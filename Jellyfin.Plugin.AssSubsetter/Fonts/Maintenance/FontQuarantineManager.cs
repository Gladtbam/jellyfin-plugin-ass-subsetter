using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        var (existingManifest, _) = await FindManifestAsync(candidate => candidate.OperationRequestId == request.Id, cancellationToken).ConfigureAwait(false);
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

            manifest = BuildManifest(batch, analysis, request, payload.SelectedFileIds, files);
            await _fileSystem.CreateDirectoryAsync(Path.Join(BatchDirectory(batch.Id), "items"), cancellationToken).ConfigureAwait(false);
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
        var (found, unreadable) = await FindManifestAsync(candidate => candidate.BatchId == payload.BatchId, cancellationToken).ConfigureAwait(false);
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

        await ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < manifest.Items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = manifest.Items[index];
            if (!selected.Contains(item.FileId) || !QuarantineManifestItem.CanRequestRestore(item.Status))
            {
                continue;
            }

            // A copy left by a step that failed before the source was removed must not be restored beside the original.
            if (item.Status != QuarantineItemStatus.Restoring && await OriginalStillInPlaceAsync(item, cancellationToken).ConfigureAwait(false))
            {
                item = item with { Error = "The original font is still in place; nothing was restored." };
                manifest = ReplaceItem(manifest, index, item);
                await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                continue;
            }

            // Chosen before the lease so the target is locked with the other paths in one ordered acquisition, and
            // checked again under it.
            var target = item.Status == QuarantineItemStatus.Restoring ? RestoreTarget(item) : FindRestoreTarget(item) ?? item.SourcePath;
            var lease = await _coordinator.AcquireExclusiveAsync(
                [item.SourcePath, target, item.QuarantinePath, RestoreStagingPath(manifest.BatchId, item)],
                cancellationToken).ConfigureAwait(false);
            await using var leaseScope = lease.ConfigureAwait(false);
            try
            {
                if (item.Status == QuarantineItemStatus.Restoring)
                {
                    item = await ReconcileRestoreItemAsync(manifest.BatchId, item, cancellationToken).ConfigureAwait(false);
                    manifest = ReplaceItem(manifest, index, item);
                    await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                    if (item.Status != QuarantineItemStatus.Quarantined)
                    {
                        continue;
                    }

                    // A rolled-back restore beside the original keeps the name it recorded, which is leased with the rest.
                    target = RestoreTarget(item);
                }

                async Task PersistRestoringAsync(QuarantineManifestItem restoring)
                {
                    manifest = ReplaceItem(manifest, index, restoring);
                    await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
                }

                var result = await RestoreItemAsync(manifest.BatchId, item, target, PersistRestoringAsync, cancellationToken).ConfigureAwait(false);
                if (result == manifest.Items[index])
                {
                    continue;
                }

                manifest = ReplaceItem(manifest, index, result);
                await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A locked, denied or failing file fails only its own item; later items still run, and the files already
                // moved back still count.
                manifest = ReplaceItem(manifest, index, await SettleFailedRestoreAsync(manifest.BatchId, manifest.Items[index], exception).ConfigureAwait(false));
                await PersistItemAsync(batch, manifest, index).ConfigureAwait(false);
            }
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

    /// <summary>Restores one item whose paths are leased, after proving its quarantine copy.</summary>
    /// <param name="batchId">The quarantine batch.</param>
    /// <param name="item">The item, in any state from which a restore may be requested.</param>
    /// <param name="target">The free path chosen before the lease: the original path, or a new name beside it.</param>
    /// <param name="persistRestoringAsync">Durably records the restore intent before any file moves.</param>
    /// <param name="cancellationToken">Cancels verification or the move.</param>
    /// <returns>The item's next state, or the same item when there is nothing to restore.</returns>
    private async Task<QuarantineManifestItem> RestoreItemAsync(
        long batchId,
        QuarantineManifestItem item,
        string target,
        Func<QuarantineManifestItem, Task> persistRestoringAsync,
        CancellationToken cancellationToken)
    {
        if (!RecoveryPathsSafe(batchId, item))
        {
            return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current directory or path safety no longer authorizes restoration." };
        }

        if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            // Without a verified copy there is nothing to restore. A missing copy only counts as a failure for an item
            // that claims to hold one.
            return _fileSystem.FileExists(item.QuarantinePath) || item.Status == QuarantineItemStatus.Quarantined
                ? item with { Status = QuarantineItemStatus.FailedVerification, Error = "The quarantine copy failed size or SHA-256 verification." }
                : item;
        }

        if (_fileSystem.FileExists(item.SourcePath)
            && await MatchesAsync(item.SourcePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            // The same font is still at its original path, for example because removing it failed; the verified copy is
            // a duplicate of it.
            await _fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            return Restored(item with { RestoredPath = null });
        }

        if (!await EnsureRestoreDirectoryAsync(item, cancellationToken).ConfigureAwait(false))
        {
            return item with
            {
                Status = QuarantineItemStatus.EvidenceDrift,
                Error = "The original folder is missing and is not inside an available configured font folder; restore did not create it."
            };
        }

        if (!IsOccupied(item.SourcePath))
        {
            // The original path is leased too, so a path that became free meanwhile is used.
            target = item.SourcePath;
        }
        else if (IsOccupied(target))
        {
            // The name chosen before the lease was taken meanwhile; a later restore chooses again.
            return item with { Status = QuarantineItemStatus.DestinationOccupied, Error = "The original path is occupied and no free name beside it could be reserved; restore did not overwrite anything." };
        }

        var restoreStagingPath = RestoreStagingPath(batchId, item);
        if (!_fileSystem.IsSameVolume(item.QuarantinePath, target) && _fileSystem.FileExists(restoreStagingPath))
        {
            return item with { Status = QuarantineItemStatus.DestinationOccupied, Error = "The generated restore staging path is already occupied." };
        }

        item = item with
        {
            Status = QuarantineItemStatus.Restoring,
            RestoredPath = FontPathComparison.Comparer.Equals(target, item.SourcePath) ? null : target,
            Error = null
        };
        await persistRestoringAsync(item).ConfigureAwait(false);
        var restored = await RestoreFileAsync(batchId, item, cancellationToken).ConfigureAwait(false);
        return restored ? Restored(item) : item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed during restoration." };
    }

    /// <summary>Chooses where a restore writes the font: the original path, or else the first free "(restored)" name beside it.</summary>
    /// <param name="item">The item to restore.</param>
    /// <returns>The free path, or <see langword="null"/> when every candidate name is taken.</returns>
    private string? FindRestoreTarget(QuarantineManifestItem item)
    {
        if (!IsOccupied(item.SourcePath))
        {
            return item.SourcePath;
        }

        var directory = Path.GetDirectoryName(item.SourcePath)!;
        var stem = Path.GetFileNameWithoutExtension(item.SourcePath);
        var extension = Path.GetExtension(item.SourcePath);
        for (var number = 1; number <= 100; number++)
        {
            var suffix = number == 1 ? " (restored)" : " (restored " + number.ToString(CultureInfo.InvariantCulture) + ")";
            var candidate = Path.Join(directory, stem + suffix + extension);
            if (!IsOccupied(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private bool IsOccupied(string path) => _fileSystem.FileExists(path) || _fileSystem.DirectoryExists(path);

    /// <summary>Checks whether the item's own original file, the one quarantine recorded, still occupies its path.</summary>
    private async Task<bool> OriginalStillInPlaceAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(item.SourcePhysicalIdentity))
        {
            return false;
        }

        try
        {
            var current = await _fileSystem.ReadMetadataAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            // A reused inode number alone can match a different file, so its length and modification time must match too.
            return current is not null
                && current.Size == item.Size
                && current.ModifiedUtc == item.ModifiedUtc
                && PhysicalFileIdentity.IsSameFile(item.SourcePhysicalIdentity, current.PhysicalIdentity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unknown: restoring beside an unreadable occupant adds a file but never overwrites one.
            return false;
        }
    }

    /// <summary>Recreates a missing original folder, but only inside a configured font folder that is itself present.</summary>
    private async Task<bool> EnsureRestoreDirectoryAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(item.SourcePath)!;
        if (_fileSystem.DirectoryExists(directory))
        {
            return true;
        }

        // An absent configured folder usually means an unmounted drive or share; creating it would write to the wrong disk.
        var root = _policy().GetOwningCustomRoot(item.SourcePath);
        if (root is null || !FontPathComparison.IsWithin(directory, root) || !_fileSystem.DirectoryExists(root))
        {
            return false;
        }

        await _fileSystem.CreateDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        return _fileSystem.IsPhysicalPath(item.SourcePath);
    }

    private static string RestoreTarget(QuarantineManifestItem item) => item.RestoredPath ?? item.SourcePath;

    /// <summary>
    ///     Settles an item whose restore failed with a file error, preferring to undo it: a font that already reached its
    ///     target is kept and finished as recovery would, and otherwise the restore's own staging copy is removed while the
    ///     verified quarantine copy remains, and the item fails with the cause.
    /// </summary>
    /// <param name="batchId">The quarantine batch.</param>
    /// <param name="item">The item's last persisted state, with its paths still leased.</param>
    /// <param name="exception">The file error that stopped the restore.</param>
    /// <returns>The item's next state. It stays restoring, for recovery to settle, when nothing can be proven or undone now.</returns>
    private async Task<QuarantineManifestItem> SettleFailedRestoreAsync(long batchId, QuarantineManifestItem item, Exception exception)
    {
        var failed = item with { Status = QuarantineItemStatus.FailedIo, RestoredPath = null, Error = DescribeFailure(exception, restore: true) };
        if (item.Status != QuarantineItemStatus.Restoring)
        {
            // Nothing moves before the restore intent is recorded.
            return failed;
        }

        try
        {
            if (await MatchesAsync(RestoreTarget(item), item.Size, item.Sha256, null, CancellationToken.None).ConfigureAwait(false))
            {
                return await ReconcileRestoreItemAsync(batchId, item, CancellationToken.None).ConfigureAwait(false);
            }

            if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, CancellationToken.None).ConfigureAwait(false))
            {
                // The restore staging copy may be the only verified copy left; recovery finishes the restore from it.
                return item with { Error = failed.Error };
            }

            var stagingPath = RestoreStagingPath(batchId, item);
            if (_fileSystem.FileExists(stagingPath))
            {
                if (!RecoveryPathsSafe(batchId, item))
                {
                    return item with { Error = failed.Error };
                }

                await _fileSystem.DeleteOwnedCopyAsync(stagingPath, CancellationToken.None).ConfigureAwait(false);
            }

            return failed;
        }
        catch (Exception settleException) when (settleException is IOException or UnauthorizedAccessException)
        {
            // The recorded intent stays for recovery, which settles it at the next start or analysis.
            return item with { Error = failed.Error };
        }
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
        // A damaged manifest keeps its own copies, since nothing can prove them, but does not block the others' expiry.
        var manifests = await _manifestStore.LoadReadableAsync(
            (path, exception) => _logger.LogWarning(exception, "[AssSubsetter] Quarantine expiry skipped an unreadable manifest. Path: {ManifestPath}.", path),
            cancellationToken).ConfigureAwait(false);
        var total = manifests.Sum(manifest => (long)manifest.Items.Count);
        long inspected = 0;
        long eligible = 0;
        var blocked = new Dictionary<string, int>(StringComparer.Ordinal);
        var replacementEvidence = new EvidenceCache(_fileSystem);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("[AssSubsetter] Quarantine expiry started. Manifests: {ManifestCount}; Items: {ItemCount}; ThresholdUtc: {ThresholdUtc}.", manifests.Count, total, threshold);
        }

        foreach (var loaded in manifests)
        {
            var manifest = loaded;
            try
            {
                manifest.ValidateCurrentFormat();
            }
            catch (InvalidDataException exception)
            {
                _logger.LogWarning(exception, "[AssSubsetter] Quarantine expiry skipped an unsupported manifest. BatchId: {BatchId}.", manifest.BatchId);
                inspected += manifest.Items.Count;
                progress?.Report(inspected * 100d / Math.Max(1, total));
                blocked["manifest-unreadable"] = blocked.GetValueOrDefault("manifest-unreadable") + manifest.Items.Count;
                continue;
            }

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

                if (manifest.EvidenceVersion < FontDuplicateAnalyzer.CurrentEvidenceVersion
                    && !item.FaceReplacementProofs.All(proof => proof.RelationshipKind is FontRelationshipKind.IdenticalFileHash or FontRelationshipKind.StrictFaceDuplicate))
                {
                    // Older evidence may have judged a non-identical relationship wrongly; the copy stays until restored.
                    blocked["older-evidence"] = blocked.GetValueOrDefault("older-evidence") + 1;
                    continue;
                }

                eligible++;
                // Only the quarantine copy is deleted; replacements are verified under shared leases, so subtitle
                // generation can keep reading these often popular fonts meanwhile.
                var lease = await _coordinator.AcquireAsync(
                    [item.QuarantinePath],
                    item.Replacements.Select(replacement => replacement.Path),
                    cancellationToken).ConfigureAwait(false);
                await using var leaseScope = lease.ConfigureAwait(false);
                QuarantineManifestItem result;
                string? reason;
                try
                {
                    result = await PurgeItemAsync(manifest.BatchId, item, replacementEvidence, cancellationToken).ConfigureAwait(false);
                    reason = result.Error;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The item stays quarantined, so the next expiry run tries again; later items still run.
                    result = item with { Error = "Expiry could not delete the quarantine copy and will retry: " + exception.Message };
                    reason = "deletion-failed";
                }

                if (result.Status == QuarantineItemStatus.Purged)
                {
                    purged++;
                }
                else if (reason is not null)
                {
                    blocked[reason] = blocked.GetValueOrDefault(reason) + 1;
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

    /// <summary>Deletes one expired quarantine copy after proving every replacement and the copy itself.</summary>
    /// <param name="batchId">The quarantine batch.</param>
    /// <param name="item">The expired quarantined item, with its paths leased.</param>
    /// <param name="replacementEvidence">Replacement hashes already proven during this run.</param>
    /// <param name="cancellationToken">Cancels verification or deletion.</param>
    /// <returns>The purged item, or the item with the reason expiry was blocked.</returns>
    private async Task<QuarantineManifestItem> PurgeItemAsync(long batchId, QuarantineManifestItem item, EvidenceCache replacementEvidence, CancellationToken cancellationToken)
    {
        if (!PurgePathsSafe(batchId, item))
        {
            return item with { Error = "Expiry was blocked because current directory or path safety no longer authorizes deletion." };
        }

        if (!_fileSystem.FileExists(item.QuarantinePath) && _fileSystem.DirectoryExists(Path.GetDirectoryName(item.QuarantinePath)!))
        {
            // An earlier expiry deleted the copy but stopped before it could record that.
            return item with { Status = QuarantineItemStatus.Purged, Error = null };
        }

        if (!FaceProofsValid(item) || !await ReplacementsMatchAsync(item, replacementEvidence, cancellationToken).ConfigureAwait(false))
        {
            // Never delete a copy whose replacement is gone; restore still accepts it.
            return item with
            {
                Status = QuarantineItemStatus.ReplacementMissing,
                Error = "Expiry was blocked because a retained replacement is missing or changed."
            };
        }

        if (!await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            return item with
            {
                Status = QuarantineItemStatus.FailedVerification,
                Error = "Expiry was blocked because the quarantine copy failed verification."
            };
        }

        if (!PurgePathsSafe(batchId, item))
        {
            return item with { Error = "Expiry was blocked because current directory or path safety changed during verification." };
        }

        await _fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        return item with { Status = QuarantineItemStatus.Purged, Error = null };
    }

    /// <summary>Reconciles durable manifests with staging, quarantine, source, and database states after restart.</summary>
    /// <param name="cancellationToken">A token that cancels before the next provable transition.</param>
    /// <returns>The number of manifest items advanced through a provable transition.</returns>
    /// <remarks>
    ///     A damaged manifest, or an item whose files cannot be read, moved or deleted, is logged and left in its last durable
    ///     state for a later pass; it never stops the recovery of other items, so the font catalog still starts.
    /// </remarks>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var reconciled = 0;
        var movedFonts = false;
        var manifests = await _manifestStore.LoadReadableAsync(
            (path, exception) => _logger.LogError(exception, "[AssSubsetter] Quarantine recovery skipped an unreadable manifest. Path: {ManifestPath}.", path),
            cancellationToken).ConfigureAwait(false);
        foreach (var loaded in manifests)
        {
            try
            {
                var (count, moved) = await ReconcileManifestAsync(loaded, cancellationToken).ConfigureAwait(false);
                reconciled += count;
                movedFonts |= moved;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(exception, "[AssSubsetter] Quarantine recovery failed for a batch and will retry later. BatchId: {BatchId}.", loaded.BatchId);
            }
        }

        if (movedFonts)
        {
            await QueueRefreshAfterRecoveryAsync().ConfigureAwait(false);
        }

        return reconciled;
    }

    /// <summary>
    ///     Queues one analysis after recovery finished moving a font out of or back into the library, because the request
    ///     that started the move was interrupted before it could queue one. Nothing is queued when an analysis is waiting.
    /// </summary>
    private async Task QueueRefreshAfterRecoveryAsync()
    {
        try
        {
            var refresh = await new FontOperationRequestStore(_repository, _timeProvider)
                .QueueFollowUpAnalysisAsync("quarantine-recovery:" + Guid.NewGuid().ToString("N"), CancellationToken.None)
                .ConfigureAwait(false);
            if (refresh is not null)
            {
                _logger.LogInformation("[AssSubsetter] Queued a font analysis because quarantine recovery moved fonts. AnalysisRequestId: {AnalysisRequestId}.", refresh.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Recovery itself succeeded; the next scheduled analysis catches up instead.
            _logger.LogWarning(exception, "[AssSubsetter] Could not queue a font analysis after quarantine recovery moved fonts.");
        }
    }

    private static bool MovedFont(QuarantineManifestItem before, QuarantineManifestItem after)
        => before.Status != after.Status
            && (after.Status == QuarantineItemStatus.Restored
                || (after.Status == QuarantineItemStatus.Quarantined && before.Status != QuarantineItemStatus.Restoring));

    private async Task<(int Reconciled, bool MovedFonts)> ReconcileManifestAsync(QuarantineManifest loaded, CancellationToken cancellationToken)
    {
        var reconciled = 0;
        loaded.ValidateCurrentFormat();
        var batch = await LoadOrImportBatchAsync(loaded, cancellationToken).ConfigureAwait(false);
        var manifest = new RecoveringManifest(this, batch, loaded);
        for (var index = 0; index < loaded.Items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await ReconcileItemAsync(manifest, index, cancellationToken).ConfigureAwait(false))
                {
                    reconciled++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The item keeps the state its last completed step persisted, which the next pass resumes from.
                _logger.LogError(
                    exception,
                    "[AssSubsetter] Quarantine recovery failed for an item and will retry later. BatchId: {BatchId}; FileId: {FileId}.",
                    loaded.BatchId,
                    manifest.Current.Items[index].FileId);
            }
        }

        if (batch.Status == MaintenanceBatchStatus.Running
            && manifest.Current.Items.Any(item => item.Status == QuarantineItemStatus.FailedIo))
        {
            batch = BatchWithManifest(batch, manifest.Current, MaintenanceBatchStatus.Partial, _timeProvider.GetUtcNow());
            await PersistAsync(batch with { Items = [] }, manifest.Current, CancellationToken.None).ConfigureAwait(false);
        }

        return (reconciled, loaded.Items.Where((item, index) => MovedFont(item, manifest.Current.Items[index])).Any());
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
        if (item.Status is QuarantineItemStatus.Restored or QuarantineItemStatus.Purged
            || !RecoveryPathsSafe(batchId, item)
            || !await MayNeedRepairAsync(item, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var lease = await _coordinator.AcquireAsync(
            RecoveryPaths(batchId, item).Except(item.Replacements.Select(replacement => replacement.Path), FontPathComparison.Comparer),
            item.Replacements.Select(replacement => replacement.Path),
            cancellationToken).ConfigureAwait(false);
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

        // Once quarantined, the source is gone: a file at its path is a new one, which says nothing about the copy.
        if (item.Status != QuarantineItemStatus.Quarantined
            && _fileSystem.FileExists(item.SourcePath)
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

        if (!replacementsValid && quarantineValid && !_fileSystem.FileExists(item.SourcePath) && !QuarantineManifestItem.CanRequestRestore(item.Status))
        {
            // The move finished but was not recorded, and the retained font is gone: this copy may be the only one left, so
            // it must accept a restore.
            _coordinator.SetPathAvailable(item.SourcePath, false);
            return await manifest.SaveIfChangedAsync(
                index,
                item with { Status = QuarantineItemStatus.ReplacementMissing, Error = "A retained replacement is missing or changed; the quarantine copy can be restored." }).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    ///     Checks cheaply whether reconciliation could change an item, so that settled and failed items are not hashed again
    ///     on every startup and analysis.
    /// </summary>
    /// <param name="item">The item, which is neither restored nor purged.</param>
    /// <param name="cancellationToken">Cancels a metadata read.</param>
    /// <returns><see langword="false"/> when nothing on disk is left that reconciliation could repair.</returns>
    private async Task<bool> MayNeedRepairAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        if (item.Status == QuarantineItemStatus.Restoring || _fileSystem.FileExists(item.StagingPath))
        {
            return true;
        }

        if (!_fileSystem.FileExists(item.QuarantinePath))
        {
            // Without a staging or quarantine copy there is nothing to promote, finish or roll back.
            return false;
        }

        // A quarantined item is settled, even when a new file has appeared at its old path.
        if (item.Status == QuarantineItemStatus.Quarantined)
        {
            return false;
        }

        if (_fileSystem.FileExists(item.SourcePath))
        {
            return true;
        }

        // Only the quarantine copy remains. One that already failed verification stays failed. Any other state completes
        // once its replacements are back, which their lengths rule out cheaply.
        if (item.Status == QuarantineItemStatus.FailedVerification)
        {
            return false;
        }

        var copy = await _fileSystem.ReadMetadataAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        if (copy is null || copy.Size != item.Size)
        {
            return false;
        }

        if (!QuarantineManifestItem.CanRequestRestore(item.Status))
        {
            // Without its replacements the item still has to become restorable.
            return true;
        }

        foreach (var replacement in item.Replacements)
        {
            var current = await _fileSystem.ReadMetadataAsync(replacement.Path, cancellationToken).ConfigureAwait(false);
            if (current is null || current.Size != replacement.Size)
            {
                return false;
            }
        }

        return true;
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

            await _fileSystem.DeleteOwnedCopyAsync(item.StagingPath, cancellationToken).ConfigureAwait(false);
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A locked source, or one on a read-only mount, keeps its item recoverable instead of failing recovery.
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
            .Append(RestoreStagingPath(batchId, item))
            .Concat(item.RestoredPath is null ? [] : [item.RestoredPath]);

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

                var itemDirectory = Path.Join(BatchDirectory(batch.Id), "items");
                var stem = fileId.ToString("D20", CultureInfo.InvariantCulture);
                return new QuarantineManifestItem
                {
                    FileId = fileId,
                    SourcePath = file.Path,
                    SourcePhysicalIdentity = file.PhysicalIdentity,
                    StagingPath = Path.Join(itemDirectory, stem + ".stage"),
                    QuarantinePath = Path.Join(itemDirectory, stem + ".font"),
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

                if (!relations.TryGetValue((Math.Min(replacement.Id, target.Id), Math.Max(replacement.Id, target.Id)), out var relation)
                    || !FontReplacementRules.IsAutomatic(relation.RelationshipKind, relation.ReplacementDirection)
                    || !FontReplacementRules.Replaces(relation.ReplacementDirection, replacement.Id, target.Id))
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
            // Replacements are only verified, so subtitle generation can keep reading them meanwhile.
            lease = await _coordinator.AcquireAsync(
                [item.SourcePath, item.StagingPath, item.QuarantinePath],
                item.Replacements.Select(replacement => replacement.Path),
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
                await _fileSystem.DeleteOwnedCopyAsync(item.StagingPath, CancellationToken.None).ConfigureAwait(false);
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A locked, denied or failing file is recorded on its own item; later items still run.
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
        // A locked source may not even be readable; checks that cannot read a file treat it as unproven.
        var sourceValid = await TryMatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc).ConfigureAwait(false);
        var sourceInPlace = sourceValid || await OriginalStillInPlaceAsync(item, CancellationToken.None).ConfigureAwait(false);
        if (!sourceInPlace && !_fileSystem.FileExists(item.SourcePath)
            && await TryMatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null).ConfigureAwait(false))
        {
            return Quarantined(item);
        }

        var cleanupErrors = new List<string>();
        if (sourceValid)
        {
            if (mayRemoveFinalCopy
                && await TryMatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null).ConfigureAwait(false))
            {
                try
                {
                    await _fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, CancellationToken.None).ConfigureAwait(false);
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
                    await _fileSystem.DeleteOwnedCopyAsync(item.StagingPath, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    cleanupErrors.Add("The staging copy could not be removed: " + cleanupException.Message);
                }
            }
        }

        if (sourceInPlace)
        {
            // The source never left its path, so runtime lookup may select it again.
            _coordinator.SetPathAvailable(item.SourcePath, true);
        }

        var error = DescribeFailure(exception);
        if (cleanupErrors.Count > 0)
        {
            error += " " + string.Join(" ", cleanupErrors);
        }

        return item with { Status = QuarantineItemStatus.FailedIo, Error = error };
    }

    // The prefix before the first colon is a stable code the configuration page translates.
    private static string DescribeFailure(Exception exception, bool restore = false)
    {
        var code = (exception.InnerException as Win32Exception)?.NativeErrorCode;
        if (exception is UnauthorizedAccessException
            || (code.HasValue && (OperatingSystem.IsWindows() ? code.Value is 5 or 19 : code.Value is 1 or 13 or 30)))
        {
            return restore
                ? "restore-permission-denied: Jellyfin cannot write the font back to its folder or remove its quarantine copy; check write access to the original folder."
                : "permission-denied: Jellyfin cannot move or remove the source font; check write access to its parent directory.";
        }

        // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
        if (OperatingSystem.IsWindows() && code is 32 or 33)
        {
            return restore
                ? "restore-file-in-use: another program has the font or its quarantine copy open; close it and restore again."
                : "file-in-use: another program has the source font open; close it and run quarantine again.";
        }

        return "io-failure: " + exception.Message;
    }

    private async Task<bool> TryMatchesAsync(string path, long size, ReadOnlyMemory<byte> sha256, DateTimeOffset? modifiedUtc)
    {
        try
        {
            return await MatchesAsync(path, size, sha256, modifiedUtc, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
                || !PhysicalFileIdentity.IsSameFile(item.SourcePhysicalIdentity, current.PhysicalIdentity)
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

        var target = RestoreTarget(item);
        if (_fileSystem.IsSameVolume(item.QuarantinePath, target))
        {
            await _fileSystem.MoveForRestoreAsync(item.QuarantinePath, target, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var stagingPath = RestoreStagingPath(batchId, item);
        await _fileSystem.CopyAsync(item.QuarantinePath, stagingPath, cancellationToken).ConfigureAwait(false);
        if (!await MatchesAsync(stagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            await _fileSystem.DeleteOwnedCopyAsync(stagingPath, CancellationToken.None).ConfigureAwait(false);
            throw new IOException("The restore staging copy failed verification.");
        }

        if (!RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await _fileSystem.MoveForRestoreAsync(stagingPath, target, cancellationToken).ConfigureAwait(false);
        if (!RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await _fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<QuarantineManifestItem> ReconcileRestoreItemAsync(
        long batchId,
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
    {
        var stagingPath = RestoreStagingPath(batchId, item);
        var target = RestoreTarget(item);
        var sourceExists = _fileSystem.FileExists(target);
        var sourceValid = await MatchesAsync(target, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var quarantineExists = _fileSystem.FileExists(item.QuarantinePath);
        var quarantineValid = await MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var stagingExists = _fileSystem.FileExists(stagingPath);
        var stagingValid = await MatchesAsync(stagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        if (sourceExists && !sourceValid)
        {
            // The restore's own staging copy is redundant while the verified quarantine copy remains; left behind, it would
            // make a later cross-volume restore find its staging path occupied.
            if (stagingExists && quarantineValid && RecoveryPathsSafe(batchId, item))
            {
                await _fileSystem.DeleteOwnedCopyAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return item with { Status = QuarantineItemStatus.DestinationOccupied, Error = "The restore destination became occupied during restore." };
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

                await _fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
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

                await _fileSystem.DeleteOwnedCopyAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return Restored(item);
        }

        if (stagingValid)
        {
            if (!RecoveryPathsSafe(batchId, item))
            {
                return item;
            }

            await _fileSystem.MoveForRestoreAsync(stagingPath, target, cancellationToken).ConfigureAwait(false);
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

                await _fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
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

                await _fileSystem.DeleteOwnedCopyAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return item with { Status = QuarantineItemStatus.Quarantined, Error = "Interrupted restore staging was rolled back." };
        }

        return item with { Status = QuarantineItemStatus.FailedVerification, Error = "No verified restore source remains." };
    }

    private Task<bool> ReplacementsMatchAsync(
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
        => ReplacementsMatchAsync(item, null, cancellationToken);

    private async Task<bool> ReplacementsMatchAsync(
        QuarantineManifestItem item,
        EvidenceCache? cache,
        CancellationToken cancellationToken)
    {
        foreach (var replacement in item.Replacements)
        {
            var current = cache is null
                ? await _fileSystem.ReadEvidenceAsync(replacement.Path, cancellationToken).ConfigureAwait(false)
                : await cache.ReadAsync(replacement.Path, cancellationToken).ConfigureAwait(false);
            if (current is null
                || current.Size != replacement.Size
                || !current.Sha256.Span.SequenceEqual(replacement.Sha256.Span))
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
            replacementFileIds.Contains(proof.ReplacementFileId)
            && FontReplacementRules.IsAutomatic(proof.RelationshipKind, proof.ReplacementDirection)
            && FontReplacementRules.Replaces(proof.ReplacementDirection, proof.ReplacementFaceId, proof.TargetFaceId)
            && !string.IsNullOrWhiteSpace(proof.Technology));
    }

    private QuarantineManifestItem Restored(QuarantineManifestItem item)
    {
        if (item.RestoredPath is null)
        {
            _coordinator.SetPathAvailable(item.SourcePath, true);
        }

        // Restored beside the original path, the font is new to the catalog until the next inventory refresh, while the
        // original path keeps its fence: the runtime snapshot still describes the quarantined font there.
        return item with
        {
            Status = QuarantineItemStatus.Restored,
            RestoredUtc = _timeProvider.GetUtcNow(),
            Error = item.RestoredPath is null
                ? null
                : "Restored as '" + Path.GetFileName(item.RestoredPath) + "' because a different file occupies the original path."
        };
    }

    private static string RestoreStagingPath(long batchId, QuarantineManifestItem item)
    {
        var sourceDirectory = Path.GetDirectoryName(item.SourcePath)
            ?? throw new InvalidOperationException("The original path has no parent directory.");
        return Path.Join(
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
            JsonSerializerOptions.Web);
        return batch with { SummaryJson = summary };
    }

    /// <summary>Finds one batch's manifest without letting another batch's damaged manifest stop the request.</summary>
    /// <param name="match">Selects the wanted manifest.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>The manifest if it can be read, and the error of the first one that cannot.</returns>
    private async Task<(QuarantineManifest? Manifest, Exception? Unreadable)> FindManifestAsync(Func<QuarantineManifest, bool> match, CancellationToken cancellationToken)
    {
        Exception? unreadable = null;
        var manifests = await _manifestStore.LoadReadableAsync(
            (path, exception) =>
            {
                unreadable ??= exception;
                _logger.LogWarning(exception, "[AssSubsetter] A quarantine manifest could not be read. Path: {ManifestPath}.", path);
            },
            cancellationToken).ConfigureAwait(false);
        return (manifests.SingleOrDefault(match), unreadable);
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

        return FontOperationRequestPayloadCodec.ParseSelection(request.RequestJson);
    }

    private string BatchDirectory(long batchId)
        => Path.Join(_quarantineRoot, batchId.ToString("D20", CultureInfo.InvariantCulture));

    /// <summary>
    ///     Reuses a file's hash within one run while its length, modification time, identity and link count are unchanged,
    ///     so a replacement retained for many duplicates is read once.
    /// </summary>
    private sealed class EvidenceCache(IQuarantineFileSystem fileSystem)
    {
        private readonly Dictionary<string, QuarantineFileEvidence> _evidence = new(FontPathComparison.Comparer);

        public async Task<QuarantineFileEvidence?> ReadAsync(string path, CancellationToken cancellationToken)
        {
            if (_evidence.TryGetValue(path, out var cached))
            {
                var metadata = await fileSystem.ReadMetadataAsync(path, cancellationToken).ConfigureAwait(false);
                if (metadata is not null
                    && metadata.Size == cached.Size
                    && metadata.ModifiedUtc == cached.ModifiedUtc
                    && string.Equals(metadata.PhysicalIdentity, cached.PhysicalIdentity, StringComparison.Ordinal)
                    && metadata.LinkCount == cached.LinkCount)
                {
                    return cached;
                }
            }

            var current = await fileSystem.ReadEvidenceAsync(path, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                _evidence.Remove(path);
            }
            else
            {
                _evidence[path] = current;
            }

            return current;
        }
    }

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
