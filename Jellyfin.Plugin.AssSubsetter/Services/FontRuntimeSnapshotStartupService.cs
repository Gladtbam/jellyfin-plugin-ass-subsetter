using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using MediaBrowser.Controller;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Recovers the font catalog and loads the last published snapshot after Jellyfin starts.</summary>
public sealed class FontRuntimeSnapshotStartupService : BackgroundService
{
    /// <summary>The error recorded on requests that a previous process left running.</summary>
    internal const string InterruptedRequestError = "interrupted: Jellyfin stopped while this request was running. Its files were recovered at startup; submit the request again if it is still needed.";

    private static readonly TimeSpan _startupCheckInterval = TimeSpan.FromMilliseconds(250);
    private readonly RuntimeFontLibrary _fontLibrary;
    private readonly ILogger<FontRuntimeSnapshotStartupService> _logger;
    private readonly IFontInventoryReader _repository;
    private readonly IFontOperationRepository _operations;
    private readonly FileRenameManifestStore _renameManifests;
    private readonly QuarantineFenceCalculator _quarantineFences;
    private readonly FontMaintenanceCoordinator _coordinator;
    private readonly IServerApplicationHost _applicationHost;
    private readonly IFontFilenameNormalizationExecutor _normalizer;
    private readonly FontCatalogReadiness _readiness;
    private readonly IPhysicalFileIdentityProvider _identity;
    private readonly FontAnalysisRunJournal _analysisRuns;
    private readonly IHostApplicationLifetime? _lifetime;
    private CancellationTokenRegistration _stoppingRegistration;

    /// <summary>Initializes a new instance of the <see cref="FontRuntimeSnapshotStartupService"/> class with both durable maintenance journals.</summary>
    /// <param name="fontLibrary">The owner of the published immutable runtime snapshot.</param>
    /// <param name="logger">The diagnostic sink for startup failures.</param>
    /// <param name="repository">The durable catalog whose published generation may still contain moved paths.</param>
    /// <param name="operations">Closes requests that a previous process left running.</param>
    /// <param name="renameManifests">The durable rename transition journal.</param>
    /// <param name="quarantineManifests">The durable quarantine recovery journal.</param>
    /// <param name="coordinator">The memory-only path availability fence.</param>
    /// <param name="applicationHost">Indicates when Jellyfin has completed its core startup tasks.</param>
    /// <param name="normalizer">Recovers durable rename and quarantine state before new maintenance work is allowed.</param>
    /// <param name="readiness">Reports the result of catalog recovery to other font consumers.</param>
    /// <param name="analysisRuns">Tells an analysis that a shutdown interrupted from one the previous process died in.</param>
    /// <param name="identity">Reads physical file identities; the platform provider when omitted.</param>
    /// <param name="lifetime">Signals a clean Jellyfin shutdown to <paramref name="analysisRuns"/>; outside a host, nothing does.</param>
    public FontRuntimeSnapshotStartupService(
        RuntimeFontLibrary fontLibrary,
        ILogger<FontRuntimeSnapshotStartupService> logger,
        IFontInventoryReader repository,
        IFontOperationRepository operations,
        FileRenameManifestStore renameManifests,
        IQuarantineManifestStore quarantineManifests,
        FontMaintenanceCoordinator coordinator,
        IServerApplicationHost applicationHost,
        IFontFilenameNormalizationExecutor normalizer,
        FontCatalogReadiness readiness,
        FontAnalysisRunJournal analysisRuns,
        IPhysicalFileIdentityProvider? identity = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _fontLibrary = fontLibrary ?? throw new ArgumentNullException(nameof(fontLibrary));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
        _renameManifests = renameManifests ?? throw new ArgumentNullException(nameof(renameManifests));
        _identity = identity ?? new PlatformPhysicalFileIdentityProvider();
        _quarantineFences = new QuarantineFenceCalculator(
            quarantineManifests ?? throw new ArgumentNullException(nameof(quarantineManifests)),
            repository,
            logger,
            _identity);
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _applicationHost = applicationHost;
        _normalizer = normalizer;
        _readiness = readiness;
        _analysisRuns = analysisRuns ?? throw new ArgumentNullException(nameof(analysisRuns));
        _lifetime = lifetime;
    }

