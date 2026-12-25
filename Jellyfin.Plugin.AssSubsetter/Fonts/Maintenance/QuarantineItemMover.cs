using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Moves one duplicate font into quarantine, and settles a move that failed.</summary>
/// <param name="files">Checks files against their items.</param>
/// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
/// <param name="coordinator">Leases font paths, and hides a moved font from lookups.</param>
/// <param name="timeProvider">The UTC clock.</param>
internal sealed class QuarantineItemMover(QuarantineItemFiles files, IQuarantineFileSystem fileSystem, FontMaintenanceCoordinator coordinator, TimeProvider timeProvider)
{
    internal async Task<QuarantineManifestItem> QuarantineItemAsync(
        long batchId,
        QuarantineManifestItem item,
        Func<QuarantineManifestItem, Task> persistIntermediateAsync,
        CancellationToken cancellationToken)
    {
        var quarantineDestinationExisted = fileSystem.FileExists(item.QuarantinePath);
        var sourceMarkedUnavailable = false;
        IAsyncDisposable? lease = null;
        try
        {
            // Replacements are only verified, so subtitle generation can keep reading them meanwhile.
            lease = await coordinator.AcquireAsync(
                [item.SourcePath, item.StagingPath, item.QuarantinePath],
                item.Replacements.Select(replacement => replacement.Path),
                cancellationToken).ConfigureAwait(false);
            // Content is hashed once under the lease; later checks under the same lease compare metadata only,
            // except before deleting a cross-volume source, which is the one step that cannot be undone.
            switch (await files.CheckSourceAsync(batchId, item, hashContent: true, cancellationToken).ConfigureAwait(false))
            {
                case QuarantineSourceState.Unsafe:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current directory or physical path safety no longer authorizes quarantine." };
                case QuarantineSourceState.Changed:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Source evidence changed after analysis." };
            }

            if (!QuarantineItemFiles.FaceProofsValid(item))
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The manifest does not prove a direct replacement for every source Face." };
            }

            if (!await files.ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.ReplacementMissing, Error = "A retained replacement is missing or changed." };
            }

