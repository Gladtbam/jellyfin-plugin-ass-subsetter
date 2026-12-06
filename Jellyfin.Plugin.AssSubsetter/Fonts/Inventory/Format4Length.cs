using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Lengthens cmap format 4 subtables that look glyph IDs up past the length they declare.</summary>
/// <remarks>
/// Some DynaLab fonts declare a format 4 length four bytes short of their glyph ID array, which leaves the last two
/// characters, such as U+FFE4 and U+FFE5 at the end of a Japanese cmap, past it. FreeType, and so libass, looks glyph IDs
/// up as far as the end of the cmap table, and so does the Face's inspection; HarfBuzz 8.3 only as far as the declared
/// length, so hb-subset would leave out characters the Face's coverage promises. A copy of the Face whose subtables
/// declare the length they use is subset and checked in its place; nothing else in it changes.
/// </remarks>
internal static class Format4Length
{
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    /// <summary>Builds a standalone copy of a Face whose cmap format 4 subtables declare the length they use.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The SFNT bytes, or <see langword="null"/> when no subtable looks a glyph ID up past its length.</returns>
    internal static byte[]? Repair(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        return face.Tables.TryGetValue(_cmapTag, out var cmap) && Lengthen(cmap.Data.Span) is { } lengthened
            ? StandaloneFace.Copy(face, new Dictionary<uint, byte[]> { [_cmapTag] = lengthened })
            : null;
    }

    /// <summary>
    /// Builds a standalone copy of one Face of a font file whose cmap format 4 subtables declare the length they use.
    /// </summary>
    /// <param name="font">The whole font file.</param>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <returns>The SFNT bytes, or <see langword="null"/> when the Face needs no copy or cannot be parsed.</returns>
    internal static byte[]? Repair(byte[] font, int faceIndex) => OpenTypeFontReader.FindFace(font, faceIndex) is { } face ? Repair(face) : null;

    private static byte[]? Lengthen(ReadOnlySpan<byte> cmap)
    {
        if (cmap.Length < 4)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        byte[]? copy = null;
        for (var index = 0; index < count && 4 + ((index + 1) * 8) <= cmap.Length; index++)
        {
            var offset = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(8 + (index * 8), 4));
            if (offset + 16L > cmap.Length || BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)offset, 2)) != 4)
            {
                continue;
            }

            var subtable = cmap[(int)offset..];
            var declared = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(2, 2));
            var reach = Reach(subtable);

            // A glyph ID past the table or past 64 KiB is one the inspection refuses the subtable for.
            if (reach > declared && reach <= Math.Min(subtable.Length, ushort.MaxValue))
            {
                copy ??= cmap.ToArray();
                BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan((int)offset + 2, 2), (ushort)reach);
            }
        }

        return copy;
    }

    /// <summary>
    /// How far into a format 4 subtable its glyph ID lookups reach, for the characters the inspection reads from it, or
    /// 0 when it looks none up or its arrays do not fit in the table.
    /// </summary>
    private static int Reach(ReadOnlySpan<byte> subtable)
    {
        const int EndCodes = 14;
        var segmentCount = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(6, 2)) / 2;
        var startCodes = EndCodes + (segmentCount * 2) + 2;
        var rangeOffsets = startCodes + (segmentCount * 4);
        if (rangeOffsets + (segmentCount * 2) > subtable.Length)
        {
            return 0;
        }

        var reach = 0;
        for (var segment = 0; segment < segmentCount; segment++)
        {
            // The last character a segment looks up is its end, but never U+FFFF, which maps to no glyph.
            var start = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(startCodes + (segment * 2), 2));
            var last = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(EndCodes + (segment * 2), 2)), 0xFFFE);
            var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(subtable.Slice(rangeOffsets + (segment * 2), 2));
            if (rangeOffset != 0 && start <= last)
            {
                reach = Math.Max(reach, rangeOffsets + (segment * 2) + rangeOffset + ((last - start) * 2) + 2);
            }
        }

        return reach;
    }
}
