using System;
using System.Buffers.Binary;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Where a font file keeps the outline of each glyph of a Face: in the glyf table, by the offsets of loca, or in the
/// CharStrings INDEX of the CFF table. All offsets are from the start of the file.
/// </summary>
/// <param name="Offsets">The offset of the array of outline offsets, which has an entry for each glyph and one for the end.</param>
/// <param name="EntryCount">The number of entries.</param>
/// <param name="EntrySize">The size of an entry in bytes.</param>
/// <param name="Scale">What an entry is multiplied by.</param>
/// <param name="Base">The offset the entries count from.</param>
/// <param name="Start">The offset of the first outline.</param>
/// <param name="End">The offset after the last outline.</param>
internal sealed record GlyphOutlines(int Offsets, int EntryCount, int EntrySize, int Scale, long Base, long Start, long End)
{
    private const int CharStringsOperator = 17;

    // The Top DICT follows the header and the font's name, so it lies within the first bytes of the table.
    private const int CffPrefixLength = 4096;

    private static readonly uint _glyfTag = OpenTypeTag.FromString("glyf");
    private static readonly uint _locaTag = OpenTypeTag.FromString("loca");
    private static readonly uint _headTag = OpenTypeTag.FromString("head");
    private static readonly uint _cffTag = OpenTypeTag.FromString("CFF ");

    /// <summary>Whether a table holds outlines that <see cref="Find"/> can tell apart.</summary>
    /// <param name="tag">The table's tag.</param>
    /// <returns>Whether the table is glyf or CFF.</returns>
    internal static bool IsOutlineTable(uint tag) => tag == _glyfTag || tag == _cffTag;

    /// <summary>Finds the outlines of a Face, and reads the parts of its CFF table that are not outlines.</summary>
    /// <param name="image">The font file, with every table of the Face read except the one with the outlines.</param>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The outlines, or <see langword="null"/> when the table with them must be read whole.</returns>
    internal static GlyphOutlines? Find(FontFileImage image, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(face);
        var hasGlyf = face.Tables.TryGetValue(_glyfTag, out var glyf);
        var hasCff = face.Tables.TryGetValue(_cffTag, out var cff);
        return (hasGlyf, hasCff) switch
        {
            (true, false) => FindTrueType(face, glyf!),
            (false, true) => FindCff(image, cff!),
            _ => null
        };
    }

    /// <summary>Gets the range of one outline.</summary>
    /// <param name="file">The font file.</param>
    /// <param name="glyph">The glyph ID.</param>
    /// <returns>The range, empty when the glyph has no outline or its offsets are not in order, as HarfBuzz reads it.</returns>
    internal (long Start, long End) Range(ReadOnlySpan<byte> file, uint glyph)
    {
        if (glyph >= (uint)(EntryCount - 1))
        {
            return default;
        }

        var entry = Offsets + ((int)glyph * EntrySize);
        var start = Base + (ReadEntry(file, entry) * Scale);
        var end = Math.Min(Base + (ReadEntry(file, entry + EntrySize) * Scale), End);
        return start < end ? (start, end) : default;
    }

    private static GlyphOutlines? FindTrueType(OpenTypeFace face, OpenTypeTable glyf)
    {
        if (!face.Tables.TryGetValue(_locaTag, out var loca) || !face.Tables.TryGetValue(_headTag, out var head) || head.Length < 52)
        {
            return null;
        }

        // indexToLocFormat: 0 stores half the offsets in 16 bits, 1 stores them in 32.
        int? entrySize = BinaryPrimitives.ReadInt16BigEndian(head.Data.Span[50..]) switch
        {
            0 => 2,
            1 => 4,
            _ => null
        };
        return entrySize is { } size
            ? new GlyphOutlines(loca.Offset, loca.Length / size, size, size == 2 ? 2 : 1, glyf.Offset, glyf.Offset, (long)glyf.Offset + glyf.Length)
            : null;
    }

