using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<FontRelationshipKind> _automaticRelationshipKinds =
    [
        FontRelationshipKind.IdenticalFileHash,
        FontRelationshipKind.StrictFaceDuplicate,
        FontRelationshipKind.RenderingAndLayoutEquivalent,
        FontRelationshipKind.MetadataOnlyDifference,
        FontRelationshipKind.CoverageSuperset
    ];

    private readonly IFontRepository _repository;
    private readonly ILogger<FontQuarantineManager> _logger;
    private readonly FontMaintenanceCoordinator _coordinator;
    private readonly IQuarantineFileSystem _fileSystem;
    private readonly IQuarantineManifestStore _manifestStore;
    private readonly string _quarantineRoot;
    private readonly TimeProvider _timeProvider;
    private readonly Func<FontDirectoryPolicyResolver> _policy;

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
        _logger = logger ?? NullLogger<FontQuarantineManager>.Instance;
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _manifestStore = manifestStore ?? throw new ArgumentNullException(nameof(manifestStore));
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantineRoot);
        _quarantineRoot = Path.GetFullPath(quarantineRoot);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    private enum SourceState
    {
        Unchanged,
        Changed,
        Unsafe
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

        var payload = JsonSerializer.Deserialize<FontOperationRequestPayload>(request.RequestJson, _jsonOptions)
            ?? throw new InvalidOperationException("The operation request payload is invalid.");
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
        var existingManifest = (await _manifestStore.LoadAllAsync(cancellationToken).ConfigureAwait(false))
            .SingleOrDefault(candidate => candidate.OperationRequestId == request.Id);
        MaintenanceBatch batch;
        QuarantineManifest manifest;
        if (existingManifest is null)
        {
            await EnsureSpaceAsync(files, payload.SelectedFileIds, cancellationToken).ConfigureAwait(false);
            var existingBatch = await _repository.GetMaintenanceBatchByOperationRequestAsync(
                request.Id,
                cancellationToken).ConfigureAwait(false);
            if (existingBatch is null)
            {
                batch = await _repository.SaveMaintenanceBatchAsync(
                    new MaintenanceBatch
                    {
                        OperationRequestId = request.Id,
                        Kind = FontOperationKind.Quarantine,
                        Status = MaintenanceBatchStatus.Running,
                        StartedUtc = _timeProvider.GetUtcNow(),
                        SummaryJson = "{}"
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                batch = existingBatch;
            }

            if (batch.Kind != FontOperationKind.Quarantine)
            {
                throw new InvalidOperationException("The operation request is already assigned to a different maintenance kind.");
            }

            manifest = BuildManifest(batch, analysis, request, payload.SelectedFileIds, files);
            await _fileSystem.CreateDirectoryAsync(Path.Combine(BatchDirectory(batch.Id), "items"), cancellationToken).ConfigureAwait(false);
            await PersistAsync(BatchWithManifest(batch, manifest, batch.Status, batch.CompletedUtc), manifest, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            manifest = existingManifest;
            manifest.ValidateCurrentFormat();

            batch = await _repository.GetMaintenanceBatchAsync(manifest.BatchId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The resumable quarantine batch does not exist.");
            await ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
            batch = batch with { Status = MaintenanceBatchStatus.Running, CompletedUtc = null };
        }

        try
        {
            progress?.Report(0);
            for (var index = 0; index < manifest.Items.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = manifest.Items[index];
                if (item.Status is not (QuarantineItemStatus.Pending or QuarantineItemStatus.Cancelled))
                {
                    progress?.Report((index + 1) * 100d / manifest.Items.Count);
                    continue;
                }

                var currentIndex = index;
                var result = await QuarantineItemAsync(
                    batch.Id,
                    item,
                    async intermediate =>
                    {
                        manifest = ReplaceItem(manifest, currentIndex, intermediate);
                        await PersistItemAsync(batch, manifest, currentIndex).ConfigureAwait(false);
                        var stage = intermediate.Status == QuarantineItemStatus.Staged ? 0.4 : 0.8;
                        progress?.Report((currentIndex + stage) * 100d / manifest.Items.Count);
                    },
                    cancellationToken).ConfigureAwait(false);
                manifest = ReplaceItem(manifest, index, result);
                await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                progress?.Report((index + 1) * 100d / manifest.Items.Count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            batch = BatchWithManifest(batch, manifest, MaintenanceBatchStatus.Cancelled, _timeProvider.GetUtcNow());
            await PersistAsync(batch with { Items = [] }, manifest, CancellationToken.None).ConfigureAwait(false);
            return batch;
        }

        var status = manifest.Items.All(item => item.Status == QuarantineItemStatus.Quarantined)
            ? MaintenanceBatchStatus.Complete
            : MaintenanceBatchStatus.Partial;
        batch = BatchWithManifest(batch, manifest, status, _timeProvider.GetUtcNow());
        await PersistAsync(batch with { Items = [] }, manifest, CancellationToken.None).ConfigureAwait(false);
        return batch;
    }

    /// <summary>Restores selected quarantined Font Files after hash verification without overwriting original paths.</summary>
    /// <param name="request">The persisted immutable restore request.</param>
    /// <param name="cancellationToken">A token that stops before acquiring later items.</param>
    /// <returns>The updated durable quarantine batch.</returns>
    public async Task<MaintenanceBatch> RestoreAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        var payload = ReadPayload(request, FontOperationKind.Restore);
        var manifest = (await _manifestStore.LoadAllAsync(cancellationToken).ConfigureAwait(false))
            .SingleOrDefault(candidate => candidate.BatchId == payload.BatchId)
            ?? throw new InvalidOperationException("The referenced quarantine manifest does not exist.");
        manifest.ValidateCurrentFormat();
        var batch = await _repository.GetMaintenanceBatchAsync(payload.BatchId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The referenced quarantine batch does not exist.");
        HashSet<long> selected = [.. payload.SelectedFileIds];
        if (!selected.IsSubsetOf(manifest.Items.Select(item => item.FileId)))
        {
            throw new InvalidOperationException("The restore request contains a physical Font File outside the referenced manifest.");
        }

        await ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < manifest.Items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = manifest.Items[index];
            if (!selected.Contains(item.FileId)
                || item.Status is not (QuarantineItemStatus.Quarantined or QuarantineItemStatus.Restoring))
            {
                continue;
            }

            var lease = await _coordinator.AcquireExclusiveAsync(
                [item.SourcePath, item.QuarantinePath, RestoreStagingPath(manifest.BatchId, item)],
                cancellationToken).ConfigureAwait(false);
            await using var leaseScope = lease.ConfigureAwait(false);
            if (item.Status == QuarantineItemStatus.Restoring)
            {
                item = await ReconcileRestoreItemAsync(manifest.BatchId, item, cancellationToken).ConfigureAwait(false);
                manifest = ReplaceItem(manifest, index, item);
                await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                if (item.Status != QuarantineItemStatus.Quarantined)
                {
                    continue;
                }
            }

            QuarantineManifestItem result;
            if (!RecoveryPathsSafe(manifest.BatchId, item))
            {
                result = item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current directory or path safety no longer authorizes restoration." };
            }
            else if (_fileSystem.FileExists(item.SourcePath))
            {
                result = item with
                {
                    Status = QuarantineItemStatus.DestinationOccupied,
                    Error = "The original path is occupied; restore did not overwrite it."
                };
            }
            else if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
            {
                result = item with
                {
                    Status = QuarantineItemStatus.FailedVerification,
                    Error = "The quarantine copy failed size or SHA-256 verification."
                };
            }
            else
            {
                var restoreStagingPath = RestoreStagingPath(manifest.BatchId, item);
                if (!_fileSystem.IsSameVolume(item.QuarantinePath, item.SourcePath)
                    && _fileSystem.FileExists(restoreStagingPath))
                {
                    result = item with
                    {
                        Status = QuarantineItemStatus.DestinationOccupied,
                        Error = "The generated restore staging path is already occupied."
                    };
                }
                else
                {
                    item = item with { Status = QuarantineItemStatus.Restoring, Error = null };
                    manifest = ReplaceItem(manifest, index, item);
                    await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                    var restored = await RestoreFileAsync(manifest.BatchId, item, cancellationToken).ConfigureAwait(false);
                    result = restored ? Restored(item) : item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed during restoration." };
                }
            }

            manifest = ReplaceItem(manifest, index, result);
            await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
        }

        var status = manifest.Items
            .Where(item => selected.Contains(item.FileId))
            .All(item => item.Status == QuarantineItemStatus.Restored)
                ? MaintenanceBatchStatus.Complete
                : MaintenanceBatchStatus.Partial;
        batch = BatchWithManifest(batch, manifest, status, _timeProvider.GetUtcNow());
        await PersistAsync(batch with { Items = [] }, manifest, CancellationToken.None).ConfigureAwait(false);
        return batch;
    }

    /// <summary>Permanently removes quarantine copies older than thirty days after revalidating every replacement.</summary>
    /// <param name="cancellationToken">A token that stops before acquiring later items.</param>
    /// <param name="progress">Optional progress across inspected manifest items.</param>
    /// <returns>The number of quarantine copies permanently removed.</returns>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken, IProgress<double>? progress = null)
    {
        progress?.Report(0);
        var now = _timeProvider.GetUtcNow();
        var threshold = now.AddDays(-30);
        var purged = 0;
        var manifests = await _manifestStore.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        var total = manifests.Sum(manifest => (long)manifest.Items.Count);
        long inspected = 0;
        long eligible = 0;
        var blocked = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Quarantine expiry started. Manifests: {ManifestCount}; Items: {ItemCount}; ThresholdUtc: {ThresholdUtc}.", manifests.Count, total, threshold);
        }

        foreach (var loaded in manifests)
        {
            var manifest = loaded;
            manifest.ValidateCurrentFormat();
            var batch = await _repository.GetMaintenanceBatchAsync(manifest.BatchId, cancellationToken).ConfigureAwait(false);
            if (batch is null)
            {
                inspected += manifest.Items.Count;
                progress?.Report(inspected * 100d / Math.Max(1, total));
                blocked["maintenance-batch-missing"] = blocked.GetValueOrDefault("maintenance-batch-missing") + manifest.Items.Count;
                continue;
            }

            await ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
            // A failed or cancelled transition leaves this item outside the processed count.
            for (var index = 0; index < manifest.Items.Count; index++, inspected++, progress?.Report(inspected * 100d / Math.Max(1, total)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = manifest.Items[index];
                if (item.Status != QuarantineItemStatus.Quarantined
                    || !item.QuarantinedUtc.HasValue
                    || item.QuarantinedUtc.Value > threshold)
                {
                    continue;
                }

                eligible++;
                var lease = await _coordinator.AcquireExclusiveAsync(
                    item.Replacements.Select(replacement => replacement.Path).Append(item.QuarantinePath),
                    cancellationToken).ConfigureAwait(false);
                await using var leaseScope = lease.ConfigureAwait(false);
                if (!PurgePathsSafe(manifest.BatchId, item))
                {
                    manifest = ReplaceItem(manifest, index, item with
                    {
                        Error = "Expiry was blocked because current directory or path safety no longer authorizes deletion."
                    });
                    await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                    blocked["unsafe-path"] = blocked.GetValueOrDefault("unsafe-path") + 1;
                    continue;
                }

                var replacementsValid = FaceProofsValid(item) && await ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false);

                QuarantineManifestItem result;
                if (!replacementsValid)
                {
                    result = item with
                    {
                        Status = QuarantineItemStatus.ReplacementMissing,
                        Error = "Expiry was blocked because a retained replacement is missing or changed."
                    };
                }
                else if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
                {
                    result = item with
                    {
                        Status = QuarantineItemStatus.FailedVerification,
                        Error = "Expiry was blocked because the quarantine copy failed verification."
                    };
                }
                else if (!PurgePathsSafe(manifest.BatchId, item))
                {
                    result = item with
                    {
                        Error = "Expiry was blocked because current directory or path safety changed during verification."
                    };
                }
                else
                {
                    await _fileSystem.DeleteAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
                    result = item with { Status = QuarantineItemStatus.Purged, Error = null };
                    purged++;
                }

                if (result.Error is not null)
                {
                    blocked[result.Error] = blocked.GetValueOrDefault(result.Error) + 1;
                }

                manifest = ReplaceItem(manifest, index, result);
                await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
            }
        }

        foreach ((var reason, var count) in blocked)
        {
            _logger.LogWarning("[AssSubsetter] Quarantine expiry blocked. Reason: {Reason}; Items: {ItemCount}.", reason, count);
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Quarantine expiry completed. Inspected: {Inspected}; Eligible: {Eligible}; Purged: {Purged}; Blocked: {Blocked}.", inspected, eligible, purged, blocked.Values.Sum());
        }

        progress?.Report(100);
        return purged;
    }

    /// <summary>Reconciles durable manifests with staging, quarantine, source, and database states after restart.</summary>
    /// <param name="cancellationToken">A token that cancels before the next provable transition.</param>
    /// <returns>The number of manifest items advanced through a provable transition.</returns>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var reconciled = 0;
        var manifests = await _manifestStore.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (var loaded in manifests)
        {
            loaded.ValidateCurrentFormat();
            var batch = await LoadOrImportBatchAsync(loaded, cancellationToken).ConfigureAwait(false);
            var manifest = new RecoveringManifest(this, batch, loaded);
            for (var index = 0; index < loaded.Items.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await ReconcileItemAsync(manifest, index, cancellationToken).ConfigureAwait(false))
                {
                    reconciled++;
                }
            }

            if (batch.Status == MaintenanceBatchStatus.Running
                && manifest.Current.Items.Any(item => item.Status == QuarantineItemStatus.FailedIo))
            {
                batch = BatchWithManifest(batch, manifest.Current, MaintenanceBatchStatus.Partial, _timeProvider.GetUtcNow());
                await PersistAsync(batch with { Items = [] }, manifest.Current, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return reconciled;
    }

    /// <summary>Replays a manifest into its batch, or imports the manifest as a partial batch when the database no longer has it.</summary>
    /// <param name="manifest">The durable manifest.</param>
    /// <param name="cancellationToken">Cancels the lookup, replay, or import.</param>
    /// <returns>The manifest's batch.</returns>
    private async Task<MaintenanceBatch> LoadOrImportBatchAsync(QuarantineManifest manifest, CancellationToken cancellationToken)
    {
        var batch = await _repository.GetMaintenanceBatchAsync(manifest.BatchId, cancellationToken).ConfigureAwait(false);
        if (batch is not null)
        {
            await ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
            return batch;
        }

        var imported = new MaintenanceBatch
        {
            Id = manifest.BatchId,
            OperationRequestId = manifest.OperationRequestId,
            Kind = FontOperationKind.Quarantine,
            Status = MaintenanceBatchStatus.Partial,
            StartedUtc = manifest.CreatedUtc,
            SummaryJson = "{}"
        };
        batch = BatchWithManifest(imported, manifest, MaintenanceBatchStatus.Partial, null);
        await _repository.ImportMaintenanceBatchAsync(
            batch,
            manifest.AnalysisBatchId,
            manifest.OperationIdempotencyKey,
            manifest.OperationRequestJson,
            cancellationToken).ConfigureAwait(false);
        return batch;
    }

    /// <summary>Advances one manifest item as far as its files prove, persisting each change as it is made.</summary>
    /// <param name="manifest">The manifest being reconciled.</param>
    /// <param name="index">The item's position in the manifest.</param>
    /// <param name="cancellationToken">Cancels the lease wait or a file verification.</param>
    /// <returns><see langword="true" /> when the item advanced through a provable transition.</returns>
    private async Task<bool> ReconcileItemAsync(RecoveringManifest manifest, int index, CancellationToken cancellationToken)
    {
        var batchId = manifest.Current.BatchId;
        var item = manifest.Current.Items[index];
        if (item.Status is QuarantineItemStatus.Restored or QuarantineItemStatus.Purged || !RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        var lease = await _coordinator.AcquireExclusiveAsync(RecoveryPaths(batchId, item), cancellationToken).ConfigureAwait(false);
        await using var leaseScope = lease.ConfigureAwait(false);
        if (item.Status == QuarantineItemStatus.Restoring)
        {
            var restored = await ReconcileRestoreItemAsync(batchId, item, cancellationToken).ConfigureAwait(false);
            return await manifest.SaveIfChangedAsync(index, restored).ConfigureAwait(false);
        }

        if (item.Status == QuarantineItemStatus.Cancelled && _fileSystem.FileExists(item.StagingPath))
        {
            return await manifest.SaveIfChangedAsync(
                index,
                item with
                {
                    Error = "Recovery was blocked because existing staging ownership for the cancelled item cannot be verified."
                }).ConfigureAwait(false);
        }

        // With no source or staging copy left, nothing below can change a quarantined item. Skipping it avoids hashing
        // its quarantine copy and replacements again on every startup and analysis.
        if (item.Status == QuarantineItemStatus.Quarantined && !_fileSystem.FileExists(item.SourcePath) && !_fileSystem.FileExists(item.StagingPath))
        {
            return false;
        }

        if (_fileSystem.FileExists(item.SourcePath)
            && !await SourceSafetyMatchesAsync(batchId, item, cancellationToken).ConfigureAwait(false))
        {
            await manifest.SaveAsync(
                index,
                item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current source identity, links, bytes, or policy no longer authorize recovery mutation." }).ConfigureAwait(false);
            return false;
        }

        var sourceValid = await MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        var stagingValid = await MatchesAsync(item.StagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var quarantineValid = await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        if (_fileSystem.FileExists(item.StagingPath) && !stagingValid)
        {
            return await manifest.SaveIfChangedAsync(
                index,
                item with
                {
                    Status = QuarantineItemStatus.FailedVerification,
                    Error = "Unverified staging data was preserved; inspect the existing copy before retrying recovery."
                }).ConfigureAwait(false);
        }

        var replacementsValid = FaceProofsValid(item) && await ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false);
        if (replacementsValid && quarantineValid)
        {
            return await FinishVerifiedQuarantineCopyAsync(manifest, index, cancellationToken).ConfigureAwait(false);
        }

        if (replacementsValid && stagingValid && sourceValid && !_fileSystem.FileExists(item.QuarantinePath))
        {
            return await PromoteVerifiedStagingAsync(manifest, index, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    ///     Finishes an item whose final quarantine copy and replacements verified: deletes the source while it is still the
    ///     quarantined file, then removes leftover staging.
    /// </summary>
    /// <param name="manifest">The manifest being reconciled.</param>
    /// <param name="index">The item's position in the manifest.</param>
    /// <param name="cancellationToken">Cancels a file verification or deletion.</param>
    /// <returns><see langword="true" /> when the item advanced through a provable transition.</returns>
    private async Task<bool> FinishVerifiedQuarantineCopyAsync(RecoveringManifest manifest, int index, CancellationToken cancellationToken)
    {
        var batchId = manifest.Current.BatchId;
        var item = manifest.Current.Items[index];
        var result = item;
        if (item.Status != QuarantineItemStatus.Quarantined)
        {
            if (item.Status != QuarantineItemStatus.Promoted)
            {
                item = await manifest.SaveAsync(index, item with { Status = QuarantineItemStatus.Promoted, Error = null }).ConfigureAwait(false);
            }

            var sourceStillValid = await MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, cancellationToken).ConfigureAwait(false);
            if (!await ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false))
            {
                result = item with
                {
                    Status = QuarantineItemStatus.ReplacementMissing,
                    Error = "A retained replacement changed after final quarantine promotion."
                };
            }
            else if (!sourceStillValid)
            {
                result = Quarantined(item);
            }
            else if (!await SourceSafetyMatchesAsync(batchId, item, cancellationToken).ConfigureAwait(false))
            {
                await manifest.SaveAsync(
                    index,
                    item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current source safety changed before recovered source deletion." }).ConfigureAwait(false);
                return false;
            }
            else
            {
                result = await DeleteRecoveredSourceAsync(item, cancellationToken).ConfigureAwait(false);
            }
        }

        if (_fileSystem.FileExists(item.StagingPath))
        {
            if (!RecoveryPathsSafe(batchId, item))
            {
                return false;
            }

            await _fileSystem.DeleteAsync(item.StagingPath, cancellationToken).ConfigureAwait(false);
        }

        return await manifest.SaveIfChangedAsync(index, result).ConfigureAwait(false);
    }

    /// <summary>Moves verified staging to the final quarantine path, then deletes the source once it is proven unchanged.</summary>
    /// <param name="manifest">The manifest being reconciled.</param>
    /// <param name="index">The item's position in the manifest.</param>
    /// <param name="cancellationToken">Cancels the move, a file verification, or the deletion.</param>
    /// <returns><see langword="true" /> when the item advanced through a provable transition.</returns>
    private async Task<bool> PromoteVerifiedStagingAsync(RecoveringManifest manifest, int index, CancellationToken cancellationToken)
    {
        var batchId = manifest.Current.BatchId;
        var item = manifest.Current.Items[index];
        if (!RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await _fileSystem.MoveAsync(item.StagingPath, item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            return await manifest.SaveIfChangedAsync(
                index,
                item with
                {
                    Status = QuarantineItemStatus.FailedVerification,
                    Error = "The reconciled final quarantine copy failed verification."
                }).ConfigureAwait(false);
        }

        item = await manifest.SaveAsync(index, item with { Status = QuarantineItemStatus.Promoted, Error = null }).ConfigureAwait(false);
        var sourceStillValid = await MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        var replacementsStillValid = await ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false);
        QuarantineManifestItem result;
        if (!sourceStillValid)
        {
            result = item with
            {
                Status = QuarantineItemStatus.EvidenceDrift,
                Error = "Source evidence changed while reconciling a promoted quarantine copy."
            };
        }
        else if (!replacementsStillValid)
        {
            result = item with
            {
                Status = QuarantineItemStatus.ReplacementMissing,
                Error = "A retained replacement changed while reconciling a promoted quarantine copy."
            };
        }
        else if (!await SourceSafetyMatchesAsync(batchId, item, cancellationToken).ConfigureAwait(false))
        {
            await manifest.SaveAsync(
                index,
                item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current source safety changed after recovered staging promotion." }).ConfigureAwait(false);
            return false;
        }
        else
        {
            result = await DeleteRecoveredSourceAsync(item, cancellationToken).ConfigureAwait(false);
        }

        return await manifest.SaveIfChangedAsync(index, result).ConfigureAwait(false);
    }

    /// <summary>Deletes the source of a promoted item whose final quarantine copy verified.</summary>
    /// <param name="item">The promoted item.</param>
    /// <param name="cancellationToken">Cancels the deletion.</param>
    /// <returns>The quarantined item, or its stabilized state when the source could not be deleted.</returns>
    private async Task<QuarantineManifestItem> DeleteRecoveredSourceAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        _coordinator.SetPathAvailable(item.SourcePath, false);
        try
        {
            await _fileSystem.DeleteAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            return Quarantined(item);
        }
        catch (UnauthorizedAccessException exception)
        {
            return await StabilizeIoFailureAsync(item, exception, true).ConfigureAwait(false);
        }
    }

    private bool PurgePathsSafe(long batchId, QuarantineManifestItem item)
        => RecoveryPathsSafe(batchId, item)
            && (_policy().GetPolicy(item.QuarantinePath) & FontDirectoryPolicy.Protected) == 0;

    private bool RecoveryPathsSafe(long batchId, QuarantineManifestItem item)
    {
        var current = _policy().GetPolicy(item.SourcePath);
        if ((current & FontDirectoryPolicy.Custom) == 0 || (current & FontDirectoryPolicy.Protected) != 0)
        {
            return false;
        }

        return RecoveryPaths(batchId, item).All(_fileSystem.IsPhysicalPath);
    }

    private static IEnumerable<string> RecoveryPaths(long batchId, QuarantineManifestItem item)
        => item.Replacements.Select(replacement => replacement.Path)
            .Append(item.SourcePath)
            .Append(item.StagingPath)
            .Append(item.QuarantinePath)
            .Append(RestoreStagingPath(batchId, item));

    private QuarantineManifest BuildManifest(
        MaintenanceBatch batch,
        AnalysisBatch analysis,
        OperationRequest request,
        IReadOnlyList<long> selectedFileIds,
        Dictionary<long, FontFileRecord> files)
    {
        Dictionary<(long Left, long Right), FontRelationRecord> relations = analysis.Relations
            .ToDictionary(relation => (relation.LeftFaceId, relation.RightFaceId));
        QuarantineManifestItem[] items =
        [
            .. selectedFileIds.Distinct().Order().Select(fileId =>
            {
                if (!files.TryGetValue(fileId, out var file))
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} is not in the published inventory.");
                }

                if (file.DirectoryPolicy.HasFlag(FontDirectoryPolicy.Protected)
                    || file.LinkKind != FontLinkKind.None
                    || file.Health != FontFileHealth.Healthy)
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} is protected or unsafe.");
                }

                DuplicateGroupRecord[] groups =
                [
                    .. analysis.Groups
                        .Where(group => group.Members.Any(member => member.FileId == fileId
                            && member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate))
                ];
                if (groups.Length == 0)
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} is not a verified quarantine candidate.");
                }

                FontFileRecord[] retainedFiles =
                [
                    .. groups
                        .SelectMany(group => group.Members)
                        .Where(member => member.Decision == DuplicateGroupMemberDecision.Retained)
                        .Select(member => files[member.FileId])
                        .DistinctBy(replacement => replacement.Id)
                ];
                QuarantineFaceReplacementProof[] faceProofs = [.. file.Faces.Select(face => CreateFaceReplacementProof(face, retainedFiles, relations))];
                QuarantineReplacementEvidence[] replacements =
                [
                    .. faceProofs
                        .Select(proof => files[proof.ReplacementFileId])
                        .DistinctBy(replacement => replacement.Id)
                        .Select(replacement => new QuarantineReplacementEvidence(
                            replacement.Id,
                            replacement.Path,
                            replacement.Size,
                            replacement.Sha256))
                ];
                if (replacements.Length == 0)
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} has no retained replacement.");
                }

                var itemDirectory = Path.Combine(BatchDirectory(batch.Id), "items");
                var stem = fileId.ToString("D20", CultureInfo.InvariantCulture);
                return new QuarantineManifestItem
                {
                    FileId = fileId,
                    SourcePath = file.Path,
                    SourcePhysicalIdentity = file.PhysicalIdentity,
                    StagingPath = Path.Combine(itemDirectory, stem + ".stage"),
                    QuarantinePath = Path.Combine(itemDirectory, stem + ".font"),
                    Size = file.Size,
                    ModifiedUtc = file.ModifiedUtc,
                    Sha256 = file.Sha256,
                    Replacements = replacements,
                    FaceReplacementProofs = faceProofs,
                    Status = QuarantineItemStatus.Pending
                };
            })
        ];
        return new QuarantineManifest
        {
            Version = 2,
            EvidenceVersion = analysis.EvidenceVersion,
            BatchId = batch.Id,
            OperationRequestId = batch.OperationRequestId,
            OperationIdempotencyKey = request.IdempotencyKey,
            OperationRequestJson = request.RequestJson,
            AnalysisBatchId = analysis.Id,
            CreatedUtc = batch.StartedUtc,
            Items = items
        };
    }

    private static QuarantineFaceReplacementProof CreateFaceReplacementProof(
        FontFaceRecord target,
        IReadOnlyList<FontFileRecord> retainedFiles,
        Dictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        foreach (var retainedFile in retainedFiles)
        {
            foreach (var replacement in retainedFile.Faces)
            {
                if (!string.Equals(replacement.Technology, target.Technology, StringComparison.Ordinal))
                {
                    continue;
                }

                var left = Math.Min(replacement.Id, target.Id);
                var right = Math.Max(replacement.Id, target.Id);
                if (!relations.TryGetValue((left, right), out var relation)
                    || !_automaticRelationshipKinds.Contains(relation.RelationshipKind)
                    || (relation.ReplacementDirection != FontReplacementDirection.Both
                        && !(replacement.Id == left && relation.ReplacementDirection == FontReplacementDirection.LeftReplacesRight)
                        && !(replacement.Id == right && relation.ReplacementDirection == FontReplacementDirection.RightReplacesLeft)))
                {
                    continue;
                }

                return new QuarantineFaceReplacementProof(
                    target.Id,
                    replacement.Id,
                    retainedFile.Id,
                    relation.RelationshipKind,
                    relation.ReplacementDirection,
                    target.Technology);
            }
        }

        throw new InvalidOperationException($"Face {target.Id} has no persisted direct retained replacement.");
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

    private async Task<QuarantineManifestItem> QuarantineItemAsync(
        long batchId,
        QuarantineManifestItem item,
        Func<QuarantineManifestItem, Task> persistIntermediateAsync,
        CancellationToken cancellationToken)
    {
        var quarantineDestinationExisted = _fileSystem.FileExists(item.QuarantinePath);
        var sourceMarkedUnavailable = false;
        IAsyncDisposable? lease = null;
        try
        {
            lease = await _coordinator.AcquireExclusiveAsync(
                item.Replacements.Select(replacement => replacement.Path)
                    .Append(item.SourcePath).Append(item.StagingPath).Append(item.QuarantinePath),
                cancellationToken).ConfigureAwait(false);
            // Content is hashed once under the lease; later checks under the same lease compare metadata only,
            // except before deleting a cross-volume source, which is the one step that cannot be undone.
            switch (await CheckSourceAsync(batchId, item, hashContent: true, cancellationToken).ConfigureAwait(false))
            {
                case SourceState.Unsafe:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current directory or physical path safety no longer authorizes quarantine." };
                case SourceState.Changed:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Source evidence changed after analysis." };
            }

            if (!FaceProofsValid(item))
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The manifest does not prove a direct replacement for every source Face." };
            }

            if (!await ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.ReplacementMissing, Error = "A retained replacement is missing or changed." };
            }

            if (_fileSystem.IsSameVolume(item.SourcePath, item.QuarantinePath))
            {
                if (!await SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
                {
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before quarantine movement." };
                }

                if (quarantineDestinationExisted)
                {
                    return item with { Status = QuarantineItemStatus.DestinationOccupied, Error = "The generated quarantine destination is already occupied." };
                }

                _coordinator.SetPathAvailable(item.SourcePath, false);
                sourceMarkedUnavailable = true;
                await _fileSystem.MoveAsync(item.SourcePath, item.QuarantinePath, cancellationToken).ConfigureAwait(false);
                return Quarantined(item);
            }

            if (!await SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before quarantine staging." };
            }

            await _fileSystem.CopyAsync(item.SourcePath, item.StagingPath, cancellationToken).ConfigureAwait(false);
            if (!await MatchesAsync(item.StagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
            {
                await _fileSystem.DeleteAsync(item.StagingPath, CancellationToken.None).ConfigureAwait(false);
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The staging copy failed size or SHA-256 verification." };
            }

            item = item with { Status = QuarantineItemStatus.Staged, Error = null };
            await persistIntermediateAsync(item).ConfigureAwait(false);
            if (!await SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before quarantine promotion." };
            }

            await _fileSystem.MoveAsync(item.StagingPath, item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The promoted quarantine copy failed size or SHA-256 verification." };
            }

            item = item with { Status = QuarantineItemStatus.Promoted, Error = null };
            await persistIntermediateAsync(item).ConfigureAwait(false);
            switch (await CheckSourceAsync(batchId, item, hashContent: true, cancellationToken).ConfigureAwait(false))
            {
                case SourceState.Unsafe:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before source deletion." };
                case SourceState.Changed:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Source evidence changed during cross-volume quarantine." };
            }

            if (!await ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.ReplacementMissing, Error = "A retained replacement changed during cross-volume quarantine." };
            }

            if (!await SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before source deletion." };
            }

            _coordinator.SetPathAvailable(item.SourcePath, false);
            sourceMarkedUnavailable = true;
            await _fileSystem.DeleteAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            return Quarantined(item);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (sourceMarkedUnavailable
                && await SourceSafetyMatchesAsync(batchId, item, CancellationToken.None).ConfigureAwait(false))
            {
                _coordinator.SetPathAvailable(item.SourcePath, true);
            }

            return item with { Status = QuarantineItemStatus.Cancelled, Error = "Cancellation preserved existing copies for reconciliation." };
        }
        catch (UnauthorizedAccessException exception)
        {
            return await StabilizeIoFailureAsync(item, exception, !quarantineDestinationExisted).ConfigureAwait(false);
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<QuarantineManifestItem> StabilizeIoFailureAsync(
        QuarantineManifestItem item,
        Exception exception,
        bool mayRemoveFinalCopy)
    {
        var sourceValid = await MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, CancellationToken.None).ConfigureAwait(false);
        if (!sourceValid && !_fileSystem.FileExists(item.SourcePath)
            && await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, CancellationToken.None).ConfigureAwait(false))
        {
            return Quarantined(item);
        }

        var cleanupErrors = new List<string>();
        if (sourceValid)
        {
            if (mayRemoveFinalCopy
                && await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, CancellationToken.None).ConfigureAwait(false))
            {
                try
                {
                    await _fileSystem.DeleteAsync(item.QuarantinePath, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    cleanupErrors.Add("The generated quarantine copy could not be removed: " + cleanupException.Message);
                }
            }

            if (_fileSystem.FileExists(item.StagingPath))
            {
                try
                {
                    await _fileSystem.DeleteAsync(item.StagingPath, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    cleanupErrors.Add("The staging copy could not be removed: " + cleanupException.Message);
                }
            }

            _coordinator.SetPathAvailable(item.SourcePath, true);
        }

        var error = exception is UnauthorizedAccessException
            ? "permission-denied: Jellyfin cannot move or remove the source font; check write access to its parent directory."
            : "io-failure: " + exception.Message;
        if (cleanupErrors.Count > 0)
        {
            error += " " + string.Join(" ", cleanupErrors);
        }

        return item with { Status = QuarantineItemStatus.FailedIo, Error = error };
    }

    private Task<bool> SourceSafetyMatchesAsync(long batchId, QuarantineManifestItem item, CancellationToken cancellationToken)
        => SourceSafetyMatchesAsync(batchId, item, hashContent: true, cancellationToken);

    private async Task<bool> SourceSafetyMatchesAsync(long batchId, QuarantineManifestItem item, bool hashContent, CancellationToken cancellationToken)
        => await CheckSourceAsync(batchId, item, hashContent, cancellationToken).ConfigureAwait(false) == SourceState.Unchanged;

    // Without hashContent, a source rewritten in place to the same length and modification time reads as unchanged.
    private async Task<SourceState> CheckSourceAsync(long batchId, QuarantineManifestItem item, bool hashContent, CancellationToken cancellationToken)
    {
        if (!RecoveryPathsSafe(batchId, item))
        {
            return SourceState.Unsafe;
        }

        try
        {
            var current = hashContent
                ? await _fileSystem.ReadEvidenceAsync(item.SourcePath, cancellationToken).ConfigureAwait(false)
                : await _fileSystem.ReadMetadataAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            if (current is null
                || current.LinkCount != 1
                || string.IsNullOrEmpty(item.SourcePhysicalIdentity)
                || !string.Equals(current.PhysicalIdentity, item.SourcePhysicalIdentity, StringComparison.Ordinal)
                || !RecoveryPathsSafe(batchId, item))
            {
                return SourceState.Unsafe;
            }

            return current.Size == item.Size
                && current.ModifiedUtc == item.ModifiedUtc
                && (!hashContent || current.Sha256.Span.SequenceEqual(item.Sha256.Span))
                    ? SourceState.Unchanged
                    : SourceState.Changed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return SourceState.Unsafe;
        }
    }

    private async Task<bool> RestoreFileAsync(
        long batchId,
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
    {
        if (!RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        if (_fileSystem.IsSameVolume(item.QuarantinePath, item.SourcePath))
        {
            await _fileSystem.MoveForRestoreAsync(item.QuarantinePath, item.SourcePath, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var stagingPath = RestoreStagingPath(batchId, item);
        await _fileSystem.CopyAsync(item.QuarantinePath, stagingPath, cancellationToken).ConfigureAwait(false);
        if (!await MatchesAsync(stagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            await _fileSystem.DeleteAsync(stagingPath, CancellationToken.None).ConfigureAwait(false);
            throw new IOException("The restore staging copy failed verification.");
        }

        if (!RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await _fileSystem.MoveForRestoreAsync(stagingPath, item.SourcePath, cancellationToken).ConfigureAwait(false);
        if (!RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await _fileSystem.DeleteAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<QuarantineManifestItem> ReconcileRestoreItemAsync(
        long batchId,
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
    {
        var stagingPath = RestoreStagingPath(batchId, item);
        var sourceExists = _fileSystem.FileExists(item.SourcePath);
        var sourceValid = await MatchesAsync(item.SourcePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var quarantineExists = _fileSystem.FileExists(item.QuarantinePath);
        var quarantineValid = await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var stagingExists = _fileSystem.FileExists(stagingPath);
        var stagingValid = await MatchesAsync(stagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        if (sourceExists && !sourceValid)
        {
            return item with { Status = QuarantineItemStatus.DestinationOccupied, Error = "The original path became occupied during restore." };
        }

        if (sourceValid)
        {
            if (quarantineExists && !quarantineValid)
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "Restore completed, but the remaining quarantine path failed verification." };
            }

            if (quarantineValid)
            {
                if (!RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await _fileSystem.DeleteAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            }

            if (stagingExists)
            {
                if (!stagingValid)
                {
                    return item with { Status = QuarantineItemStatus.FailedVerification, Error = "Restore completed, but its staging path contains unverified data." };
                }

                if (!RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await _fileSystem.DeleteAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return Restored(item);
        }

        if (stagingValid)
        {
            if (!RecoveryPathsSafe(batchId, item))
            {
                return item;
            }

            await _fileSystem.MoveForRestoreAsync(stagingPath, item.SourcePath, cancellationToken).ConfigureAwait(false);
            if (quarantineExists && !quarantineValid)
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The source was restored, but the quarantine path contains unverified data." };
            }

            if (quarantineValid)
            {
                if (!RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await _fileSystem.DeleteAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            }

            return Restored(item);
        }

        if (quarantineValid)
        {
            if (stagingExists)
            {
                if (!RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await _fileSystem.DeleteAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return item with { Status = QuarantineItemStatus.Quarantined, Error = "Interrupted restore staging was rolled back." };
        }

        return item with { Status = QuarantineItemStatus.FailedVerification, Error = "No verified restore source remains." };
    }

    private async Task<bool> ReplacementsMatchAsync(
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
    {
        foreach (var replacement in item.Replacements)
        {
            if (!await MatchesAsync(replacement.Path, replacement.Size, replacement.Sha256, null, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    private static bool FaceProofsValid(QuarantineManifestItem item)
    {
        if (item.FaceReplacementProofs.Count == 0
            || item.FaceReplacementProofs.Select(proof => proof.TargetFaceId).Distinct().Count() != item.FaceReplacementProofs.Count)
        {
            return false;
        }

        HashSet<long> replacementFileIds = [.. item.Replacements.Select(replacement => replacement.FileId)];
        return item.FaceReplacementProofs.All(proof =>
        {
            var left = Math.Min(proof.ReplacementFaceId, proof.TargetFaceId);
            var right = Math.Max(proof.ReplacementFaceId, proof.TargetFaceId);
            var directionValid = proof.ReplacementDirection == FontReplacementDirection.Both
                || (proof.ReplacementFaceId == left && proof.ReplacementDirection == FontReplacementDirection.LeftReplacesRight)
                || (proof.ReplacementFaceId == right && proof.ReplacementDirection == FontReplacementDirection.RightReplacesLeft);
            return replacementFileIds.Contains(proof.ReplacementFileId)
                && _automaticRelationshipKinds.Contains(proof.RelationshipKind)
                && directionValid
                && !string.IsNullOrWhiteSpace(proof.Technology);
        });
    }

    private QuarantineManifestItem Restored(QuarantineManifestItem item)
    {
        _coordinator.SetPathAvailable(item.SourcePath, true);
        return item with
        {
            Status = QuarantineItemStatus.Restored,
            RestoredUtc = _timeProvider.GetUtcNow(),
            Error = null
        };
    }

    private static string RestoreStagingPath(long batchId, QuarantineManifestItem item)
    {
        var sourceDirectory = Path.GetDirectoryName(item.SourcePath)
            ?? throw new InvalidOperationException("The original path has no parent directory.");
        return Path.Combine(
            sourceDirectory,
            ".ass-subsetter-restore-"
                + batchId.ToString("D20", CultureInfo.InvariantCulture)
                + "-"
                + item.FileId.ToString("D20", CultureInfo.InvariantCulture));
    }

    private async Task<bool> MatchesAsync(
        string path,
        long size,
        ReadOnlyMemory<byte> sha256,
        DateTimeOffset? modifiedUtc,
        CancellationToken cancellationToken)
    {
        var current = await _fileSystem.ReadEvidenceAsync(path, cancellationToken).ConfigureAwait(false);
        return current is not null
            && current.Size == size
            && (!modifiedUtc.HasValue || current.ModifiedUtc == modifiedUtc.Value)
            && current.Sha256.Span.SequenceEqual(sha256.Span);
    }

    private QuarantineManifestItem Quarantined(QuarantineManifestItem item)
    {
        var quarantinedUtc = item.QuarantinedUtc ?? _timeProvider.GetUtcNow();
        return item with
        {
            Status = QuarantineItemStatus.Quarantined,
            QuarantinedUtc = quarantinedUtc,
            ExpiresUtc = item.ExpiresUtc ?? quarantinedUtc.AddDays(30),
            Error = null
        };
    }

    private Task PersistItemAsync(MaintenanceBatch batch, QuarantineManifest manifest, int index)
        => PersistAsync(
            WithManifestSummary(batch, manifest) with { Items = [ToRecord(batch.Id, manifest.Items[index])] },
            manifest,
            CancellationToken.None);

    private async Task PersistAsync(
        MaintenanceBatch batch,
        QuarantineManifest manifest,
        CancellationToken cancellationToken)
    {
        await _manifestStore.SaveAsync(manifest, cancellationToken).ConfigureAwait(false);
        await _repository.UpdateMaintenanceBatchAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    private Task ReplayManifestAsync(MaintenanceBatch batch, QuarantineManifest manifest, CancellationToken cancellationToken)
    {
        // The manifest can be ahead of SQLite after an interrupted write, including for terminal items.
        var stored = batch.Items.ToDictionary(item => item.FileId);
        QuarantineItemRecord[] changed =
        [
            .. manifest.Items.Select(item => ToRecord(batch.Id, item)).Where(item =>
                !stored.TryGetValue(item.FileId, out var previous)
                || !MatchesProjection(previous, item))
        ];
        var next = WithManifestSummary(batch, manifest);
        return changed.Length == 0 && next.SummaryJson == batch.SummaryJson
            ? Task.CompletedTask
            : _repository.UpdateMaintenanceBatchAsync(next with { Items = changed }, cancellationToken);
    }

    private static bool MatchesProjection(QuarantineItemRecord stored, QuarantineItemRecord manifestItem)
    {
        var projection = stored with { Id = manifestItem.Id, Sha256 = manifestItem.Sha256 };
        return projection == manifestItem && stored.Sha256.Span.SequenceEqual(manifestItem.Sha256.Span);
    }

    private static MaintenanceBatch BatchWithManifest(
        MaintenanceBatch batch,
        QuarantineManifest manifest,
        MaintenanceBatchStatus status,
        DateTimeOffset? completedUtc)
        => WithManifestSummary(batch, manifest) with
        {
            Status = status,
            CompletedUtc = completedUtc,
            Items = [.. manifest.Items.Select(item => ToRecord(batch.Id, item))]
        };

    private static QuarantineItemRecord ToRecord(long batchId, QuarantineManifestItem item)
        => new()
        {
            MaintenanceBatchId = batchId,
            FileId = item.FileId,
            SourcePath = item.SourcePath,
            StagingPath = item.StagingPath,
            QuarantinePath = item.QuarantinePath,
            Sha256 = item.Sha256,
            Size = item.Size,
            Status = item.Status,
            QuarantinedUtc = item.QuarantinedUtc,
            ExpiresUtc = item.ExpiresUtc,
            RestoredUtc = item.RestoredUtc,
            Error = item.Error
        };

    private static MaintenanceBatch WithManifestSummary(MaintenanceBatch batch, QuarantineManifest manifest)
    {
        var quarantined = manifest.Items.Count(item => item.Status == QuarantineItemStatus.Quarantined);
        var summary = JsonSerializer.Serialize(
            new
            {
                items = manifest.Items.Count,
                quarantined,
                failed = manifest.Items.Count - quarantined
            },
            _jsonOptions);
        return batch with { SummaryJson = summary };
    }

    private static QuarantineManifest ReplaceItem(QuarantineManifest manifest, int index, QuarantineManifestItem item)
    {
        QuarantineManifestItem[] items = [.. manifest.Items];
        items[index] = item;
        return manifest with { Items = items };
    }

    private static FontOperationRequestPayload ReadPayload(OperationRequest request, FontOperationKind expectedKind)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id <= 0 || request.Kind != expectedKind)
        {
            throw new ArgumentException($"A persisted {expectedKind} request is required.", nameof(request));
        }

        return JsonSerializer.Deserialize<FontOperationRequestPayload>(request.RequestJson, _jsonOptions)
            ?? throw new InvalidOperationException("The operation request payload is invalid.");
    }

    private string BatchDirectory(long batchId)
        => Path.Combine(_quarantineRoot, batchId.ToString("D20", CultureInfo.InvariantCulture));

    /// <summary>The latest copy of one manifest during reconciliation. Each item change is persisted before the next step reads it.</summary>
    private sealed class RecoveringManifest(FontQuarantineManager owner, MaintenanceBatch batch, QuarantineManifest manifest)
    {
        public QuarantineManifest Current { get; private set; } = manifest;

        public async Task<QuarantineManifestItem> SaveAsync(int index, QuarantineManifestItem item)
        {
            Current = ReplaceItem(Current, index, item);
            await owner.PersistItemAsync(batch, Current, index).ConfigureAwait(false);
            return item;
        }

        public async Task<bool> SaveIfChangedAsync(int index, QuarantineManifestItem item)
        {
            if (item == Current.Items[index])
            {
                return false;
            }

            await SaveAsync(index, item).ConfigureAwait(false);
            return true;
        }
    }
}
