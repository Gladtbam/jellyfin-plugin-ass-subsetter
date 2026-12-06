using System.Buffers.Binary;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

internal static class CmapTables
{
    // A cmap whose encoding records each point to a format 4 subtable mapping its segments, in the order given, by delta
    // alone: a segment maps its first character to FirstGlyph and each following one to the next glyph.
    internal static byte[] Format4(params ((ushort Platform, ushort Encoding) Record, (ushort Start, ushort End, ushort FirstGlyph)[] Segments)[] subtables)
    {
        var lengths = subtables.Select(subtable => 16 + (8 * (subtable.Segments.Length + 1))).ToArray();
        var cmap = new byte[4 + (8 * subtables.Length) + lengths.Sum()];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), (ushort)subtables.Length);
        var offset = 4 + (8 * subtables.Length);
        for (var index = 0; index < subtables.Length; index++)
        {
            ((var platform, var encoding), var segments) = subtables[index];
            var record = cmap.AsSpan(4 + (8 * index));
            BinaryPrimitives.WriteUInt16BigEndian(record, platform);
            BinaryPrimitives.WriteUInt16BigEndian(record[2..], encoding);
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], (uint)offset);
            var subtable = cmap.AsSpan(offset, lengths[index]);
            var count = segments.Length + 1;
            BinaryPrimitives.WriteUInt16BigEndian(subtable, 4);
            BinaryPrimitives.WriteUInt16BigEndian(subtable[2..], (ushort)lengths[index]);
            BinaryPrimitives.WriteUInt16BigEndian(subtable[6..], (ushort)(count * 2));
            for (var segment = 0; segment < count; segment++)
            {
                // The closing segment maps U+FFFF to glyph 0, as the format requires.
                (var start, var end, var firstGlyph) = segment < segments.Length ? segments[segment] : ((ushort)0xFFFF, (ushort)0xFFFF, (ushort)0);
                BinaryPrimitives.WriteUInt16BigEndian(subtable[(14 + (2 * segment))..], end);
                BinaryPrimitives.WriteUInt16BigEndian(subtable[(16 + (2 * count) + (2 * segment))..], start);
                BinaryPrimitives.WriteUInt16BigEndian(subtable[(16 + (4 * count) + (2 * segment))..], unchecked((ushort)(firstGlyph - start)));
            }

            offset += lengths[index];
        }

        return cmap;
    }

    // A cmap with one record pointing to a format 4 subtable that maps each character, in the order given, through its
    // own segment's entry in the glyph ID array. The array starts padding bytes after the segment arrays and ends the
    // table, and the subtable declares a length shortBy bytes short of it, as some DynaLab fonts do by four.
    internal static byte[] Format4ThroughGlyphArray((ushort Platform, ushort Encoding) record, int shortBy, (ushort Code, ushort Glyph)[] mappings, int padding = 0)
    {
        var count = mappings.Length + 1;
        var rangeOffsets = 16 + (6 * count);
        var glyphIds = rangeOffsets + (2 * count) + padding;
        var length = glyphIds + (2 * mappings.Length);
        var cmap = new byte[12 + length];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4), record.Platform);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6), record.Encoding);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), 12);
        var subtable = cmap.AsSpan(12);
        BinaryPrimitives.WriteUInt16BigEndian(subtable, 4);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[2..], checked((ushort)(length - shortBy)));
        BinaryPrimitives.WriteUInt16BigEndian(subtable[6..], (ushort)(count * 2));
        for (var segment = 0; segment < count; segment++)
        {
            // The closing segment maps U+FFFF to glyph 0 by delta, as the format requires.
            var code = segment < mappings.Length ? mappings[segment].Code : (ushort)0xFFFF;
            BinaryPrimitives.WriteUInt16BigEndian(subtable[(14 + (2 * segment))..], code);
            BinaryPrimitives.WriteUInt16BigEndian(subtable[(16 + (2 * count) + (2 * segment))..], code);
            if (segment < mappings.Length)
            {
                var rangeWord = rangeOffsets + (2 * segment);
                BinaryPrimitives.WriteUInt16BigEndian(subtable[rangeWord..], (ushort)(glyphIds + (2 * segment) - rangeWord));
                BinaryPrimitives.WriteUInt16BigEndian(subtable[(glyphIds + (2 * segment))..], mappings[segment].Glyph);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(subtable[(16 + (4 * count) + (2 * segment))..], 1);
            }
        }

        return cmap;
    }

    // A cmap with one Windows Big5 (3,4) record pointing to a format 2 subtable: single bytes are mapped through
    // sub-header 0, and each lead byte of a two-byte code has a sub-header of its own. Every sub-header covers all 256
    // low bytes through a glyph array of its own.
    internal static byte[] Format2Big5(params (int Code, ushort Glyph)[] mappings)
    {
        int[] leads = [.. mappings.Where(mapping => mapping.Code > 0xFF).Select(mapping => mapping.Code >> 8).Distinct().Order()];
        const int SubHeaders = 6 + 512;
        var arrays = SubHeaders + ((leads.Length + 1) * 8);
        var length = arrays + ((leads.Length + 1) * 512);
        var cmap = new byte[12 + length];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6), 4);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), 12);
        var subtable = cmap.AsSpan(12);
        BinaryPrimitives.WriteUInt16BigEndian(subtable, 2);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[2..], (ushort)length);
        for (var index = 0; index <= leads.Length; index++)
        {
            if (index > 0)
            {
                BinaryPrimitives.WriteUInt16BigEndian(subtable[(6 + (leads[index - 1] * 2))..], (ushort)(index * 8));
            }

            var header = SubHeaders + (index * 8);
            BinaryPrimitives.WriteUInt16BigEndian(subtable[(header + 2)..], 256);
            BinaryPrimitives.WriteUInt16BigEndian(subtable[(header + 6)..], (ushort)(arrays + (index * 512) - (header + 6)));
        }

        foreach (var (code, glyph) in mappings)
        {
            var index = code > 0xFF ? Array.IndexOf(leads, code >> 8) + 1 : 0;
            BinaryPrimitives.WriteUInt16BigEndian(subtable[(arrays + (index * 512) + ((code & 0xFF) * 2))..], glyph);
        }

        return cmap;
    }
}
