using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>Per-subset choices that depend on the request rather than on the font.</summary>
/// <param name="AxisLocations">
///     User-space axis locations that pin a variable font to one static instance, in fvar axis order; empty keeps the
///     font as it is. libass draws only the default instance of an embedded variable font.
/// </param>
/// <param name="KeepLegacyKerning">Whether the subtitle enables kerning, so a legacy kern table is worth keeping.</param>
internal sealed record HarfBuzzSubsetOptions(IReadOnlyList<KeyValuePair<uint, float>> AxisLocations, bool KeepLegacyKerning)
{
    /// <summary>
    ///     Gets a value indicating whether the Face's hinting programs are kept. libass draws unhinted, so they are
    ///     dropped, except from the fonts FreeType runs them for anyway because they assemble the glyphs.
    /// </summary>
    public bool KeepHinting { get; init; }

    /// <summary>Gets options that keep the font's own instance and drop legacy kerning.</summary>
    public static HarfBuzzSubsetOptions Default { get; } = new([], false);

    /// <summary>
    /// Gets the style of the named instance <see cref="AxisLocations"/> pins, which the subset then declares in its
    /// OS/2 table; <see langword="null"/> keeps what HarfBuzz writes.
    /// </summary>
    public HarfBuzzInstanceStyle? InstanceStyle { get; init; }
}
