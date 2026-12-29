using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// One Face of a <see cref="SubsetFontFile"/> as hb-subset reads it, with the tables of <see cref="SubsetSource"/> in
/// place of its own. An outline is zero until <see cref="ReadGlyphs"/> reads it.
/// </summary>
/// <param name="image">The font file.</param>
/// <param name="faceIndex">The Face's index in the file.</param>
/// <param name="outlines">Where the outlines are, or <see langword="null"/> when all of them were read.</param>
/// <param name="mapsThroughLegacyCmap">Whether the Face maps characters only through a legacy cmap, as renderers read it.</param>
internal sealed class SubsetFontFace(FontFileImage image, int faceIndex, GlyphOutlines? outlines, bool mapsThroughLegacyCmap)
{
    /// <summary>Gets the font file. Getting another Face of it can replace this memory.</summary>
    internal ReadOnlyMemory<byte> Data => image.Data;

    /// <summary>Gets the Face's index in the file.</summary>
    internal int FaceIndex => faceIndex;

    /// <summary>
    /// Gets a value indicating whether the Face maps characters only through a legacy cmap, and so keeps its hinting
    /// programs (<see cref="SubsetSource.KeepsHinting"/>).
    /// </summary>
    internal bool MapsThroughLegacyCmap => mapsThroughLegacyCmap;

    /// <summary>Reads the outlines of glyphs that are not in memory yet.</summary>
    /// <param name="glyphs">The glyph IDs.</param>
    /// <returns>Whether any had to be read, so that what was worked out from the outlines before may be incomplete.</returns>
    /// <exception cref="System.IO.IOException">The file cannot be read.</exception>
    internal bool ReadGlyphs(IReadOnlyCollection<uint> glyphs)
    {
        if (outlines is null)
        {
            return false;
        }

        var data = image.Data;
        return image.Read(glyphs.Select(glyph => outlines.Range(data.Span, glyph)));
    }
}
