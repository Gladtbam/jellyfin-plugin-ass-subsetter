using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

/// <summary>Serializes inventory analysis and file maintenance while preserving durable operation-request lifecycles.</summary>
public sealed partial class FontMaintenanceTaskExecutor : IFontMaintenanceTaskExecutor, IDisposable
{
    private static readonly JsonSerializerOptions _jsonOptions = JsonSerializerOptions.Web;
    private readonly IFontMaintenanceExecutionRepository _repository;
    private readonly FontAnalysisWorkflow _workflow;
    private readonly ILogger<FontMaintenanceTaskExecutor> _logger;
    private readonly FontCatalogReadiness? _readiness;
    private readonly FontOperationRequestStore _requestStore;
    private readonly TimeProvider _timeProvider;
    private readonly IFontFilenameNormalizationExecutor _filenameNormalizer;
    private readonly Func<OperationRequest, IProgress<double>?, CancellationToken, Task<MaintenanceBatch>> _quarantine;
    private readonly Func<OperationRequest, CancellationToken, Task<MaintenanceBatch>> _restore;
    private readonly Func<IProgress<double>?, CancellationToken, Task<int>> _purge;
    private readonly Lock _taskLifetime = new();
    private readonly Action? _signalPendingRequests;
    private readonly Func<long, CancellationToken, Task<FontRenameCandidateState>>? _rebuildCandidates;
    private readonly Func<FontRenameCandidateReadRequirements>? _candidateRequirements;
    private readonly Func<CancellationToken, Task<OperationRequest?>>? _ensureCandidates;
    private readonly FontAnalysisRunJournal? _analysisRuns;
    private bool _taskActive;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="FontMaintenanceTaskExecutor"/> class.</summary>
    /// <param name="repository">The durable font catalog and operation queue.</param>
    /// <param name="requestStore">The immutable idempotent request factory.</param>
    /// <param name="workflow">The analysis and publication workflow.</param>
    /// <param name="quarantineManager">The recoverable quarantine lifecycle.</param>
    /// <param name="filenameNormalizer">The filename maintenance executor.</param>
    /// <param name="timeProvider">The request clock.</param>
    /// <param name="requestDispatcher">Signals pending requests.</param>
    /// <param name="candidateService">The candidate lifecycle.</param>
    /// <param name="candidateQueue">Queues candidate repairs.</param>
    /// <param name="refreshService">Signals candidate refresh.</param>
    /// <param name="logger">The task logger.</param>
    /// <param name="readiness">The shared startup recovery result.</param>
    /// <param name="analysisRuns">Records the running analysis so startup can tell when one took the process down.</param>
    public FontMaintenanceTaskExecutor(
        IFontMaintenanceExecutionRepository repository,
        FontOperationRequestStore requestStore,
        FontAnalysisWorkflow workflow,
        FontQuarantineManager quarantineManager,
        IFontFilenameNormalizationExecutor filenameNormalizer,
        TimeProvider timeProvider,
        IFontOperationRequestDispatcher requestDispatcher,
        FontRenameCandidateService candidateService,
        FontRenameCandidateRefreshQueue candidateQueue,
        FontRenameCandidateRefreshService refreshService,
        ILogger<FontMaintenanceTaskExecutor> logger,
        FontCatalogReadiness readiness,
        FontAnalysisRunJournal analysisRuns)
    {
        ArgumentNullException.ThrowIfNull(quarantineManager);
        ArgumentNullException.ThrowIfNull(candidateService);
        ArgumentNullException.ThrowIfNull(candidateQueue);

        _repository = repository;
        _requestStore = requestStore;
        _workflow = workflow;
        _logger = logger;
        _readiness = readiness;
        _timeProvider = timeProvider;
        _filenameNormalizer = filenameNormalizer;
        _quarantine = quarantineManager.QuarantineAsync;
        _restore = quarantineManager.RestoreAsync;
        _purge = (progress, token) => quarantineManager.PurgeExpiredAsync(token, progress);
        _rebuildCandidates = candidateService.RebuildCurrentAsync;
        _candidateRequirements = candidateService.ReadRequirements;
        _ensureCandidates = candidateQueue.EnsureCurrentAsync;
        _analysisRuns = analysisRuns ?? throw new ArgumentNullException(nameof(analysisRuns));
        _signalPendingRequests = () =>
        {
            requestDispatcher.Signal();
            refreshService.Signal();
        };
    }

