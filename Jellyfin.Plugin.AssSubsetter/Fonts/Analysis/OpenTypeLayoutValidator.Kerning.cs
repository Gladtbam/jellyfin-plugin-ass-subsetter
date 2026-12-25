using System;
using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks kern.</content>
internal sealed partial class OpenTypeLayoutValidator
{
    private bool ValidateKerningTable()
    {
        if (!Fits(0, 4))
        {
            return false;
        }

        if (Read16(0) == 0)
        {
            int count = Read16(2);
            var cursor = 4;
            for (var index = 0; index < count; index++)
            {
                if (!Step() || !Fits(cursor, 6))
                {
                    return false;
                }

                int length = Read16(cursor + 2);
                var format = Read16(cursor + 4) >> 8;

                // OpenType 'kern' subtable lengths are 16-bit; like HarfBuzz, trust the length of every subtable
                // except the last, whose real size can exceed 64 KiB.
                var last = index == count - 1;
                var end = last ? Data.Length : cursor + length;
                if ((!last && (length < 6 || !Fits(cursor, length))) || !ValidateKerningSubtable(cursor, 6, end, format))
                {
                    return false;
                }

                cursor = end;
            }

            return true;
        }

        if (Read32(0) != 0x00010000)
        {
            _unknown = true;
            return true;
        }

        if (!Fits(0, 8))
        {
            return false;
        }

        var tables = Read32(4);
        var position = 8;
        for (uint index = 0; index < tables; index++)
        {
            if (!Step() || !Fits(position, 8) || !TryReadOffset32(position, out var length) || length < 8 || !Fits(position, length))
            {
                return false;
            }

            if (!ValidateKerningSubtable(position, 8, position + length, Read16(position + 4) & 0xFF))
            {
                return false;
            }

            position += length;
        }

        return true;
    }

    private bool ValidateKerningSubtable(int subtable, int headerSize, int end, int format)
    {
        var body = subtable + headerSize;
        switch (format)
        {
            case 0:
            {
                if (body + 8 > end || !Fits(body, 8))
                {
                    return false;
                }

                // Pairs out of order are accepted, as in Dutch 801 BT. HarfBuzz binary-searches the pairs and may miss
                // those, but it keeps the table and finds the rest. A subset copies a kern table it keeps byte for byte
                // with the original glyph IDs, so libass misses the very same pairs in the subset as in the original.
                int pairs = Read16(body);
                return (long)body + 8 + (pairs * 6L) <= end;
            }

            case 2:
            {
                if (body + 8 > end || !Fits(body, 8))
                {
                    return false;
                }

                int left = Read16(body + 2);
                int right = Read16(body + 4);
                int array = Read16(body + 6);
                var maximumLeft = KerningClassMaximum(subtable, left, end);
                var maximumRight = KerningClassMaximum(subtable, right, end);
                return maximumLeft >= 0 && maximumRight >= 0 && array >= headerSize + 8
                    && (maximumLeft + maximumRight == 0 || (long)subtable + maximumLeft + maximumRight + 2 <= end);
            }

            default:
                // Apple state-machine (1) and index-array (3) kerning are not parsed here.
                _unknown = true;
                return true;
        }
    }

    private int KerningClassMaximum(int subtable, int relative, int end)
    {
        var table = subtable + relative;
        if (relative == 0 || table + 4 > end || !Fits(table, 4))
        {
            return -1;
        }

        int count = Read16(table + 2);
        if ((long)table + 4 + (count * 2L) > end)
        {
            return -1;
        }

        var maximum = 0;
        for (var index = 0; index < count; index++)
        {
            if (!Step())
            {
                return -1;
            }

            maximum = Math.Max(maximum, Read16(table + 4 + (index * 2)));
        }

        return maximum;
    }
}
