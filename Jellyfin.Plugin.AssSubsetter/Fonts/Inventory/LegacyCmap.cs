using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Reads a Windows legacy CJK cmap subtable (Shift-JIS, PRC, Big5, Wansung or Johab) as the characters renderers draw
/// from it, and rebuilds such a Face with the equivalent Unicode cmap.
/// </summary>
/// <remarks>
/// GDI, and so VSFilter, and libass draw a font that has neither a Unicode nor a symbol cmap through its first Windows
/// cmap: each character is encoded in that cmap's Windows code page, with no best-fit substitute, and the code is looked
/// up in the subtable. libass converts with iconv outside Windows, so a build without iconv draws nothing from such a
/// font, and hb-subset, which writes only Unicode cmaps, keeps no mapping of it at all. Doing the same lookup here gives
/// the Face Unicode mappings, and a copy of the Face whose cmap carries them is what gets subset and verified. Glyph IDs
/// and every other table stay as they are. The code pages are .NET's, which are Windows' own, including the
/// user-defined Big5 and GBK areas that Windows maps to the Private Use Area.
/// </remarks>
internal static class LegacyCmap
{
    private const int Unmapped = -1;
    private const int MaxFormat4Length = ushort.MaxValue;
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");
    private static readonly ConcurrentDictionary<int, int[]> _codesByCodePage = new();

