using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Returns one quarantined font to the library, and settles a restore that failed or was interrupted.</summary>
/// <param name="files">Checks files against their items.</param>
/// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
/// <param name="coordinator">Leases font paths, and hides a moved font from lookups.</param>
/// <param name="timeProvider">The UTC clock.</param>
/// <param name="policy">Creates the current directory policy.</param>
internal sealed class QuarantineItemRestorer(
    QuarantineItemFiles files,
    IQuarantineFileSystem fileSystem,
    FontMaintenanceCoordinator coordinator,
    TimeProvider timeProvider,
    Func<FontDirectoryPolicyResolver> policy)
{
    internal static string RestoreTarget(QuarantineManifestItem item) => item.RestoredPath ?? item.SourcePath;

    /// <summary>Chooses where a restore writes the font: the original path, or else the first free "(restored)" name beside it.</summary>
    /// <param name="item">The item to restore.</param>
    /// <returns>The free path, or <see langword="null"/> when every candidate name is taken.</returns>
    internal string? FindRestoreTarget(QuarantineManifestItem item)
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

    /// <summary>Restores one item whose paths are leased, after proving its quarantine copy.</summary>
    /// <param name="batchId">The quarantine batch.</param>
    /// <param name="item">The item, in any state from which a restore may be requested.</param>
    /// <param name="target">The free path chosen before the lease: the original path, or a new name beside it.</param>
    /// <param name="persistRestoringAsync">Durably records the restore intent before any file moves.</param>
    /// <param name="cancellationToken">Cancels verification or the move.</param>
    /// <returns>The item's next state, or the same item when there is nothing to restore.</returns>
    internal async Task<QuarantineManifestItem> RestoreItemAsync(
        long batchId,
        QuarantineManifestItem item,
        string target,
        Func<QuarantineManifestItem, Task> persistRestoringAsync,
        CancellationToken cancellationToken)
    {
        if (!files.RecoveryPathsSafe(batchId, item))
        {
            return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current directory or path safety no longer authorizes restoration." };
        }

        if (!await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            // Without a verified copy there is nothing to restore. A missing copy only counts as a failure for an item
            // that claims to hold one.
            return fileSystem.FileExists(item.QuarantinePath) || item.Status == QuarantineItemStatus.Quarantined
                ? item with { Status = QuarantineItemStatus.FailedVerification, Error = "The quarantine copy failed size or SHA-256 verification." }
                : item;
        }

        if (fileSystem.FileExists(item.SourcePath)
            && await files.MatchesAsync(item.SourcePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            // The same font is still at its original path, for example because removing it failed; the verified copy is
            // a duplicate of it.
            await fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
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

        var restoreStagingPath = QuarantineItemFiles.RestoreStagingPath(batchId, item);
        if (!fileSystem.IsSameVolume(item.QuarantinePath, target) && fileSystem.FileExists(restoreStagingPath))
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

    /// <summary>
    ///     Settles an item whose restore failed with a file error, preferring to undo it: a font that already reached its
    ///     target is kept and finished as recovery would, and otherwise the restore's own staging copy is removed while the
    ///     verified quarantine copy remains, and the item fails with the cause.
    /// </summary>
    /// <param name="batchId">The quarantine batch.</param>
    /// <param name="item">The item's last persisted state, with its paths still leased.</param>
    /// <param name="exception">The file error that stopped the restore.</param>
    /// <returns>The item's next state. It stays restoring, for recovery to settle, when nothing can be proven or undone now.</returns>
    internal async Task<QuarantineManifestItem> SettleFailedRestoreAsync(long batchId, QuarantineManifestItem item, Exception exception)
    {
        var failed = item with { Status = QuarantineItemStatus.FailedIo, RestoredPath = null, Error = QuarantineFailure.Describe(exception, restore: true) };
        if (item.Status != QuarantineItemStatus.Restoring)
        {
            // Nothing moves before the restore intent is recorded.
            return failed;
        }

        try
        {
            if (await files.MatchesAsync(RestoreTarget(item), item.Size, item.Sha256, null, CancellationToken.None).ConfigureAwait(false))
            {
                return await ReconcileRestoreItemAsync(batchId, item, CancellationToken.None).ConfigureAwait(false);
            }

            if (!await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, CancellationToken.None).ConfigureAwait(false))
            {
                // The restore staging copy may be the only verified copy left; recovery finishes the restore from it.
                return item with { Error = failed.Error };
            }

            var stagingPath = QuarantineItemFiles.RestoreStagingPath(batchId, item);
            if (fileSystem.FileExists(stagingPath))
            {
                if (!files.RecoveryPathsSafe(batchId, item))
                {
                    return item with { Error = failed.Error };
                }

                await fileSystem.DeleteOwnedCopyAsync(stagingPath, CancellationToken.None).ConfigureAwait(false);
            }

            return failed;
        }
        catch (Exception settleException) when (settleException is IOException or UnauthorizedAccessException)
        {
            // The recorded intent stays for recovery, which settles it at the next start or analysis.
            return item with { Error = failed.Error };
        }
    }

    internal async Task<QuarantineManifestItem> ReconcileRestoreItemAsync(
        long batchId,
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
    {
        var stagingPath = QuarantineItemFiles.RestoreStagingPath(batchId, item);
        var target = RestoreTarget(item);
        var sourceExists = fileSystem.FileExists(target);
        var sourceValid = await files.MatchesAsync(target, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var quarantineExists = fileSystem.FileExists(item.QuarantinePath);
        var quarantineValid = await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        var stagingExists = fileSystem.FileExists(stagingPath);
        var stagingValid = await files.MatchesAsync(stagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false);
        if (sourceExists && !sourceValid)
        {
            // The restore's own staging copy is redundant while the verified quarantine copy remains; left behind, it would
            // make a later cross-volume restore find its staging path occupied.
            if (stagingExists && quarantineValid && files.RecoveryPathsSafe(batchId, item))
            {
                await fileSystem.DeleteOwnedCopyAsync(stagingPath, cancellationToken).ConfigureAwait(false);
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
                if (!files.RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            }

            if (stagingExists)
            {
                if (!stagingValid)
                {
                    return item with { Status = QuarantineItemStatus.FailedVerification, Error = "Restore completed, but its staging path contains unverified data." };
                }

                if (!files.RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await fileSystem.DeleteOwnedCopyAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return Restored(item);
        }

        if (stagingValid)
        {
            if (!files.RecoveryPathsSafe(batchId, item))
            {
                return item;
            }

            await fileSystem.MoveForRestoreAsync(stagingPath, target, cancellationToken).ConfigureAwait(false);
            if (quarantineExists && !quarantineValid)
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The source was restored, but the quarantine path contains unverified data." };
            }

            if (quarantineValid)
            {
                if (!files.RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            }

            return Restored(item);
        }

        if (quarantineValid)
        {
            if (stagingExists)
            {
                if (!files.RecoveryPathsSafe(batchId, item))
                {
                    return item;
                }

                await fileSystem.DeleteOwnedCopyAsync(stagingPath, cancellationToken).ConfigureAwait(false);
            }

            return item with { Status = QuarantineItemStatus.Quarantined, Error = "Interrupted restore staging was rolled back." };
        }

        return item with { Status = QuarantineItemStatus.FailedVerification, Error = "No verified restore source remains." };
    }

    private async Task<bool> RestoreFileAsync(
        long batchId,
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
    {
        if (!files.RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        var target = RestoreTarget(item);
        if (fileSystem.IsSameVolume(item.QuarantinePath, target))
        {
            await fileSystem.MoveForRestoreAsync(item.QuarantinePath, target, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var stagingPath = QuarantineItemFiles.RestoreStagingPath(batchId, item);
        await fileSystem.CopyAsync(item.QuarantinePath, stagingPath, cancellationToken).ConfigureAwait(false);
        if (!await files.MatchesAsync(stagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
        {
            await fileSystem.DeleteOwnedCopyAsync(stagingPath, CancellationToken.None).ConfigureAwait(false);
            throw new IOException("The restore staging copy failed verification.");
        }

        if (!files.RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await fileSystem.MoveForRestoreAsync(stagingPath, target, cancellationToken).ConfigureAwait(false);
        if (!files.RecoveryPathsSafe(batchId, item))
        {
            return false;
        }

        await fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private bool IsOccupied(string path) => fileSystem.FileExists(path) || fileSystem.DirectoryExists(path);

    /// <summary>Recreates a missing original folder, but only inside a configured font folder that is itself present.</summary>
    private async Task<bool> EnsureRestoreDirectoryAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(item.SourcePath)!;
        if (fileSystem.DirectoryExists(directory))
        {
            return true;
        }

        // An absent configured folder usually means an unmounted drive or share; creating it would write to the wrong disk.
        var root = policy().GetOwningCustomRoot(item.SourcePath);
        if (root is null || !FontPathComparison.IsWithin(directory, root) || !fileSystem.DirectoryExists(root))
        {
            return false;
        }

        await fileSystem.CreateDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        return fileSystem.IsPhysicalPath(item.SourcePath);
    }

    private QuarantineManifestItem Restored(QuarantineManifestItem item)
    {
        if (item.RestoredPath is null)
        {
            coordinator.SetPathAvailable(item.SourcePath, true);
        }

        // Restored beside the original path, the font is new to the catalog until the next inventory refresh, while the
        // original path keeps its fence: the runtime snapshot still describes the quarantined font there.
        return item with
        {
            Status = QuarantineItemStatus.Restored,
            RestoredUtc = timeProvider.GetUtcNow(),
            Error = item.RestoredPath is null
                ? null
                : "Restored as '" + Path.GetFileName(item.RestoredPath) + "' because a different file occupies the original path."
        };
    }
}
