using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Executes recoverable, per-file quarantine lifecycle transitions from immutable requests.</summary>
public sealed class FontQuarantineManager
{
    private readonly IFontRepository _repository;
    private readonly FontMaintenanceCoordinator _coordinator;
    private readonly IQuarantineFileSystem _fileSystem;
    private readonly string _quarantineRoot;
    private readonly TimeProvider _timeProvider;
    private readonly QuarantineBatchStore _store;
    private readonly QuarantineItemFiles _files;
    private readonly QuarantineItemMover _mover;
    private readonly QuarantineItemRestorer _restorer;
    private readonly QuarantineExpiry _expiry;
    private readonly QuarantineRecovery _recovery;

    /// <summary>Initializes a new instance of the <see cref="FontQuarantineManager"/> class.</summary>
    /// <param name="repository">The durable font repository.</param>
    /// <param name="coordinator">The runtime Font File lease coordinator.</param>
    /// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
    /// <param name="manifestStore">The durable recovery-manifest store.</param>
    /// <param name="quarantineRoot">The fixed plugin-internal quarantine root.</param>
    /// <param name="timeProvider">The UTC clock used for lifecycle timestamps.</param>
    /// <param name="policy">Creates the current directory policy used to guard recovery mutations.</param>
    /// <param name="logger">Records quarantine expiry counts and blocked reasons.</param>
    public FontQuarantineManager(
        IFontRepository repository,
        FontMaintenanceCoordinator coordinator,
        IQuarantineFileSystem fileSystem,
        IQuarantineManifestStore manifestStore,
        string quarantineRoot,
        TimeProvider timeProvider,
        Func<FontDirectoryPolicyResolver> policy,
        ILogger<FontQuarantineManager>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        ArgumentNullException.ThrowIfNull(manifestStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantineRoot);
        _quarantineRoot = Path.GetFullPath(quarantineRoot);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentNullException.ThrowIfNull(policy);
        ILogger log = logger ?? NullLogger<FontQuarantineManager>.Instance;
        _store = new QuarantineBatchStore(repository, manifestStore, log);
        _files = new QuarantineItemFiles(fileSystem, policy);
        _mover = new QuarantineItemMover(_files, fileSystem, coordinator, timeProvider);
        _restorer = new QuarantineItemRestorer(_files, fileSystem, coordinator, timeProvider, policy);
        _expiry = new QuarantineExpiry(_files, fileSystem, coordinator, _store, repository, manifestStore, timeProvider, log);
        _recovery = new QuarantineRecovery(_files, _mover, _restorer, fileSystem, coordinator, _store, repository, manifestStore, timeProvider, log);
    }

    /// <summary>Quarantines selected physical Font Files and reports per-file progress.</summary>
    /// <param name="request">The persisted immutable quarantine request.</param>
    /// <param name="progress">Receives percentage progress across the selected files.</param>
    /// <param name="cancellationToken">A token that stops before acquiring later items.</param>
    /// <returns>The durable terminal or resumable maintenance batch.</returns>
    public async Task<MaintenanceBatch> QuarantineAsync(OperationRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id <= 0 || request.Kind != FontOperationKind.Quarantine || !request.AnalysisBatchId.HasValue)
        {
            throw new ArgumentException("A persisted quarantine request with an analysis batch is required.", nameof(request));
        }

        var payload = FontOperationRequestPayloadCodec.ParseSelection(request.RequestJson);
        if (payload.BatchId != request.AnalysisBatchId.Value)
        {
            throw new InvalidOperationException("The immutable payload does not match the referenced analysis batch.");
        }

