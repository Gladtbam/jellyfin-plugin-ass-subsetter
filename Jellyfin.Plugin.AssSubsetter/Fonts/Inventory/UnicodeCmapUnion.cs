using System;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Gives a Face whose Unicode cmap subtables map different characters a single one that maps them all.</summary>
/// <remarks>
/// libass draws a font through one subtable, the Windows Unicode one when there is any. Songti, Yuanti and other macOS
/// fonts map thousands of characters only in a platform 0 subtable beside it: Skia and the Face's coverage find them, and
/// hb-subset keeps every subtable as it was, so a client would draw nothing for them. Glyph IDs and every other table stay
/// as they are.
/// </remarks>
internal static class UnicodeCmapUnion
{
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    /// <summary>Builds the cmap that maps every character of a Face's coverage through one Windows Unicode subtable.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The cmap table, or <see langword="null"/> when libass finds them all in the Face's own cmap.</returns>
    internal static byte[]? UnitedCmap(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        if (!face.Tables.TryGetValue(_cmapTag, out var table))
        {
            return null;
        }

        var cmap = table.Data.Span;
        try
        {
            if (!CmapReader.SpreadsOverSubtables(cmap))
            {
                return null;
            }

            // A character two subtables map to different glyphs is in no coverage, but libass has always drawn it through
            // its own subtable, so it keeps that glyph.
            var mappings = CmapReader.Read(cmap, inventoryOnly: false).Mappings.ToDictionary();
            foreach (var (scalar, glyph) in CmapReader.DrawnMappings(cmap))
            {
                mappings[scalar] = glyph;
            }

            return CmapWriter.WindowsUnicode(mappings, CmapReader.VariationSubtable(cmap));
        }
        catch (InvalidDataException)
        {
            // Such a Face has no coverage either, so no subtitle asks for its characters.
            return null;
        }
    }
}
