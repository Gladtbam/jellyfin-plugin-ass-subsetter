namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// One variable-font axis extracted from the OpenType <c>fvar</c> table.
/// </summary>
/// <param name="Tag">The four-character axis tag.</param>
/// <param name="MinimumValue">The minimum axis coordinate.</param>
/// <param name="DefaultValue">The default axis coordinate.</param>
/// <param name="MaximumValue">The maximum axis coordinate.</param>
/// <param name="Flags">The OpenType axis flags.</param>
/// <param name="NameId">The name-table identifier for the axis label.</param>
public sealed record FontVariationAxis(
    uint Tag,
    float MinimumValue,
    float DefaultValue,
    float MaximumValue,
    ushort Flags,
    ushort NameId)
{
    /// <summary>
    /// Whether a wght axis with this range is on the OpenType weight scale, where a coordinate is a weight class.
    /// Some fonts, such as Apple's Skia with 0.48 to 3.2, use their own scale, on which a requested weight means
    /// nothing; such an axis is left at its default rather than pinned by weight.
    /// </summary>
    /// <param name="minimum">The axis minimum.</param>
    /// <param name="maximum">The axis maximum.</param>
    /// <returns>Whether the range lies within 1 to 1000.</returns>
    internal static bool IsOpenTypeWeightRange(float minimum, float maximum) => minimum >= 1 && maximum <= 1000;
}