    /// <summary>Reads the characters a renderer draws through the cmap's legacy subtable.</summary>
    /// <param name="cmap">The cmap table.</param>
    /// <returns>
    /// The mappings, or <see langword="null"/> when the cmap has a Unicode or symbol subtable, which renderers use
    /// instead, or no Windows legacy subtable that can be read.
    /// </returns>
    internal static LegacyCmapMappings? Read(ReadOnlySpan<byte> cmap)
    {
        if (cmap.Length < 4)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        if (cmap.Length - 4 < count * 8)
        {
            return null;
        }

        for (var index = 0; index < count; index++)
        {
            var platform = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(4 + (index * 8), 2));
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(6 + (index * 8), 2));
            if (platform == 0 || (platform == 3 && encoding is 0 or 1 or 10))
            {
                return null;
            }
        }

        for (var index = 0; index < count; index++)
        {
            var platform = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(4 + (index * 8), 2));
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(6 + (index * 8), 2));
            var offset = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(8 + (index * 8), 4));
            if (platform != 3 || CodePage(encoding) is not { } codePage || offset > (uint)cmap.Length - 2)
            {
                continue;
            }

            var subtable = cmap[(int)offset..];
            var codes = new Dictionary<int, ushort>();
            var ambiguous = new HashSet<int>();
            try
            {
                switch (BinaryPrimitives.ReadUInt16BigEndian(subtable))
                {
                    case 0:
                        ReadFormat0(subtable, codes);
                        break;
                    case 2:
                        ReadFormat2(subtable, codes);
                        break;
                    case 4:
                        ReadFormat4(subtable, codes, ambiguous);
                        break;
                    case 6:
                        ReadFormat6(subtable, codes);
                        break;
                    default:
                        // FreeType would keep a subtable of another format, so the one libass draws through is unknown.
                        return null;
                }
            }
            catch (InvalidDataException)
            {
                // FreeType drops a subtable that fails validation, and libass then selects the next Windows one.
                continue;
            }

            return Convert(encoding, codePage, codes, ambiguous);
        }

        return null;
    }

    /// <summary>
    /// Builds a standalone copy of a Face that maps characters only through a legacy cmap, with a Unicode cmap that maps
    /// the characters renderers draw through it to the same glyphs.
    /// </summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The SFNT bytes, or <see langword="null"/> when the Face has no legacy cmap that maps any character.</returns>
    internal static byte[]? ToUnicodeFont(OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        return ReadFace(face) is { } legacy ? StandaloneFace.Copy(face, new Dictionary<uint, byte[]> { [_cmapTag] = BuildUnicodeCmap(legacy.Mappings) }) : null;
    }

    /// <summary>
    /// Builds a standalone copy of one Face of a font file with a Unicode cmap, when the Face maps characters only
    /// through a legacy cmap.
    /// </summary>
    /// <param name="font">The whole font file.</param>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <returns>The SFNT bytes, or <see langword="null"/> when the Face is not one to convert or cannot be parsed.</returns>
    internal static byte[]? ToUnicodeFont(byte[] font, int faceIndex) => FindFace(font, faceIndex) is { } face ? ToUnicodeFont(face) : null;

    /// <summary>Whether one Face of a font file maps characters only through a legacy cmap, as renderers read it.</summary>
    /// <param name="font">The whole font file.</param>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <returns>Whether <see cref="ToUnicodeFont(byte[], int)"/> converts the Face.</returns>
    internal static bool MapsThroughLegacyCmap(byte[] font, int faceIndex) => FindFace(font, faceIndex) is { } face && ReadFace(face) is not null;

    /// <summary>
    /// Writes a cmap table with one Windows Unicode subtable: format 4 when the mappings are all in the BMP and fit its
    /// 64 KiB, otherwise format 12.
    /// </summary>
    /// <param name="mappings">Unicode scalar to glyph mappings.</param>
    /// <returns>The cmap table.</returns>
    internal static byte[] BuildUnicodeCmap(IReadOnlyDictionary<uint, ushort> mappings)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        KeyValuePair<uint, ushort>[] sorted = [.. mappings.Where(pair => pair.Value != 0).OrderBy(pair => pair.Key)];
        var subtable = sorted.All(pair => pair.Key < 0xFFFF) ? Format4(sorted) : null;
        var encoding = subtable is null ? (ushort)10 : (ushort)1;
        subtable ??= Format12(sorted);
        var table = new byte[12 + subtable.Length];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6, 2), encoding);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8, 4), 12);
        subtable.CopyTo(table, 12);
        return table;
    }

    /// <summary>The Windows code page of a Windows cmap encoding, as FreeType, GDI and libass use it.</summary>
    private static LegacyCmapMappings? ReadFace(OpenTypeFace face)
        => face.Tables.TryGetValue(_cmapTag, out var cmap) && Read(cmap.Data.Span) is { Mappings.Count: > 0 } legacy ? legacy : null;

    private static OpenTypeFace? FindFace(byte[] font, int faceIndex)
    {
        ArgumentNullException.ThrowIfNull(font);
        try
        {
            return OpenTypeFontReader.Read(font).Faces.FirstOrDefault(face => face.FaceIndex == faceIndex);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static int? CodePage(ushort encodingId) => encodingId switch
    {
        2 => 932,
        3 => 936,
        4 => 950,
        5 => 949,
        6 => 1361,
        _ => null
    };

    private static LegacyCmapMappings Convert(ushort encodingId, int codePage, Dictionary<int, ushort> codes, HashSet<int> ambiguous)
    {
        var codeOf = _codesByCodePage.GetOrAdd(codePage, BuildCodes);
        var mappings = new Dictionary<uint, ushort>();
        var complete = true;
        for (var scalar = 0; scalar < codeOf.Length; scalar++)
        {
            var code = codeOf[scalar];
            if (code == Unmapped)
            {
                continue;
            }

            // A code the subtable maps to two glyphs is drawn with whichever its search reaches first.
            if (ambiguous.Contains(code))
            {
                complete = false;
            }
            else if (codes.TryGetValue(code, out var glyph))
            {
                mappings.Add((uint)scalar, glyph);
            }
        }

        return new LegacyCmapMappings(encodingId, codePage, mappings, complete);
    }

    /// <summary>
    /// Encodes every BMP character in a code page, as libass packs the bytes: one byte, or the lead byte above the trail
    /// byte. Only a character that converts back to itself has a code, as Windows converts with WC_NO_BEST_FIT_CHARS.
    /// </summary>
    private static int[] BuildCodes(int codePage)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage, new EncoderReplacementFallback("?"), new DecoderReplacementFallback("?"))
            ?? throw new InvalidOperationException($"Code page {codePage} is unavailable.");
        var codes = new int[0x10000];
        Array.Fill(codes, Unmapped);
        Span<char> character = stackalloc char[1];
        Span<byte> bytes = stackalloc byte[8];
        Span<char> decoded = stackalloc char[8];
        for (var scalar = 0; scalar < codes.Length; scalar++)
        {
            if (scalar is >= 0xD800 and <= 0xDFFF)
            {
                continue;
            }

            character[0] = (char)scalar;
            var length = encoding.GetBytes(character, bytes);
            if (length is < 1 or > 2 || encoding.GetChars(bytes[..length], decoded) != 1 || decoded[0] != character[0])
            {
                continue;
            }

            codes[scalar] = length == 1 ? bytes[0] : (bytes[0] << 8) | bytes[1];
        }

        return codes;
    }

    private static void ReadFormat0(ReadOnlySpan<byte> data, Dictionary<int, ushort> codes)
    {
        EnsureRange(data.Length, 6, 256, "cmap format 0 glyphs");
        for (var code = 0; code < 256; code++)
        {
            if (data[6 + code] != 0)
            {
                codes[code] = data[6 + code];
            }
        }
    }

    /// <summary>Reads a high-byte mapping subtable as FreeType looks codes up in it.</summary>
    private static void ReadFormat2(ReadOnlySpan<byte> data, Dictionary<int, ushort> codes)
    {
        const int SubHeaders = 6 + 512;
        EnsureRange(data.Length, 0, SubHeaders, "cmap format 2 header");
        var length = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2)), data.Length);
        var keys = new int[256];
        var lastSubHeader = 0;
        for (var high = 0; high < 256; high++)
        {
            var key = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6 + (high * 2), 2));
            if ((key & 7) != 0)
            {
                throw new InvalidDataException("A cmap format 2 sub-header key is not a sub-header offset.");
            }

            keys[high] = key / 8;
            lastSubHeader = Math.Max(lastSubHeader, keys[high]);
        }

        EnsureRange(length, SubHeaders, (lastSubHeader + 1) * 8, "cmap format 2 sub-headers");
        for (var high = 0; high < 256; high++)
        {
            // Sub-header 0 maps the single bytes whose key is 0; any other byte leads a two-byte code.
            var subHeader = SubHeaders + (keys[high] * 8);
            var firstCode = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(subHeader, 2));
            var entryCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(subHeader + 2, 2));
            var delta = BinaryPrimitives.ReadInt16BigEndian(data.Slice(subHeader + 4, 2));
            var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(subHeader + 6, 2));
            if (firstCode + entryCount > 256)
            {
                throw new InvalidDataException("A cmap format 2 sub-header runs past the last low byte.");
            }

            if (rangeOffset == 0)
            {
                continue;
            }

            for (var low = firstCode; low < firstCode + entryCount; low++)
            {
                if (keys[high] == 0 && low != high)
                {
                    continue;
                }

                var glyphOffset = subHeader + 6 + rangeOffset + ((low - firstCode) * 2);
                if (glyphOffset > length - 2)
                {
                    throw new InvalidDataException("A cmap format 2 glyph reference lies outside the subtable.");
                }

                var glyph = (int)BinaryPrimitives.ReadUInt16BigEndian(data.Slice(glyphOffset, 2));
                glyph = glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
                if (glyph != 0)
                {
                    codes[keys[high] == 0 ? high : (high << 8) | low] = (ushort)glyph;
                }
            }
        }
    }

    /// <summary>Reads a segment mapping subtable as FreeType does, cutting a length that runs past the table to fit.</summary>
    private static void ReadFormat4(ReadOnlySpan<byte> data, Dictionary<int, ushort> codes, HashSet<int> ambiguous)
    {
        EnsureRange(data.Length, 0, 16, "cmap format 4 header");
        var length = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2)), data.Length);
        var segmentCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2)) / 2;
        if (segmentCount is <= 0 or > 0x2000)
        {
            throw new InvalidDataException("The cmap format 4 segment count is invalid.");
        }

        const int EndCodes = 14;
        var startCodes = EndCodes + (segmentCount * 2) + 2;
        var deltas = startCodes + (segmentCount * 2);
        var rangeOffsets = deltas + (segmentCount * 2);
        EnsureRange(length, rangeOffsets, segmentCount * 2, "cmap format 4 arrays");
        for (var segment = 0; segment < segmentCount; segment++)
        {
            var end = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(EndCodes + (segment * 2), 2));
            var start = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(startCodes + (segment * 2), 2));
            var delta = BinaryPrimitives.ReadInt16BigEndian(data.Slice(deltas + (segment * 2), 2));
            var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(rangeOffsets + (segment * 2), 2));
            if (start > end)
            {
                throw new InvalidDataException("A cmap format 4 segment starts after it ends.");
            }

            for (int code = start; code <= end && code != 0xFFFF; code++)
            {
                int glyph;
                if (rangeOffset == 0)
                {
                    glyph = (code + delta) & 0xFFFF;
                }
                else
                {
                    var glyphOffset = rangeOffsets + (segment * 2) + rangeOffset + ((code - start) * 2);
                    if (glyphOffset > length - 2)
                    {
                        throw new InvalidDataException("A cmap format 4 glyph reference lies outside the subtable.");
                    }

                    glyph = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(glyphOffset, 2));
                    glyph = glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
                }

                if (glyph == 0)
                {
                    continue;
                }

                if (codes.TryGetValue(code, out var previous) && previous != glyph)
                {
                    ambiguous.Add(code);
                }
                else
                {
                    codes[code] = (ushort)glyph;
                }
            }
        }
    }

    private static void ReadFormat6(ReadOnlySpan<byte> data, Dictionary<int, ushort> codes)
    {
        EnsureRange(data.Length, 0, 10, "cmap format 6 header");
        var firstCode = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));
        var entryCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8, 2));
        if (firstCode + entryCount > 0x10000)
        {
            throw new InvalidDataException("The cmap format 6 range runs past the last code.");
        }

        EnsureRange(data.Length, 10, entryCount * 2, "cmap format 6 glyphs");
        for (var index = 0; index < entryCount; index++)
        {
            var glyph = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(10 + (index * 2), 2));
            if (glyph != 0)
            {
                codes[firstCode + index] = glyph;
            }
        }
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

    private static void EnsureRange(int sourceLength, int offset, int length, string field)
    {
        if (offset < 0 || length < 0 || offset > sourceLength - length)
        {
            throw new InvalidDataException($"The {field} range lies outside its OpenType table.");
        }
    }
}
