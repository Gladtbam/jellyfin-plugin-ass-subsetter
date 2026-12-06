using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Native;

public sealed class HarfBuzzSubsetNativeTests
{
    // GeneratedAnalysisFont maps U+0020-0023 to glyphs 1-4.
    private const uint Space = 0x20;
    private const uint Exclamation = 0x21;

    [Fact]
    public void SubsetFont_ShouldKeepVerticalKanaForms()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = SingleSubstitution("vkna"));

        var subset = Subset(font, [Space]);

        Assert.True(HarfBuzzSubsetNative.HasFeature(Table(subset, "GSUB"), Tag("vkna")));
    }

    [Fact]
    public void SubsetFont_ShouldDropHintingThatLibassNeverRuns()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fpgm"] = [0xB0, 0x00, 0x2C];
            tables["prep"] = [0xB0, 0x00, 0x2C];
            tables["cvt "] = [0x00, 0x10, 0x00, 0x20];
        });

        var subset = Subset(font, [Space]);

        var tags = OpenTypeFontReader.Read(subset).Faces[0].Tables.Keys.Select(OpenTypeTag.ToString).ToArray();
        Assert.DoesNotContain("fpgm", tags);
        Assert.DoesNotContain("prep", tags);
        Assert.DoesNotContain("cvt ", tags);
    }

    [Fact]
    public void SubsetFont_ShouldKeepTheHintingThatFreeTypeRunsForTrickyFonts()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fpgm"] = [0xB0, 0x00, 0x2C];
            tables["prep"] = [0xB0, 0x00, 0x2C];
            tables["cvt "] = [0x00, 0x10, 0x00, 0x20];
        });

        var subset = HarfBuzzSubsetNative.SubsetFont(font, 0, [Space], new HarfBuzzSubsetOptions([], false) { KeepHinting = true }, NullLogger.Instance)!;

        // FreeType also recognises these fonts by the checksums of these tables, so they must stay byte for byte.
        Assert.Equal(new byte[] { 0xB0, 0x00, 0x2C }, Table(subset, "fpgm").ToArray());
        Assert.Equal(new byte[] { 0xB0, 0x00, 0x2C }, Table(subset, "prep").ToArray());
        Assert.Equal(new byte[] { 0x00, 0x10, 0x00, 0x20 }, Table(subset, "cvt ").ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SubsetFont_ShouldKeepALegacyKernTableOnlyWhenTheSubtitleKerns(bool kerning)
    {
        var font = GeneratedAnalysisFont.Create(modify: tables => tables["kern"] = KernPair(1, 2, -50));

        var subset = HarfBuzzSubsetNative.SubsetFont(font, 0, [Space, Exclamation], new HarfBuzzSubsetOptions([], kerning), NullLogger.Instance)!;

        var kern = Table(subset, "kern");
        Assert.Equal(kerning, kern.Length > 0);
        if (kerning)
        {
            // The table is copied byte for byte, so the glyph IDs it names must survive. Analysis relies on the copy
            // too: a subset misses exactly the pairs out of order that the original misses.
            Assert.Equal(KernPair(1, 2, -50), kern.ToArray());
            Assert.True(HarfBuzzSubsetNative.HasKerningPair(kern, new HashSet<uint> { 1, 2 }));
        }
    }

    [Fact]
    public void SubsetFont_ShouldKeepASymbolCmapThatLibassAddressesByLowByte()
    {
        var font = GeneratedAnalysisFont.Create(cmap: SymbolCmap(0xF020, 0xF023));

        var subset = Subset(font, [Exclamation]);

        Assert.True(HarfBuzzSubsetNative.IsSymbolEncoded(Table(subset, "cmap")));
        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]);
        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal((ushort)2, inspected.UnicodeMappings[Exclamation]);
        Assert.Equal((ushort)2, inspected.UnicodeMappings[0xF021]);
    }

    [Fact]
    public void SubsetFont_ShouldKeepTheSymbolGlyphsLibassFindsFromTheCmapsFirstCharacter()
    {
        // A symbol cmap starting at U+0420 is addressed from U+0400: libass looks '!' up at U+0421, glyph 2.
        var font = GeneratedAnalysisFont.Create(cmap: SymbolCmap(0x0420, 0x0423));

        var subset = Subset(font, [Exclamation]);

        Assert.Equal(2, FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]).UnicodeMappings[Exclamation]);
        Assert.Equal(520, Advance(subset, 2));
    }

    [Theory]
    [InlineData(0xF020, 0xF000U)]
    [InlineData(0x0420, 0x0400U)]
    [InlineData(0x0020, 0U)]
    [InlineData(0xE020, 0U)]
    public void ReadSymbolOffset_ShouldFollowLibass(int first, uint expected)
    {
        Assert.Equal(expected, FontFaceInspector.ReadSymbolOffset(SymbolCmap((ushort)first, (ushort)(first + 3))));
    }

    [Fact]
    public void SubsetFont_ShouldPinAVariableFontToTheRequestedWeight()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fvar"] = WeightFvar(100, 400, 900, 400, 700);
            tables["gvar"] = EmptyGvar(GeneratedAnalysisFont.GlyphCount);
        });

        var locations = HarfBuzzSubsetNative.ResolveAxisLocations(font, 0, 650);
        var subset = HarfBuzzSubsetNative.SubsetFont(font, 0, [Space], new HarfBuzzSubsetOptions(locations, false), NullLogger.Instance)!;

        Assert.Equal([new KeyValuePair<uint, float>(Tag("wght"), 700)], locations);
        Assert.Empty(Table(subset, "fvar").ToArray());
        Assert.Equal(700, FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]).Weight);
    }

    [Fact]
    public void ResolveAxisLocations_ShouldLeaveCff2FontsAtTheirDefaultInstance()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fvar"] = WeightFvar(100, 400, 900, 400, 700);
            tables["CFF2"] = [2, 0, 5, 0, 0];
        });

        Assert.Empty(HarfBuzzSubsetNative.ResolveAxisLocations(font, 0, 700));
    }

    [Theory]
    [InlineData(650, 700)]
    [InlineData(500, 400)]
    [InlineData(1000, 700)]
    public void ChooseAxisLocations_ShouldPickTheNearestNamedInstance(int requested, float expected)
    {
        var location = Assert.Single(HarfBuzzSubsetNative.ChooseAxisLocations(WeightFvar(100, 400, 900, 400, 700), requested));

        Assert.Equal(new KeyValuePair<uint, float>(Tag("wght"), expected), location);
    }

    [Fact]
    public void ChooseAxisLocations_ShouldClampTheWeightWithoutNamedInstancesAndIgnoreFontsWithoutAWeightAxis()
    {
        Assert.Equal([new KeyValuePair<uint, float>(Tag("wght"), 900)], HarfBuzzSubsetNative.ChooseAxisLocations(WeightFvar(100, 400, 900), 1000));
        Assert.Empty(HarfBuzzSubsetNative.ChooseAxisLocations(WeightFvar(75, 100, 125, tag: "wdth"), 700));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(700)]
    public void ChooseAxisLocations_ShouldLeaveAWeightAxisOffTheWeightScaleAtItsDefault(int requested)
    {
        // Skia's wght runs from 0.48 to 3.2; clamping a weight class into it always lands on Black.
        Assert.Empty(HarfBuzzSubsetNative.ChooseAxisLocations(WeightFvar(0.48f, 1, 3.2f, 0.48f, 1.95f, 3.2f), requested));
        Assert.Empty(HarfBuzzSubsetNative.ChooseAxisLocations(WeightFvar(0.48f, 1, 3.2f), requested));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(700)]
    public void ResolveAxisLocations_ShouldLeaveSkiaAtItsDefaultInstance(int requested)
    {
        const string Path = "/System/Library/Fonts/Supplemental/Skia.ttf";
        Assert.SkipUnless(File.Exists(Path), "Skia ships only with macOS.");

        Assert.Empty(HarfBuzzSubsetNative.ResolveAxisLocations(File.ReadAllBytes(Path), 0, requested));
    }

    [Fact]
    public void SubsetFont_ShouldDeclareTheStyleOfThePinnedInstance()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fvar"] = WeightFvar(100, 400, 900);
            tables["gvar"] = EmptyGvar(GeneratedAnalysisFont.GlyphCount);
        });

        // HarfBuzz would write the pinned 650 as the weight class and leave the upright default's italic bits.
        var options = new HarfBuzzSubsetOptions([new KeyValuePair<uint, float>(Tag("wght"), 650)], false) { InstanceStyle = new HarfBuzzInstanceStyle(600, 3, true) };
        var subset = HarfBuzzSubsetNative.SubsetFont(font, 0, [Space], options, NullLogger.Instance)!;

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]);
        Assert.Equal((600, 3, true), (inspected.Weight, inspected.Width, inspected.IsItalic));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(Table(subset, "head")[44..]) & 2);
        AssertChecksums(subset);
    }

    [Fact]
    public void SubsetFont_ShouldKeepTheDefaultStyleWhenItCannotPinTheInstance()
    {
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fvar"] = WeightFvar(100, 400, 900);
            tables["gvar"] = EmptyGvar(GeneratedAnalysisFont.GlyphCount);
        });

        // The font has no wdth axis, so the subset falls back to the default instance, whose style it keeps.
        var options = new HarfBuzzSubsetOptions([new KeyValuePair<uint, float>(Tag("wdth"), 75)], false) { InstanceStyle = new HarfBuzzInstanceStyle(700, 3, true) };
        var subset = HarfBuzzSubsetNative.SubsetFont(font, 0, [Space], options, NullLogger.Instance)!;

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]);
        Assert.Equal((400, 5, false), (inspected.Weight, inspected.Width, inspected.IsItalic));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SubsetFont_ShouldGiveAFaceWithOnlyALegacyCmapAUnicodeCmap(bool inCollection)
    {
        // Big5 A4A4 is U+4E2D and the user-defined FA40 is U+E000; hb-subset alone would keep no mapping of either.
        var legacy = GeneratedAnalysisFont.Create(CmapTables.Format2Big5((0x20, 1), (0xA4A4, 2), (0xFA40, 4)));
        var font = inCollection ? TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), legacy) : legacy;

        var subset = HarfBuzzSubsetNative.SubsetFont(font, inCollection ? 1U : 0U, [0x4E2D, 0xE000], NullLogger.Instance);

        Assert.NotNull(subset);
        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]);
        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.True(inspected.ValidCmapCount > 0);
        Assert.Equal([0x4E2DU, 0xE000U], inspected.UnicodeMappings.Keys.Order());
        Assert.Equal(520, Advance(subset, inspected.UnicodeMappings[0x4E2D]));
        Assert.Equal(540, Advance(subset, inspected.UnicodeMappings[0xE000]));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 0xFFFE - 44)]
    public void SubsetFont_ShouldKeepCharactersWhoseGlyphIdsLiePastTheirFormat4SubtablesDeclaredLength(bool inCollection, int padding)
    {
        // As U+FFE4 and U+FFE5 in DCAiG-W5: FreeType finds their glyph IDs past a length declared four bytes short, and
        // HarfBuzz 8.3 alone would not.
        var font = GeneratedAnalysisFont.Create(CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x4E2D, 1), (0xFFE5, 3)], padding));
        font = inCollection ? TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), font) : font;

        var subset = HarfBuzzSubsetNative.SubsetFont(font, inCollection ? 1U : 0U, [0x4E2D, 0xFFE5], NullLogger.Instance);

        Assert.NotNull(subset);
        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]);
        Assert.Equal([0x4E2DU, 0xFFE5U], inspected.UnicodeMappings.Keys.Order());
        Assert.Equal(510, Advance(subset, inspected.UnicodeMappings[0x4E2D]));
        Assert.Equal(530, Advance(subset, inspected.UnicodeMappings[0xFFE5]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SubsetFont_ShouldKeepTheHintingProgramsOnlyOfAFaceWithOnlyALegacyCmap(bool legacy)
    {
        // Such a font was made for GDI, which runs them, and some assemble their strokes there.
        var cmap = legacy ? CmapTables.Format2Big5((0xA4A4, 2)) : CmapTables.Format4(((3, 1), [(0x4E2D, 0x4E2D, 2)]));
        var font = GeneratedAnalysisFont.Create(cmap, tables =>
        {
            tables["fpgm"] = [0xB0, 0x00, 0x2C];
            tables["prep"] = [0xB0, 0x00, 0x2C];
            tables["cvt "] = [0x00, 0x10, 0x00, 0x20];
        });

        var subset = Subset(font, [0x4E2D]);

        Assert.Equal(legacy, Table(subset, "fpgm").Length > 0);
        Assert.Equal(legacy, Table(subset, "prep").Length > 0);
        Assert.Equal(legacy, Table(subset, "cvt ").Length > 0);
    }

    private static byte[] Subset(byte[] font, uint[] codepoints)
        => HarfBuzzSubsetNative.SubsetFont(font, 0, codepoints, NullLogger.Instance) ?? throw new InvalidOperationException("Subsetting failed.");

    private static ReadOnlySpan<byte> Table(byte[] font, string tag)
        => OpenTypeFontReader.Read(font).Faces[0].Tables.TryGetValue(OpenTypeTag.FromString(tag), out var table) ? table.Data.Span : [];

    private static uint Tag(string tag) => OpenTypeTag.FromString(tag);

    /// <summary>A glyph's advance: the generated glyphs have no outlines, so whether hb-subset kept one shows here.</summary>
    private static int Advance(byte[] font, int glyph)
    {
        var metrics = BinaryPrimitives.ReadUInt16BigEndian(Table(font, "hhea")[34..]);
        return BinaryPrimitives.ReadUInt16BigEndian(Table(font, "hmtx")[(Math.Min(glyph, metrics - 1) * 4)..]);
    }

    /// <summary>Checks every table checksum and head.checkSumAdjustment, which must hold after the style is patched.</summary>
    private static void AssertChecksums(byte[] font)
    {
        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var table = 0; table < tableCount; table++)
        {
            var record = font.AsSpan(12 + (table * 16), 16);
            var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
            var data = new byte[(length + 3) & ~3];
            font.AsSpan(offset, length).CopyTo(data);
            if (BinaryPrimitives.ReadUInt32BigEndian(record) == Tag("head"))
            {
                data.AsSpan(8, 4).Clear();
            }

            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(record[4..]), Sum(data));
        }

        Assert.Equal(0xB1B0AFBAu, Sum(font));

        static uint Sum(byte[] data)
        {
            uint sum = 0;
            for (var index = 0; index + 4 <= data.Length; index += 4)
            {
                sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(index)));
            }

            return sum;
        }
    }

    /// <summary>A GSUB whose only feature substitutes glyph 1 with glyph 2.</summary>
    private static byte[] SingleSubstitution(string feature)
    {
        var table = new byte[68];
        var span = table.AsSpan();
        Write16(span, 0, 1, 0, 10, 30, 44);
        Write16(span, 10, 1);
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], Tag("DFLT"));
        Write16(span, 16, 8, 4, 0, 0, 0xFFFF, 1, 0);
        Write16(span, 30, 1);
        BinaryPrimitives.WriteUInt32BigEndian(span[32..], Tag(feature));
        Write16(span, 36, 8, 0, 1, 0);
        Write16(span, 44, 1, 4, 1, 0, 1, 8, 1, 6, 1, 1, 1, 1);
        return table;
    }

    private static byte[] KernPair(ushort left, ushort right, short value)
    {
        var table = new byte[24];
        Write16(table, 0, 0, 1, 0, 20, 0x0001, 1, 6, 0, 0, left, right, unchecked((ushort)value));
        return table;
    }

    private static byte[] SymbolCmap(ushort first, ushort last)
    {
        var table = new byte[12 + 32];
        Write16(table, 0, 0, 1, 3, 0, 0, 12);
        Write16(table, 12, 4, 32, 0, 4, 4, 1, 0, last, 0xFFFF, 0, first, 0xFFFF, unchecked((ushort)(1 - first)), 1, 0, 0);
        return table;
    }

    private static byte[] WeightFvar(float minimum, float defaultValue, float maximum, params float[] instances)
        => WeightFvar(minimum, defaultValue, maximum, "wght", instances);

    private static byte[] WeightFvar(float minimum, float defaultValue, float maximum, string tag, params float[] instances)
    {
        var table = new byte[16 + 20 + (instances.Length * 8)];
        Write16(table, 0, 1, 0, 16, 2, 1, 20, (ushort)instances.Length, 8);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(16), Tag(tag));
        BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(20), (int)(minimum * 65536));
        BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(24), (int)(defaultValue * 65536));
        BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(28), (int)(maximum * 65536));
        Write16(table, 32, 0, 256);
        for (var index = 0; index < instances.Length; index++)
        {
            Write16(table, 36 + (index * 8), (ushort)(257 + index), 0);
            BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(40 + (index * 8)), (int)(instances[index] * 65536));
        }

        return table;
    }

    private static byte[] EmptyGvar(int glyphCount)
    {
        var length = 20 + ((glyphCount + 1) * 2);
        var table = new byte[length];
        Write16(table, 0, 1, 0, 1, 0);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8), (uint)length);
        Write16(table, 12, (ushort)glyphCount, 0);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(16), (uint)length);
        return table;
    }

    private static void Write16(Span<byte> target, int offset, params ushort[] values)
    {
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(target[(offset + (index * 2))..], values[index]);
        }
    }
}
