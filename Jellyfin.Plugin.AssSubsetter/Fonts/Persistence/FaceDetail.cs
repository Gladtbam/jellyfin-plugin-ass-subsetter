using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Decoded Face details, shared by every Face read with the same content.</summary>
/// <param name="Names">The lookup names.</param>
/// <param name="Axes">The variation axes in fvar order.</param>
/// <param name="Instances">The named instances in fvar order.</param>
/// <param name="NameRecords">The name records.</param>
/// <param name="Coverage">The ordinary Unicode coverage, empty when it was not read.</param>
internal sealed record FaceDetail(
    IReadOnlyList<string> Names,
    IReadOnlyList<FontVariationAxis> Axes,
    IReadOnlyList<FontNamedInstance> Instances,
    IReadOnlyList<OpenTypeNameRecord> NameRecords,
    IReadOnlyList<UnicodeRange> Coverage)
{
    /// <summary>Gets the details of a Face that has none stored.</summary>
    internal static FaceDetail Empty { get; } = new([], [], [], [], []);
}
