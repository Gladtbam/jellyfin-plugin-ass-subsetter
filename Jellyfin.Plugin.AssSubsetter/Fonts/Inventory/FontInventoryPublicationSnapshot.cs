using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

internal sealed record FontInventoryPublicationSnapshot(long GenerationId, FontAnalysisInputSnapshot Input, IReadOnlyList<FontInventoryPublicationSnapshot.FileEvidence> Files)
{
    internal static FontInventoryPublicationSnapshot Capture(
        long generationId, FontAnalysisInputSnapshot input, IReadOnlyList<FontFileRecord> files, IReadOnlyCollection<string>? carriedForwardPaths = null)
    {
        var carried = carriedForwardPaths?.ToHashSet(FontPathComparison.Comparer);
        FileEvidence[] evidence = [.. files.Select(file => FileEvidence.Capture(file) with { IsCarriedForward = carried?.Contains(file.Path) == true })];
        return new(generationId, input, evidence);
    }

    internal readonly record struct FileEvidence(
        string Path,
        string PhysicalIdentity,
        FontLinkKind LinkKind,
        FontDirectoryPolicy Policy,
        IReadOnlyList<string> Aliases,
        long Size,
        DateTimeOffset ModifiedUtc,
        ReadOnlyMemory<byte> Sha256)
    {
        /// <summary>Gets a value indicating whether the record was kept from the published inventory because its folder could not be read.</summary>
        internal bool IsCarriedForward { get; init; }

        internal static FileEvidence Capture(FontFileRecord file) => new(
            file.Path,
            file.PhysicalIdentity,
            file.LinkKind,
            file.DirectoryPolicy,
            [.. file.PathAliases],
            file.Size,
            file.ModifiedUtc,
            file.Sha256.ToArray());
    }
}