        var analysis = await _repository.GetAnalysisBatchAsync(payload.BatchId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The referenced analysis batch does not exist.");
        if (analysis.Status != AnalysisBatchStatus.Complete)
        {
            throw new InvalidOperationException("Only a complete analysis batch can authorize quarantine.");
        }

        if (analysis.EvidenceVersion != FontDuplicateAnalyzer.CurrentEvidenceVersion
            || analysis.Relations.Any(relation => relation.EvidenceVersion != FontDuplicateAnalyzer.CurrentEvidenceVersion))
        {
            throw new InvalidOperationException("Unsupported analysis evidence cannot authorize quarantine; run a fresh analysis.");
        }

        var inventory = await _repository.LoadPublishedInventoryAsync(cancellationToken).ConfigureAwait(false);
        if (inventory.Count == 0 || inventory.Any(file => file.GenerationId != analysis.GenerationId))
        {
            throw new InvalidOperationException("The published inventory generation no longer matches the analysis batch.");
        }

        var files = inventory.ToDictionary(file => file.Id);
        // If this request's own manifest is the unreadable one, saving the new manifest over it fails before any file moves.
        var (existingManifest, _) = await _store.FindManifestAsync(candidate => candidate.OperationRequestId == request.Id, cancellationToken).ConfigureAwait(false);
        MaintenanceBatch batch;
        QuarantineManifest manifest;
        if (existingManifest is null)
        {
            await EnsureSpaceAsync(files, payload.SelectedFileIds, cancellationToken).ConfigureAwait(false);
            var existingBatch = await _repository.GetMaintenanceBatchByOperationRequestAsync(
                request.Id,
                cancellationToken).ConfigureAwait(false);
            batch = existingBatch ?? await _repository.SaveMaintenanceBatchAsync(
                new MaintenanceBatch
                {
                    OperationRequestId = request.Id,
                    Kind = FontOperationKind.Quarantine,
                    Status = MaintenanceBatchStatus.Running,
                    StartedUtc = _timeProvider.GetUtcNow(),
                    SummaryJson = "{}"
                },
                cancellationToken).ConfigureAwait(false);

            if (batch.Kind != FontOperationKind.Quarantine)
            {
                throw new InvalidOperationException("The operation request is already assigned to a different maintenance kind.");
            }

            manifest = QuarantineManifestBuilder.Build(BatchDirectory(batch.Id), batch, analysis, request, payload.SelectedFileIds, files);
            await _fileSystem.CreateDirectoryAsync(Path.Join(BatchDirectory(batch.Id), "items"), cancellationToken).ConfigureAwait(false);
            await _store.PersistAsync(QuarantineBatchStore.BatchWithManifest(batch, manifest, batch.Status, batch.CompletedUtc), manifest, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            manifest = existingManifest;
            manifest.ValidateCurrentFormat();

            batch = await _repository.GetMaintenanceBatchAsync(manifest.BatchId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The resumable quarantine batch does not exist.");
            await _store.ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
            batch = batch with { Status = MaintenanceBatchStatus.Running, CompletedUtc = null };
        }

        var session = new QuarantineBatchSession(_store, batch, manifest);
        try
        {
            progress?.Report(0);
            for (var index = 0; index < manifest.Items.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = manifest.Items[index];
                if (item.Status is QuarantineItemStatus.Pending or QuarantineItemStatus.Cancelled)
                {
                    var currentIndex = index;
                    var result = await _mover.QuarantineItemAsync(
                        batch.Id,
                        item,
                        async intermediate =>
                        {
                            await session.SaveAsync(currentIndex, intermediate).ConfigureAwait(false);
                            var stage = intermediate.Status == QuarantineItemStatus.Staged ? 0.4 : 0.8;
                            progress?.Report((currentIndex + stage) * 100d / manifest.Items.Count);
                        },
                        cancellationToken).ConfigureAwait(false);
                    await session.SaveAsync(index, result).ConfigureAwait(false);
                }

                progress?.Report((index + 1) * 100d / manifest.Items.Count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await session.FinishAsync(MaintenanceBatchStatus.Cancelled, _timeProvider.GetUtcNow()).ConfigureAwait(false);
        }

        var status = session.Current.Items.All(item => item.Status == QuarantineItemStatus.Quarantined)
            ? MaintenanceBatchStatus.Complete
            : MaintenanceBatchStatus.Partial;
        return await session.FinishAsync(status, _timeProvider.GetUtcNow()).ConfigureAwait(false);
    }

    /// <summary>Restores selected quarantined Font Files after hash verification without overwriting original paths.</summary>
    /// <param name="request">The persisted immutable restore request.</param>
    /// <param name="cancellationToken">A token that stops before acquiring later items.</param>
    /// <returns>The updated durable quarantine batch.</returns>
    public async Task<MaintenanceBatch> RestoreAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        var payload = ReadPayload(request, FontOperationKind.Restore);
        var (found, unreadable) = await _store.FindManifestAsync(candidate => candidate.BatchId == payload.BatchId, cancellationToken).ConfigureAwait(false);
        var manifest = found
            ?? throw (unreadable is null
                ? new InvalidOperationException("The referenced quarantine manifest does not exist.")
                : new InvalidDataException("The referenced quarantine manifest is not among those that can be read: " + unreadable.Message, unreadable));
        manifest.ValidateCurrentFormat();
        var batch = await _repository.GetMaintenanceBatchAsync(payload.BatchId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The referenced quarantine batch does not exist.");
        HashSet<long> selected = [.. payload.SelectedFileIds];
        if (!selected.IsSubsetOf(manifest.Items.Select(item => item.FileId)))
        {
            throw new InvalidOperationException("The restore request contains a physical Font File outside the referenced manifest.");
        }

        await _store.ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
        var session = new QuarantineBatchSession(_store, batch, manifest);
        for (var index = 0; index < manifest.Items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = manifest.Items[index];
            if (!selected.Contains(item.FileId) || !QuarantineManifestItem.CanRequestRestore(item.Status))
            {
                continue;
            }

            // A copy left by a step that failed before the source was removed must not be restored beside the original.
            if (item.Status != QuarantineItemStatus.Restoring && await _files.OriginalStillInPlaceAsync(item, cancellationToken).ConfigureAwait(false))
            {
                await session.SaveAsync(index, item with { Error = "The original font is still in place; nothing was restored." }).ConfigureAwait(false);
                continue;
            }

            // Chosen before the lease so the target is locked with the other paths in one ordered acquisition, and
            // checked again under it.
            var target = item.Status == QuarantineItemStatus.Restoring ? QuarantineItemRestorer.RestoreTarget(item) : _restorer.FindRestoreTarget(item) ?? item.SourcePath;
            var lease = await _coordinator.AcquireExclusiveAsync(
                [item.SourcePath, target, item.QuarantinePath, QuarantineItemFiles.RestoreStagingPath(manifest.BatchId, item)],
                cancellationToken).ConfigureAwait(false);
            await using var leaseScope = lease.ConfigureAwait(false);
            try
            {
                if (item.Status == QuarantineItemStatus.Restoring)
                {
                    item = await _restorer.ReconcileRestoreItemAsync(manifest.BatchId, item, cancellationToken).ConfigureAwait(false);
                    await session.SaveAsync(index, item).ConfigureAwait(false);
                    if (item.Status != QuarantineItemStatus.Quarantined)
                    {
                        continue;
                    }

                    // A rolled-back restore beside the original keeps the name it recorded, which is leased with the rest.
                    target = QuarantineItemRestorer.RestoreTarget(item);
                }

                var currentIndex = index;
                var result = await _restorer.RestoreItemAsync(manifest.BatchId, item, target, restoring => session.SaveAsync(currentIndex, restoring), cancellationToken).ConfigureAwait(false);
                await session.SaveIfChangedAsync(index, result).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A locked, denied or failing file fails only its own item; later items still run, and the files already
                // moved back still count.
                var settled = await _restorer.SettleFailedRestoreAsync(manifest.BatchId, session.Current.Items[index], exception).ConfigureAwait(false);
                await session.SaveAsync(index, settled).ConfigureAwait(false);
            }
        }

        var status = session.Current.Items
            .Where(item => selected.Contains(item.FileId))
            .All(item => item.Status == QuarantineItemStatus.Restored)
                ? MaintenanceBatchStatus.Complete
                : MaintenanceBatchStatus.Partial;
        return await session.FinishAsync(status, _timeProvider.GetUtcNow()).ConfigureAwait(false);
    }

    /// <summary>Permanently removes quarantine copies older than thirty days after revalidating every replacement.</summary>
    /// <param name="cancellationToken">A token that stops before acquiring later items.</param>
    /// <param name="progress">Optional progress across inspected manifest items.</param>
    /// <returns>The number of quarantine copies permanently removed.</returns>
    public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken, IProgress<double>? progress = null)
        => _expiry.PurgeExpiredAsync(cancellationToken, progress);

    /// <summary>Reconciles durable manifests with staging, quarantine, source, and database states after restart.</summary>
    /// <param name="cancellationToken">A token that cancels before the next provable transition.</param>
    /// <returns>The number of manifest items advanced through a provable transition.</returns>
    /// <remarks>
    ///     A damaged manifest, or an item whose files cannot be read, moved or deleted, is logged and left in its last durable
    ///     state for a later pass; it never stops the recovery of other items, so the font catalog still starts.
    /// </remarks>
    public Task<int> ReconcileAsync(CancellationToken cancellationToken) => _recovery.ReconcileAsync(cancellationToken);

    private static FontOperationRequestPayload ReadPayload(OperationRequest request, FontOperationKind expectedKind)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id <= 0 || request.Kind != expectedKind)
        {
            throw new ArgumentException($"A persisted {expectedKind} request is required.", nameof(request));
        }

        return FontOperationRequestPayloadCodec.ParseSelection(request.RequestJson);
    }

    private async Task EnsureSpaceAsync(
        Dictionary<long, FontFileRecord> files,
        IReadOnlyList<long> selectedFileIds,
        CancellationToken cancellationToken)
    {
        long required = 0;
        foreach (var fileId in selectedFileIds)
        {
            if (!files.TryGetValue(fileId, out var file))
            {
                throw new InvalidOperationException($"Selected Font File {fileId} is absent from the published inventory.");
            }

            if (!_fileSystem.IsSameVolume(file.Path, _quarantineRoot))
            {
                required = checked(required + file.Size);
            }
        }

        if (required == 0)
        {
            return;
        }

        var available = await _fileSystem.GetAvailableSpaceAsync(_quarantineRoot, cancellationToken).ConfigureAwait(false);
        if (available < required)
        {
            throw new IOException($"Quarantine requires {required} bytes but only {available} bytes are available.");
        }
    }

    private string BatchDirectory(long batchId)
        => Path.Join(_quarantineRoot, batchId.ToString("D20", CultureInfo.InvariantCulture));
}
