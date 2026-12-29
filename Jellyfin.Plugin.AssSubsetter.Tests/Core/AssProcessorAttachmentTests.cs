using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssProcessorAttachmentTests
{
    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldSubsetAFaceSharedByEveryStyleOnceUnderTheSharedFamily()
    {
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fontPath = Path.Join(root, "source.ttf");
            using var stream = SKTypeface.Default.OpenStream();
            using var data = SKData.Create(stream);
            await File.WriteAllBytesAsync(fontPath, data.ToArray(), TestContext.Current.CancellationToken);
            var input = Path.Join(root, "input.ass");
            const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Regular,Example,20,0,0\nStyle: Bold,Example,20,-1,0\nStyle: Italic,Example,20,0,-1\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Regular,A\nDialogue: 0,0:00:00.00,0:00:01.00,Bold,B\nDialogue: 0,0:00:00.00,0:00:01.00,Italic,C";
            await File.WriteAllTextAsync(input, Content, TestContext.Current.CancellationToken);
            var processor = new AssProcessor(
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            // Three copies of one static Face would only make libass pick among identical fonts.
            Assert.NotNull(artifact);
            var font = Assert.Single(artifact.Fonts);
            Assert.EndsWith(".ttf", font.FileName, StringComparison.Ordinal);
            Assert.Equal("font/ttf", font.MimeType);
            using var subset = SKData.CreateCopy(font.Data);
            using var typeface = SKTypeface.FromData(subset);
            Assert.NotNull(typeface);
            Assert.Equal("SHAREDFAMILY", typeface.FamilyName);
            Assert.True(typeface.ContainsGlyphs("ABC"));

            Assert.Contains("Style: Regular,SHAREDFAMILY,20,0,0", artifact.AssContent, StringComparison.Ordinal);
            Assert.Contains("Style: Bold,SHAREDFAMILY,20,-1,0", artifact.AssContent, StringComparison.Ordinal);
            Assert.Contains("Style: Italic,SHAREDFAMILY,20,0,-1", artifact.AssContent, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false, "SHAREDFAMILY")]
    [InlineData(true, "Arial")] // The event in no style asks for Arial without naming it, so nothing can be renamed there.
    public async Task GenerateSubsetArtifactAsync_ShouldKeepTheNameOfAFontUsedWithoutBeingNamed(bool unnamed, string expected)
    {
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fontPath = Path.Join(root, "source.ttf");
            await File.WriteAllBytesAsync(fontPath, DefaultFontData(), TestContext.Current.CancellationToken);
            var input = Path.Join(root, "input.ass");
            var content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Main,ARIAL,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Main,A\nDialogue: 0,0:00:00.00,0:00:01.00,"
                + (unnamed ? "Missing" : "Main") + ",B";
            await File.WriteAllTextAsync(input, content + "\n\0[Fonts]\nfontname: old.ttf", TestContext.Current.CancellationToken);
            var processor = new AssProcessor(
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            Assert.NotNull(artifact);
            using var subset = SKData.CreateCopy(Assert.Single(artifact.Fonts).Data);
            using var typeface = SKTypeface.FromData(subset);
            Assert.Equal(expected, typeface.FamilyName);
            Assert.True(typeface.ContainsGlyphs("AB"));

            // libass would stop at the NUL and never reach the fonts appended to the script.
            Assert.Equal(content.Replace("ARIAL", expected, StringComparison.Ordinal) + "\n[Fonts]\nfontname: old.ttf", artifact.AssContent);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false, "SHAREDFAMILY")]
    [InlineData(true, "Arial")] // A SUP is drawn with the embedded fonts alone, so there is no other Arial to replace.
    public async Task UnnamedText_ShouldNotTakeAFontThatOnlyResemblesArialInPlaceOfTheClients(bool sup, string expected)
    {
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fontPath = Path.Join(root, "narrow.ttf");
            await File.WriteAllBytesAsync(fontPath, DefaultFontData(), TestContext.Current.CancellationToken);
            var input = Path.Join(root, "input.ass");
            await File.WriteAllTextAsync(input, "[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Missing,B", TestContext.Current.CancellationToken);

            // The typographic family joins a Narrow Face to Arial, but libass knows it by Name ID 1.
            var face = new RuntimeFontFace(0, fontPath, 0, "Arial", "Narrow", [], 400, 3, 0, false, false, string.Empty, 0, false)
            {
                NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, "Arial Narrow"), new OpenTypeNameRecord(3, 1, 0x409, 16, "Arial")]
            };
            var processor = new AssProcessor(
                (requests, _) => Task.FromResult(new FontAcquisition(
                    [.. requests.Select(request => new FontSelection([new FontSelectionPart(face, [.. request.Characters])]))],
                    [new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)])),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = sup
                ? await processor.GenerateSupArtifactAsync(input, TestContext.Current.CancellationToken)
                : await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            Assert.NotNull(artifact);
            using var subset = SKData.CreateCopy(Assert.Single(artifact.Fonts).Data);
            using var typeface = SKTypeface.FromData(subset);
            Assert.Equal(expected, typeface.FamilyName);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldNameSubsetOfFontWithOnlyMacNames()
    {
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // HarfBuzz drops every name record that is not US-English Windows, so these family names vanish.
            var fontPath = Path.Join(root, "source.ttf");
            await File.WriteAllBytesAsync(fontPath, WithOnlyMacNames(DefaultFontData(), "Example"), TestContext.Current.CancellationToken);
            var input = Path.Join(root, "input.ass");
            const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Regular,Example,20,0,0\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Regular,A";
            await File.WriteAllTextAsync(input, Content, TestContext.Current.CancellationToken);
            var processor = new AssProcessor(
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            Assert.NotNull(artifact);
            var font = Assert.Single(artifact.Fonts);
            var names = FontNameRewriterTests.ReadNames(font.Data.ToArray());
            Assert.Contains(names, name => name is { PlatformId: 3, LanguageId: 0x0409, NameId: 1, Value: "SHAREDFAMILY" });
            Assert.DoesNotContain(names, name => name.Value.Contains("Example", StringComparison.Ordinal));
            using var subset = SKData.CreateCopy(font.Data);
            using var typeface = SKTypeface.FromData(subset);
            Assert.NotNull(typeface);
            Assert.Equal("SHAREDFAMILY", typeface.FamilyName);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldKeepTrickyFontsRecognisableAndHinted()
    {
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fontPath = Path.Join(root, "kaiu.ttf");
            var font = FreeTypeTrickyFontsTests.Named("DFKai-SB", tables =>
            {
                tables["fpgm"] = [0xB0, 0x00, 0x2C];
                tables["prep"] = [0xB0, 0x00, 0x2C];
                tables["cvt "] = [0x00, 0x10, 0x00, 0x20];
            });
            await File.WriteAllBytesAsync(fontPath, font, TestContext.Current.CancellationToken);
            var input = Path.Join(root, "input.ass");
            const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Regular,DFKai-SB,20\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Regular,{\\fnDFKai-SB}!";
            await File.WriteAllTextAsync(input, Content, TestContext.Current.CancellationToken);
            var processor = new AssProcessor(
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            // FreeType runs the hinting programs of fonts whose family name contains DFKai-SB even when libass asks for
            // none, because they assemble the glyphs: the subset keeps them, and the name that marks the font.
            Assert.NotNull(artifact);
            var subset = Assert.Single(artifact.Fonts).Data.ToArray();
            Assert.Contains("Style: Regular,SHAREDFAMILY-DFKai-SB,20", artifact.AssContent, StringComparison.Ordinal);
            Assert.Contains("{\\fnSHAREDFAMILY-DFKai-SB}!", artifact.AssContent, StringComparison.Ordinal);
            Assert.Contains(FontNameRewriterTests.ReadNames(subset), name => name is { NameId: 1, Value: "SHAREDFAMILY-DFKai-SB" });
            var tags = OpenTypeFontReader.Read(subset).Faces[0].Tables.Keys.Select(OpenTypeTag.ToString).ToArray();
            Assert.Contains("fpgm", tags);
            Assert.Contains("prep", tags);
            Assert.Contains("cvt ", tags);
            if (FreeTypeNative.IsAvailable)
            {
                Assert.True(FreeTypeNative.IsTricky(subset, 0));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateSubsetArtifactAsync_ShouldHaveFreeTypeRunTheHintingProgramsOfAFaceWithOnlyALegacyCmap(bool legacy)
    {
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Big5 A4A4 is U+4E2D. The fixture's family is on no FreeType list.
            var fontPath = Path.Join(root, "big5.ttf");
            var cmap = legacy ? CmapTables.Format2Big5((0xA4A4, 2)) : CmapTables.Format4(((3, 1), [(0x4E2D, 0x4E2D, 2)]));
            var font = GeneratedAnalysisFont.Create(cmap, tables =>
            {
                tables["fpgm"] = [0xB0, 0x00, 0x2C];
                tables["prep"] = [0xB0, 0x00, 0x2C];
                tables["cvt "] = [0x00, 0x10, 0x00, 0x20];
            });
            await File.WriteAllBytesAsync(fontPath, font, TestContext.Current.CancellationToken);
            var input = Path.Join(root, "input.ass");
            const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Regular,Deterministic Subset Fixture,20\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Regular,\u4E2D";
            await File.WriteAllTextAsync(input, Content, TestContext.Current.CancellationToken);
            var processor = new AssProcessor(
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            // libass matches the family, which the script names; FreeType reads the typographic family, which carries
            // a name from its tricky-font list, and then runs the programs the subset keeps even unhinted.
            Assert.NotNull(artifact);
            var subset = Assert.Single(artifact.Fonts).Data.ToArray();
            Assert.Contains("Style: Regular,SHAREDFAMILY,20", artifact.AssContent, StringComparison.Ordinal);
            var names = FontNameRewriterTests.ReadNames(subset);
            Assert.Contains(names, name => name is { PlatformId: 3, LanguageId: 0x0409, NameId: 1, Value: "SHAREDFAMILY" });
            Assert.Equal(legacy, names.Contains((3, 1, 0x0409, 16, "SHAREDFAMILY-" + FreeTypeTrickyFonts.BorrowedName)));
            Assert.Equal(legacy ? 1 : 0, names.Count(name => name.NameId == 16));
            var face = OpenTypeFontReader.Read(subset).Faces[0];
            Assert.Equal(0x4E2DU, Assert.Single(FontFaceInspector.Inspect(face).UnicodeMappings).Key);
            Assert.Equal(legacy, face.Tables.ContainsKey(OpenTypeTag.FromString("fpgm")));
            if (FreeTypeNative.IsAvailable)
            {
                Assert.Equal(legacy, FreeTypeNative.IsTricky(subset, 0));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldSubsetAFaceOfAMacFontSuitcaseWhosePostTableHarfBuzzCannotRead()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "AssProcessorAttachmentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // As in DynaFont's TTM fonts, whose TrueType resource has Apple's version 4.0 post table.
            var source = OpenTypeFontReader.Read(DefaultFontData()).Faces[0];
            var post = source.Tables[OpenTypeTag.FromString("post")].Data[..32].ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(post, 0x00040000);
            var font = Assert.IsType<byte[]>(StandaloneFace.Copy(source, new Dictionary<uint, byte[]> { [OpenTypeTag.FromString("post")] = post }));
            var suitcase = MacSuitcaseBuilder.Build(("FOND", 1, [0]), ("sfnt", 9, font), ("sfnt", 2, GeneratedAnalysisFont.Create()));
            var fontPath = Path.Join(root, "source.ttm");
            await File.WriteAllBytesAsync(fontPath, suitcase, token);
            var input = Path.Join(root, "input.ass");
            const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Regular,Example,20\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Regular,ABC";
            await File.WriteAllTextAsync(input, Content, token);
            var observer = new RecordingFontDependencyObserver();
            var processor = new AssProcessor(
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 1, () => ValueTask.CompletedTask)),
                () => "SUITCASE",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance,
                observer);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, token);

            // The second Face by resource ID is the TrueType font, as FreeType numbers it.
            Assert.NotNull(artifact);
            var subset = Assert.Single(artifact.Fonts).Data.ToArray();
            Assert.Contains("Style: Regular,SUITCASE,20", artifact.AssContent, StringComparison.Ordinal);
            var face = OpenTypeFontReader.Read(subset).Faces[0];
            Assert.Equal(source.Tables[OpenTypeTag.FromString("head")].Data.Slice(18, 2).ToArray(), face.Tables[OpenTypeTag.FromString("head")].Data.Slice(18, 2).ToArray());
            Assert.Equal(0x00030000u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(face.Tables[OpenTypeTag.FromString("post")].Data.Span));
            using var data = SKData.CreateCopy(subset);
            using var typeface = SKTypeface.FromData(data);
            Assert.Equal("SUITCASE", typeface.FamilyName);
            Assert.True(typeface.ContainsGlyphs("ABC"));

            // The cache keys on the file as it is on disk.
            var (path, contentHash) = Assert.Single(observer.Files);
            Assert.Equal(fontPath, path);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(suitcase)), contentHash);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static byte[] DefaultFontData()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }

    private static byte[] WithOnlyMacNames(byte[] font, string family)
    {
        var face = OpenTypeFontReader.Read(font).Faces[0];
        var builder = TestFontBuilder.Sfnt().WithScalerType(face.ScalerType);
        foreach (var table in face.Tables.Values.Where(table => OpenTypeTag.ToString(table.Tag) != "name"))
        {
            builder.WithTable(OpenTypeTag.ToString(table.Tag), table.Data.ToArray());
        }

        return builder.WithNameRecords((1, 0, 0, 1, family), (1, 0, 0, 2, "Regular"), (1, 0, 0, 4, family), (1, 0, 0, 6, family)).Build();
    }
}
