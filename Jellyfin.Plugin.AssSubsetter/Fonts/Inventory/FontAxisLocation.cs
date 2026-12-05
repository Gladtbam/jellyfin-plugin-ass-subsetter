namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>A user-space coordinate on one variation axis.</summary>
/// <param name="Tag">The four-character axis tag.</param>
/// <param name="Value">The coordinate in the axis's own units, as fvar stores it.</param>
public readonly record struct FontAxisLocation(uint Tag, float Value);
