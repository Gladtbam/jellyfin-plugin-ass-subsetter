using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>What GSUB and GPOS may reference from a validated GDEF table.</summary>
/// <param name="Present">Whether a valid GDEF table exists.</param>
/// <param name="HasGlyphClasses">Whether GDEF declares glyph classes.</param>
/// <param name="MarkGlyphSetCount">The number of mark glyph sets a lookup may filter with.</param>
/// <param name="VariationItemCounts">The item count of each ItemVariationData, or <see langword="null"/> without a store.</param>
internal sealed record OpenTypeGlyphDefinitionSummary(
    bool Present,
    bool HasGlyphClasses,
    int MarkGlyphSetCount,
    IReadOnlyList<int>? VariationItemCounts)
{
    /// <summary>Gets the summary used when a face has no GDEF table.</summary>
    internal static OpenTypeGlyphDefinitionSummary Absent { get; } = new(false, false, 0, null);

    /// <summary>Gets the summary of a GDEF table whose validation ran out of work: it refuses no reference to it.</summary>
    internal static OpenTypeGlyphDefinitionSummary Unverified { get; } = new(true, false, ushort.MaxValue + 1, null);
}
