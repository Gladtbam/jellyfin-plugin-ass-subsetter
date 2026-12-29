using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

/// <summary>Checks how the processor tells the content of the font files it reads.</summary>
public sealed class AssProcessorFontReadingTests : IDisposable
{
    // Not the hash of any file here, so a report of it shows that no file was hashed.
    private const string PublishedHash = "ABCD";

    private readonly string _root = Path.Join(Path.GetTempPath(), "AssProcessorFontReadingTests_" + Guid.NewGuid().ToString("N"));
    private readonly RecordingFontDependencyObserver _observer = new();

    public AssProcessorFontReadingTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generate_ShouldTakeAFileWithItsPublishedSizeAndTimeForItsPublishedContent(bool sup)
    {
        var face = await PublishAsync("font.ttf", SparseOutlineFont.TrueType());

        var artifact = await GenerateAsync(sup, face, face, _observer);
        var fromWholeFile = await GenerateAsync(sup, face with { ContentHash = string.Empty }, face with { ContentHash = string.Empty }, null);

        // The file serves a request and the fallback, but is opened and reported once.
        Assert.Equal((face.Path, PublishedHash), Assert.Single(_observer.Files));
        Assert.Equal(sup ? 2 : 1, artifact!.Fonts.Count);
        Assert.Equal(fromWholeFile!.Fonts.Select(font => font.Data.ToArray()), artifact.Fonts.Select(font => font.Data.ToArray()));
        Assert.Equal(fromWholeFile.AssContent, artifact.AssContent);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public async Task Generate_ShouldHashAFileWithAnotherSizeOrTime(int sizeDifference, int ticksDifference)
    {
        var data = SparseOutlineFont.TrueType();
        var face = await PublishAsync("font.ttf", data);

        var artifact = await GenerateAsync(false, face with { FileSize = face.FileSize + sizeDifference, FileModifiedUtc = face.FileModifiedUtc.AddTicks(ticksDifference) }, null, _observer);

        // A file that was only touched still has the published content, which the observer checks by this hash.
        Assert.Equal((face.Path, Convert.ToHexString(SHA256.HashData(data))), Assert.Single(_observer.Files));
        Assert.Single(artifact!.Fonts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generate_ShouldFailWhenAFileChangesWhileItIsRead(bool fallbackFile)
    {
        var request = await PublishAsync("request.ttf", SparseOutlineFont.TrueType());
        var fallback = await PublishAsync("fallback.ttf", SparseOutlineFont.TrueType());
        var changed = 0;
        var observer = new RecordingFontDependencyObserver((_, _) =>
        {
            changed++;
            File.SetLastWriteTimeUtc(fallbackFile ? fallback.Path : request.Path, DateTime.UtcNow.AddMinutes(5));
        });

        Assert.Null(await GenerateAsync(true, request, fallback, observer));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Generate_ShouldCloseEveryFileBeforeItsLeaseEnds()
    {
        var request = await PublishAsync("request.ttf", SparseOutlineFont.TrueType());
        var fallback = await PublishAsync("fallback.ttf", SparseOutlineFont.TrueType());

        // Maintenance waits for the lease to rename or delete the file, which Windows refuses while it is open.
        var artifact = await GenerateAsync(true, request, fallback, _observer, File.Delete);

        Assert.Equal(2, artifact!.Fonts.Count);
        Assert.False(File.Exists(request.Path));
        Assert.False(File.Exists(fallback.Path));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<RuntimeFontFace> PublishAsync(string name, byte[] data)
    {
        var path = Path.Join(_root, name);
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
        return new RuntimeFontFace(1, path, 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, true)
        {
            ContentHash = PublishedHash,
            FileSize = data.Length,
            FileModifiedUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(path))
        };
    }

    // One request for the composite glyph, and a fallback for another character when the artifact is for a SUP.
    private async Task<SubsetArtifact?> GenerateAsync(bool sup, RuntimeFontFace request, RuntimeFontFace? fallback, IFontDependencyObserver? observer, Action<string>? onRelease = null)
    {
        var token = TestContext.Current.CancellationToken;
        var input = Path.Join(_root, "input.ass");
        await File.WriteAllTextAsync(input, "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,Example,20\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,A!#", token);
        var prefixes = 0;
        var processor = new AssProcessor(
            (requests, withFallback, _) => Task.FromResult(new FontAcquisition(
                [.. requests.Select(_ => new FontSelection([new FontSelectionPart(request, [SparseOutlineFont.Composite])]))],
                new[] { request, fallback }.OfType<RuntimeFontFace>().Select(face => face.Path).Distinct().Select(path => new FontFileLease(path, 0, () =>
                {
                    onRelease?.Invoke(path);
                    return ValueTask.CompletedTask;
                })),
                withFallback ? new FontFallbackPlan([new FontSelectionPart(fallback!, [SparseOutlineFont.Component])], []) : null)),
            () => $"PREFIX{prefixes++}",
            new AssDocumentParser(),
            NullLogger<AssProcessor>.Instance,
            observer);
        return await (sup ? processor.GenerateSupArtifactAsync(input, token) : processor.GenerateSubsetArtifactAsync(input, token));
    }
}