    /// <summary>Stops listening for the shutdown signal and releases the background task.</summary>
    public override void Dispose()
    {
        _stoppingRegistration.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Waits for Jellyfin's core startup to finish, then initializes the catalog, reconciles maintenance journals, and loads the published font snapshot.
    /// </summary>
    /// <param name="stoppingToken">Cancels the wait for Jellyfin or the catalog work in progress.</param>
    /// <returns>The background task that reports catalog readiness after the snapshot load attempt.</returns>
    /// <remarks>Logs catalog or snapshot failures. If snapshot loading fails after catalog recovery, font maintenance can still run.</remarks>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovered = false;
        if (_lifetime is not null)
        {
            // Raised before any hosted service or task is stopped, so an analysis that the shutdown cuts short is not
            // mistaken for one that crashed the process.
            _stoppingRegistration = _lifetime.ApplicationStopping.Register(_analysisRuns.MarkStopping);
        }

        try
        {
            // Jellyfin runs core startup tasks after the generic host has started.
            while (!_applicationHost.CoreStartupHasCompleted)
            {
                await Task.Delay(_startupCheckInterval, stoppingToken).ConfigureAwait(false);
            }

            stoppingToken.ThrowIfCancellationRequested();
            await _fontLibrary.LoadPublishedSnapshotAsync(
                async token =>
                {
                    await _normalizer.ReconcileAsync(token).ConfigureAwait(false);
                    await CloseInterruptedRequestsAsync(token).ConfigureAwait(false);
                    recovered = true;
                    await RestoreFencesAsync(token).ConfigureAwait(false);
                },
                stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(
                exception,
                "[AssSubsetter] Failed to {Operation}.",
                recovered ? "load the published font runtime snapshot" : "initialize or recover the font catalog");
        }
        finally
        {
            _readiness.Complete(recovered && !stoppingToken.IsCancellationRequested);
        }
    }

    /// <summary>
    ///     Fails requests left running by the previous process, so their batches close and their rename reservations are
    ///     released. Recovery has already brought their files to a durable state; the requests themselves are not run again.
    ///     Because an interrupted request never queued the analysis that follows moved fonts, one analysis is queued unless
    ///     one is already waiting, or unless analyses keep ending with the process dying: then queueing another one would
    ///     crash Jellyfin again on every start.
    /// </summary>
    private async Task CloseInterruptedRequestsAsync(CancellationToken cancellationToken)
    {
        int closed;
        try
        {
            closed = await _operations.FailInterruptedOperationsAsync(InterruptedRequestError, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The catalog is still usable; the requests stay running and keep their reservations until the next start.
            _logger.LogError(exception, "[AssSubsetter] Failed to close font maintenance requests interrupted by the previous shutdown.");
            return;
        }

        var analysis = _analysisRuns.Recover();
        if (analysis is not null)
        {
            await ReportInterruptedAnalysisAsync(analysis, cancellationToken).ConfigureAwait(false);
        }

        if (closed == 0)
        {
            return;
        }

        _logger.LogWarning("[AssSubsetter] Closed {Count} font maintenance request(s) that were interrupted by the previous shutdown.", closed);
        if (analysis?.StopsAutomaticAnalysis == true)
        {
            return;
        }

        try
        {
            var refresh = await new FontOperationRequestStore(_operations, TimeProvider.System)
                .QueueFollowUpAnalysisAsync("interrupted-recovery:" + Guid.NewGuid().ToString("N"), cancellationToken)
                .ConfigureAwait(false);
            if (refresh is not null)
            {
                _logger.LogInformation("[AssSubsetter] Queued a font analysis to catch up with the interrupted requests. AnalysisRequestId: {AnalysisRequestId}.", refresh.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The next scheduled analysis catches up instead.
            _logger.LogWarning(exception, "[AssSubsetter] Could not queue a font analysis after closing interrupted requests.");
        }
    }

    /// <summary>The error recorded on an analysis request when the process died while it ran.</summary>
    /// <param name="stage">The last stage the analysis entered.</param>
    /// <returns>The request error.</returns>
    internal static string AbnormalExitError(string stage)
        => "interrupted: Jellyfin exited without shutting down while this analysis was in its " + stage
            + " stage. The server log of that run shows the cause.";

    /// <summary>Logs how the previous process left its analysis and, when it died, records that on the request.</summary>
    private async Task ReportInterruptedAnalysisAsync(FontAnalysisInterruption analysis, CancellationToken cancellationToken)
    {
        if (!analysis.Abnormal)
        {
            _logger.LogInformation(
                "[AssSubsetter] Jellyfin stopped while font analysis request {RequestId} was in its {Stage} stage.",
                analysis.RequestId,
                analysis.Stage);
            return;
        }

        if (analysis.StopsAutomaticAnalysis)
        {
            _logger.LogError(
                "[AssSubsetter] Jellyfin exited without shutting down while font analysis request {RequestId} was in its {Stage} stage; {Count} analyses in a row have ended this way. Startup no longer queues a font analysis after interrupted requests, so a crashing analysis cannot restart Jellyfin in a loop. Find the crash at the end of the previous server log and fix its cause, then run the font maintenance task or queue an analysis by hand; an analysis that runs to its end turns automatic catch-up back on.",
                analysis.RequestId,
                analysis.Stage,
                analysis.ConsecutiveAbnormalExits);
        }
        else
        {
            _logger.LogWarning(
                "[AssSubsetter] Jellyfin exited without shutting down while font analysis request {RequestId} was in its {Stage} stage ({Count} of {Limit} in a row). If the next analysis ends this way too, startup stops queueing font analyses.",
                analysis.RequestId,
                analysis.Stage,
                analysis.ConsecutiveAbnormalExits,
                FontAnalysisRunJournal.AbnormalExitLimit);
        }

        try
        {
            var request = await _operations.GetOperationRequestAsync(analysis.RequestId, cancellationToken).ConfigureAwait(false);
            if (request is { Status: OperationRequestStatus.Failed } && string.Equals(request.Error, InterruptedRequestError, StringComparison.Ordinal))
            {
                await _operations.UpdateOperationAsync(request with { Error = AbnormalExitError(analysis.Stage) }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The request keeps the generic interrupted error; the log above has the details.
            _logger.LogWarning(exception, "[AssSubsetter] Could not record the abnormal exit on font analysis request {RequestId}.", analysis.RequestId);
        }
    }

    private async Task RestoreFencesAsync(CancellationToken cancellationToken)
    {
        var paths = GetManifestPaths(
            await _renameManifests.LoadAllAsync(cancellationToken).ConfigureAwait(false),
            await _quarantineFences.LoadManifestsAsync(cancellationToken).ConfigureAwait(false));
        while (paths.Count > 0)
        {
            var lease = await _coordinator.AcquireExclusiveAsync(paths, cancellationToken).ConfigureAwait(false);
            await using var leaseScope = lease.ConfigureAwait(false);
            var renameManifests = await _renameManifests.LoadAllAsync(cancellationToken).ConfigureAwait(false);
            var quarantineManifests = await _quarantineFences.LoadManifestsAsync(cancellationToken).ConfigureAwait(false);
            var currentPaths = GetManifestPaths(renameManifests, quarantineManifests);
            if (!paths.IsSupersetOf(currentPaths))
            {
                // Reacquire the full path set in the coordinator's lock order if the journals changed.
                paths = currentPaths;
                continue;
            }

            var published = await _repository.LoadPublishedFileEvidenceByPathAsync(currentPaths, cancellationToken).ConfigureAwait(false);
            RestoreFences(renameManifests, quarantineManifests, published.ToLookup(file => file.Path, FontPathComparison.Comparer));
            return;
        }
    }

    private static HashSet<string> GetManifestPaths(
        IReadOnlyList<RenameManifest> renameManifests, IReadOnlyList<QuarantineManifest> quarantineManifests)
        => renameManifests.SelectMany(manifest => manifest.Batch.RenameItems.Select(item => manifest.Request.Kind == FontOperationKind.RollbackNames ? item.NewPath : item.OldPath))
            .Concat(QuarantineFenceCalculator.CandidatePaths(quarantineManifests))
            .ToHashSet(FontPathComparison.Comparer);

    private void RestoreFences(
        IReadOnlyList<RenameManifest> renameManifests,
        IReadOnlyList<QuarantineManifest> quarantineManifests,
        ILookup<string, (string Path, string PhysicalIdentity, long GenerationId)> publishedByPath)
    {
        foreach (var manifest in renameManifests)
        {
            var rollback = manifest.Request.Kind == FontOperationKind.RollbackNames;
            foreach (var item in manifest.Batch.RenameItems)
            {
                if (item.Status is not (RenameItemStatus.Moving or RenameItemStatus.Temporary
                    or RenameItemStatus.Renamed or RenameItemStatus.RollingBack or RenameItemStatus.RolledBack))
                {
                    continue;
                }

                var source = rollback ? item.NewPath : item.OldPath;
                if (publishedByPath[source].Any(file => string.Equals(file.PhysicalIdentity, item.Evidence.PhysicalIdentity, StringComparison.Ordinal)
                    && (rollback || file.GenerationId == item.Evidence.GenerationId))
                    && !OriginalFilePresent(source, item.Evidence.PhysicalIdentity))
                {
                    _coordinator.SetRenamePathAvailable(source, false);
                }
            }
        }

        _coordinator.ReplaceQuarantineFences(_quarantineFences.Compute(quarantineManifests, publishedByPath));
    }

    private bool OriginalFilePresent(string path, string identity)
    {
        try
        {
            return File.Exists(path) && string.Equals(_identity.GetIdentity(path), identity, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
