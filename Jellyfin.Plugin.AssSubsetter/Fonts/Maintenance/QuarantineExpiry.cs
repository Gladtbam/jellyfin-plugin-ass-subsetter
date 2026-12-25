using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Deletes quarantine copies whose thirty days are over.</summary>
/// <param name="files">Checks files against their items.</param>
/// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
/// <param name="coordinator">Leases font paths, and hides a moved font from lookups.</param>
/// <param name="store">Saves manifests and batches.</param>
/// <param name="repository">The durable font repository.</param>
/// <param name="manifestStore">The durable recovery-manifest store.</param>
/// <param name="timeProvider">The UTC clock.</param>
/// <param name="logger">Records what was skipped or failed.</param>
internal sealed class QuarantineExpiry(
    QuarantineItemFiles files,
    IQuarantineFileSystem fileSystem,
    FontMaintenanceCoordinator coordinator,
    QuarantineBatchStore store,
    IFontRepository repository,
    IQuarantineManifestStore manifestStore,
    TimeProvider timeProvider,
    ILogger logger)
{
    /// <summary>Permanently removes quarantine copies older than thirty days after revalidating every replacement.</summary>
    /// <param name="cancellationToken">A token that stops before acquiring later items.</param>
    /// <param name="progress">Optional progress across inspected manifest items.</param>
    /// <returns>The number of quarantine copies permanently removed.</returns>
    internal async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken, IProgress<double>? progress = null)
    {
        progress?.Report(0);
        var now = timeProvider.GetUtcNow();
        var threshold = now.AddDays(-30);
        var purged = 0;
        // A damaged manifest keeps its own copies, since nothing can prove them, but does not block the others' expiry.
        var manifests = await manifestStore.LoadReadableAsync(
            (path, exception) => logger.LogWarning(exception, "[AssSubsetter] Quarantine expiry skipped an unreadable manifest. Path: {ManifestPath}.", path),
            cancellationToken).ConfigureAwait(false);
        var total = manifests.Sum(manifest => (long)manifest.Items.Count);
        long inspected = 0;
        long eligible = 0;
        var blocked = new Dictionary<string, int>(StringComparer.Ordinal);
        var replacementEvidence = new QuarantineEvidenceCache(fileSystem);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[AssSubsetter] Quarantine expiry started. Manifests: {ManifestCount}; Items: {ItemCount}; ThresholdUtc: {ThresholdUtc}.", manifests.Count, total, threshold);
        }

        foreach (var manifest in manifests)
        {
            try
            {
                manifest.ValidateCurrentFormat();
            }
            catch (InvalidDataException exception)
            {
                logger.LogWarning(exception, "[AssSubsetter] Quarantine expiry skipped an unsupported manifest. BatchId: {BatchId}.", manifest.BatchId);
                inspected += manifest.Items.Count;
                progress?.Report(inspected * 100d / Math.Max(1, total));
                blocked["manifest-unreadable"] = blocked.GetValueOrDefault("manifest-unreadable") + manifest.Items.Count;
                continue;
            }

            var batch = await repository.GetMaintenanceBatchAsync(manifest.BatchId, cancellationToken).ConfigureAwait(false);
            if (batch is null)
            {
                inspected += manifest.Items.Count;
                progress?.Report(inspected * 100d / Math.Max(1, total));
                blocked["maintenance-batch-missing"] = blocked.GetValueOrDefault("maintenance-batch-missing") + manifest.Items.Count;
                continue;
            }

            await store.ReplayManifestAsync(batch, manifest, cancellationToken).ConfigureAwait(false);
            var session = new QuarantineBatchSession(store, batch, manifest);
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
                var lease = await coordinator.AcquireAsync(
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

                await session.SaveAsync(index, result).ConfigureAwait(false);
            }
        }

        foreach ((var reason, var count) in blocked)
        {
            logger.LogWarning("[AssSubsetter] Quarantine expiry blocked. Reason: {Reason}; Items: {ItemCount}.", reason, count);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[AssSubsetter] Quarantine expiry completed. Inspected: {Inspected}; Eligible: {Eligible}; Purged: {Purged}; Blocked: {Blocked}.", inspected, eligible, purged, blocked.Values.Sum());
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
    private async Task<QuarantineManifestItem> PurgeItemAsync(long batchId, QuarantineManifestItem item, QuarantineEvidenceCache replacementEvidence, CancellationToken cancellationToken)
    {
        if (!files.PurgePathsSafe(batchId, item))
        {
            return item with { Error = "Expiry was blocked because current directory or path safety no longer authorizes deletion." };
        }

        if (!fileSystem.FileExists(item.QuarantinePath) && fileSystem.DirectoryExists(Path.GetDirectoryName(item.QuarantinePath)!))
        {
            // An earlier expiry deleted the copy but stopped before it could record that.
            return item with { Status = QuarantineItemStatus.Purged, Error = null };
        }

        if (!QuarantineItemFiles.FaceProofsValid(item) || !await files.ReplacementsMatchAsync(item, replacementEvidence, cancellationToken).ConfigureAwait(false))
        {
            // Never delete a copy whose replacement is gone; restore still accepts it.
            return item with
            {
                Status = QuarantineItemStatus.ReplacementMissing,
                Error = "Expiry was blocked because a retained replacement is missing or changed."
            };
        }

        if (!await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            return item with
            {
                Status = QuarantineItemStatus.FailedVerification,
                Error = "Expiry was blocked because the quarantine copy failed verification."
            };
        }

        if (!files.PurgePathsSafe(batchId, item))
        {
            return item with { Error = "Expiry was blocked because current directory or path safety changed during verification." };
        }

        await fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        return item with { Status = QuarantineItemStatus.Purged, Error = null };
    }
}
