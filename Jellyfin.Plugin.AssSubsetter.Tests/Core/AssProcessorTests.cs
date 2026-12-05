using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Tests.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssProcessorTests : IDisposable
{
    private readonly string _tempDataPath;
    private readonly PluginConfiguration _config;
    private readonly RuntimeFontLibraryFixture _fontLibrary;
    private readonly AssProcessor _assProcessor;

    public AssProcessorTests()
    {
        _tempDataPath = Path.Join(Path.GetTempPath(), "AssProcessorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDataPath);

        _config = new PluginConfiguration();

        _fontLibrary = new RuntimeFontLibraryFixture();
        var assParser = new AssDocumentParser();
        _assProcessor = new AssProcessor(() => _config, _fontLibrary.Library, assParser, NullLogger<AssProcessor>.Instance);
    }

    [Fact]
    public async Task GenerateSubsetFontAsync_ShouldCopyFileAsIs_WhenNoFontsUsed()
    {
        // Arrange
        var inputAss = Path.Join(_tempDataPath, "input.ass");
        var outputAss = Path.Join(_tempDataPath, "output.ass");
        const string Content = "Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Plain Text";

        // Simple text, no font overrides, no V4 Styles
        await File.WriteAllTextAsync(inputAss, Content, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(outputAss, "old-cache", TestContext.Current.CancellationToken);

        // Act
        var result = await _assProcessor.GenerateSubsetFontAsync(inputAss, outputAss, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result);
        Assert.True(File.Exists(outputAss));
        Assert.Equal(Content, await File.ReadAllTextAsync(outputAss, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_tempDataPath, "*.partial.ass"));
    }

    [Fact]
    public async Task GenerateSubsetFontAsync_ShouldCatchCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var inputAss = Path.Join(_tempDataPath, "cancelled-write.ass");
        var outputAss = Path.Join(_tempDataPath, "cancelled-write.out.ass");
        await File.WriteAllTextAsync(inputAss, OneFontDocument, token);
        await File.WriteAllTextAsync(outputAss, "old-cache", token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The request is cancelled while its only font is looked up, after which the subtitle could still be written.
        var processor = CreateProcessor(async (_, _, _) =>
        {
            await cancellation.CancelAsync();
            return null;
        });

        var result = await processor.GenerateSubsetFontAsync(inputAss, outputAss, cancellation.Token);

        Assert.False(result);
        Assert.Equal("old-cache", await File.ReadAllTextAsync(outputAss, token));
        Assert.Empty(Directory.GetFiles(_tempDataPath, "*.partial.ass"));
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldReturnPlainAss_WhenNoFontsUsed()
    {
        var inputAss = Path.Join(_tempDataPath, "plain.ass");
        const string Content = "Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Plain Text";
        await File.WriteAllTextAsync(inputAss, Content, TestContext.Current.CancellationToken);

        var result = await _assProcessor.GenerateSubsetArtifactAsync(inputAss, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(Content, result.AssContent);
        Assert.Empty(result.Fonts);
        Assert.DoesNotContain("[Fonts]", result.AssContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldReturnNull_WhenCancelled()
    {
        var token = TestContext.Current.CancellationToken;
        var inputAss = Path.Join(_tempDataPath, "cancelled-fonts.ass");
        const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,FirstFont,20\nStyle: Sign,SecondFont,20\n"
            + "[Events]\nFormat: Layer, Start, End, Style, Text\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Default,A\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Sign,B";
        await File.WriteAllTextAsync(inputAss, Content, token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var requested = new List<string>();
        var processor = CreateProcessor(async (descriptor, _, _) =>
        {
            requested.Add(descriptor.FontName);
            await cancellation.CancelAsync();
            return null;
        });

        var result = await processor.GenerateSubsetArtifactAsync(inputAss, cancellation.Token);

        // Cancelled between fonts, the remaining font is not looked up and no partial artifact is returned.
        Assert.Null(result);
        Assert.Single(requested);
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldKeepOriginalName_WhenFontCannotBeFound()
    {
        var inputAss = Path.Join(_tempDataPath, "missing-font.ass");
        const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,MissingFont,20\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,Hello";
        await File.WriteAllTextAsync(inputAss, Content, TestContext.Current.CancellationToken);

        var result = await _assProcessor.GenerateSubsetArtifactAsync(inputAss, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Empty(result.Fonts);
        Assert.Contains("Style: Default,MissingFont,20", result.AssContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateSubsetArtifactAsync_ShouldPassSubtitleCharactersToFontLookup(bool utf16)
    {
        var inputAss = Path.Join(_tempDataPath, "coverage.ass");
        const string Content = "[V4+ Styles]\r\nFormat: Name, Fontname, Fontsize\nStyle: Default,ExampleFont,20\r"
            + "[Events]\r\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,Aé字😀";
        var encoding = utf16 ? Encoding.Unicode : Encoding.UTF8;
        await File.WriteAllTextAsync(inputAss, Content, encoding, TestContext.Current.CancellationToken);
        string? requestedName = null;
        IReadOnlyCollection<uint>? requestedCharacters = null;
        var processor = new AssProcessor(
            () => _config,
            (descriptor, characters, _) =>
            {
                requestedName = descriptor.FontName;
                requestedCharacters = [.. characters];
                return Task.FromResult<FontFileLease?>(null);
            },
            () => "PREFIX",
            new AssDocumentParser(),
            NullLogger<AssProcessor>.Instance);

        var result = await processor.GenerateSubsetArtifactAsync(inputAss, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("ExampleFont", requestedName);
        Assert.NotNull(requestedCharacters);
        Assert.Equal<uint>(['A', 'é', '字', 0x1F600u], requestedCharacters.Order());
        Assert.Equal(Content, result.AssContent);
        Assert.Empty(result.Fonts);
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldReadAFileOnceForAllRequestsThatShareIt()
    {
        var token = TestContext.Current.CancellationToken;
        var inputAss = Path.Join(_tempDataPath, "variants.ass");
        // The bold request is parsed after another family, and a third family lives in the same file.
        const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,SharedFont,20\nStyle: Sign,OtherFont,20\nStyle: Note,AliasFont,20\n"
            + "[Events]\nFormat: Layer, Start, End, Style, Text\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Default,A\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Sign,B\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Note,D\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Default,{\\b1}C";
        await File.WriteAllTextAsync(inputAss, Content, token);
        var shared = Path.Join(_tempDataPath, "shared.ttf");
        var other = Path.Join(_tempDataPath, "other.ttf");
        await File.WriteAllBytesAsync(shared, [1, 2, 3], token);
        await File.WriteAllBytesAsync(other, [4, 5, 6], token);
        var observer = new RecordingFontDependencyObserver();
        var processor = new AssProcessor(
            () => _config,
            (descriptor, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(descriptor.FontName == "OtherFont" ? other : shared, 0, () => ValueTask.CompletedTask)),
            () => "PREFIX",
            new AssDocumentParser(),
            NullLogger<AssProcessor>.Instance,
            observer);

        await processor.GenerateSubsetArtifactAsync(inputAss, token);

        Assert.Equal([other, shared], observer.Files.Select(file => file.Path).Order(StringComparer.Ordinal));
        Assert.Equal(4, observer.Requests.Count);
    }

    [Fact]
    public async Task GenerateSubsetArtifactAsync_ShouldDecodeLegacyCharsetsAsJellyfinDoes()
    {
        var token = TestContext.Current.CancellationToken;
        var inputAss = Path.Join(_tempDataPath, "gbk.ass");
        const string Content = "[V4+ Styles]\r\nFormat: Name, Fontname, Fontsize\r\nStyle: Default,方正准圆_GBK,20\r\n"
            + "[Events]\r\nFormat: Layer, Start, End, Style, Text\r\n"
            + "Dialogue: 0,0:00:00.00,0:00:01.00,Default,我们今天去公园散步，天气非常好。\r\n"
            + "Dialogue: 0,0:00:01.00,0:00:02.00,Default,你好世界，这是一个测试字幕。\r\n";
        await File.WriteAllBytesAsync(inputAss, CodePagesEncodingProvider.Instance.GetEncoding("gb18030")!.GetBytes(Content), token);
        var requests = new List<(string Name, uint[] Characters)>();
        var processor = CreateProcessor((descriptor, characters, _) =>
        {
            requests.Add((descriptor.FontName, [.. characters.Order()]));
            return Task.FromResult<FontFileLease?>(null);
        });

        var result = await processor.GenerateSubsetArtifactAsync(inputAss, token);

        // The artifact is served as UTF-8, so it must carry the text the GBK bytes meant, not replacement characters.
        Assert.NotNull(result);
        Assert.Equal(Content, result.AssContent);
        var request = Assert.Single(requests);
        Assert.Equal("方正准圆_GBK", request.Name);
        Assert.Equal<uint>([.. "我们今天去公园散步，天气非常好。你好世界，这是一个测试字幕。".Distinct().Select(character => (uint)character).Order()], request.Characters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateSubsetArtifactAsync_ShouldReuseTheParseOfTheSameFileVersion(bool sameVersion)
    {
        var token = TestContext.Current.CancellationToken;
        var inputAss = Path.Join(_tempDataPath, "parsed-once.ass");
        await File.WriteAllTextAsync(inputAss, OneFontDocument, token);
        var modified = File.GetLastWriteTimeUtc(inputAss);
        // Computing the subtitle's cache identity parses it first; that parse is the one the artifact must match.
        Assert.Single(new Jellyfin.Plugin.AssSubsetter.Services.SubtitleFontRequestCache().Get(inputAss));

        // Same length, different characters: only a fresh parse can see the change.
        await File.WriteAllTextAsync(inputAss, OneFontDocument.Replace("Hello", "World", StringComparison.Ordinal), token);
        File.SetLastWriteTimeUtc(inputAss, sameVersion ? modified : modified.AddMinutes(1));
        uint[]? requested = null;
        var processor = CreateProcessor((_, characters, _) =>
        {
            requested = [.. characters.Order()];
            return Task.FromResult<FontFileLease?>(null);
        });

        await processor.GenerateSubsetArtifactAsync(inputAss, token);

        Assert.Equal<uint>([.. (sameVersion ? "Hello" : "World").Distinct().Select(character => (uint)character).Order()], requested!);
    }

    private const string OneFontDocument = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,ExampleFont,20\n"
        + "[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,Hello";

    private AssProcessor CreateProcessor(Func<FontDescriptor, IReadOnlyCollection<uint>, CancellationToken, Task<FontFileLease?>> acquireFont)
        => new(() => _config, acquireFont, () => "PREFIX", new AssDocumentParser(), NullLogger<AssProcessor>.Instance);

    public void Dispose()
    {
        _fontLibrary.Dispose();
        if (Directory.Exists(_tempDataPath))
        {
            try { Directory.Delete(_tempDataPath, true); } catch (IOException) { /* Ignore */ } catch (UnauthorizedAccessException) { /* Ignore */ }
        }
    }
}