    internal FontMaintenanceTaskExecutor(
        IFontRepository repository,
        FontOperationRequestStore requestStore,
        TimeProvider timeProvider,
        IFontFilenameNormalizationExecutor filenameNormalizer,
        Func<IProgress<double>?, bool, CancellationToken, Task<FontInventoryScanResult>> refresh,
        Func<long, IProgress<double>?, CancellationToken, Task<AnalysisBatch>> analyze,
        Func<OperationRequest, IProgress<double>?, CancellationToken, Task<MaintenanceBatch>> quarantine,
        Func<OperationRequest, CancellationToken, Task<MaintenanceBatch>> restore,
        Func<IProgress<double>?, CancellationToken, Task<int>> purge,
        Func<AnalysisBatch, FontRenameCandidatePreparation?, CancellationToken, Task<AnalysisBatch>> publish,
        Action? signalPendingRequests = null,
        Func<FontInventoryScanResult, IProgress<double>?, CancellationToken, Task>? validate = null,
        Func<AnalysisBatch, CancellationToken, Task<FontRenameCandidatePreparation>>? prepare = null,
        Func<long, CancellationToken, Task>? repairCandidates = null,
        Func<long, CancellationToken, Task<FontRenameCandidateState>>? rebuildCandidates = null,
        Func<FontRenameCandidateReadRequirements>? candidateRequirements = null,
        Func<CancellationToken, Task<OperationRequest?>>? ensureCandidates = null,
        ILogger<FontMaintenanceTaskExecutor>? logger = null,
        FontAnalysisRunJournal? analysisRuns = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? NullLogger<FontMaintenanceTaskExecutor>.Instance;
        _requestStore = requestStore ?? throw new ArgumentNullException(nameof(requestStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _filenameNormalizer = filenameNormalizer ?? throw new ArgumentNullException(nameof(filenameNormalizer));
        _workflow = new FontAnalysisWorkflow(repository, refresh, analyze, publish, validate, prepare, repairCandidates, _logger);
        _rebuildCandidates = rebuildCandidates;
        _candidateRequirements = candidateRequirements;
        _ensureCandidates = ensureCandidates;
        _analysisRuns = analysisRuns;
        _quarantine = quarantine ?? throw new ArgumentNullException(nameof(quarantine));
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        _purge = purge ?? throw new ArgumentNullException(nameof(purge));
        _signalPendingRequests = signalPendingRequests;
    }

    /// <summary>Gets a value indicating whether a font operation holds the shared maintenance slot.</summary>
    public bool IsBusy
    {
        get
        {
            lock (_taskLifetime)
            {
                return _taskActive;
            }
        }
    }

    /// <summary>Consumes existing durable authorization without synthesizing scheduled work.</summary>
    /// <param name="kind">The pending operation kind.</param>
    /// <param name="progress">Receives execution progress.</param>
    /// <param name="cancellationToken">Cancels background execution.</param>
    /// <returns>The consumed operation, or a deferred result while another task is active or its authorization was already claimed.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> has no supported scheduled operation.</exception>
    public Task<FontTaskExecutionResult> ExecutePendingOperationAsync(FontOperationKind kind, IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        Func<Task<FontTaskExecutionResult>> work = kind switch
        {
            FontOperationKind.Analyze or FontOperationKind.RebuildDerivedData => () => RunAnalysisCoreAsync(progress, allowScheduledWork: false, cancellationToken),
            FontOperationKind.RefreshRenameCandidates => () => RefreshClaimedCandidatesAsync(cancellationToken),
            FontOperationKind.Quarantine => () => RunQuarantineCoreAsync(progress, allowScheduledWork: false, cancellationToken),
            FontOperationKind.Purge => () => RunPurgeCoreAsync(progress, allowScheduledWork: false, cancellationToken),
            FontOperationKind.NormalizeNames or FontOperationKind.RollbackNames => () => RunFilenameOperationCoreAsync(progress, allowScheduledWork: false, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No scheduled font operation handles this request.")
        };
        return RunExclusiveAsync(work, cancellationToken);
    }

    /// <summary>Rejects new tasks while allowing the current operation to finish.</summary>
    public void Dispose()
    {
        lock (_taskLifetime)
        {
            _disposed = true;
        }
    }

    private async Task<(int DeletedBatches, int DeletedGenerations)> PruneHistoryCoreAsync(int retentionCount, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] History pruning reports. RetentionCount: {RetentionCount}.", retentionCount);
        }

        var batches = await _repository.PruneAnalysisBatchesAsync(retentionCount, cancellationToken).ConfigureAwait(false);
        progress.Report(3);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] History pruning inventory. DeletedBatches: {DeletedBatches}.", batches);
        }

