using System;
using System.Buffers.Binary;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Computes and writes the checksums of an SFNT font file.</summary>
internal static class SfntChecksum
{
    private const uint Magic = 0xB1B0AFBA;
    private static readonly uint _headTag = OpenTypeTag.FromString("head");

    /// <summary>Computes a table checksum: the sum of the table's big-endian 32-bit words, padded with zeros.</summary>
    /// <param name="data">The table, with or without its padding.</param>
    /// <returns>The checksum.</returns>
    internal static uint Compute(ReadOnlySpan<byte> data)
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

    /// <summary>
    ///     Recomputes every table checksum and head.checksumAdjustment, which the OpenType specification requires after
    ///     any table changes and which Windows' font loader checks for some fonts.
    /// </summary>
    /// <param name="font">A single-Face SFNT font, changed in place. A table outside it keeps the checksum it has.</param>
    internal static void Update(byte[] font)
    {
        var span = font.AsSpan();
        int tableCount = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
        Span<byte> adjustment = default;
        for (var table = 0; table < tableCount; table++)
        {
            var record = span.Slice(12 + (table * 16), 16);
            var offset = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4));
            if (BinaryPrimitives.ReadUInt32BigEndian(record) == _headTag && offset + 12L <= font.Length)
            {
                // The head checksum and the font checksum are both defined with the adjustment set to zero.
                adjustment = span.Slice((int)offset + 8, 4);
                adjustment.Clear();
            }
        }

        for (var table = 0; table < tableCount; table++)
        {
            var record = span.Slice(12 + (table * 16), 16);
            var offset = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4));
            var length = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12, 4));
            if ((ulong)offset + length <= (ulong)font.Length)
            {
                BinaryPrimitives.WriteUInt32BigEndian(record.Slice(4, 4), Compute(span.Slice((int)offset, (int)length)));
            }
        }

        if (!adjustment.IsEmpty)
        {
            BinaryPrimitives.WriteUInt32BigEndian(adjustment, unchecked(Magic - Compute(font)));
        }
    }
}
