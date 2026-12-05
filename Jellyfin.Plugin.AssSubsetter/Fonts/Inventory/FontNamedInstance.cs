using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// One named instance of a variable Face, described the way fontconfig lists it to libass beside the Face's default
/// instance: a font of the same family with its own full name, PostScript name, weight, width and slant.
/// </summary>
public sealed record FontNamedInstance
{
    /// <summary>The <see cref="Index"/> of the instance a variable Face draws by default, which fvar need not name.</summary>
    public const int DefaultIndex = -1;

    /// <summary>The <see cref="Index"/> of an instance pinned at a requested weight rather than named by the font.</summary>
    public const int WeightIndex = -2;

    /// <summary>Gets the zero-based position of the instance in fvar, or a negative value for an unnamed instance.</summary>
    public required int Index { get; init; }

    /// <summary>Gets the instance's subfamily name, which fontconfig reports as its style.</summary>
    public required string SubfamilyName { get; init; }

    /// <summary>Gets the full name fontconfig synthesizes for the instance: its English family, a space, and its style.</summary>
    public required string FullName { get; init; }

    /// <summary>Gets the PostScript name FreeType gives the instance, when it can build one.</summary>
    public string? PostScriptName { get; init; }

    /// <summary>Gets the instance's coordinate on every axis, in fvar axis order.</summary>
    public required IReadOnlyList<FontAxisLocation> Coordinates { get; init; }

    /// <summary>Gets the OpenType weight fontconfig reports: the Face's weight class scaled by the instance's wght.</summary>
    public int Weight { get; init; }

    /// <summary>Gets the OpenType width class matching the instance's wdth coordinate.</summary>
    public int Width { get; init; }

    /// <summary>Gets a value indicating whether the instance is italic, from its style name or the Face's own slant.</summary>
    public bool IsItalic { get; init; }
}
