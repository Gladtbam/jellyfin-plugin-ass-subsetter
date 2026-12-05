using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using static Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures.VariableFontFixture;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssProcessorInstanceTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "AssProcessorInstanceTests_" + Guid.NewGuid().ToString("N"));

    public AssProcessorInstanceTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldPinEachRequestToTheInstanceLookupChose()
    {
        var token = TestContext.Current.CancellationToken;
        var font = Create(
            [new Axis("wght", 100, 400, 900), new Axis("slnt", -12, 0, 0)],
            [new Instance(2, [400, 0]), new Instance(257, [600, 0]), new Instance(258, [700, 0]), new Instance(259, [400, -12])],
            English(1, "Example"),
            English(2, "Regular"),
            English(4, "Example Regular"),
            English(6, "Example-Regular"),
            English(257, "SemiBold"),
            English(258, "Bold"),
            English(259, "Italic"));
        var fontPath = Path.Join(_root, "variable.ttf");
        await File.WriteAllBytesAsync(fontPath, font, token);
        var index = new RuntimeFontIndex([Publish(FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]), 1, fontPath)]);
        var input = Path.Join(_root, "input.ass");
        const string Content = """
            [V4+ Styles]
            Format: Name, Fontname, Fontsize, Bold, Italic
            Style: Regular,Example,20,0,0
            Style: Bold,Example,20,-1,0
            Style: Named,Example SemiBold,20,0,0
            Style: Slanted,Example Italic,20,0,0
            [Events]
            Format: Layer, Start, End, Style, Text
            Dialogue: 0,0:00:00.00,0:00:01.00,Regular,!
            Dialogue: 0,0:00:00.00,0:00:01.00,Bold,"
            Dialogue: 0,0:00:00.00,0:00:01.00,Regular,{\b800}#
            Dialogue: 0,0:00:00.00,0:00:01.00,Named,!
            Dialogue: 0,0:00:00.00,0:00:01.00,Slanted,!
            """;
        await File.WriteAllTextAsync(input, Content, token);
        var prefixes = 0;
        var processor = new AssProcessor(
            () => new PluginConfiguration(),
            (requests, _) => Task.FromResult(new FontAcquisition(
                [.. requests.Select(request => index.Resolve(request.Descriptor, requiredCharacters: request.Characters))],
                [new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)])),
            () => "P" + ++prefixes,
            new AssDocumentParser(),
            NullLogger<AssProcessor>.Instance);

        var artifact = await processor.GenerateSubsetArtifactAsync(input, token);

        // The regular and bold requests of one family become two instances under its new name, the 800 request
        // shares the bold instance, and each instance named by its full name is pinned under its own name: the
        // italic one on its slnt axis too, which HarfBuzz writes as the italic angle.
        Assert.NotNull(artifact);
        Assert.False(artifact.HasMissingFonts);
        var subsets = artifact.Fonts
            .Select(attachment => OpenTypeFontReader.Read(attachment.Data).Faces[0])
            .Select(face => (Face: face, Inspected: FontFaceInspector.Inspect(face)))
            .ToList();
        Assert.All(subsets, subset => Assert.False(subset.Face.Tables.ContainsKey(OpenTypeTag.FromString("fvar"))));
        Assert.Equal(
            [("P1", 400, false, 0, "!"), ("P1", 700, false, 0, "\"#"), ("P2", 600, false, 0, "!"), ("P3", 400, true, -12, "!")],
            subsets
                .Select(subset => (
                    subset.Inspected.FamilyName,
                    subset.Inspected.Weight,
                    subset.Inspected.IsItalic,
                    BinaryPrimitives.ReadInt32BigEndian(subset.Face.Tables[OpenTypeTag.FromString("post")].Data.Span[4..]) / 65536,
                    new string([.. subset.Inspected.UnicodeMappings.Keys.Where(key => key > ' ').Order().Select(key => (char)key)])))
                .OrderBy(subset => subset.FamilyName, StringComparer.Ordinal)
                .ThenBy(subset => subset.Weight));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }
}