        var abandonedBeforeUtc = _timeProvider.GetUtcNow().AddDays(-1);
        var generations = await _repository.PruneObsoleteGenerationsAsync(
            retentionCount,
            abandonedBeforeUtc,
            new ScaledProgress(progress, 3, 99),
            cancellationToken).ConfigureAwait(false);
        return (batches, generations);
    }

    private async Task<FontTaskExecutionResult> RunAnalysisCoreAsync(IProgress<double> progress, bool allowScheduledWork, CancellationToken cancellationToken)
    {
        // A catalog found damaged since startup is replaced before anything reads or writes it: reconciling then imports the
        // manifests into the new one. The replacement also drops the request that started this run, so one is created again.
        allowScheduledWork |= await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _filenameNormalizer.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        var request = await ClaimAnalysisOrRebuildRequestAsync(allowScheduledWork, cancellationToken).ConfigureAwait(false);
        return request is null
            ? new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing)
            : await RunClaimedAsync(request, () => AnalyzeClaimedAsync(request, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Runs a claimed analysis and records it in the run journal, so the next start knows when this process died in the
    ///     middle of it instead of returning.
    /// </summary>
    private async Task<FontTaskExecutionResult> AnalyzeClaimedAsync(OperationRequest request, IProgress<double> progress, CancellationToken cancellationToken)
    {
        _analysisRuns?.Begin(request);
        var finished = true;
        try
        {
            return await AnalyzeAndCompleteAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            finished = false;
            throw;
        }
        finally
        {
            _analysisRuns?.End(request.Id, finished);
        }
    }

    private async Task<FontTaskExecutionResult> AnalyzeAndCompleteAsync(OperationRequest request, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var (batchId, batchStatus, scan) = await _workflow.RunAsync(
            request.Id,
            request.Kind == FontOperationKind.RebuildDerivedData,
            progress,
            cancellationToken,
            _analysisRuns is null ? null : stage => _analysisRuns.SetStage(request.Id, stage)).ConfigureAwait(false);
        var generationId = scan.GenerationId;
        var status = batchStatus == AnalysisBatchStatus.Complete
            ? OperationRequestStatus.Complete
            : OperationRequestStatus.Failed;
        await CompleteRequestAsync(
            request with { ResultJson = status == OperationRequestStatus.Complete ? JsonSerializer.Serialize(new FontScanOutcome(generationId, batchId, scan.HasChanges, scan.ChangeReasons), _jsonOptions) : null },
            status,
            status == OperationRequestStatus.Failed ? "The analysis batch did not complete." : null).ConfigureAwait(false);
        if (status == OperationRequestStatus.Complete)
        {
            progress.Report(100);
        }

        return new FontTaskExecutionResult(
            batchId,
            status == OperationRequestStatus.Complete ? (scan.HasChanges ? FontTaskOutcome.Analyzed : FontTaskOutcome.NoChanges) : FontTaskExecutionResult.FromBatch(batchStatus),
            request.Id);
    }

    private async Task<FontTaskExecutionResult> RunQuarantineCoreAsync(IProgress<double> progress, bool allowScheduledWork, CancellationToken cancellationToken)
    {
        var request = await _repository.ClaimNextOperationAsync(
            FontOperationKind.Quarantine,
            cancellationToken).ConfigureAwait(false);
        if (request is null)
        {
            if (!allowScheduledWork)
            {
                return new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing);
            }

            var latest = await _repository.GetLatestCompleteAnalysisSummaryAsync(cancellationToken).ConfigureAwait(false);
            if (latest is null)
            {
                return new FontTaskExecutionResult(null, FontTaskOutcome.AnalysisMissing);
            }

            var analysis = latest.Value.Summary;
            if (!await IsCurrentAsync(analysis, cancellationToken).ConfigureAwait(false))
            {
                return new FontTaskExecutionResult(analysis.Id, FontTaskOutcome.AnalysisStale);
            }

            var selectedFileIds = await _repository.LoadQuarantineCandidateFileIdsAsync(analysis.Id, null, cancellationToken).ConfigureAwait(false);
            if (selectedFileIds.Count == 0)
            {
                return new FontTaskExecutionResult(analysis.Id, FontTaskOutcome.NoCandidates);
            }

            var scheduled = await _requestStore.CreateScheduledQuarantineAsync(analysis.Id, selectedFileIds, cancellationToken).ConfigureAwait(false);
            if (scheduled.Status != OperationRequestStatus.Pending)
            {
                var outcome = scheduled.Status == OperationRequestStatus.Running
                    ? FontTaskOutcome.RequestActive
                    : FontTaskOutcome.RequestAlreadyProcessed;
                return new FontTaskExecutionResult(analysis.Id, outcome, scheduled.Id);
            }

            request = await _repository.ClaimNextOperationAsync(
                FontOperationKind.Quarantine,
                cancellationToken).ConfigureAwait(false);
            if (request is null)
            {
                return new FontTaskExecutionResult(analysis.Id, FontTaskOutcome.RequestActive);
            }
        }

        return await RunClaimedAsync(
            request,
            async () =>
            {
                if (!await IsCurrentRequestAnalysisAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The request analysis is missing, stale, or no longer matches the published inventory.");
                }

                progress.Report(5);
                return await RunMaintenanceOperationAsync(
                    request,
                    (operationRequest, token) => _quarantine(operationRequest, new ScaledProgress(progress, 5, 95), token),
                    cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Queues one analysis after a quarantine or restore moved fonts, so the catalog, the duplicate groups and the
    ///     quarantine fences catch up without waiting for the next scheduled analysis. It costs one incremental scan, which
    ///     rereads only changed files, plus one analysis. Nothing is queued when an analysis is already waiting, because that
    ///     one sees the change too.
    /// </summary>
    /// <param name="request">The finished maintenance request.</param>
    /// <param name="batch">The batch the request left behind.</param>
    /// <param name="restoredBefore">The selected files the batch had already restored before this request ran.</param>
    private async Task QueueRefreshAfterFileChangesAsync(OperationRequest request, MaintenanceBatch batch, IReadOnlySet<long> restoredBefore)
    {
        var changed = request.Kind switch
        {
            FontOperationKind.Quarantine => batch.Items.Any(item => item.Status == QuarantineItemStatus.Quarantined),
            FontOperationKind.Restore => RestoredSelection(request, batch, restoredBefore),
            _ => false
        };
        if (!changed)
        {
            return;
        }

        try
        {
            var refresh = await _requestStore.QueueFollowUpAnalysisAsync(
                "maintenance-refresh:" + request.Id.ToString(CultureInfo.InvariantCulture),
                CancellationToken.None).ConfigureAwait(false);
            if (refresh is not null && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "[AssSubsetter] Queued a font analysis because {Kind} request {RequestId} moved fonts. AnalysisRequestId: {AnalysisRequestId}.",
                    request.Kind,
                    request.Id,
                    refresh.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The maintenance itself succeeded; the next scheduled analysis catches up instead.
            _logger.LogWarning(exception, "[AssSubsetter] Could not queue a font analysis after {Kind} request {RequestId} moved fonts.", request.Kind, request.Id);
        }
    }

    /// <summary>
    ///     Queues the same analysis after a quarantine or restore that was cancelled or failed part way, for the fonts it had
    ///     already moved. Every moved item is saved as it finishes, so the stored batch tells which ones those are.
    /// </summary>
    /// <param name="request">The interrupted maintenance request.</param>
    /// <param name="restoredBefore">The selected files the batch had already restored before this request ran.</param>
    private async Task QueueRefreshAfterInterruptionAsync(OperationRequest request, IReadOnlySet<long> restoredBefore)
    {
        if (request.Kind is not (FontOperationKind.Quarantine or FontOperationKind.Restore))
        {
            // A rename batch records in its manifest that it owes an analysis, and recovery queues it.
            return;
        }

        try
        {
            var batch = request.Kind == FontOperationKind.Quarantine
                ? await _repository.GetMaintenanceBatchByOperationRequestAsync(request.Id, CancellationToken.None).ConfigureAwait(false)
                : JsonSerializer.Deserialize<FontOperationRequestPayload>(request.RequestJson, _jsonOptions) is { } payload
                    ? await _repository.GetMaintenanceBatchAsync(payload.BatchId, CancellationToken.None).ConfigureAwait(false)
                    : null;
            if (batch is not null)
            {
                await QueueRefreshAfterFileChangesAsync(request, batch, restoredBefore).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // The interruption itself is what the caller has to see.
            _logger.LogWarning(exception, "[AssSubsetter] Could not read what the interrupted {Kind} request {RequestId} had moved.", request.Kind, request.Id);
        }
    }

    private static bool RestoredSelection(OperationRequest request, MaintenanceBatch batch, IReadOnlySet<long> restoredBefore)
    {
        var payload = JsonSerializer.Deserialize<FontOperationRequestPayload>(request.RequestJson, _jsonOptions);
        return payload is not null
            && batch.Items.Any(item => item.Status == QuarantineItemStatus.Restored
                && payload.SelectedFileIds.Contains(item.FileId)
                && !restoredBefore.Contains(item.FileId));
    }

    /// <summary>
    ///     Reads which selected files a restore request's batch had already restored, so a retry that restores nothing new
    ///     does not queue an analysis. When the batch cannot be read, nothing counts as restored before and the analysis is
    ///     queued as it was before this check.
    /// </summary>
    private async Task<IReadOnlySet<long>> LoadRestoredBeforeAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        if (request.Kind != FontOperationKind.Restore)
        {
            return new HashSet<long>();
        }

        try
        {
            var payload = JsonSerializer.Deserialize<FontOperationRequestPayload>(request.RequestJson, _jsonOptions);
            var batch = payload is null ? null : await _repository.GetMaintenanceBatchAsync(payload.BatchId, cancellationToken).ConfigureAwait(false);
            return batch is null
                ? new HashSet<long>()
                : batch.Items.Where(item => item.Status == QuarantineItemStatus.Restored).Select(item => item.FileId).ToHashSet();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "[AssSubsetter] Could not read restore request {RequestId}'s batch before it ran.", request.Id);
            return new HashSet<long>();
        }
    }

    /// <summary>Consumes at most one explicit restore request.</summary>
    /// <param name="cancellationToken">A token that cancels before or during restore.</param>
    /// <returns>The maintenance batch or safe-skip summary.</returns>
    public async Task<FontTaskExecutionResult> RestoreQuarantinedFontsAsync(CancellationToken cancellationToken)
    {
        return await RunExclusiveAsync(
            async () =>
            {
                var request = await _repository.ClaimNextOperationAsync(
                    FontOperationKind.Restore,
                    cancellationToken).ConfigureAwait(false);
                return request is null
                    ? new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing)
                    : await ExecuteRequestAsync(request, _restore, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<FontTaskExecutionResult> RunPurgeCoreAsync(IProgress<double> progress, bool allowScheduledWork, CancellationToken cancellationToken)
    {
        var request = allowScheduledWork
            ? await ClaimOrSynthesizeTaskRequestAsync(FontOperationKind.Purge, cancellationToken).ConfigureAwait(false)
            : await _repository.ClaimNextOperationAsync(FontOperationKind.Purge, cancellationToken).ConfigureAwait(false);
        return request is null
            ? new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing)
            : await RunClaimedAsync(request, () => PurgeClaimedAsync(request, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<FontTaskExecutionResult> PurgeClaimedAsync(OperationRequest request, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Quarantine purge verification started. RequestId: {RequestId}.", request.Id);
        }

        progress.Report(5);
        var purged = await _purge(new ScaledProgress(progress, 5, 95), cancellationToken).ConfigureAwait(false);
        progress.Report(95);
        await CompleteRequestAsync(request, OperationRequestStatus.Complete, null).ConfigureAwait(false);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Quarantine purge completed. RequestId: {RequestId}; PurgedFiles: {PurgedFiles}.", request.Id, purged);
        }

        return new FontTaskExecutionResult(null, FontTaskOutcome.Purged, request.Id);
    }

    private async Task<FontTaskExecutionResult> RunFilenameOperationCoreAsync(IProgress<double> progress, bool allowScheduledWork, CancellationToken cancellationToken)
    {
        var request = await _repository.ClaimNextOperationAsync(FontOperationKind.NormalizeNames, cancellationToken).ConfigureAwait(false);
        if (request is not null)
        {
            return await ExecuteRequestAsync(request, (operation, token) => _filenameNormalizer.ExecuteAsync(operation, token, progress), cancellationToken).ConfigureAwait(false);
        }

        request = await _repository.ClaimNextOperationAsync(FontOperationKind.RollbackNames, cancellationToken).ConfigureAwait(false);
        if (request is not null)
        {
            return await ExecuteRequestAsync(request, (operation, token) => _filenameNormalizer.RollbackAsync(operation, token, progress), cancellationToken).ConfigureAwait(false);
        }

        if (!allowScheduledWork)
        {
            return new FontTaskExecutionResult(null, FontTaskOutcome.RequestMissing);
        }

        var created = await _filenameNormalizer.CreateCurrentRequestAsync(cancellationToken).ConfigureAwait(false);
        if (created is null)
        {
            return new FontTaskExecutionResult(null, FontTaskOutcome.RenameCandidatesEmpty);
        }

        request = await _repository.ClaimNextOperationAsync(FontOperationKind.NormalizeNames, cancellationToken).ConfigureAwait(false);
        return request is null
            ? new FontTaskExecutionResult(null, FontTaskOutcome.RequestActive, created.Id)
            : await ExecuteRequestAsync(request, (operation, token) => _filenameNormalizer.ExecuteAsync(operation, token, progress), cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryEnterTaskAsync(CancellationToken cancellationToken)
    {
        if (_readiness is not null && !await _readiness.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The font catalog could not be recovered. See the server log for details.");
        }

        lock (_taskLifetime)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_taskActive)
            {
                return false;
            }

            _taskActive = true;
            return true;
        }
    }

    /// <summary>Runs <paramref name="work"/> while holding the shared execution slot.</summary>
    /// <param name="work">The font task.</param>
    /// <param name="cancellationToken">Cancels the wait for catalog recovery.</param>
    /// <returns>The task result, or <see cref="FontTaskOutcome.TaskActive"/> when another font task holds the slot.</returns>
    private async Task<FontTaskExecutionResult> RunExclusiveAsync(Func<Task<FontTaskExecutionResult>> work, CancellationToken cancellationToken)
    {
        if (!await TryEnterTaskAsync(cancellationToken).ConfigureAwait(false))
        {
            return new FontTaskExecutionResult(null, FontTaskOutcome.TaskActive);
        }

        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            ReleaseTask();
        }
    }

    private void ReleaseTask()
    {
        lock (_taskLifetime)
        {
            _taskActive = false;
        }

        _signalPendingRequests?.Invoke();
    }

    private async Task<OperationRequest> ClaimOrSynthesizeTaskRequestAsync(
        FontOperationKind kind,
        CancellationToken cancellationToken)
    {
        var request = await _repository.ClaimNextOperationAsync(kind, cancellationToken).ConfigureAwait(false);
        if (request is not null)
        {
            return request;
        }

        await _requestStore.CreateTaskAsync(
            kind,
            "scheduled-" + kind.ToString().ToLowerInvariant() + ":" + Guid.NewGuid().ToString("N"),
            cancellationToken).ConfigureAwait(false);
        request = await _repository.ClaimNextOperationAsync(kind, cancellationToken).ConfigureAwait(false);
        return request ?? throw new InvalidOperationException("The scheduled operation request could not be claimed.");
    }

    private async Task<OperationRequest?> ClaimAnalysisOrRebuildRequestAsync(bool allowScheduledWork, CancellationToken cancellationToken)
    {
        var request = await _repository.ClaimNextOperationAsync(FontOperationKind.Analyze, cancellationToken).ConfigureAwait(false);
        if (request is not null)
        {
            return request;
        }

        request = await _repository.ClaimNextOperationAsync(FontOperationKind.RebuildDerivedData, cancellationToken).ConfigureAwait(false);
        return request ?? (allowScheduledWork
            ? await ClaimOrSynthesizeTaskRequestAsync(FontOperationKind.Analyze, cancellationToken).ConfigureAwait(false)
            : null);
    }

    private async Task<bool> IsCurrentAsync(AnalysisBatchSummary analysis, CancellationToken cancellationToken)
        => analysis.Status == AnalysisBatchStatus.Complete
            && await _repository.GetPublishedInventoryGenerationAsync(cancellationToken).ConfigureAwait(false) == analysis.GenerationId;

    private async Task<bool> IsCurrentRequestAnalysisAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        if (!request.AnalysisBatchId.HasValue)
        {
            return false;
        }

        var analysis = await _repository.GetAnalysisSummaryAsync(request.AnalysisBatchId.Value, cancellationToken).ConfigureAwait(false);
        return analysis is not null && await IsCurrentAsync(analysis, cancellationToken).ConfigureAwait(false);
    }

    private Task<FontTaskExecutionResult> ExecuteRequestAsync(
        OperationRequest request,
        Func<OperationRequest, CancellationToken, Task<MaintenanceBatch>> operation,
        CancellationToken cancellationToken)
        => RunClaimedAsync(request, () => RunMaintenanceOperationAsync(request, operation, cancellationToken), cancellationToken);

    private async Task<FontTaskExecutionResult> RunMaintenanceOperationAsync(
        OperationRequest request,
        Func<OperationRequest, CancellationToken, Task<MaintenanceBatch>> operation,
        CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] File maintenance started. RequestId: {RequestId}; Kind: {Kind}.", request.Id, request.Kind);
        }

        var stopwatch = Stopwatch.StartNew();
        var restoredBefore = await LoadRestoredBeforeAsync(request, cancellationToken).ConfigureAwait(false);
        MaintenanceBatch batch;
        try
        {
            batch = await operation(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await QueueRefreshAfterInterruptionAsync(request, restoredBefore).ConfigureAwait(false);
            throw;
        }

        var logLevel = batch.Status == MaintenanceBatchStatus.Complete ? LogLevel.Information : LogLevel.Warning;
        if (_logger.IsEnabled(logLevel))
        {
            var counts = batch.RenameItems.Count > 0
                ? string.Join(", ", batch.RenameItems.GroupBy(item => item.Status).Select(group => group.Key + ":" + group.Count()))
                : string.Join(", ", batch.Items.GroupBy(item => item.Status).Select(group => group.Key + ":" + group.Count()));
            var errors = string.Join("; ", batch.RenameItems.Select(item => item.Error).Concat(batch.Items.Select(item => item.Error))
                .Where(error => !string.IsNullOrEmpty(error)).GroupBy(error => error).Select(group => group.Key + " (" + group.Count() + ")"));
            _logger.Log(
                logLevel,
                "[AssSubsetter] File maintenance finished. RequestId: {RequestId}; BatchId: {BatchId}; Kind: {Kind}; Status: {Status}; Counts: {Counts}; Reasons: {Reasons}; ElapsedMs: {ElapsedMs}.",
                request.Id,
                batch.Id,
                request.Kind,
                batch.Status,
                counts,
                errors,
                stopwatch.ElapsedMilliseconds);
        }

        var requestStatus = batch.Status switch
        {
            MaintenanceBatchStatus.Cancelled => OperationRequestStatus.Cancelled,
            MaintenanceBatchStatus.Failed or MaintenanceBatchStatus.Running => OperationRequestStatus.Failed,
            _ => OperationRequestStatus.Complete
        };
        await CompleteRequestAsync(
            request,
            requestStatus,
            requestStatus == OperationRequestStatus.Failed
                ? batch.Status == MaintenanceBatchStatus.Running ? "The maintenance batch was interrupted; its durable manifest remains recoverable." : "The maintenance batch failed."
                : null).ConfigureAwait(false);
        await QueueRefreshAfterFileChangesAsync(request, batch, restoredBefore).ConfigureAwait(false);
        return new FontTaskExecutionResult(batch.Id, FontTaskExecutionResult.FromBatch(batch.Status), request.Id);
    }

    /// <summary>
    ///     Runs <paramref name="work"/> for a claimed request. When the work throws, the request is closed as cancelled or
    ///     failed so it never stays claimed, and the exception carries the request identifiers.
    /// </summary>
    /// <param name="request">The claimed request.</param>
    /// <param name="work">Executes the request and closes it on success.</param>
    /// <param name="cancellationToken">The token whose cancellation closes the request as cancelled instead of failed.</param>
    /// <returns>The result of <paramref name="work"/>.</returns>
    private async Task<FontTaskExecutionResult> RunClaimedAsync(
        OperationRequest request,
        Func<Task<FontTaskExecutionResult>> work,
        CancellationToken cancellationToken)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            await CompleteRequestAsync(request, OperationRequestStatus.Cancelled, "The scheduled task was cancelled.").ConfigureAwait(false);
            AddOperationRequestIdentifiers(exception, request);
            throw;
        }
        catch (Exception exception)
        {
            await CompleteRequestAsync(request, OperationRequestStatus.Failed, exception.Message).ConfigureAwait(false);
            AddOperationRequestIdentifiers(exception, request);
            throw;
        }
    }

    private Task CompleteRequestAsync(OperationRequest request, OperationRequestStatus status, string? error)
    {
        return _repository.UpdateOperationAsync(
            request with
            {
                Status = status,
                CompletedUtc = _timeProvider.GetUtcNow(),
                Error = error
            },
            CancellationToken.None);
    }

    private static void AddOperationRequestIdentifiers(Exception exception, OperationRequest request)
    {
        exception.Data[FontScheduledTaskExecution.OperationRequestIdDataKey] = request.Id;
        var batchId = request.AnalysisBatchId;
        if (!batchId.HasValue)
        {
            try
            {
                batchId = JsonSerializer.Deserialize<FontOperationRequestPayload>(request.RequestJson, _jsonOptions)?.BatchId;
            }
            catch (JsonException)
            {
                batchId = null;
            }
        }

        if (batchId is > 0)
        {
            exception.Data[FontScheduledTaskExecution.BatchIdDataKey] = batchId.Value;
        }
    }
}
