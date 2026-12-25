using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Checks the files of a quarantine item against what its manifest recorded.</summary>
/// <param name="fileSystem">The no-overwrite filesystem adapter.</param>
/// <param name="policy">Creates the current directory policy.</param>
internal sealed class QuarantineItemFiles(IQuarantineFileSystem fileSystem, Func<FontDirectoryPolicyResolver> policy)
{
    internal static bool FaceProofsValid(QuarantineManifestItem item)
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

    internal static IEnumerable<string> RecoveryPaths(long batchId, QuarantineManifestItem item)
        => item.Replacements.Select(replacement => replacement.Path)
            .Append(item.SourcePath)
            .Append(item.StagingPath)
            .Append(item.QuarantinePath)
            .Append(RestoreStagingPath(batchId, item))
            .Concat(item.RestoredPath is null ? [] : [item.RestoredPath]);

    internal static string RestoreStagingPath(long batchId, QuarantineManifestItem item)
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

    internal bool RecoveryPathsSafe(long batchId, QuarantineManifestItem item)
    {
        var current = policy().GetPolicy(item.SourcePath);
        if ((current & FontDirectoryPolicy.Custom) == 0 || (current & FontDirectoryPolicy.Protected) != 0)
        {
            return false;
        }

        return RecoveryPaths(batchId, item).All(fileSystem.IsPhysicalPath);
    }

    internal bool PurgePathsSafe(long batchId, QuarantineManifestItem item)
        => RecoveryPathsSafe(batchId, item)
            && (policy().GetPolicy(item.QuarantinePath) & FontDirectoryPolicy.Protected) == 0;

    internal async Task<bool> MatchesAsync(
        string path,
        long size,
        ReadOnlyMemory<byte> sha256,
        DateTimeOffset? modifiedUtc,
        CancellationToken cancellationToken)
    {
        var current = await fileSystem.ReadEvidenceAsync(path, cancellationToken).ConfigureAwait(false);
        return current is not null
            && current.Size == size
            && (!modifiedUtc.HasValue || current.ModifiedUtc == modifiedUtc.Value)
            && current.Sha256.Span.SequenceEqual(sha256.Span);
    }

    internal async Task<bool> TryMatchesAsync(string path, long size, ReadOnlyMemory<byte> sha256, DateTimeOffset? modifiedUtc)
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

    internal Task<bool> SourceSafetyMatchesAsync(long batchId, QuarantineManifestItem item, CancellationToken cancellationToken)
        => SourceSafetyMatchesAsync(batchId, item, hashContent: true, cancellationToken);

    internal async Task<bool> SourceSafetyMatchesAsync(long batchId, QuarantineManifestItem item, bool hashContent, CancellationToken cancellationToken)
        => await CheckSourceAsync(batchId, item, hashContent, cancellationToken).ConfigureAwait(false) == QuarantineSourceState.Unchanged;

    // Without hashContent, a source rewritten in place to the same length and modification time reads as unchanged.
    internal async Task<QuarantineSourceState> CheckSourceAsync(long batchId, QuarantineManifestItem item, bool hashContent, CancellationToken cancellationToken)
    {
        if (!RecoveryPathsSafe(batchId, item))
        {
            return QuarantineSourceState.Unsafe;
        }

        try
        {
            var current = hashContent
                ? await fileSystem.ReadEvidenceAsync(item.SourcePath, cancellationToken).ConfigureAwait(false)
                : await fileSystem.ReadMetadataAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
            if (current is null
                || current.LinkCount != 1
                || !PhysicalFileIdentity.IsSameFile(item.SourcePhysicalIdentity, current.PhysicalIdentity)
                || !RecoveryPathsSafe(batchId, item))
            {
                return QuarantineSourceState.Unsafe;
            }

            return current.Size == item.Size
                && current.ModifiedUtc == item.ModifiedUtc
                && (!hashContent || current.Sha256.Span.SequenceEqual(item.Sha256.Span))
                    ? QuarantineSourceState.Unchanged
                    : QuarantineSourceState.Changed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return QuarantineSourceState.Unsafe;
        }
    }

    internal Task<bool> ReplacementsMatchAsync(
        QuarantineManifestItem item,
        CancellationToken cancellationToken)
        => ReplacementsMatchAsync(item, null, cancellationToken);

    internal async Task<bool> ReplacementsMatchAsync(
        QuarantineManifestItem item,
        QuarantineEvidenceCache? cache,
        CancellationToken cancellationToken)
    {
        foreach (var replacement in item.Replacements)
        {
            var current = cache is null
                ? await fileSystem.ReadEvidenceAsync(replacement.Path, cancellationToken).ConfigureAwait(false)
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

    // Checks whether the item's own original file, the one quarantine recorded, still occupies its path.
    internal async Task<bool> OriginalStillInPlaceAsync(QuarantineManifestItem item, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(item.SourcePhysicalIdentity))
        {
            return false;
        }

        try
        {
            var current = await fileSystem.ReadMetadataAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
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
}
