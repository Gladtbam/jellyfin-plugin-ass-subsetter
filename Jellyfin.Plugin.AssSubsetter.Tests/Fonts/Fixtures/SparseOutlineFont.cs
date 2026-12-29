using System.Buffers.Binary;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

/// <summary>
/// Builds variants of <see cref="GeneratedAnalysisFont"/> with outlines far apart: U+0021 (glyph 2) is made of glyph 4,
/// U+0023, and the outlines of glyphs 1 and 3 before each of them are a megabyte of <see cref="Filler"/>.
/// </summary>
internal static class SparseOutlineFont
{
    internal const uint Composite = 0x21;
    internal const uint Component = 0x23;
    internal const byte Filler = 0x5A;
    private const int FillerLength = 1024 * 1024;

    /// <summary>Creates a TrueType font whose glyph 2 is a composite glyph.</summary>
    internal static byte[] TrueType(byte[]? cmap = null, Action<SortedDictionary<string, byte[]>>? modify = null, bool shortOffsets = false)
        => GeneratedAnalysisFont.Create(cmap, tables =>
        {
            // One component, glyph 4, by an offset of zero; then a triangle.
            byte[] composite = [0xFF, 0xFF, 0, 0, 0, 0, 0, 100, 0, 100, 0x00, 0x02, 0x00, 0x04, 0x00, 0x00];
            byte[] triangle = [0, 1, 0, 0, 0, 0, 0, 100, 0, 100, 0, 2, 0, 0, 0x01, 0x01, 0x01, 0, 0, 0, 100, 0, 0, 0, 0, 0, 0, 0, 100, 0];

            // Halved 16-bit offsets reach no further than 128 KiB.
            var filler = Enumerable.Repeat(Filler, shortOffsets ? 65_000 : FillerLength).ToArray();
            byte[][] glyphs = [[], filler, composite, filler, triangle];
            var loca = new byte[(glyphs.Length + 1) * (shortOffsets ? 2 : 4)];
            var offset = 0;
            for (var index = 0; index <= glyphs.Length; index++)
            {
                if (shortOffsets)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(index * 2), (ushort)(offset / 2));
                }
                else
                {
                    BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(index * 4), offset);
                }

                offset += index < glyphs.Length ? glyphs[index].Length : 0;
            }

            tables["glyf"] = [.. glyphs.SelectMany(glyph => glyph)];
            tables["loca"] = loca;
            BinaryPrimitives.WriteUInt16BigEndian(tables["head"].AsSpan(50), (ushort)(shortOffsets ? 0 : 1));
            modify?.Invoke(tables);
        });

    /// <summary>Creates a CFF font whose glyph 2 is the accented character endchar builds from glyph 4 (A) twice.</summary>
    /// <param name="repeatCharStrings">Whether the Top DICT names the CharStrings twice.</param>
    internal static byte[] Cff(bool repeatCharStrings = false)
    {
        byte[] triangle = [0xEF, 0xEF, 0x15, 0xF7, 0x5C, 0x06, 0xF7, 0x5C, 0x07, 0x0E];
        var filler = Enumerable.Repeat(Filler, FillerLength).ToArray();
        byte[][] charStrings = [[0x0E], filler, [0x8B, 0x8B, 0xCC, 0xCC, 0x0E], filler, triangle];

        // The operands are five bytes each whatever they hold, so the offsets after the Top DICT are known.
        byte[] header = [1, 0, 4, 4];
        var name = Index("Sparse"u8.ToArray());
        byte[] empty = [0, 0];
        var topDictLength = Index(TopDict(0, 0, 0)).Length;
        var charset = header.Length + name.Length + topDictLength + (2 * empty.Length);

        // Format 0: the string IDs of B, C, D and A.
        byte[] charsetData = [0, 0, 35, 0, 36, 0, 37, 0, 34];
        var privateDict = charset + charsetData.Length;

        // The private DICT and its data come after the outlines, as well as before them.
        var charStringsOffset = privateDict;
        var outlines = Index(charStrings);
        privateDict = charStringsOffset + outlines.Length;
        byte[] cff = [.. header, .. name, .. Index(TopDict(charset, charStringsOffset, privateDict)), .. empty, .. empty, .. charsetData, .. outlines, 0x8B, 0x14];
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables.Remove("glyf");
            tables.Remove("loca");
            tables["CFF "] = cff;
        });
        "OTTO"u8.CopyTo(font);
        return font;

        byte[] TopDict(int charsetOffset, int charStringsAt, int privateAt)
            =>
            [
                .. Operand(charsetOffset), 15,
                .. repeatCharStrings ? (byte[])[.. Operand(charsetOffset), 17] : [],
                0x1E, 0x1A, 0x5F, 12, 8, // A real number, 1.5, as the stroke width.
                .. Operand(charStringsAt), 17,
                .. Operand(2), .. Operand(privateAt), 18
            ];

        static byte[] Operand(int value)
        {
            var bytes = new byte[5];
            bytes[0] = 29;
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1), value);
            return bytes;
        }
    }

    private static byte[] Index(params byte[][] objects)
    {
        var index = new List<byte> { (byte)(objects.Length >> 8), (byte)objects.Length, 4 };
        var offset = 1;
        foreach (var length in objects.Select(item => item.Length).Append(0))
        {
            index.AddRange([(byte)(offset >> 24), (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset]);
            offset += length;
        }

        return [.. index, .. objects.SelectMany(item => item)];
    }
}
