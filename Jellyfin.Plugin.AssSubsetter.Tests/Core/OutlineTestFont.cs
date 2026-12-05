using System.Buffers.Binary;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

/// <summary>
/// Builds a minimal TrueType font whose glyphs are filled rectangles, so a real libass render shows which font drew a
/// character by the size of what it drew.
/// </summary>
internal static class OutlineTestFont
{
    private const int UnitsPerEm = 1000;

    /// <summary>Creates the font.</summary>
    /// <param name="family">The family name.</param>
    /// <param name="glyphs">Each character with its rectangle's width and height in font units (1000 per em).</param>
    /// <returns>The font file.</returns>
    internal static byte[] Create(string family, params (uint Character, int Width, int Height)[] glyphs)
    {
        (uint Character, int Width, int Height)[] sorted = [.. glyphs.OrderBy(glyph => glyph.Character)];
        var glyphCount = sorted.Length + 1;
        var glyf = new List<byte>();
        var loca = new byte[(glyphCount + 1) * 4];
        var hmtx = new byte[glyphCount * 4];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 500);
        for (var index = 0; index < sorted.Length; index++)
        {
            var glyphId = index + 1;
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(glyphId * 4, 4), (uint)glyf.Count);
            glyf.AddRange(Rectangle(50, 0, 50 + sorted[index].Width, sorted[index].Height));
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(glyphId * 4, 2), (ushort)(sorted[index].Width + 100));
            BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan((glyphId * 4) + 2, 2), 50);
        }

        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(glyphCount * 4, 4), (uint)glyf.Count);
        var name = OpenTypeFontReader.Read(TestFontBuilder.Sfnt().WithNames((1, family), (2, "Regular"), (4, family), (6, family.Replace(" ", string.Empty, StringComparison.Ordinal) + "-Regular")).Build())
            .Faces[0].Tables[OpenTypeTag.FromString("name")].Data.ToArray();
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OS/2"] = Os2(sorted),
            ["cmap"] = Cmap(sorted),
            ["glyf"] = [.. glyf],
            ["head"] = Head(),
            ["hhea"] = Hhea(glyphCount),
            ["hmtx"] = hmtx,
            ["loca"] = loca,
            ["maxp"] = Maxp(glyphCount),
            ["name"] = name,
            ["post"] = Post(),
        };
        return Assemble(tables);
    }

    private static byte[] Rectangle(int xMin, int yMin, int xMax, int yMax)
    {
        var glyph = new byte[10 + 2 + 2 + 4 + 16];
        BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(2, 2), (short)xMin);
        BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(4, 2), (short)yMin);
        BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(6, 2), (short)xMax);
        BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(8, 2), (short)yMax);
        BinaryPrimitives.WriteUInt16BigEndian(glyph.AsSpan(10, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(glyph.AsSpan(12, 2), 0);

        // Four on-curve points with full 16-bit deltas, clockwise as TrueType expects for filled contours.
        glyph.AsSpan(14, 4).Fill(0x01);
        (int X, int Y)[] points = [(xMin, yMin), (xMin, yMax), (xMax, yMax), (xMax, yMin)];
        var offset = 18;
        var previous = 0;
        foreach (var (x, _) in points)
        {
            BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(offset, 2), (short)(x - previous));
            previous = x;
            offset += 2;
        }

        previous = 0;
        foreach (var (_, y) in points)
        {
            BinaryPrimitives.WriteInt16BigEndian(glyph.AsSpan(offset, 2), (short)(y - previous));
            previous = y;
            offset += 2;
        }

        return glyph;
    }

    private static byte[] Cmap((uint Character, int Width, int Height)[] glyphs)
    {
        var segments = glyphs.Length + 1;
        var subtable = new byte[16 + (segments * 8)];
        BinaryPrimitives.WriteUInt16BigEndian(subtable.AsSpan(0, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(subtable.AsSpan(2, 2), (ushort)subtable.Length);
        BinaryPrimitives.WriteUInt16BigEndian(subtable.AsSpan(6, 2), (ushort)(segments * 2));
        var endCodes = 14;
        var startCodes = endCodes + (segments * 2) + 2;
        var deltas = startCodes + (segments * 2);
        for (var index = 0; index < segments; index++)
        {
            var code = index < glyphs.Length ? (ushort)glyphs[index].Character : (ushort)0xFFFF;
            var delta = index < glyphs.Length ? (ushort)((index + 1 - code) & 0xFFFF) : (ushort)1;
            BinaryPrimitives.WriteUInt16BigEndian(subtable.AsSpan(endCodes + (index * 2), 2), code);
            BinaryPrimitives.WriteUInt16BigEndian(subtable.AsSpan(startCodes + (index * 2), 2), code);
            BinaryPrimitives.WriteUInt16BigEndian(subtable.AsSpan(deltas + (index * 2), 2), delta);
        }

        var table = new byte[12 + subtable.Length];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8, 4), 12);
        subtable.CopyTo(table, 12);
        return table;
    }

    private static byte[] Head()
    {
        var table = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(4, 4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(12, 4), 0x5F0F3CF5);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(18, 2), UnitsPerEm);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(36, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(38, 2), -200);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(40, 2), 2000);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(42, 2), 2000);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(46, 2), 8);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(48, 2), 2);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(50, 2), 1);
        return table;
    }

    private static byte[] Hhea(int glyphCount)
    {
        var table = new byte[36];
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(10, 2), 2100);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(34, 2), (ushort)glyphCount);
        return table;
    }

    private static byte[] Maxp(int glyphCount)
    {
        var table = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), (ushort)glyphCount);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(14, 2), 2);
        return table;
    }

    private static byte[] Os2((uint Character, int Width, int Height)[] glyphs)
    {
        var table = new byte[96];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(0, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), 400);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6, 2), 5);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(62, 2), 0x40);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(64, 2), (ushort)glyphs[0].Character);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(66, 2), (ushort)glyphs[^1].Character);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(68, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(70, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(74, 2), 800);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(76, 2), 200);
        return table;
    }

    private static byte[] Post()
    {
        var table = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(0, 4), 0x00030000);
        return table;
    }

    private static byte[] Assemble(SortedDictionary<string, byte[]> tables)
    {
        var directoryLength = 12 + (tables.Count * 16);
        var length = Align4(directoryLength) + tables.Values.Sum(table => Align4(table.Length));
        var font = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4, 2), (ushort)tables.Count);
        var power = 1;
        var log = 0;
        while (power * 2 <= tables.Count)
        {
            power *= 2;
            log++;
        }

        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6, 2), (ushort)(power * 16));
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8, 2), (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10, 2), (ushort)((tables.Count - power) * 16));
        var record = 12;
        var offset = Align4(directoryLength);
        var headOffset = 0;
        foreach (var (tag, data) in tables)
        {
            Encoding.ASCII.GetBytes(tag, font.AsSpan(record, 4));
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 4, 4), Checksum(data));
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 8, 4), (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 12, 4), (uint)data.Length);
            data.CopyTo(font, offset);
            headOffset = tag == "head" ? offset : headOffset;
            record += 16;
            offset += Align4(data.Length);
        }

        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headOffset + 8, 4), unchecked(0xB1B0AFBAU - Checksum(font)));
        return font;
    }

    private static uint Checksum(byte[] data)
    {
        uint sum = 0;
        for (var offset = 0; offset < data.Length; offset += 4)
        {
            uint word = 0;
            for (var index = 0; index < 4 && offset + index < data.Length; index++)
            {
                word |= (uint)data[offset + index] << (24 - (index * 8));
            }

            sum = unchecked(sum + word);
        }

        return sum;
    }

    private static int Align4(int value) => (value + 3) & ~3;
}