            if (fileSystem.IsSameVolume(item.SourcePath, item.QuarantinePath))
            {
                if (!await files.SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
                {
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before quarantine movement." };
                }

                if (quarantineDestinationExisted)
                {
                    return item with { Status = QuarantineItemStatus.DestinationOccupied, Error = "The generated quarantine destination is already occupied." };
                }

                coordinator.SetPathAvailable(item.SourcePath, false);
                sourceMarkedUnavailable = true;
                await fileSystem.MoveAsync(item.SourcePath, item.QuarantinePath, cancellationToken).ConfigureAwait(false);
                return Quarantined(item);
            }

            if (!await files.SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before quarantine staging." };
            }

            await fileSystem.CopyAsync(item.SourcePath, item.StagingPath, cancellationToken).ConfigureAwait(false);
            if (!await files.MatchesAsync(item.StagingPath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
            {
                await fileSystem.DeleteOwnedCopyAsync(item.StagingPath, CancellationToken.None).ConfigureAwait(false);
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The staging copy failed size or SHA-256 verification." };
            }

            item = item with { Status = QuarantineItemStatus.Staged, Error = null };
            await persistIntermediateAsync(item).ConfigureAwait(false);
            if (!await files.SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before quarantine promotion." };
            }

            await fileSystem.MoveAsync(item.StagingPath, item.QuarantinePath, cancellationToken).ConfigureAwait(false);
            if (!await files.MatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.FailedVerification, Error = "The promoted quarantine copy failed size or SHA-256 verification." };
            }

            item = item with { Status = QuarantineItemStatus.Promoted, Error = null };
            await persistIntermediateAsync(item).ConfigureAwait(false);
            switch (await files.CheckSourceAsync(batchId, item, hashContent: true, cancellationToken).ConfigureAwait(false))
            {
                case QuarantineSourceState.Unsafe:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before source deletion." };
                case QuarantineSourceState.Changed:
                    return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Source evidence changed during cross-volume quarantine." };
            }

            if (!await files.ReplacementsMatchAsync(item, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.ReplacementMissing, Error = "A retained replacement changed during cross-volume quarantine." };
            }

            if (!await files.SourceSafetyMatchesAsync(batchId, item, hashContent: false, cancellationToken).ConfigureAwait(false))
            {
                return item with { Status = QuarantineItemStatus.EvidenceDrift, Error = "Current path safety changed before source deletion." };
            }

            coordinator.SetPathAvailable(item.SourcePath, false);
            sourceMarkedUnavailable = true;
            await fileSystem.DeleteAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            return Quarantined(item);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (sourceMarkedUnavailable
                && await files.SourceSafetyMatchesAsync(batchId, item, CancellationToken.None).ConfigureAwait(false))
            {
                coordinator.SetPathAvailable(item.SourcePath, true);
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

    /// <summary>Deletes the source of a promoted item whose final quarantine copy verified.</summary>
    /// <param name="item">The promoted item.</param>
    /// <param name="cancellationToken">Cancels the deletion.</param>
    /// <returns>The quarantined item, or its stabilized state when the source could not be deleted.</returns>
    internal async Task<QuarantineManifestItem> DeleteRecoveredSourceAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        coordinator.SetPathAvailable(item.SourcePath, false);
        try
        {
            await fileSystem.DeleteAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            return Quarantined(item);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A locked source, or one on a read-only mount, keeps its item recoverable instead of failing recovery.
            return await StabilizeIoFailureAsync(item, exception, true).ConfigureAwait(false);
        }
    }

    internal QuarantineManifestItem Quarantined(QuarantineManifestItem item)
    {
        var quarantinedUtc = item.QuarantinedUtc ?? timeProvider.GetUtcNow();
        return item with
        {
            Status = QuarantineItemStatus.Quarantined,
            QuarantinedUtc = quarantinedUtc,
            ExpiresUtc = item.ExpiresUtc ?? quarantinedUtc.AddDays(30),
            Error = null
        };
    }

    private async Task<QuarantineManifestItem> StabilizeIoFailureAsync(
        QuarantineManifestItem item,
        Exception exception,
        bool mayRemoveFinalCopy)
    {
        // A locked source may not even be readable; checks that cannot read a file treat it as unproven.
        var sourceValid = await files.TryMatchesAsync(item.SourcePath, item.Size, item.Sha256, item.ModifiedUtc).ConfigureAwait(false);
        var sourceInPlace = sourceValid || await files.OriginalStillInPlaceAsync(item, CancellationToken.None).ConfigureAwait(false);
        if (!sourceInPlace && !fileSystem.FileExists(item.SourcePath)
            && await files.TryMatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null).ConfigureAwait(false))
        {
            return Quarantined(item);
        }

        var cleanupErrors = new List<string>();
        if (sourceValid)
        {
            if (mayRemoveFinalCopy
                && await files.TryMatchesAsync(item.QuarantinePath, item.Size, item.Sha256, null).ConfigureAwait(false))
            {
                try
                {
                    await fileSystem.DeleteOwnedCopyAsync(item.QuarantinePath, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    cleanupErrors.Add("The generated quarantine copy could not be removed: " + cleanupException.Message);
                }
            }

            if (fileSystem.FileExists(item.StagingPath))
            {
                try
                {
                    await fileSystem.DeleteOwnedCopyAsync(item.StagingPath, CancellationToken.None).ConfigureAwait(false);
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
            coordinator.SetPathAvailable(item.SourcePath, true);
        }

        var error = QuarantineFailure.Describe(exception);
        if (cleanupErrors.Count > 0)
        {
            error += " " + string.Join(" ", cleanupErrors);
        }

        return item with { Status = QuarantineItemStatus.FailedIo, Error = error };
    }
}
