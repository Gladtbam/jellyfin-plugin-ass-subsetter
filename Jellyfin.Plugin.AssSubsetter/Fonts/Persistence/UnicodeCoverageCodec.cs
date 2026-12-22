using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Encodes normalized inclusive cmap ranges as eight bytes per range.</summary>
internal static class UnicodeCoverageCodec
{
    public static byte[] Encode(UnicodeRangeCollection coverage)
    {
        var bytes = new byte[checked(coverage.Count * 8)];
        var offset = 0;
        foreach (var range in coverage)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset, 4), range.Start);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset + 4, 4), range.End);
            offset += 8;
        }

        return bytes;
    }

    public static UnicodeRangeCollection Decode(byte[] bytes, CoveragePages pages)
    {
        if (bytes.Length == 0 || bytes.Length % 8 != 0)
        {
            throw new InvalidDataException("Unicode coverage has an invalid encoded length.");
        }

        var count = bytes.Length / 8;
        var ranges = ArrayPool<UnicodeRange>.Shared.Rent(count);
        try
        {
            for (var index = 0; index < count; index++)
            {
                ranges[index] = new UnicodeRange(
                    BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(index * 8, 4)),
                    BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan((index * 8) + 4, 4)));
            }

            return UnicodeRangeCollection.Create(ranges.AsSpan(0, count), pages);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("Unicode coverage contains an invalid or overlapping range.", exception);
        }
        finally
        {
            ArrayPool<UnicodeRange>.Shared.Return(ranges);
        }
    }
}
