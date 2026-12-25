using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontFaceInspectorTests
{
    [Fact]
    public void Inspect_ShouldReadDefaultAndNonDefaultVariationMappings()
    {
        // Default A+FE0F uses the ordinary glyph; non-default B+FE0F uses glyph 3.
        byte[] cmap = [0, 0, 0, 2, 0, 3, 0, 10, 0, 0, 0, 20, 0, 0, 0, 5, 0, 0, 0, 48,
            0, 12, 0, 0, 0, 0, 0, 28, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 65, 0, 0, 0, 66, 0, 0, 0, 2,
            0, 14, 0, 0, 0, 38, 0, 0, 0, 1, 0, 254, 15, 0, 0, 0, 21, 0, 0, 0, 29,
            0, 0, 0, 1, 0, 0, 65, 0, 0, 0, 0, 1, 0, 0, 66, 0, 3];
        var font = TestFontBuilder.Sfnt().WithName("UVS Fixture").WithTable("cmap", cmap).Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Collection(inspected.VariationMappings,
            mapping => Assert.Equal(new UnicodeVariationMapping(0x41, 0xfe0f, null), mapping),
            mapping => Assert.Equal(new UnicodeVariationMapping(0x42, 0xfe0f, 3), mapping));
    }

    [Fact]
    public void Inspect_ShouldRefuseMalformedVariationEvidenceEvenWithValidOrdinaryCmap()
    {
        var font = TestFontBuilder.Sfnt().WithName("UVS Fixture").WithCmapFormat12And14(0x41, 0x42, 0xfe0f).Build();
        var face = OpenTypeFontReader.Read(font).Faces[0];
        var cmap = face.Tables[OpenTypeTag.FromString("cmap")];
        font[cmap.Offset + 68] = 255; // non-default UVS offset points beyond format 14.

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.False(inspected.IsClassifiable);
    }

    [Fact]
    public void Inspect_ShouldExtractLookupStyleCoverageAndVariationEvidence()
    {
        var font = TestFontBuilder.Sfnt()
            .WithHead(0)
            .WithName("Example Sans")
            .WithStyleMetadata(weight: 650, width: 7, italic: true, fixedPitch: true)
            .WithCmapFormat12(0x1f600, 0x1f601)
            .WithSingleVariationAxis("wght", 100, 400, 900)
            .Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable);
        Assert.Equal("Example Sans", inspected.FamilyName);
        Assert.Equal(650, inspected.Weight);
        Assert.Equal(7, inspected.Width);
        Assert.True(inspected.IsItalic);
        Assert.True(inspected.IsFixedPitch);
        Assert.Equal("0", inspected.HeadRevision);
        Assert.Equal("TEST", inspected.VendorId);
        Assert.Contains(inspected.UnicodeCoverage, range => range.Start == 0x1f600 && range.End == 0x1f601);
        var axis = Assert.Single(inspected.VariationAxes);
        Assert.Equal("wght", OpenTypeTag.ToString(axis.Tag));
        Assert.Equal(400, axis.DefaultValue);
    }

    [Fact]
    public void Inspect_ShouldPreferTypographicNamesAndCountVariationSelectors()
    {
        var font = TestFontBuilder.Sfnt()
            .WithNames((1, "Legacy Family"), (2, "Regular"), (6, "ExamplePS"), (16, "Typographic Family"), (17, "Display"))
            .WithCmapFormat12And14(0x41, 0x42, 0xfe0f)
            .Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.Equal("Typographic Family", inspected.FamilyName);
        Assert.Equal("Display", inspected.StyleName);
        Assert.Contains("ExamplePS", inspected.Names);
        Assert.Equal([0xfe0fU], inspected.VariationSelectors);
        Assert.Equal(2, inspected.ValidCmapCount);
    }

    [Fact]
    public void Inspect_ShouldReadBmpCoverageFromCmapFormat4()
    {
        var font = TestFontBuilder.Sfnt()
            .WithName("BMP Example")
            .WithCmapFormat4(0x20, 0x7e)
            .Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable);
        Assert.Contains(inspected.UnicodeCoverage, range => range.Start == 0x20 && range.End == 0x7e);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inspect_ShouldIgnoreValidMacintoshCmapButRejectInvalidRecordOffset(bool invalidMacOffset)
    {
        var unicodeFont = TestFontBuilder.Sfnt().WithCmapFormat12(0x41, 0x42).Build();
        var unicodeCmap = OpenTypeFontReader.Read(unicodeFont).Faces[0]
            .Tables[OpenTypeTag.FromString("cmap")].Data.ToArray();
        var cmap = new byte[58];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 10);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 20);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(14, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(16, 4), invalidMacOffset ? uint.MaxValue : 48);
        unicodeCmap.AsSpan(12, 28).CopyTo(cmap.AsSpan(20));
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(48, 2), 6);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(50, 2), 10);
        var font = TestFontBuilder.Sfnt().WithName("Unicode and Macintosh")
            .WithTable("cmap", cmap).Build();
        var face = OpenTypeFontReader.Read(font).Faces[0];

        var inspected = FontFaceInspector.Inspect(face);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal(!invalidMacOffset, inspected.IsMappingComplete);
        Assert.Equal(1, inspected.ValidCmapCount);
        Assert.Equal(!invalidMacOffset, FontFingerprintBuilder.BuildFace(face).IsSemanticEvidenceComplete);
    }

    [Fact]
    public void Inspect_ShouldRefuseClassificationWhenCmapEvidenceIsMalformed()
    {
        var font = TestFontBuilder.Sfnt()
            .WithName("Broken Example")
            .WithTable("cmap", [0, 0, 0, 1])
            .Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.False(inspected.IsClassifiable);
        Assert.Empty(inspected.UnicodeCoverage);
        Assert.NotNull(inspected.Error);
        Assert.NotEmpty(inspected.Error);
    }
    [Fact]
    public void Inspect_ShouldExplainACmapWithOnlyMacintoshLegacySubtables()
    {
        var font = TestFontBuilder.Sfnt().WithName("Legacy Example").WithCmapFormat4(0x20, 0x7e).Build();
        var cmap = OpenTypeFontReader.Read(font).Faces[0].Tables[OpenTypeTag.FromString("cmap")];
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(cmap.Offset + 4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(cmap.Offset + 6, 2), 2); // Macintosh Traditional Chinese.

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.False(inspected.IsClassifiable);
        Assert.Contains("legacy cmap", inspected.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Inspect_ShouldCoverAWindowsLegacyCmapByItsCodePageWithoutCountingItAsAUnicodeCmap()
    {
        var font = GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 4), [(0x20, 0x20, 1), (0xA4A4, 0xA4A4, 2), (0xFA40, 0xFA40, 3)])));

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.True(inspected.IsMappingComplete);
        Assert.Equal(0, inspected.ValidCmapCount);
        Assert.True(inspected.MapsThroughLegacyCmap);
        Assert.False(FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create()).Faces[0]).MapsThroughLegacyCmap);
        Assert.Equal([new UnicodeRange(0x20, 0x20), new UnicodeRange(0x4E2D, 0x4E2D), new UnicodeRange(0xE000, 0xE000)], inspected.UnicodeCoverage);
        Assert.Equal([(0x20U, (ushort)1), (0x4E2DU, (ushort)2), (0xE000U, (ushort)3)], inspected.UnicodeMappings.Select(pair => (pair.Key, pair.Value)).Order());
    }

    [Fact]
    public void Inspect_ShouldCoverASymbolCmapAtBothAddressesLibassLooksUp()
    {
        var font = TestFontBuilder.Sfnt().WithName("Symbol Example").WithCmapFormat4(0xF020, 0xF07E).Build();
        var cmap = OpenTypeFontReader.Read(font).Faces[0].Tables[OpenTypeTag.FromString("cmap")];
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(cmap.Offset + 4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(cmap.Offset + 6, 2), 0); // Windows symbol.

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal([new UnicodeRange(0x20, 0x7E), new UnicodeRange(0xF020, 0xF07E)], inspected.UnicodeCoverage);
        Assert.Equal(inspected.UnicodeMappings[0xF041], inspected.UnicodeMappings['A']);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inspect_ShouldReadASymbolCmapBesideAnotherPlatformsOnlyWhenWindowsHasNoUnicodeCmap(bool windowsUnicode)
    {
        // Hoefler Text Ornaments has both; libass draws it through the Windows symbol cmap, as U+F021 for '!'.
        ((ushort, ushort), (ushort, ushort, ushort)[]) unicode = ((0, 3), [(0x2701, 0x2703, 1)]);
        ((ushort, ushort), (ushort, ushort, ushort)[]) symbol = ((3, 0), [(0xF020, 0xF022, 1)]);
        ((ushort, ushort), (ushort, ushort, ushort)[]) windows = ((3, 1), [(0x2701, 0x2703, 1)]);
        var cmap = CmapTables.Format4(windowsUnicode ? [unicode, symbol, windows] : [unicode, symbol]);
        var font = GeneratedAnalysisFont.Create(cmap);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal(windowsUnicode ? null : 0xF000U, CmapReader.ReadSymbolOffset(cmap));
        Assert.Equal(windowsUnicode ? [new UnicodeRange(0x2701, 0x2703)] : [new UnicodeRange(0x20, 0x22), new UnicodeRange(0xF020, 0xF022)], inspected.UnicodeCoverage);
    }

    [Theory]
    [InlineData(0, false, 400)]
    [InlineData(0, true, 700)]
    [InlineData(1, false, 100)]
    [InlineData(4, false, 350)]
    [InlineData(5, false, 400)]
    [InlineData(6, false, 600)]
    [InlineData(9, false, 900)]
    [InlineData(10, false, 10)]
    [InlineData(300, true, 300)]
    public void Inspect_ShouldReadWeightClassesAsLibassDoes(int weightClass, bool bold, int expected)
    {
        var os2 = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(4), (ushort)weightClass);
        BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(6), 5);
        BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(62), (ushort)(0x200 | (bold ? 0x20 : 0)));
        var font = TestFontBuilder.Sfnt().WithName("Weight").WithCmapFormat4(0x20, 0x7e).WithTable("OS/2", os2).Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal((expected, 5, true), (inspected.Weight, inspected.Width, inspected.IsItalic));
    }

    [Theory]
    [InlineData(0, 400, false)]
    [InlineData(1, 700, false)]
    [InlineData(2, 400, true)]
    [InlineData(3, 700, true)]
    public void Inspect_ShouldReadTheStyleFromTheHeadTableWithoutAnOs2Table(int macStyle, int weight, bool italic)
    {
        // As the faces of the Mac's Courier.ttc are told apart.
        var head = new byte[54];
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18), 1000);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(44), (ushort)macStyle);
        var font = TestFontBuilder.Sfnt().WithName("Old Mac").WithCmapFormat4(0x20, 0x7e).WithTable("head", head).Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal((weight, 5, italic), (inspected.Weight, inspected.Width, inspected.IsItalic));
    }

    [Fact]
    public void Inspect_ShouldLeaveOutOnlyTheNameRecordsItCannotRead()
    {
        var name = NameTable((3, 1, 0x0409, 1, [0, 0x41, 0, 0x42, 0, 0]), (3, 1, 0x0409, 2, [0, 0x43]));
        // The second record's value starts past the end of the table.
        BinaryPrimitives.WriteUInt16BigEndian(name.AsSpan(6 + 12 + 10), 0x7FFF);
        var font = TestFontBuilder.Sfnt().WithTable("name", name).WithCmapFormat4(0x20, 0x7e).Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal("AB", inspected.FamilyName);
        Assert.Single(inspected.NameRecords);
    }

    [Theory]
    [InlineData(0x41, 0x42)]
    [InlineData(0x30, 0x31)]
    public void Inspect_ShouldRefuseFormat12GroupsOutOfOrderAsFreeTypeDoes(uint start, uint end)
    {
        var cmap = new byte[12 + 16 + 24];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6), 10);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), 12);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12), 12);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(16), 40);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(24), 2);
        uint[] groups = [0x41, 0x42, 1, start, end, 1];
        for (var index = 0; index < groups.Length; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(28 + (index * 4)), groups[index]);
        }

        var font = TestFontBuilder.Sfnt().WithName("Unordered").WithTable("cmap", cmap).Build();

        Assert.False(FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]).IsClassifiable);
    }

    [Fact]
    public void Inspect_ShouldDecodeLegacyWindowsAndMacintoshNameEncodings()
    {
        // GBK "A宋体" stored as 16-bit units, as Windows PRC fonts store it, and Mac Roman "Café".
        var font = TestFontBuilder.Sfnt()
            .WithTable("name", NameTable((3, 3, 0x0804, 1, [0x00, 0x41, 0xCB, 0xCE, 0xCC, 0xE5]), (1, 0, 0, 4, [0x43, 0x61, 0x66, 0x8E])))
            .WithCmapFormat4(0x20, 0x7e)
            .Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal("A宋体", inspected.FamilyName);
        Assert.Contains("Café", inspected.Names);
    }

    [Fact]
    public void Decode_ShouldRejectBytesInvalidForTheirEncoding()
    {
        Assert.Null(FontNameDecoder.Decode(3, 2, 0x0411, [0x00, 0x81, 0x00, 0x20])); // A lone ShiftJIS lead byte.
        Assert.Null(FontNameDecoder.Decode(3, 1, 0x0409, [0x00]));
        Assert.Equal("Ж", FontNameDecoder.Decode(1, 7, 0, [0x86]));
    }

    [Fact]
    public void Inspect_ShouldExposeMalformedUnicodeSubtableReason()
    {
        var font = TestFontBuilder.Sfnt().WithName("Malformed Example").WithCmapFormat4(0x20, 0x7e).Build();
        var cmap = OpenTypeFontReader.Read(font).Faces[0].Tables[OpenTypeTag.FromString("cmap")];
        var subtableOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(cmap.Offset + 8, 4));
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(cmap.Offset + subtableOffset + 2, 2), 18);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.False(inspected.IsClassifiable);
        Assert.Contains("cmap format 4", inspected.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Inspect_ShouldLookFormat4GlyphIdsUpPastTheDeclaredLengthAsFarAsTheCmapTableAsFreeTypeDoes(int trimmed, bool readable)
    {
        // The subtable declares a length four bytes short of its glyph IDs; FreeType refuses one that runs past the table.
        var cmap = CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x20, 1), (0x21, 3)]);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap[..^trimmed])).Faces[0]);

        Assert.Equal(readable, inspected.IsClassifiable);
        if (readable)
        {
            Assert.True(inspected.IsMappingComplete);
            Assert.Equal([(0x20u, (ushort)1), (0x21u, (ushort)3)], inspected.UnicodeMappings.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));
        }
        else
        {
            Assert.Contains("cmap format 4 glyph array", inspected.Error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0xFFFC, true)]
    [InlineData(0xFFFE, false)]
    public void Inspect_ShouldLookNoFormat4GlyphIdUpPast64KiBOfItsSubtable(int glyphIdOffset, bool readable)
    {
        // No length a copy could declare would make HarfBuzz find a glyph ID past 64 KiB.
        var cmap = CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x20, 2)], padding: glyphIdOffset - 32);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]);

        Assert.Equal(readable, inspected.IsClassifiable);
        Assert.Equal(readable ? [0x20u] : [], inspected.UnicodeMappings.Keys);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    public void Inspect_ShouldCutAFormat4LengthThatRunsPastTheCmapTableAsFreeTypeAndHarfBuzzDo(int excess)
    {
        // One format 4 subtable mapping U+0020-U+0023 to glyphs 1-4, whose declared length may overrun the table.
        var cmap = new byte[44];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), 12);
        var subtable = cmap.AsSpan(12);
        BinaryPrimitives.WriteUInt16BigEndian(subtable, 4);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[2..], (ushort)(32 + excess));
        BinaryPrimitives.WriteUInt16BigEndian(subtable[6..], 4);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[8..], 4);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[10..], 1);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[14..], 0x23);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[16..], 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[20..], 0x20);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[22..], 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(subtable[24..], unchecked((ushort)(1 - 0x20)));
        BinaryPrimitives.WriteUInt16BigEndian(subtable[26..], 1);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal([new UnicodeRange(0x20, 0x23)], inspected.UnicodeCoverage);
        Assert.Equal((ushort)4, inspected.UnicodeMappings[0x23]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inspect_ShouldLeaveOutACharacterOneOfTwoOverlappingFormat4SegmentsLeavesUnmapped(bool mappedLast)
    {
        // One of the two segments that hold U+0022 maps it to glyph 0, and that is the one hb-subset finds.
        var cmap = CmapTables.Format4(((3, 1), mappedLast ? [(0x20, 0x21, 1), (0x22, 0x22, 0), (0x22, 0x23, 3)] : [(0x20, 0x22, 1), (0x22, 0x23, 0)]));
        var font = GeneratedAnalysisFont.Create(cmap);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);
        var subset = Assert.IsType<byte[]>(HarfBuzzSubsetNative.SubsetFont(font, 0, [0x20, 0x22, 0x23], NullLogger.Instance));

        Assert.DoesNotContain(0x22U, FontFaceInspector.Inspect(OpenTypeFontReader.Read(subset).Faces[0]).UnicodeMappings.Keys);
        Assert.Equal([new UnicodeRange(0x20, 0x21), new UnicodeRange(0x23, 0x23)], inspected.UnicodeCoverage);
        Assert.DoesNotContain(0x22U, inspected.UnicodeMappings.Keys);
        Assert.False(inspected.IsMappingComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inspect_ShouldLeaveOutOnlyTheCharacterOverlappingFormat4SegmentsMapToTwoGlyphs(bool agree)
    {
        // U+0022 ends the first segment as glyph 3 and starts the second as glyph 3 or 2.
        var cmap = CmapTables.Format4(((3, 1), [(0x20, 0x22, 1), (0x22, 0x23, agree ? (ushort)3 : (ushort)2)]));
        var face = OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0];

        var inspected = FontFaceInspector.Inspect(face);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal(1, inspected.ValidCmapCount);
        Assert.Equal(agree, inspected.IsMappingComplete);
        Assert.Equal(agree ? [new UnicodeRange(0x20, 0x23)] : [new UnicodeRange(0x20, 0x21), new UnicodeRange(0x23, 0x23)], inspected.UnicodeCoverage);
        Assert.Equal(
            agree ? [(0x20u, (ushort)1), (0x21u, (ushort)2), (0x22u, (ushort)3), (0x23u, (ushort)4)] : [(0x20u, (ushort)1), (0x21u, (ushort)2), (0x23u, (ushort)3)],
            inspected.UnicodeMappings.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));

        // Mappings that leave a character out cannot stand for the cmap when fonts are compared.
        Assert.Equal(agree, FontFingerprintBuilder.BuildFace(face).IsSemanticEvidenceComplete);
    }

    [Fact]
    public void Inspect_ShouldLeaveOutTheCharactersTwoUnicodeSubtablesMapToDifferentGlyphs()
    {
        var cmap = CmapTables.Format4(((0, 3), [(0x20, 0x23, 1)]), ((3, 1), [(0x20, 0x21, 1), (0x22, 0x22, 4), (0x23, 0x23, 3)]));

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal(2, inspected.ValidCmapCount);
        Assert.False(inspected.IsMappingComplete);
        Assert.Equal([new UnicodeRange(0x20, 0x21)], inspected.UnicodeCoverage);
        Assert.Equal([0x20u, 0x21u], inspected.UnicodeMappings.Keys.Order());
    }

    [Fact]
    public void Inspect_ShouldNotLeaveOutCharactersForTheContradictionsOfASubtableItExcludes()
    {
        // The first subtable maps U+0021 to two glyphs, then fails on a glyph array reference past its end.
        var cmap = CmapTables.Format4(((0, 3), [(0x20, 0x21, 1), (0x21, 0x21, 3), (0x30, 0x30, 1)]), ((3, 1), [(0x20, 0x21, 1)]));
        var firstSubtable = 4 + (2 * 8);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(firstSubtable + 16 + (6 * 4) + (2 * 2)), 0xFFF0);

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.Equal(1, inspected.ValidCmapCount);
        Assert.False(inspected.IsMappingComplete);
        Assert.Equal([new UnicodeRange(0x20, 0x21)], inspected.UnicodeCoverage);
        Assert.Equal((ushort)2, inspected.UnicodeMappings[0x21]);
    }

    [Theory]
    [InlineData(4, 0xD7FEu, 0xD801u, 0xD7FEu, 0xD7FFu)]
    [InlineData(12, 0xDFFEu, 0xE001u, 0xE000u, 0xE001u)]
    public void Inspect_ShouldLeaveSurrogatesOutOfTheCoverage(int format, uint start, uint end, uint coveredStart, uint coveredEnd)
    {
        var builder = TestFontBuilder.Sfnt().WithName("Surrogate Example");
        var font = (format == 4 ? builder.WithCmapFormat4((ushort)start, (ushort)end) : builder.WithCmapFormat12(start, end)).Build();

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.True(inspected.IsClassifiable, inspected.Error);
        Assert.False(inspected.IsMappingComplete);
        Assert.Equal([new UnicodeRange(coveredStart, coveredEnd)], inspected.UnicodeCoverage);
        Assert.Equal([coveredStart, coveredEnd], inspected.UnicodeMappings.Keys.Order());
    }

    [Fact]
    public void InspectForInventory_ShouldStoreTheSameEvidenceAsAFullInspection()
    {
        byte[] defaultFont;
        using (var stream = SKTypeface.Default.OpenStream())
        using (var data = SKData.Create(stream))
        {
            defaultFont = data.ToArray();
        }

        byte[][] fonts =
        [
            defaultFont,
            WithCmapOf(TestFontBuilder.Sfnt().WithCmapFormat4(0x20, 0x7e)),
            WithCmapOf(TestFontBuilder.Sfnt().WithCmapFormat4(0xF020, 0xF07E)),
            WithCmapOf(TestFontBuilder.Sfnt().WithCmapFormat12(0x1F400, 0x1F600)),
            WithCmapOf(TestFontBuilder.Sfnt().WithCmapFormat12And14(0x41, 0x42, 0xfe0f)),
            GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 1), [(0x20, 0x22, 1), (0x22, 0x23, 2)]))),
            GeneratedAnalysisFont.Create(CmapTables.Format2Big5((0x20, 1), (0xA4A4, 2), (0xFA40, 3))),
            GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 4), [(0xA440, 0xA440, 1), (0xA4A4, 0xA4A4, 2), (0xA4A4, 0xA4A4, 3)])))
        ];

        // Skia opens a font only with the tables the generated one has.
        static byte[] WithCmapOf(TestFontBuilder builder)
            => GeneratedAnalysisFont.Create(OpenTypeFontReader.Read(builder.Build()).Faces[0].Tables[OpenTypeTag.FromString("cmap")].Data.ToArray());

        foreach (var font in fonts)
        {
            using var data = SKData.CreateCopy(font);
            var face = OpenTypeFontReader.Read(font).Faces[0];

            var full = FontFaceInspector.Inspect(face);
            var inventory = FontFaceInspector.InspectForInventory(data, face);

            Assert.True(full.IsClassifiable, full.Error);
            Assert.True(inventory.IsClassifiable, inventory.Error);
            Assert.Equal(full.FamilyName, inventory.FamilyName);
            Assert.Equal(full.StyleName, inventory.StyleName);
            Assert.Equal(full.Names, inventory.Names);
            Assert.Equal(full.NameRecords, inventory.NameRecords);
            Assert.Equal(full.UnicodeCoverage, inventory.UnicodeCoverage);
            Assert.Equal(full.VariationSelectors, inventory.VariationSelectors);
            Assert.Equal(full.IsMappingComplete, inventory.IsMappingComplete);
            Assert.Equal(full.ValidCmapCount, inventory.ValidCmapCount);
            Assert.Equal((full.Weight, full.Width, full.IsItalic, full.Technology, full.UnitsPerEm, full.Version), (inventory.Weight, inventory.Width, inventory.IsItalic, inventory.Technology, inventory.UnitsPerEm, inventory.Version));
        }
    }

    [Fact]
    public void InspectForInventory_ShouldClassifyACollectionFacePastTheFirstAsTheSameFaceOnItsOwn()
    {
        // Skia's macOS backend opens no collection index above 0 by itself, from memory, a stream or a file.
        var alone = DefaultFont();
        var collection = TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), alone);
        var faces = OpenTypeFontReader.Read(collection).Faces;
        var aloneFace = OpenTypeFontReader.Read(alone).Faces[0];
        using var collectionData = SKData.CreateCopy(collection);
        using var aloneData = SKData.CreateCopy(alone);
        var first = FontFaceInspector.InspectForInventory(collectionData, faces[0]);
        var onItsOwn = FontFaceInspector.InspectForInventory(aloneData, aloneFace);
        InspectedFontFace[] fromCollection =
        [
            FontFaceInspector.InspectForInventory(collectionData, faces[1]),
            FontFaceInspector.Inspect(faces[1])
        ];

        Assert.True(first.IsClassifiable, first.Error);
        Assert.True(onItsOwn.IsClassifiable, onItsOwn.Error);
        Assert.NotEqual(onItsOwn.FamilyName, first.FamilyName);
        foreach (var inspected in fromCollection)
        {
            Assert.True(inspected.IsClassifiable, inspected.Error);
            Assert.Equal(1, inspected.FaceIndex);
            Assert.Equal(onItsOwn.FamilyName, inspected.FamilyName);
            Assert.Equal(onItsOwn.StyleName, inspected.StyleName);
            Assert.Equal(onItsOwn.Names, inspected.Names);
            Assert.Equal(onItsOwn.NameRecords, inspected.NameRecords);
            Assert.Equal(onItsOwn.UnicodeCoverage, inspected.UnicodeCoverage);
            Assert.Equal(onItsOwn.VariationSelectors, inspected.VariationSelectors);
            Assert.Equal((onItsOwn.Weight, onItsOwn.Width, onItsOwn.IsItalic, onItsOwn.Technology, onItsOwn.UnitsPerEm, onItsOwn.Version), (inspected.Weight, inspected.Width, inspected.IsItalic, inspected.Technology, inspected.UnitsPerEm, inspected.Version));
        }

        Assert.Equal(FontFingerprintBuilder.BuildStrictFingerprint(aloneFace).ToArray(), FontFingerprintBuilder.BuildStrictFingerprint(faces[1]).ToArray());
    }

    [Fact]
    public void InspectForInventory_ShouldClassifyEveryFaceOfAnInstalledCollection()
    {
        var path = new[]
        {
            "/System/Library/Fonts/Helvetica.ttc",
            @"C:\Windows\Fonts\msyh.ttc",
            @"C:\Windows\Fonts\simsun.ttc",
            @"C:\Windows\Fonts\cambria.ttc",
            "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
            "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
        }.FirstOrDefault(File.Exists);
        Assert.SkipWhen(path is null, "Requires an installed TrueType or OpenType collection.");
        var bytes = File.ReadAllBytes(path!);
        var faces = OpenTypeFontReader.Read(bytes).Faces;
        using var data = SKData.CreateCopy(bytes);

        Assert.True(faces.Count > 1, path);
        foreach (var face in faces)
        {
            var inventory = FontFaceInspector.InspectForInventory(data, face);
            var parsed = FontFaceInspector.Inspect(face);

            Assert.True(parsed.IsClassifiable, $"Face {face.FaceIndex}: {parsed.Error}");
            Assert.True(inventory.IsClassifiable, $"Face {face.FaceIndex}: {inventory.Error}");
            Assert.Equal(parsed.FamilyName, inventory.FamilyName);
            Assert.Equal(parsed.StyleName, inventory.StyleName);
            Assert.Equal(parsed.NameRecords, inventory.NameRecords);
            Assert.Equal(parsed.UnicodeCoverage, inventory.UnicodeCoverage);
        }
    }

    private static byte[] DefaultFont()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }

    private static byte[] NameTable(params (ushort PlatformId, ushort EncodingId, ushort LanguageId, ushort NameId, byte[] Data)[] records)
    {
        var storage = 6 + (records.Length * 12);
        var table = new byte[storage + records.Sum(record => record.Data.Length)];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2, 2), (ushort)records.Length);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), (ushort)storage);
        var offset = 0;
        for (var index = 0; index < records.Length; index++)
        {
            var record = table.AsSpan(6 + (index * 12), 12);
            BinaryPrimitives.WriteUInt16BigEndian(record, records[index].PlatformId);
            BinaryPrimitives.WriteUInt16BigEndian(record[2..], records[index].EncodingId);
            BinaryPrimitives.WriteUInt16BigEndian(record[4..], records[index].LanguageId);
            BinaryPrimitives.WriteUInt16BigEndian(record[6..], records[index].NameId);
            BinaryPrimitives.WriteUInt16BigEndian(record[8..], (ushort)records[index].Data.Length);
            BinaryPrimitives.WriteUInt16BigEndian(record[10..], (ushort)offset);
            records[index].Data.CopyTo(table, storage + offset);
            offset += records[index].Data.Length;
        }

        return table;
    }
}