    private static GlyphOutlines? FindCff(FontFileImage image, OpenTypeTable cff)
    {
        var prefixLength = Math.Min(cff.Length, CffPrefixLength);
        image.Read([(cff.Offset, (long)cff.Offset + prefixLength)]);
        if (CharStringsOffset(cff.Data.Span[..prefixLength]) is not { } offset || offset < 0 || offset > cff.Length - 3)
        {
            return null;
        }

        // An INDEX is a count, the size of an offset, one offset more than the count, and the data; the offsets count
        // from the byte before the data.
        long index = cff.Offset + offset;
        image.Read([(index, index + 3)]);
        var span = cff.Data.Span;
        var count = BinaryPrimitives.ReadUInt16BigEndian(span[offset..]);
        int entrySize = span[offset + 2];
        var baseOffset = offset + 3 + ((count + 1L) * entrySize) - 1;
        if (count == 0 || entrySize is < 1 or > 4 || baseOffset >= cff.Length)
        {
            return null;
        }

        var start = cff.Offset + baseOffset + 1;
        image.Read([(index, start)]);
        var tableEnd = (long)cff.Offset + cff.Length;
        var end = Math.Clamp(cff.Offset + baseOffset + ReadEntry(span.Slice(offset + 3 + (count * entrySize), entrySize)), start, tableEnd);
        image.Read([(cff.Offset, start), (end, tableEnd)]);
        return new GlyphOutlines((int)index + 3, count + 1, entrySize, 1, cff.Offset + baseOffset, start, end);
    }

    // The operand of CharStrings in the first Top DICT, or null when the start of the table cannot be read.
    private static int? CharStringsOffset(ReadOnlySpan<byte> cff)
    {
        if (cff.Length < 4 || cff[0] != 1 || IndexEnd(cff, cff[2], out _) is not { } topDicts || IndexEnd(cff, topDicts, out var topDict) is null)
        {
            return null;
        }

        var dict = cff[topDict];
        int? operand = null;
        int? charStrings = null;
        for (var position = 0; position < dict.Length;)
        {
            int first = dict[position];
            var length = first switch
            {
                12 or (>= 247 and <= 254) => 2,
                28 => 3,
                29 => 5,
                _ => 1
            };
            if (position + length > dict.Length)
            {
                return null;
            }

            var bytes = dict.Slice(position, length);
            position += length;
            switch (first)
            {
                case CharStringsOperator:
                    if (operand is null || charStrings is not null)
                    {
                        return null;
                    }

                    (charStrings, operand) = (operand, null);
                    break;
                case <= 21:
                    operand = null;
                    break;
                case 28:
                    operand = BinaryPrimitives.ReadInt16BigEndian(bytes[1..]);
                    break;
                case 29:
                    operand = BinaryPrimitives.ReadInt32BigEndian(bytes[1..]);
                    break;
                case 30:
                    // A real number runs up to a byte with the end marker 0xF in either half.
                    while (position < dict.Length && (dict[position] & 0x0F) != 0x0F && dict[position] >> 4 != 0x0F)
                    {
                        position++;
                    }

                    position++;
                    operand = null;
                    break;
                case >= 32 and <= 246:
                    operand = first - 139;
                    break;
                case >= 247 and <= 250:
                    operand = ((first - 247) * 256) + bytes[1] + 108;
                    break;
                case >= 251 and <= 254:
                    operand = -((first - 251) * 256) - bytes[1] - 108;
                    break;
                default:
                    return null;
            }
        }

        return charStrings;
    }

    // The offset after an INDEX, and the range of its first object; null when either lies outside the bytes given.
    private static int? IndexEnd(ReadOnlySpan<byte> cff, int offset, out Range firstObject)
    {
        firstObject = default;
        if (offset > cff.Length - 2)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(cff[offset..]);
        if (count == 0)
        {
            return offset + 2;
        }

        if (offset > cff.Length - 3 || cff[offset + 2] is < 1 or > 4)
        {
            return null;
        }

        int entrySize = cff[offset + 2];
        var entries = offset + 3;
        var baseOffset = entries + ((count + 1L) * entrySize) - 1;
        if (baseOffset >= cff.Length)
        {
            return null;
        }

        var start = baseOffset + ReadEntry(cff.Slice(entries, entrySize));
        var firstEnd = baseOffset + ReadEntry(cff.Slice(entries + entrySize, entrySize));
        var end = baseOffset + ReadEntry(cff.Slice(entries + (count * entrySize), entrySize));
        if (start > firstEnd || firstEnd > end || end > cff.Length)
        {
            return null;
        }

        firstObject = (int)start..(int)firstEnd;
        return (int)end;
    }

    private static long ReadEntry(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        foreach (var part in bytes)
        {
            value = (value << 8) | part;
        }

        return value;
    }

    private long ReadEntry(ReadOnlySpan<byte> file, int offset) => ReadEntry(file.Slice(offset, EntrySize));
}
