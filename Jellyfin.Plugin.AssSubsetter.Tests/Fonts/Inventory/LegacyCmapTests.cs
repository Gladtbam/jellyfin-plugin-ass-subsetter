using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class LegacyCmapTests
{
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    [Theory]
    [InlineData(4, 'A', 0x41)] // A single byte.
    [InlineData(4, 0x4E2D, 0xA4A4)] // Big5.
    [InlineData(4, 0xE000, 0xFA40)] // The Big5 user-defined area, which Windows maps to the Private Use Area.
    [InlineData(3, 0x4E2D, 0xD6D0)] // GBK.
    [InlineData(2, 0x3042, 0x82A0)] // Shift-JIS.
    [InlineData(5, 0xAC00, 0xB0A1)] // Wansung.
    [InlineData(6, 0xAC00, 0x8861)] // Johab.
    public void Read_ShouldLookACharacterUpByItsCodeInTheCmapsCodePage(ushort encoding, int character, int code)
    {
        var cmap = CmapTables.Format4(((3, encoding), [((ushort)code, (ushort)code, 3)]));

        var legacy = LegacyCmap.Read(cmap);

        Assert.NotNull(legacy);
        AssertMappings(legacy.Mappings, ((uint)character, 3));
        Assert.True(legacy.Complete);
    }

    [Fact]
    public void Read_ShouldDrawOnlyCharactersThatEncodeToACode()
    {
        // Windows would best-fit U+00E9 to "e" without WC_NO_BEST_FIT_CHARS, and Big5 A2CC decodes to U+5341, which
        // encodes as A451: renderers reach neither code from those characters.
        var cmap = CmapTables.Format4(((3, 4), [(0x65, 0x65, 1), (0xA2CC, 0xA2CC, 2)]));

        var legacy = LegacyCmap.Read(cmap);

        Assert.NotNull(legacy);
        AssertMappings(legacy.Mappings, ('e', 1));
    }

    [Fact]
    public void Read_ShouldReadAHighByteMappingSubtable()
    {
        var cmap = CmapTables.Format2Big5((0x41, 1), (0xA440, 2), (0xA4A4, 3), (0xFA40, 4));

        var legacy = LegacyCmap.Read(cmap);

        Assert.NotNull(legacy);
        AssertMappings(legacy.Mappings, ('A', 1), (0x4E00, 2), (0x4E2D, 3), (0xE000, 4));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public void Read_ShouldUseTheFirstWindowsSubtableThatFreeTypeKeeps(bool firstMalformed, ushort expectedGlyph)
    {
        var cmap = CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, 2)]), ((3, 4), [(0xA4A4, 0xA4A4, 3)]));
        if (firstMalformed)
        {
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(FirstSubtable(cmap) + 6), 0); // No segments.
        }

        var legacy = LegacyCmap.Read(cmap);

        Assert.NotNull(legacy);
        AssertMappings(legacy.Mappings, (0x4E2D, expectedGlyph));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Read_ShouldLookGlyphIdsUpPastTheDeclaredLengthAsFarAsTheCmapTableAsFreeTypeDoes(int trimmed, bool readable)
    {
        // As in 華康圓體破音: Big5 F9D6, U+7881, is the last code, and its glyph ID lies past the declared length.
        var cmap = CmapTables.Format4ThroughGlyphArray((3, 4), 4, [(0xA4A4, 2), (0xF9D6, 3)]);

        var legacy = LegacyCmap.Read(cmap[..^trimmed]);

        if (readable)
        {
            Assert.NotNull(legacy);
            AssertMappings(legacy.Mappings, (0x4E2D, 2), (0x7881, 3));
        }
        else
        {
            // FreeType drops the subtable, and the font has no other.
            Assert.Null(legacy);
        }
    }

    [Fact]
    public void Read_ShouldRefuseAFirstSubtableOfAFormatItCannotRead()
    {
        // FreeType would keep it, and libass would look characters up there.
        var cmap = CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, 2)]), ((3, 4), [(0xA4A4, 0xA4A4, 3)]));
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(FirstSubtable(cmap)), 8);

        Assert.Null(LegacyCmap.Read(cmap));
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(3, 10)]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    public void Read_ShouldLeaveACmapWithAUnicodeOrSymbolSubtableToThatSubtable(ushort platform, ushort encoding)
    {
        var cmap = CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, 2)]), ((platform, encoding), [(0x41, 0x41, 1)]));

        Assert.Null(LegacyCmap.Read(cmap));
    }

    [Fact]
    public void Read_ShouldIgnoreMacintoshSubtables()
    {
        // libass selects a Windows cmap; a font with only Macintosh ones has none it converts characters for.
        Assert.Null(LegacyCmap.Read(CmapTables.Format4(((1, 2), [(0xA4A4, 0xA4A4, 2)]))));
    }

    [Fact]
    public void Read_ShouldLeaveOutACharacterWhoseCodeMapsToTwoGlyphs()
    {
        var cmap = CmapTables.Format4(((3, 4), [(0xA440, 0xA440, 1), (0xA4A4, 0xA4A4, 2), (0xA4A4, 0xA4A4, 3)]));

        var legacy = LegacyCmap.Read(cmap);

        Assert.NotNull(legacy);
        AssertMappings(legacy.Mappings, (0x4E00, 1));
        Assert.False(legacy.Complete);
    }

    [Theory]
    [InlineData(100, 1)]
    [InlineData(33000, 10)] // Too many unordered glyphs for format 4's 64 KiB.
    public void BuildUnicodeCmap_ShouldMapExactlyTheGivenCharacters(int count, ushort expectedEncoding)
    {
        var mappings = new Dictionary<uint, ushort>();
        for (var index = 0; index < count; index++)
        {
            // Runs of ten characters. In the small cmap half of them map to consecutive glyphs, which format 4 carries
            // by delta alone; the others, and every run of the large one, need its glyph array.
            var consecutive = count < 1000 && index % 50 < 25;
            mappings[0x3400 + (uint)(index + (index / 10))] = (ushort)(consecutive ? 1 + index : 1 + ((index * 37) % 4000));
        }

        mappings['A'] = 7;
        var cmap = LegacyCmap.BuildUnicodeCmap(mappings);
        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]);

        Assert.Equal(expectedEncoding, BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(6)));
        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal(1, inspected.ValidCmapCount);
        Assert.Equal(mappings.OrderBy(pair => pair.Key), inspected.UnicodeMappings.OrderBy(pair => pair.Key));
    }

    [Fact]
    public void ToUnicodeFont_ShouldReplaceOnlyTheCmap()
    {
        var legacy = GeneratedAnalysisFont.Create(CmapTables.Format2Big5((0x20, 1), (0xA4A4, 2), (0xFA40, 3)));
        var face = OpenTypeFontReader.Read(legacy).Faces[0];

        var unicode = OpenTypeFontReader.Read(Assert.IsType<byte[]>(LegacyCmap.ToUnicodeFont(face))).Faces[0];

        Assert.Equal(face.Tables.Keys.Order(), unicode.Tables.Keys.Order());
        Assert.All(face.Tables.Values.Where(table => table.Tag != _cmapTag), table => Assert.Equal(table.Data.ToArray(), unicode.Tables[table.Tag].Data.ToArray()));
        var cmap = unicode.Tables[_cmapTag];
        Assert.Equal(Checksum(cmap.Data.Span), cmap.Checksum);
        AssertMappings(FontFaceInspector.Inspect(unicode).UnicodeMappings, (0x20, 1), (0x4E2D, 2), (0xE000, 3));
        AssertMappings(FontFaceInspector.Inspect(face).UnicodeMappings, (0x20, 1), (0x4E2D, 2), (0xE000, 3));
    }

    [Fact]
    public void ToUnicodeFont_ShouldConvertOnlyTheRequestedLegacyFaceOfACollection()
    {
        var collection = TestFontBuilder.Collection(
            GeneratedAnalysisFont.Create(),
            GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, 2)]))));

        Assert.Null(LegacyCmap.ToUnicodeFont(collection, 0));
        Assert.Null(LegacyCmap.ToUnicodeFont(collection, 2));
        Assert.Null(LegacyCmap.ToUnicodeFont([1, 2, 3], 0));
        var converted = OpenTypeFontReader.Read(Assert.IsType<byte[]>(LegacyCmap.ToUnicodeFont(collection, 1)));
        Assert.False(converted.IsCollection);
        AssertMappings(FontFaceInspector.Inspect(converted.Faces[0]).UnicodeMappings, (0x4E2D, 2));
    }

    private static int FirstSubtable(byte[] cmap) => (int)BinaryPrimitives.ReadUInt32BigEndian(cmap.AsSpan(8));

    private static void AssertMappings(IReadOnlyDictionary<uint, ushort> actual, params (uint Scalar, ushort Glyph)[] expected)
        => Assert.Equal(expected.OrderBy(mapping => mapping.Scalar), actual.Select(pair => (pair.Key, pair.Value)).OrderBy(mapping => mapping.Key));

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        Span<byte> word = stackalloc byte[4];
        for (var index = 0; index < data.Length; index += 4)
        {
            word.Clear();
            data[index..Math.Min(index + 4, data.Length)].CopyTo(word);
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(word));
        }

        return sum;
    }
}
