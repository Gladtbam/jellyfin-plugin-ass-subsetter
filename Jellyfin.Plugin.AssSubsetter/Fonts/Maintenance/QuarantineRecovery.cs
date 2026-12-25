using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Finishes or rolls back quarantine and restore steps that a stopped server left half done.</summary>
/// <param name="files">Checks files against their items.</param>
/// <param name="mover">Finishes quarantine moves.</param>
/// <param name="restorer">Finishes restores.</param>
/// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
/// <param name="coordinator">Leases font paths, and hides a moved font from lookups.</param>
/// <param name="store">Saves manifests and batches.</param>
/// <param name="repository">The durable font repository.</param>
/// <param name="manifestStore">The durable recovery-manifest store.</param>
/// <param name="timeProvider">The UTC clock.</param>
/// <param name="logger">Records what was skipped or failed.</param>
internal sealed class QuarantineRecovery(
    QuarantineItemFiles files,
    QuarantineItemMover mover,
    QuarantineItemRestorer restorer,
    IQuarantineFileSystem fileSystem,
    FontMaintenanceCoordinator coordinator,
    QuarantineBatchStore store,
    IFontRepository repository,
    IQuarantineManifestStore manifestStore,
    TimeProvider timeProvider,
    ILogger logger)
{
    /// <summary>Reconciles durable manifests with staging, quarantine, source, and database states after restart.</summary>
    /// <param name="cancellationToken">A token that cancels before the next provable transition.</param>
    /// <returns>The number of manifest items advanced through a provable transition.</returns>
    /// <remarks>
    ///     A damaged manifest, or an item whose files cannot be read, moved or deleted, is logged and left in its last durable
    ///     state for a later pass; it never stops the recovery of other items, so the font catalog still starts.
    /// </remarks>
    internal async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var reconciled = 0;
        var movedFonts = false;
        var manifests = await manifestStore.LoadReadableAsync(
            (path, exception) => logger.LogError(exception, "[AssSubsetter] Quarantine recovery skipped an unreadable manifest. Path: {ManifestPath}.", path),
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
                logger.LogError(exception, "[AssSubsetter] Quarantine recovery failed for a batch and will retry later. BatchId: {BatchId}.", loaded.BatchId);
            }
        }

        if (movedFonts)
        {
            await QueueRefreshAfterRecoveryAsync().ConfigureAwait(false);
        }

        return reconciled;
    }

    private static bool MovedFont(QuarantineManifestItem before, QuarantineManifestItem after)
        => before.Status != after.Status
            && (after.Status == QuarantineItemStatus.Restored
                || (after.Status == QuarantineItemStatus.Quarantined && before.Status != QuarantineItemStatus.Restoring));

    /// <summary>
    ///     Queues one analysis after recovery finished moving a font out of or back into the library, because the request
    ///     that started the move was interrupted before it could queue one. Nothing is queued when an analysis is waiting.
    /// </summary>
    private async Task QueueRefreshAfterRecoveryAsync()
    {
        try
        {
            var refresh = await new FontOperationRequestStore(repository, timeProvider)
                .QueueFollowUpAnalysisAsync("quarantine-recovery:" + Guid.NewGuid().ToString("N"), CancellationToken.None)
                .ConfigureAwait(false);
            if (refresh is not null)
            {
                logger.LogInformation("[AssSubsetter] Queued a font analysis because quarantine recovery moved fonts. AnalysisRequestId: {AnalysisRequestId}.", refresh.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Recovery itself succeeded; the next scheduled analysis catches up instead.
            logger.LogWarning(exception, "[AssSubsetter] Could not queue a font analysis after quarantine recovery moved fonts.");
        }
    }

    private async Task<(int Reconciled, bool MovedFonts)> ReconcileManifestAsync(QuarantineManifest loaded, CancellationToken cancellationToken)
    {
        var reconciled = 0;
        loaded.ValidateCurrentFormat();
        var batch = await LoadOrImportBatchAsync(loaded, cancellationToken).ConfigureAwait(false);
        var manifest = new QuarantineBatchSession(store, batch, loaded);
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
                logger.LogError(
                    exception,
                    "[AssSubsetter] Quarantine recovery failed for an item and will retry later. BatchId: {BatchId}; FileId: {FileId}.",
                    loaded.BatchId,
                    manifest.Current.Items[index].FileId);
            }
        }

        if (batch.Status == MaintenanceBatchStatus.Running
            && manifest.Current.Items.Any(item => item.Status == QuarantineItemStatus.FailedIo))
        {
            await manifest.FinishAsync(MaintenanceBatchStatus.Partial, timeProvider.GetUtcNow()).ConfigureAwait(false);
        }

        return (reconciled, loaded.Items.Where((item, index) => MovedFont(item, manifest.Current.Items[index])).Any());
    }

    /// <summary>Replays a manifest into its batch, or imports the manifest as a partial batch when the database no longer has it.</summary>
    /// <param name="manifest">The durable manifest.</param>
    /// <param name="cancellationToken">Cancels the lookup, replay, or import.</param>
    /// <returns>The manifest's batch.</returns>
    private async Task<MaintenanceBatch> LoadOrImportBatchAsync(QuarantineManifest manifest, CancellationToken cancellationToken)
    {
        var batch = await repository.GetMaintenanceBatchAsync(manifest.BatchId, cancellationToken).ConfigureAwait(false);
        if (batch is not null)
        {
            await store.ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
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
        batch = QuarantineBatchStore.BatchWithManifest(imported, manifest, MaintenanceBatchStatus.Partial, null);
        await repository.ImportMaintenanceBatchAsync(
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
    private async Task<bool> ReconcileItemAsync(QuarantineBatchSession manifest, int index, CancellationToken cancellationToken)
    {
        var batchId = manifest.Current.BatchId;
        var item = manifest.Current.Items[index];
        if (item.Status is QuarantineItemStatus.Restored or QuarantineItemStatus.Purged
            || !files.RecoveryPathsSafe(batchId, item)
            || !await MayNeedRepairAsync(item, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var lease = await coordinator.AcquireAsync(
            QuarantineItemFiles.RecoveryPaths(batchId, item).Except(item.Replacements.Select(replacement => replacement.Path), FontPathComparison.Comparer),
            item.Replacements.Select(replacement => replacement.Path),
            cancellationToken).ConfigureAwait(false);
        await using var leaseScope = lease.ConfigureAwait(false);
        if (item.Status == QuarantineItemStatus.Restoring)
        {
            var restored = await restorer.ReconcileRestoreItemAsync(batchId, item, cancellationToken).ConfigureAwait(false);
            return await manifest.SaveIfChangedAsync(index, restored).ConfigureAwait(false);
        }

        if (item.Status == QuarantineItemStatus.Cancelled && fileSystem.FileExists(item.StagingPath))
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
            && fileSystem.FileExists(item.SourcePath)
            && !await files.SourceSafetyMatchesAsync(batchId, item, cancellationToken).ConfigureAwait(false))
        {
            await manifest.SaveAsync(
                index,
                item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current source identity, links, bytes, or policy no longer authorize recovery mutation." }).ConfigureAwait(false);
            return false;
        }

        var sourceValid = await files.MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        var stagingValid = await files.MatchesAsync(item.StagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var quarantineValid = await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        if (fileSystem.FileExists(item.StagingPath) && !stagingValid)
        {
            return await manifest.SaveIfChangedAsync(
                index,
                item with
                {
                    Status = QuarantineItemStatus.FailedVerification,
                    Error = "Unverified staging data was preserved; inspect the existing copy before retrying recovery."
                }).ConfigureAwait(false);
        }

        var replacementsValid = QuarantineItemFiles.FaceProofsValid(item) && await files.ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false);
        if (replacementsValid && quarantineValid)
        {
            return await FinishVerifiedQuarantineCopyAsync(manifest, index, cancellationToken).ConfigureAwait(false);
        }

        if (replacementsValid && stagingValid && sourceValid && !fileSystem.FileExists(item.QuarantinePath))
        {
            return await PromoteVerifiedStagingAsync(manifest, index, cancellationToken).ConfigureAwait(false);
        }

        if (!replacementsValid && quarantineValid && !fileSystem.FileExists(item.SourcePath) && !QuarantineManifestItem.CanRequestRestore(item.Status))
        {
            // The move finished but was not recorded, and the retained font is gone: this copy may be the only one left, so
            // it must accept a restore.
            coordinator.SetPathAvailable(item.SourcePath, false);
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
        if (item.Status == QuarantineItemStatus.Restoring || fileSystem.FileExists(item.StagingPath))
        {
            return true;
        }

        if (!fileSystem.FileExists(item.QuarantinePath))
        {
            // Without a staging or quarantine copy there is nothing to promote, finish or roll back.
            return false;
        }

        // A quarantined item is settled, even when a new file has appeared at its old path.
        if (item.Status == QuarantineItemStatus.Quarantined)
        {
            return false;
        }

        if (fileSystem.FileExists(item.SourcePath))
        {
            return true;
        }

        // Only the quarantine copy remains. One that already failed verification stays failed. Any other state completes
        // once its replacements are back, which their lengths rule out cheaply.
        if (item.Status == QuarantineItemStatus.FailedVerification)
        {
            return false;
        }

        var copy = await fileSystem.ReadMetadataAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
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
            var current = await fileSystem.ReadMetadataAsync(replacement.Path, cancellationToken).ConfigureAwait(false);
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
    private async Task<bool> FinishVerifiedQuarantineCopyAsync(QuarantineBatchSession manifest, int index, CancellationToken cancellationToken)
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

            var sourceStillValid = await files.MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, cancellationToken).ConfigureAwait(false);
            if (!await files.ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false))
            {
                result = item with
                {
                    Status = QuarantineItemStatus.ReplacementMissing,
                    Error = "A retained replacement changed after final quarantine promotion."
                };
            }
            else if (!sourceStillValid)
            {
                result = mover.Quarantined(item);
            }
            else if (!await files.SourceSafetyMatchesAsync(batchId, item, cancellationToken).ConfigureAwait(false))
            {
                await manifest.SaveAsync(
                    index,
                    item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current source safety changed before recovered source deletion." }).ConfigureAwait(false);
                return false;
            }
            else
            {
                result = await mover.DeleteRecoveredSourceAsync(item, cancellationToken).ConfigureAwait(false);
            }
        }

        if (fileSystem.FileExists(item.StagingPath))
        {
            if (!files.RecoveryPathsSafe(batchId, item))
            {
                return false;
            }

            await fileSystem.DeleteOwnedCopyAsync(item.StagingPath, cancellationToken).ConfigureAwait(false);
        }

        return await manifest.SaveIfChangedAsync(index, result).ConfigureAwait(false);
    }

    /// <summary>Moves verified staging to the final quarantine path, then deletes the source once it is proven unchanged.</summary>
    /// <param name="manifest">The manifest being reconciled.</param>
    /// <param name="index">The item's position in the manifest.</param>
    /// <param name="cancellationToken">Cancels the move, a file verification, or the deletion.</param>
    /// <returns><see langword="true" /> when the item advanced through a provable transition.</returns>
    private async Task<bool> PromoteVerifiedStagingAsync(QuarantineBatchSession manifest, int index, CancellationToken cancellationToken)
    {
        var batchId = manifest.Current.BatchId;
        var item = manifest.Current.Items[index];
        if (!files.RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await fileSystem.MoveAsync(item.StagingPath, item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        if (!await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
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
        var sourceStillValid = await files.MatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc, cancellationToken).ConfigureAwait(false);
        var replacementsStillValid = await files.ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false);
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
        else if (!await files.SourceSafetyMatchesAsync(batchId, item, cancellationToken).ConfigureAwait(false))
        {
            await manifest.SaveAsync(
                index,
                item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current source safety changed after recovered staging promotion." }).ConfigureAwait(false);
            return false;
        }
        else
        {
            result = await mover.DeleteRecoveredSourceAsync(item, cancellationToken).ConfigureAwait(false);
        }

        return await manifest.SaveIfChangedAsync(index, result).ConfigureAwait(false);
    }
}
