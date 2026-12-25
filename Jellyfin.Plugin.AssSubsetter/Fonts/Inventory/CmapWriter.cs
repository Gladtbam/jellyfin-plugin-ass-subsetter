using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Writes the cmap of a Face's standalone copy.</summary>
internal static class CmapWriter
{
    private const int MaxFormat4Length = ushort.MaxValue;

    /// <summary>
    /// Writes a cmap table with one Windows Unicode subtable: format 4 when the mappings are all in the BMP and fit its
    /// 64 KiB, otherwise format 12.
    /// </summary>
    /// <param name="mappings">Unicode scalar to glyph mappings.</param>
    /// <param name="variations">The format 14 subtable to keep beside it, or empty for none.</param>
    /// <returns>The cmap table.</returns>
    internal static byte[] WindowsUnicode(IReadOnlyDictionary<uint, ushort> mappings, ReadOnlySpan<byte> variations)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        KeyValuePair<uint, ushort>[] sorted = [.. mappings.Where(pair => pair.Value != 0).OrderBy(pair => pair.Key)];
        var subtable = sorted.All(pair => pair.Key < 0xFFFF) ? Format4(sorted) : null;
        var encoding = subtable is null ? (ushort)10 : (ushort)1;
        subtable ??= Format12(sorted);

        // Encoding records are in platform order, so the variations' (0,5) one comes first.
        var records = variations.IsEmpty ? 1 : 2;
        var offset = 4 + (records * 8);
        var table = new byte[offset + subtable.Length + variations.Length];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2, 2), (ushort)records);
        if (!variations.IsEmpty)
        {
            WriteRecord(table.AsSpan(4, 8), 0, 5, offset + subtable.Length);
            variations.CopyTo(table.AsSpan(offset + subtable.Length));
        }

        WriteRecord(table.AsSpan(offset - 8, 8), 3, encoding, offset);
        subtable.CopyTo(table, offset);
        return table;
    }

    private static void WriteRecord(Span<byte> record, ushort platform, ushort encoding, int offset)
    {
        BinaryPrimitives.WriteUInt16BigEndian(record, platform);
        BinaryPrimitives.WriteUInt16BigEndian(record[2..], encoding);
        BinaryPrimitives.WriteUInt32BigEndian(record[4..], (uint)offset);
    }

    /// <summary>Writes a format 4 subtable, or returns <see langword="null"/> when the mappings do not fit in one.</summary>
    private static byte[]? Format4(KeyValuePair<uint, ushort>[] sorted)
    {
        // Runs of consecutive characters; a run whose glyphs follow the characters needs no glyph array.
        var segments = new List<(ushort Start, ushort End, short Delta, int GlyphIndex)>();
        var glyphs = new List<ushort>();
        for (var start = 0; start < sorted.Length;)
        {
            var end = start;
            while (end + 1 < sorted.Length && sorted[end + 1].Key == sorted[end].Key + 1)
            {
                end++;
            }

            var delta = sorted[start].Value - (int)sorted[start].Key;
            var sequential = true;
            for (var index = start; index <= end && sequential; index++)
            {
                sequential = sorted[index].Value - (int)sorted[index].Key == delta;
            }

            if (sequential)
            {
                segments.Add(((ushort)sorted[start].Key, (ushort)sorted[end].Key, unchecked((short)delta), -1));
            }
            else
            {
                segments.Add(((ushort)sorted[start].Key, (ushort)sorted[end].Key, 0, glyphs.Count));
                for (var index = start; index <= end; index++)
                {
                    glyphs.Add(sorted[index].Value);
                }
            }

            start = end + 1;
        }

        // The required last segment maps U+FFFF to glyph 0.
        segments.Add((0xFFFF, 0xFFFF, 1, -1));
        var segmentCount = segments.Count;
        var length = 16 + (segmentCount * 8) + (glyphs.Count * 2);
        if (length > MaxFormat4Length)
        {
            return null;
        }

        var data = new byte[length];
        var span = data.AsSpan();
        var power = 1;
        var log = 0;
        while (power * 2 <= segmentCount)
        {
            power *= 2;
            log++;
        }

        BinaryPrimitives.WriteUInt16BigEndian(span, 4);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], (ushort)length);
        BinaryPrimitives.WriteUInt16BigEndian(span[6..], (ushort)(segmentCount * 2));
        BinaryPrimitives.WriteUInt16BigEndian(span[8..], (ushort)(power * 2));
        BinaryPrimitives.WriteUInt16BigEndian(span[10..], (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(span[12..], (ushort)((segmentCount - power) * 2));
        const int EndCodes = 14;
        var startCodes = EndCodes + (segmentCount * 2) + 2;
        var deltas = startCodes + (segmentCount * 2);
        var rangeOffsets = deltas + (segmentCount * 2);
        var glyphArray = rangeOffsets + (segmentCount * 2);
        for (var index = 0; index < segmentCount; index++)
        {
            var segment = segments[index];
            BinaryPrimitives.WriteUInt16BigEndian(span[(EndCodes + (index * 2))..], segment.End);
            BinaryPrimitives.WriteUInt16BigEndian(span[(startCodes + (index * 2))..], segment.Start);
            BinaryPrimitives.WriteInt16BigEndian(span[(deltas + (index * 2))..], segment.Delta);
            var rangeOffset = segment.GlyphIndex < 0 ? 0 : glyphArray + (segment.GlyphIndex * 2) - (rangeOffsets + (index * 2));
            BinaryPrimitives.WriteUInt16BigEndian(span[(rangeOffsets + (index * 2))..], (ushort)rangeOffset);
        }

        for (var index = 0; index < glyphs.Count; index++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(span[(glyphArray + (index * 2))..], glyphs[index]);
        }

        return data;
    }

    private static byte[] Format12(KeyValuePair<uint, ushort>[] sorted)
    {
        var groups = new List<(uint Start, uint End, uint Glyph)>();
        foreach (var (scalar, glyph) in sorted)
        {
            if (groups.Count > 0 && groups[^1].End + 1 == scalar && groups[^1].Glyph + (scalar - groups[^1].Start) == glyph)
            {
                groups[^1] = (groups[^1].Start, scalar, groups[^1].Glyph);
            }
            else
            {
                groups.Add((scalar, scalar, glyph));
            }
        }

        var data = new byte[16 + (groups.Count * 12)];
        var span = data.AsSpan();
        BinaryPrimitives.WriteUInt16BigEndian(span, 12);
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], (uint)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], (uint)groups.Count);
        for (var index = 0; index < groups.Count; index++)
        {
            var group = span[(16 + (index * 12))..];
            BinaryPrimitives.WriteUInt32BigEndian(group, groups[index].Start);
            BinaryPrimitives.WriteUInt32BigEndian(group[4..], groups[index].End);
            BinaryPrimitives.WriteUInt32BigEndian(group[8..], groups[index].Glyph);
        }

        return data;
    }
}
