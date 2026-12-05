using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssProcessorAttachmentTests
{
    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldGiveEachStyleUniqueAttachmentNameAndKeepSharedFamily()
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
                () => new PluginConfiguration(),
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            Assert.NotNull(artifact);
            Assert.Equal(3, artifact.Fonts.Count);
            Assert.Equal(3, artifact.Fonts.Select(font => font.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var font in artifact.Fonts)
            {
                Assert.EndsWith(".ttf", font.FileName, StringComparison.Ordinal);
                Assert.Equal("font/ttf", font.MimeType);
                using var subset = SKData.CreateCopy(font.Data);
                using var typeface = SKTypeface.FromData(subset);
                Assert.NotNull(typeface);
                Assert.Equal("SHAREDFAMILY", typeface.FamilyName);
            }

            Assert.Contains("Style: Regular,SHAREDFAMILY,20,0,0", artifact.AssContent, StringComparison.Ordinal);
            Assert.Contains("Style: Bold,SHAREDFAMILY,20,-1,0", artifact.AssContent, StringComparison.Ordinal);
            Assert.Contains("Style: Italic,SHAREDFAMILY,20,0,-1", artifact.AssContent, StringComparison.Ordinal);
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
                () => new PluginConfiguration(),
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "SHAREDFAMILY",
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);

            var artifact = await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken);

            Assert.NotNull(artifact);
            Assert.False(artifact.HasMissingFonts);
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
