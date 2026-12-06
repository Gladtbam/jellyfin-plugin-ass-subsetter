using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Writes one Face of a font file as a standalone SFNT of its own tables.</summary>
internal static class StandaloneFace
{
    private const int SfntHeaderLength = 12;
    private const int TableRecordLength = 16;

    /// <summary>
    /// Builds a standalone SFNT holding one Face's tables. Each table keeps its bytes and directory checksum; tables
    /// that share one range of the source share one copy. A replaced table gets the given bytes and their checksum. The
    /// head checksum adjustment is not recomputed.
    /// </summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <param name="replacements">Tables, by tag, to write in place of the Face's own; each tag must be one the Face has.</param>
    /// <returns>
    /// The SFNT bytes, or <see langword="null"/> when the Face's tables overlap so much that the copy would be larger
    /// than the part of the source file they span.
    /// </returns>
    internal static byte[]? Copy(OpenTypeFace face, IReadOnlyDictionary<uint, byte[]>? replacements = null)
    {
        ArgumentNullException.ThrowIfNull(face);
        replacements ??= new Dictionary<uint, byte[]>();
        if (replacements.Keys.Any(tag => !face.Tables.ContainsKey(tag)))
        {
            throw new ArgumentException("A replaced table must be one of the Face's own.", nameof(replacements));
        }

        var tables = face.Tables.Values.OrderBy(table => table.Tag).ToArray();
        var directoryLength = SfntHeaderLength + ((long)tables.Length * TableRecordLength);
        var ranges = new Dictionary<(int Offset, int Length), int>();
        long sourceEnd = 0;
        long copied = 0;
        var length = Align4(directoryLength);
        foreach (var table in tables)
        {
            if (replacements.TryGetValue(table.Tag, out var replacement))
            {
                length = Align4(length + replacement.Length);
                continue;
            }

            sourceEnd = Math.Max(sourceEnd, (long)table.Offset + table.Length);
            if (ranges.TryAdd((table.Offset, table.Length), 0))
            {
                copied += table.Length;
                length = Align4(length + table.Length);
            }
        }

        // Ranges that do not overlap fit in the bytes they span, so only a crafted directory can exceed that bound.
        if (copied > sourceEnd || length > Array.MaxLength)
        {
            return null;
        }

        var font = new byte[length];
        var span = font.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span[..4], face.ScalerType);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), (ushort)tables.Length);
        var power = 1;
        var log = 0;
        while (power * 2 <= tables.Length)
        {
            power *= 2;
            log++;
        }

        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(6, 2), unchecked((ushort)(power * TableRecordLength)));
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(8, 2), (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), (ushort)((tables.Length - power) * TableRecordLength));
        var offset = (int)Align4(directoryLength);
        for (var index = 0; index < tables.Length; index++)
        {
            var table = tables[index];
            int tableOffset;
            int tableLength;
            uint checksum;
            if (replacements.TryGetValue(table.Tag, out var replacement))
            {
                tableOffset = offset;
                tableLength = replacement.Length;
                checksum = Checksum(replacement);
                replacement.CopyTo(span[tableOffset..]);
                offset = (int)Align4((long)offset + replacement.Length);
            }
            else
            {
                var key = (table.Offset, table.Length);
                tableOffset = ranges[key];
                tableLength = table.Length;
                checksum = table.Checksum;
                if (tableOffset == 0)
                {
                    tableOffset = offset;
                    ranges[key] = tableOffset;
                    table.Data.Span.CopyTo(span[tableOffset..]);
                    offset = (int)Align4((long)offset + table.Length);
                }
            }

            var record = span.Slice(SfntHeaderLength + (index * TableRecordLength), TableRecordLength);
            BinaryPrimitives.WriteUInt32BigEndian(record[..4], table.Tag);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(4, 4), checksum);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(8, 4), (uint)tableOffset);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(12, 4), (uint)tableLength);
        }

        return font;
    }

    /// <summary>The OpenType table checksum: the sum of the table's big-endian 32-bit words, padded with zeros.</summary>
    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        var index = 0;
        for (; index + 4 <= data.Length; index += 4)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data.Slice(index, 4)));
        }

        uint last = 0;
        for (var shift = 24; index < data.Length; index++, shift -= 8)
        {
            last |= (uint)data[index] << shift;
        }

        return unchecked(sum + last);
    }

    private static long Align4(long value) => (value + 3) & ~3L;
}
