using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// The standalone copy of a Face that its subsets are made from, and the analysis checks, when hb-subset would not read
/// the Face itself as libass does or would refuse it.
/// </summary>
/// <param name="Data">The copy's SFNT bytes.</param>
/// <param name="KeepsHinting">
/// Whether subsets keep the hinting programs: a Face drawn through a legacy cmap was made for GDI, which always runs
/// them, and some assemble their strokes there.
/// </param>
internal sealed record SubsetSource(byte[] Data, bool KeepsHinting)
{
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    /// <summary>
    /// Builds the copy of a Face, with a Unicode cmap in place of a legacy one (<see cref="LegacyCmap"/>), else one
    /// subtable in place of several that map different characters (<see cref="UnicodeCmapUnion"/>), else a cmap whose
    /// format 4 subtables declare the length they use (<see cref="Format4Length"/>), and a version 3.0 post table in place
    /// of one HarfBuzz cannot read (<see cref="PostTable"/>). Every other table stays as it is.
    /// </summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The copy, or <see langword="null"/> when hb-subset reads the Face itself, or the Face cannot stand alone.</returns>
    internal static SubsetSource? For(OpenTypeFace face)
    {
        var replacements = Replacements(face, out var keepsHinting);
        return replacements.Count > 0 && StandaloneFace.Copy(face, replacements) is { } copy ? new SubsetSource(copy, keepsHinting) : null;
    }

    /// <summary>Builds the tables that take the place of a Face's own in the copy.</summary>
    /// <param name="face">The bounds-checked Face table directory, of which only cmap and post are read.</param>
    /// <param name="keepsHinting">Whether subsets keep the hinting programs, because the Face is drawn through a legacy cmap.</param>
    /// <returns>The tables by tag; empty when hb-subset reads the Face itself.</returns>
    internal static IReadOnlyDictionary<uint, byte[]> Replacements(OpenTypeFace face, out bool keepsHinting)
    {
        ArgumentNullException.ThrowIfNull(face);
        var replacements = new Dictionary<uint, byte[]>();
        var legacy = LegacyCmap.UnicodeCmap(face);
        keepsHinting = legacy is not null;
        if ((legacy ?? UnicodeCmapUnion.UnitedCmap(face) ?? Format4Length.LengthenedCmap(face)) is { } cmap)
        {
            replacements[_cmapTag] = cmap;
        }

        if (PostTable.Replacement(face) is { } post)
        {
            replacements[PostTable.Tag] = post;
        }

        return replacements;
    }

    /// <summary>Builds the copy of one Face of a font file.</summary>
    /// <param name="font">The whole font file.</param>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <returns>The copy, or <see langword="null"/> when the Face needs none, cannot stand alone or cannot be parsed.</returns>
    internal static SubsetSource? For(byte[] font, int faceIndex) => OpenTypeFontReader.FindFace(font, faceIndex) is { } face ? For(face) : null;
}
