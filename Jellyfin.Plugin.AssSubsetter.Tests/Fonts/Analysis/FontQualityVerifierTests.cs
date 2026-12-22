using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class FontQualityVerifierTests
{
    // One contour of four on-curve points: (0,0), (0,500), (500,500), (500,0).
    private static readonly byte[] Square =
    [
        0, 1, 0, 0, 0, 0, 0x01, 0xF4, 0x01, 0xF4, 0, 3, 0, 0,
        1, 1, 1, 1,
        0, 0, 0, 0, 0x01, 0xF4, 0, 0,
        0, 0, 0x01, 0xF4, 0, 0, 0xFE, 0x0C,
        0, 0
    ];

    [Fact]
    public void Verify_ShouldMarkAbsentOptionalCapabilitiesNotApplicable()
    {
        var result = Verify(GeneratedAnalysisFont.Create());

        foreach (var capability in new[] { "layout", "vertical", "color", "axes" })
        {
            Assert.Equal(FontVerificationStatus.NotApplicable, result[capability]);
        }
    }

    [Fact]
    public void Verify_ShouldNeitherCreditNorPenalizeADigitalSignature()
    {
        var unsigned = Verify(GeneratedAnalysisFont.Create());
        var signed = Verify(GeneratedAnalysisFont.Create(modify: tables => tables["DSIG"] = new byte[8]));

        Assert.Equal(unsigned, signed);
    }

    [Fact]
    public void Verify_ShouldRejectTruncatedVerticalMetrics()
    {
        var data = GeneratedAnalysisFont.Create(modify: tables =>
        {
            var vhea = new byte[36];
            BinaryPrimitives.WriteUInt32BigEndian(vhea, 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(vhea.AsSpan(34, 2), 2);
            tables["vhea"] = vhea;
            tables["vmtx"] = new byte[4];
        });

        Assert.Equal(FontVerificationStatus.Failed, Verify(data)["vertical"]);
    }

    [Theory]
    [InlineData(0x00010000U)]
    [InlineData(0x00011000U)]
    public void Verify_ShouldAcceptCompleteVerticalMetrics(uint version)
    {
        var data = GeneratedAnalysisFont.Create(modify: tables =>
        {
            var vhea = new byte[36];
            BinaryPrimitives.WriteUInt32BigEndian(vhea, version);
            BinaryPrimitives.WriteUInt16BigEndian(vhea.AsSpan(34, 2), 2);
            tables["vhea"] = vhea;
            tables["vmtx"] = new byte[14];
        });

        Assert.Equal(FontVerificationStatus.Passed, Verify(data)["vertical"]);
    }

    [Fact]
    public void Verify_ShouldResolveUnicodeMappingThroughFreeTypeWhenAvailable()
    {
        var result = Verify(GeneratedAnalysisFont.Create())["freetype"];

        Assert.Equal(
            FreeTypeFontVerifier.IsAvailable ? FontVerificationStatus.Passed : FontVerificationStatus.Unknown,
            result);
    }

    [Fact]
    public void Verify_ShouldRejectAnUnrenderableFixtureThroughLibassWhenAvailable()
    {
        var result = Verify(GeneratedAnalysisFont.Create())["libass"];

        Assert.Equal(
            LibassFontVerifier.IsAvailable ? FontVerificationStatus.Failed : FontVerificationStatus.Unknown,
            result);
    }

    [Fact]
    public void LibassProbe_ShouldNotAcceptAnInvalidAttachmentThroughFallback()
    {
        var valid = GeneratedAnalysisFont.Create();
        var face = OpenTypeFontReader.Read(valid).Faces[0];
        var inspected = FontFaceInspector.Inspect(face);

        var result = LibassFontVerifier.Verify([1, 2, 3, 4], inspected);

        Assert.Equal(
            LibassFontVerifier.IsAvailable ? FontVerificationStatus.Failed : FontVerificationStatus.Unknown,
            result);
    }

    [Theory]
    [InlineData(2, FontVerificationStatus.Passed)] // Only U+0021, the first character the probe could draw, is blank.
    [InlineData(1, FontVerificationStatus.Failed)] // Every glyph is.
    public void LibassProbe_ShouldNotFailAFaceForOneBlankGlyph(int drawnFrom, FontVerificationStatus expected)
    {
        Assert.SkipUnless(LibassFontVerifier.IsAvailable, "Requires a loadable libass.");

        // U+0020-U+0023 map to glyphs 1-4; a square is drawn for the glyphs past the second when there is one.
        var font = GeneratedAnalysisFont.Create(modify: tables =>
        {
            var drawn = drawnFrom == 2 ? GeneratedAnalysisFont.GlyphCount - 3 : 0;
            var glyphs = new byte[drawn * Square.Length];
            var offsets = new byte[(GeneratedAnalysisFont.GlyphCount + 1) * 4];
            for (var index = 0; index < drawn; index++)
            {
                Square.CopyTo(glyphs, index * Square.Length);
            }

            for (var glyph = 0; glyph <= GeneratedAnalysisFont.GlyphCount; glyph++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(offsets.AsSpan(glyph * 4), (uint)(Math.Max(0, glyph - (GeneratedAnalysisFont.GlyphCount - drawn)) * Square.Length));
            }

            tables["glyf"] = drawn == 0 ? new byte[4] : glyphs;
            tables["loca"] = offsets;
            BinaryPrimitives.WriteUInt16BigEndian(tables["maxp"].AsSpan(6), 4);
            BinaryPrimitives.WriteUInt16BigEndian(tables["maxp"].AsSpan(8), 1);
            BinaryPrimitives.WriteInt16BigEndian(tables["hhea"].AsSpan(4), 800);
            BinaryPrimitives.WriteInt16BigEndian(tables["hhea"].AsSpan(6), -200);
        });
        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        Assert.Equal(expected, LibassFontVerifier.Verify(font, inspected));
    }

    [Fact]
    public void LibassProbe_ShouldRenderOnlyTheInspectedFaceOfACollection()
    {
        Assert.SkipUnless(LibassFontVerifier.IsAvailable, "Requires a loadable libass.");
        var path = new[]
        {
            @"C:\Windows\Fonts\arial.ttf",
            "/System/Library/Fonts/Supplemental/Arial.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        }.FirstOrDefault(File.Exists);
        Assert.SkipWhen(path is null, "Requires a renderable single-face system font.");

        // Two faces of one family in one collection: a probe that asks libass for the family name may render the
        // sibling face instead of the face being verified.
        var renderable = FontNameRewriter.RenameFontFamily(File.ReadAllBytes(path!), "Deterministic Subset Fixture");
        Assert.NotNull(renderable);
        var collection = TestFontBuilder.Collection(renderable, GeneratedAnalysisFont.Create());
        var faces = OpenTypeFontReader.Read(collection).Faces;
        var first = FontFaceInspector.Inspect(faces[0]);
        var second = FontFaceInspector.Inspect(faces[1]);
        Assert.Equal(first.FamilyName, second.FamilyName);

        Assert.Equal(FontVerificationStatus.Passed, LibassFontVerifier.Verify(collection, first));
        Assert.Equal(FontVerificationStatus.Failed, LibassFontVerifier.Verify(collection, second));
    }

    [Fact]
    public void Verify_ShouldSubsetAFaceNamedOnlyInAnotherLanguageAsItIsEmbedded()
    {
        // HarfBuzz drops the Traditional Chinese names; renaming the subset, as every embedded subset is, writes them.
        var names = TestFontBuilder.Sfnt().WithNameRecords((3, 1, 0x0404, 1, "華康測試體"), (3, 1, 0x0404, 2, "Regular"), (3, 1, 0x0404, 6, "DFTest-W3")).Build();
        var font = GeneratedAnalysisFont.Create(modify: tables => tables["name"] = OpenTypeFontReader.Read(names).Faces[0].Tables[OpenTypeTag.FromString("name")].Data.ToArray());

        Assert.Equal(FontVerificationStatus.Passed, Verify(font)["harfbuzz"]);
    }

    [Fact]
    public void Verify_ShouldCheckTheChecksumsOfTheTablesTheFileHolds()
    {
        // The Unicode copy writes its cmap with the checksum of the new bytes, but the file's own one is still wrong.
        var font = GeneratedAnalysisFont.Create(CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, 2)])));
        var cmapTag = OpenTypeTag.FromString("cmap");
        var record = Enumerable.Range(0, BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4))).Select(index => 12 + (index * 16)).Single(offset => BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(offset)) == cmapTag);
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 4), BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(record + 4)) ^ 1);
        var legacy = OpenTypeFontReader.Read(font).Faces[0];
        var unicode = SubsetSource.For(legacy)!.Data;
        var copy = OpenTypeFontReader.Read(unicode).Faces[0];
        var inspected = FontFaceInspector.Inspect(legacy);

        var withSource = FontQualityVerifier.Verify(unicode, copy, inspected, true, (_, _, _) => FontVerificationStatus.Unknown, (_, _) => FontVerificationStatus.Unknown, legacy, TestContext.Current.CancellationToken);
        var copyAlone = FontQualityVerifier.Verify(unicode, copy, inspected, true, (_, _, _) => FontVerificationStatus.Unknown, (_, _) => FontVerificationStatus.Unknown, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(FontVerificationStatus.Failed, withSource["checksums"]);
        Assert.Equal(FontVerificationStatus.Passed, copyAlone["checksums"]);
    }

    [Fact]
    public void Verify_ShouldDrawACollectionFaceWithOnlyALegacyCmapThroughItsUnicodeCopy()
    {
        Assert.SkipUnless(LibassFontVerifier.IsAvailable, "Requires a loadable libass.");
        var path = new[]
        {
            @"C:\Windows\Fonts\arial.ttf",
            "/System/Library/Fonts/Supplemental/Arial.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        }.FirstOrDefault(File.Exists);
        Assert.SkipWhen(path is null, "Requires a renderable single-face system font.");
        var source = OpenTypeFontReader.Read(File.ReadAllBytes(path!)).Faces[0];
        var glyph = FontFaceInspector.Inspect(source).UnicodeMappings['A'];

        // The real outline of "A", reachable only through Big5 A4A4, which is U+4E2D, in the second Face of a collection.
        var cmap = CmapTables.Format4(((3, 4), [(0xA4A4, 0xA4A4, glyph)]));
        var legacyFont = StandaloneFace.Copy(source, new Dictionary<uint, byte[]> { [OpenTypeTag.FromString("cmap")] = cmap });
        var legacy = OpenTypeFontReader.Read(TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), legacyFont!)).Faces[1];
        var inspected = FontFaceInspector.Inspect(legacy);
        var unicode = SubsetSource.For(legacy)!.Data;

        var verification = FontQualityVerifier.Verify(unicode, OpenTypeFontReader.Read(unicode).Faces[0], inspected, true, source: legacy, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0x4E2DU, Assert.Single(inspected.UnicodeMappings).Key);
        Assert.Equal(FontVerificationStatus.Passed, verification["harfbuzz"]);
        Assert.Equal(FontVerificationStatus.Passed, verification["libass"]);
        Assert.NotEqual(FontVerificationStatus.Failed, verification["freetype"]);
    }

    [Fact]
    public void LibassProbe_ShouldRenderARealFontOnLinux()
    {
        const string FontPath = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf";
        if (!OperatingSystem.IsLinux() || !File.Exists(FontPath) || !LibassFontVerifier.IsAvailable)
        {
            Assert.Skip($"Requires Linux, {FontPath} and a loadable libass.");
        }

        var data = File.ReadAllBytes(FontPath);
        Assert.Equal(FontVerificationStatus.Passed, Verify(data)["libass"]);
    }

    [Fact]
    public void Verify_ShouldValidateSupportedLayoutDirectories()
    {
        var valid = GeneratedAnalysisFont.Create(modify: tables =>
        {
            var gsub = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(gsub, 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(gsub.AsSpan(4, 2), 10);
            BinaryPrimitives.WriteUInt16BigEndian(gsub.AsSpan(6, 2), 12);
            BinaryPrimitives.WriteUInt16BigEndian(gsub.AsSpan(8, 2), 14);
            tables["GSUB"] = gsub;
        });
        var broken = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = new byte[10]);

        Assert.Equal(FontVerificationStatus.Passed, Verify(valid)["layout"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(broken)["layout"]);
    }

    [Fact]
    public void Verify_ShouldValidateSingleSubstitutionAndRejectAMismatchedLookupType()
    {
        var valid = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = SingleSubstitutionTable(1, 34));
        var broken = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = SingleSubstitutionTable(1, 0xFFFF));
        var mismatched = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = SingleSubstitutionTable(2, 34));
        var overlappingMarkFilter = GeneratedAnalysisFont.Create(modify: tables =>
        {
            var table = SingleSubstitutionTable(1, 34);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(20, 2), 0x0010);
            tables["GSUB"] = table;
        });

        Assert.Equal(FontVerificationStatus.Passed, Verify(valid)["layout"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(broken)["layout"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(mismatched)["layout"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(overlappingMarkFilter)["layout"]);
    }

    [Fact]
    public void Verify_ShouldValidateColorLayersAndPaletteReferences()
    {
        var valid = GeneratedAnalysisFont.Create(modify: tables => AddColorTables(tables, 0));
        var broken = GeneratedAnalysisFont.Create(modify: tables => AddColorTables(tables, 2));
        var overlapping = GeneratedAnalysisFont.Create(modify: tables =>
        {
            AddColorTables(tables, 0);
            BinaryPrimitives.WriteUInt32BigEndian(tables["COLR"].AsSpan(8, 4), 16);
        });

        Assert.Equal(FontVerificationStatus.Passed, Verify(valid)["color"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(broken)["color"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(overlapping)["color"]);
    }

    [Theory]
    [InlineData("EBDT EBLC", false, FontVerificationStatus.NotApplicable)] // As in Calibri: bitmaps for small sizes.
    [InlineData("EBDT EBLC", true, FontVerificationStatus.Passed)]
    [InlineData("CBDT CBLC", false, FontVerificationStatus.Unknown)]
    public void Verify_ShouldCheckOnlyColorGlyphTablesAsColor(string bitmapTables, bool colorLayers, FontVerificationStatus expected)
    {
        // Monochrome and grayscale bitmaps are no color glyphs, and no subset is drawn from them.
        var data = GeneratedAnalysisFont.Create(modify: tables =>
        {
            if (colorLayers)
            {
                AddColorTables(tables, 0);
            }

            foreach (var tag in bitmapTables.Split(' '))
            {
                tables[tag] = [0, 2, 0, 0, 0, 0, 0, 0];
            }
        });

        Assert.Equal(expected, Verify(data)["color"]);
    }

    [Fact]
    public void Verify_ShouldValidateVariableAxisAndGlyphOffsets()
    {
        var valid = GeneratedAnalysisFont.Create(modify: tables => AddVariationTables(tables, 44));
        var broken = GeneratedAnalysisFont.Create(modify: tables => AddVariationTables(tables, 100));

        Assert.Equal(FontVerificationStatus.Passed, Verify(valid)["axes"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(broken)["axes"]);
    }

    [Fact]
    public void Verify_ShouldWithholdAxisCompletenessWhenGlyphDeltasAreNotDecoded()
    {
        var data = GeneratedAnalysisFont.Create(modify: tables =>
        {
            AddVariationTables(tables, 44);
            var gvar = new byte[46];
            tables["gvar"].CopyTo(gvar, 0);
            BinaryPrimitives.WriteUInt32BigEndian(gvar.AsSpan(40, 4), 2);
            tables["gvar"] = gvar;
        });

        Assert.Equal(FontVerificationStatus.Unknown, Verify(data)["axes"]);
    }

    [Fact]
    public void Verify_ShouldRejectOversizedOptionalTableOffsetsWithoutThrowing()
    {
        var color = GeneratedAnalysisFont.Create(modify: tables =>
        {
            AddColorTables(tables, 0);
            BinaryPrimitives.WriteUInt32BigEndian(tables["COLR"].AsSpan(4, 4), uint.MaxValue);
        });
        var axes = GeneratedAnalysisFont.Create(modify: tables => AddVariationTables(tables, uint.MaxValue));

        Assert.Equal(FontVerificationStatus.Failed, Verify(color)["color"]);
        Assert.Equal(FontVerificationStatus.Failed, Verify(axes)["axes"]);
    }

    private static void AddColorTables(SortedDictionary<string, byte[]> tables, ushort paletteIndex)
    {
        var colr = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(4, 4), 14);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(8, 4), 20);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(14, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(22, 2), paletteIndex);
        var cpal = new byte[18];
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cpal.AsSpan(8, 4), 14);
        cpal[17] = 255;
        tables["COLR"] = colr;
        tables["CPAL"] = cpal;
    }

    private static void AddVariationTables(SortedDictionary<string, byte[]> tables, uint dataOffset)
    {
        var axisFace = OpenTypeFontReader.Read(TestFontBuilder.Sfnt()
            .WithSingleVariationAxis("wght", 100, 400, 900).Build()).Faces[0];
        tables["fvar"] = axisFace.Tables[OpenTypeTag.FromString("fvar")].Data.ToArray();
        var gvar = new byte[44];
        BinaryPrimitives.WriteUInt32BigEndian(gvar, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(12, 2), GeneratedAnalysisFont.GlyphCount);
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(14, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(gvar.AsSpan(16, 4), dataOffset);
        tables["gvar"] = gvar;
    }

    private static byte[] SingleSubstitutionTable(ushort lookupType, ushort coverageOffset)
    {
        var table = new byte[40];
        BinaryPrimitives.WriteUInt32BigEndian(table, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4, 2), 10);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6, 2), 12);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(8, 2), 14);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(14, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(16, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(18, 2), lookupType);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(24, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(26, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(28, 2), coverageOffset == 34 ? (ushort)8 : coverageOffset);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(30, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(34, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(36, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(38, 2), 1);
        return table;
    }

    private static Dictionary<string, FontVerificationStatus> Verify(byte[] data)
    {
        var face = OpenTypeFontReader.Read(data).Faces[0];
        var inspected = FontFaceInspector.Inspect(face);
        Assert.True(inspected.IsClassifiable);
        return FontQualityVerifier.Verify(data, face, inspected, true);
    }
}
