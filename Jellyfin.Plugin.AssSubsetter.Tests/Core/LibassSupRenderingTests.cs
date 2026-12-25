using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Tests.Middleware;
using Jellyfin.Plugin.AssSubsetter.Tests.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

/// <summary>
/// Renders real SUPs with libass from fonts on disk, published through the runtime font library: fallback fonts and
/// the canvas of anamorphic video.
/// </summary>
public sealed class LibassSupRenderingTests : IDisposable
{
    // 1000 font units are one em; at 32 px on a 360-line script rendered at 360 lines, a 1400-unit glyph is 45 px tall
    // and a 400-unit glyph 13 px, so the height of what was drawn tells which font drew it.
    private const int Short = 400;
    private const int Tall = 1400;

    private static readonly Lazy<bool> _libassAvailable = new(() =>
    {
        try
        {
            NativeLibraryResolver.Register();
            var library = LibassNative.AssLibraryInit();
            if (library == IntPtr.Zero)
            {
                return false;
            }

            LibassNative.AssLibraryDone(library);
            return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    });

    private readonly string _root = Path.Join(Path.GetTempPath(), $"ass-subsetter-fallback-{Guid.NewGuid():N}");
    private readonly List<IDisposable> _disposables = [];

    public LibassSupRenderingTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task ConvertAsync_ShouldDrawAMissingFontWithTheFallbackFace()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("fallback.ttf", "Fallback Sans", ('B', Tall)));

        var sets = await ConvertAsync(library, Script("Missing Family", "B"));

        Assert.True(Assert.Single(sets, set => set.Objects.Count > 0).Objects.Single().Height >= 40);
    }

    [Fact]
    public async Task ConvertAsync_ShouldDrawTextInLibasssBuiltInStyleWithTheLibrarysArial()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("arial.ttf", "Arial", ('B', Tall)));

        // Without a style named Default, an event whose style does not exist uses the one built into libass.
        var sets = await ConvertAsync(library, Script("Main Sans", "B").Replace("Style: Default,", "Style: Main,", StringComparison.Ordinal));

        Assert.True(Assert.Single(sets, set => set.Objects.Count > 0).Objects.Single().Height >= 20);
    }

    [Fact]
    public async Task ConvertAsync_ShouldDrawAGlyphTheMatchedFaceLacksWithTheFallbackFace()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(
            await FaceAsync("primary.ttf", "Primary Sans", ('A', Short)),
            await FaceAsync("fallback.ttf", "Fallback Sans", ('B', Tall)));

        // The line keeps its own family for 'A'; only 'B' comes from the fallback, which makes the line tall.
        var both = (await ConvertAsync(library, Script("Primary Sans", "AB"))).Single(set => set.Objects.Count > 0).Objects.Single();
        var primaryOnly = (await ConvertAsync(library, Script("Primary Sans", "A"))).Single(set => set.Objects.Count > 0).Objects.Single();

        Assert.True(primaryOnly.Height < 30, $"{primaryOnly}");
        Assert.True(both.Height >= 40, $"{both}");
        Assert.True(both.Width > primaryOnly.Width, $"{both} {primaryOnly}");
    }

    [Fact]
    public async Task ConvertAsync_ShouldDrawWhatAFaceFailedToSubsetWithAPlannedFallbackFace()
    {
        SkipUnlessLibass();
        var broken = await FaceAsync("broken.ttf", "Primary Sans", ('A', Short));
        await File.WriteAllBytesAsync(broken.Path, new byte[64], TestContext.Current.CancellationToken);
        var library = await PublishAsync(broken, await FaceAsync("fallback.ttf", "Fallback Sans", ('A', Tall), ('B', Tall)));

        // 'B' is planned for the fallback Face, which has 'A' as well, so 'A' is drawn with it when the broken file
        // yields no subset, rather than left blank.
        var both = Shown(await ConvertAsync(library, Script("Primary Sans", "AB"))).Object;
        var fallbackOnly = Shown(await ConvertAsync(library, Script("Primary Sans", "B"))).Object;

        Assert.True(both.Width > fallbackOnly.Width, $"{both} {fallbackOnly}");
    }

    [Fact]
    public async Task GenerateArtifacts_ShouldEmbedTheFallbackOnlyForSup()
    {
        var library = await PublishAsync(
            await FaceAsync("primary.ttf", "Primary Sans", ('A', Short)),
            await FaceAsync("fallback.ttf", "Fallback Sans", ('B', Tall)));
        var source = await SourceAsync(Script("Primary Sans", "AB"));
        var processor = new AssProcessor(library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);

        var sup = await processor.GenerateSupArtifactAsync(source, TestContext.Current.CancellationToken);
        var ass = await processor.GenerateSubsetArtifactAsync(source, TestContext.Current.CancellationToken);

        Assert.NotNull(sup);
        Assert.NotNull(ass);
        Assert.Equal(2, sup.Fonts.Count);
        Assert.NotNull(sup.FallbackFamily);
        Assert.StartsWith(sup.FallbackFamily, sup.Fonts[1].FileName, StringComparison.Ordinal);
        Assert.DoesNotContain(sup.FallbackFamily, sup.AssContent, StringComparison.Ordinal);
        Assert.Equal(0, sup.UncoveredCharacterCount);
        Assert.Single(ass.Fonts);
        Assert.Null(ass.FallbackFamily);
    }

    [Fact]
    public async Task GenerateSupArtifactAsync_ShouldHaveFreeTypeRunTheHintingProgramsOfAFallbackFaceWithOnlyALegacyCmap()
    {
        // Big5 A4A4 is U+4E2D, which only the fallback Face draws.
        const string Family = "Deterministic Subset Fixture";
        var path = Path.Join(_root, "big5.ttf");
        var data = GeneratedAnalysisFont.Create(CmapTables.Format2Big5((0xA4A4, 2)));
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
        var fallback = new RuntimeFontFace(0, path, 0, Family, "Regular", [Family], 400, 5, 0, false, false, "TrueType", 0, true)
        {
            ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)),
            UnicodeCoverage = [new UnicodeRange(0x4E2D, 0x4E2D)]
        };
        var library = await PublishAsync(await FaceAsync("primary.ttf", "Primary Sans", ('A', Short)), fallback);
        var source = await SourceAsync(Script("Primary Sans", "A\u4E2D"));
        var processor = new AssProcessor(library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);

        var sup = await processor.GenerateSupArtifactAsync(source, TestContext.Current.CancellationToken);

        Assert.NotNull(sup);
        Assert.Equal(0, sup.UncoveredCharacterCount);
        Assert.Equal(2, sup.Fonts.Count);
        var names = FontNameRewriterTests.ReadNames(sup.Fonts[1].Data.ToArray());
        Assert.Contains((3, 1, 0x0409, 1, sup.FallbackFamily!), names);
        Assert.Contains((3, 1, 0x0409, 16, sup.FallbackFamily + "-" + FreeTypeTrickyFonts.BorrowedName), names);
    }

    [Fact]
    public async Task GenerateSupArtifactAsync_ShouldSubsetAFallbackFaceFromAMacFontSuitcaseWhosePostTableHarfBuzzCannotRead()
    {
        // As in DynaFont's TTM fonts; U+0021 is a character only the fallback Face draws.
        const string Family = "Deterministic Subset Fixture";
        var post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post, 0x00040000);
        var path = Path.Join(_root, "fallback.ttm");
        var data = MacSuitcaseBuilder.Build(("FOND", 1, [0]), ("sfnt", 1, GeneratedAnalysisFont.Create(modify: tables => tables["post"] = post)));
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
        var fallback = new RuntimeFontFace(0, path, 0, Family, "Regular", [Family], 400, 5, 0, false, false, "TrueType", 0, true)
        {
            ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)),
            UnicodeCoverage = [new UnicodeRange(0x21, 0x21)]
        };
        var library = await PublishAsync(await FaceAsync("primary.ttf", "Primary Sans", ('A', Short)), fallback);
        var source = await SourceAsync(Script("Primary Sans", "A!"));
        var processor = new AssProcessor(library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);

        var sup = await processor.GenerateSupArtifactAsync(source, TestContext.Current.CancellationToken);

        Assert.NotNull(sup);
        Assert.Equal(0, sup.UncoveredCharacterCount);
        Assert.Equal(2, sup.Fonts.Count);
        var face = OpenTypeFontReader.Read(sup.Fonts[1].Data.ToArray()).Faces[0];
        Assert.Contains(0x21u, FontFaceInspector.Inspect(face).UnicodeMappings.Keys);
        Assert.Contains((3, 1, 0x0409, 1, sup.FallbackFamily!), FontNameRewriterTests.ReadNames(sup.Fonts[1].Data.ToArray()));
    }

    [Fact]
    public async Task ConvertAsync_ShouldRenderWhatIsCoveredAndLogTheUncoveredCountOnce()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("fallback.ttf", "Fallback Sans", ('A', Short), ('B', Tall)));
        var logger = new SubtitleInterceptorMiddlewareTests.RecordingLogger<AssToSupConverter>();

        var sets = await ConvertAsync(library, Script("Missing Family", "A一B二"), logger);

        Assert.Contains(sets, set => set.Objects.Count > 0);
        var blank = Assert.Single(logger.Entries, entry => entry.Message.Contains("render blank", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, blank.Level);
        Assert.Contains("] 2 distinct characters", blank.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SupCache_ShouldCacheAFallbackRenderUnderTheIdentityThatNamesIt()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("fallback.ttf", "Fallback Sans", ('B', Tall)));
        var source = await SourceAsync(Script("Missing Family", "B"));
        var config = new PluginConfiguration { SubtitleMode = SubtitleProcessingMode.ConvertToSup, WaitForSupConversion = true };
        var processor = new AssProcessor(library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
        var converter = new AssToSupConverter(() => config, NullLogger<AssToSupConverter>.Instance, processor);
        using var service = new SubtitleCacheService(() => config, processor, converter, null, Path.Join(_root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
        var item = Guid.NewGuid();

        var result = await service.GetOrGenerateSubtitleAsync(item, source, 640, 360, TestContext.Current.CancellationToken);

        // The conversion confirmed the fallback the cache identity names, so the SUP was published under it.
        var dependencies = library.GetSubtitleDependencies(source, includeFallback: true);
        Assert.NotEqual(library.GetSubtitleDependencies(source).Fingerprint, dependencies.Fingerprint);
        var fingerprint = SubtitleCacheFingerprint.Create(source, SubtitleProcessingMode.ConvertToSup, 640, 360, Math.Clamp(config.AssToSupFrameRate, 10, 60), dependencies.Fingerprint);
        Assert.True(result.IsReady);
        Assert.Equal(Path.Join(service.CacheFolderPath, $"{item:N}_{fingerprint}.sup"), result.Path);
    }

    [Fact]
    public async Task SupCache_ShouldRenderAnAnamorphicVideoOnItsDisplayCanvasUnderItsOwnName()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("primary.ttf", "Primary Sans", ('A', Tall)));
        var source = await SourceAsync(Script("Primary Sans", "A"));
        var config = new PluginConfiguration { SubtitleMode = SubtitleProcessingMode.ConvertToSup, WaitForSupConversion = true };
        var processor = new AssProcessor(library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
        var converter = new AssToSupConverter(() => config, NullLogger<AssToSupConverter>.Instance, processor);
        using var service = new SubtitleCacheService(() => config, processor, converter, null, Path.Join(_root, "cache"), NullLogger<SubtitleCacheService>.Instance, library);
        var item = Guid.NewGuid();

        var square = await service.GetOrGenerateSubtitleAsync(item, source, new VideoGeometry(1440, 1080), TestContext.Current.CancellationToken);
        var anamorphic = await service.GetOrGenerateSubtitleAsync(item, source, new VideoGeometry(1440, 1080, 4.0 / 3), TestContext.Current.CancellationToken);

        Assert.True(square.IsReady);
        Assert.True(anamorphic.IsReady);
        Assert.NotEqual(square.Path, anamorphic.Path);
        Assert.Equal(1440, Shown(Decode(await File.ReadAllBytesAsync(square.Path, TestContext.Current.CancellationToken))).Set.CanvasWidth);
        Assert.Equal(1920, Shown(Decode(await File.ReadAllBytesAsync(anamorphic.Path, TestContext.Current.CancellationToken))).Set.CanvasWidth);
    }

    [Fact]
    public async Task ConvertAsync_ShouldDrawAnAnamorphicVideoOnItsDisplayShapeAsTheStretchedStoredFrame()
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("primary.ttf", "Primary Sans", ('A', Tall)));
        var script = Script("Primary Sans", "{\\an7\\pos(120,90)}AAAA");

        var stored = Shown(await ConvertAsync(library, script, video: new VideoGeometry(1440, 1080)));
        var display = Shown(await ConvertAsync(library, script, video: new VideoGeometry(1440, 1080, 4.0 / 3)));

        // A 4:3 pixel aspect means players used to stretch the 1440-wide canvas to 1920. The canvas now has that shape,
        // and the drawing is that stretched picture: four thirds as wide, as high as before, not stretched again.
        Assert.Equal((1440, 1080), (stored.Set.CanvasWidth, stored.Set.CanvasHeight));
        Assert.Equal((1920, 1080), (display.Set.CanvasWidth, display.Set.CanvasHeight));
        Assert.InRange(display.Object.X, (stored.Object.X * 4 / 3) - 2, (stored.Object.X * 4 / 3) + 2);
        Assert.InRange(display.Object.Width, (stored.Object.Width * 4 / 3) - 3, (stored.Object.Width * 4 / 3) + 3);
        Assert.InRange(display.Object.Height, stored.Object.Height - 1, stored.Object.Height + 1);
        Assert.Equal(stored.Object.Y, display.Object.Y);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(576)]
    public async Task ConvertAsync_ShouldDrawAnamorphicStandardDefinitionOnItsStoredFrame(int height)
    {
        SkipUnlessLibass();
        var library = await PublishAsync(await FaceAsync("primary.ttf", "Primary Sans", ('A', Tall)));
        var script = Script("Primary Sans", "AAAA");

        // Every player, mpv included, stretches a DVD-sized canvas like the video, so its SUP stays what it was.
        var square = await ConvertBytesAsync(library, script, new VideoGeometry(720, height));
        var wide = await ConvertBytesAsync(library, script, new VideoGeometry(720, height, 16.0 / 9 * height / 720));

        Assert.Equal(square, wide);
        Assert.Equal(720, Shown(Decode(wide)).Set.CanvasWidth);
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        Directory.Delete(_root, true);
    }

    internal static List<DecodedSet> Decode(byte[] sup)
    {
        var sets = new List<DecodedSet>();
        DecodedSet? current = null;
        foreach (var (type, pts, data) in PgsEncoderTests.ParseSegments(sup))
        {
            switch (type)
            {
                case 0x16:
                    current = new DecodedSet(pts, BinaryPrimitives.ReadUInt16BigEndian(data), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)), []);
                    for (var i = 0; i < data[10]; i++)
                    {
                        current.Objects.Add(new PgsWindow(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(15 + (i * 8))), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(17 + (i * 8))), 0, 0));
                    }

                    break;
                case 0x15:
                    var id = BinaryPrimitives.ReadUInt16BigEndian(data);
                    current!.Objects[id] = current.Objects[id] with { Width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(7)), Height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(9)) };
                    break;
                case 0x80:
                    sets.Add(current!);
                    break;
            }
        }

        return sets;
    }

    internal static string Script(string fontName, string text, string scriptInfo = "PlayResX: 640\nPlayResY: 360")
        => "[Script Info]\nScriptType: v4.00+\n" + scriptInfo + "\n\n[V4+ Styles]\n"
            + "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n"
            + $"Style: Default,{fontName},32,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,2,10,10,10,1\n\n"
            + "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
            + $"Dialogue: 0,0:00:00.50,0:00:01.00,Default,,0,0,0,,{text}\n";

    internal static void SkipUnlessLibass()
    {
        if (!_libassAvailable.Value)
        {
            Assert.Skip("libass is not installed.");
        }
    }

    private static (DecodedSet Set, PgsWindow Object) Shown(List<DecodedSet> sets)
    {
        var set = Assert.Single(sets, set => set.Objects.Count > 0);
        return (set, Assert.Single(set.Objects));
    }

    private async Task<List<DecodedSet>> ConvertAsync(RuntimeFontLibrary library, string script, ILogger<AssToSupConverter>? logger = null, VideoGeometry? video = null)
        => Decode(await ConvertBytesAsync(library, script, video ?? new VideoGeometry(640, 360), logger));

    private async Task<byte[]> ConvertBytesAsync(RuntimeFontLibrary library, string script, VideoGeometry video, ILogger<AssToSupConverter>? logger = null)
    {
        var source = await SourceAsync(script);
        var output = Path.Join(_root, Guid.NewGuid().ToString("N") + ".sup");
        var processor = new AssProcessor(library, new AssDocumentParser(), NullLogger<AssProcessor>.Instance);
        var converter = new AssToSupConverter(() => new PluginConfiguration(), logger ?? NullLogger<AssToSupConverter>.Instance, processor);
        Assert.True(await converter.ConvertAsync(source, output, video, TestContext.Current.CancellationToken));
        return await File.ReadAllBytesAsync(output, TestContext.Current.CancellationToken);
    }

    private async Task<string> SourceAsync(string script)
    {
        var source = Path.Join(_root, Guid.NewGuid().ToString("N") + ".ass");
        await File.WriteAllTextAsync(source, script, TestContext.Current.CancellationToken);
        return source;
    }

    private async Task<RuntimeFontFace> FaceAsync(string fileName, string family, params (char Character, int Height)[] glyphs)
    {
        var path = Path.Join(_root, fileName);
        var data = OutlineTestFont.Create(family, [.. glyphs.Select(glyph => ((uint)glyph.Character, 400, glyph.Height))]);
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
        return new RuntimeFontFace(0, path, 0, family, "Regular", [family], 400, 5, 0, false, false, "TrueType", 0, true)
        {
            ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)),
            UnicodeCoverage = [.. glyphs.Select(glyph => new UnicodeRange(glyph.Character, glyph.Character)).OrderBy(range => range.Start)]
        };
    }

    private async Task<RuntimeFontLibrary> PublishAsync(params RuntimeFontFace[] faces)
    {
        var repository = new Mock<IFontRepository>();
        repository.Setup(r => r.LoadPublishedRuntimeFacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(faces);
        var fixture = new RuntimeFontLibraryFixture(repository.Object);
        _disposables.Add(fixture);
        await fixture.Library.LoadPublishedSnapshotAsync(null, TestContext.Current.CancellationToken);
        return fixture.Library;
    }

    internal sealed record DecodedSet(uint Pts, int CanvasWidth, int CanvasHeight, List<PgsWindow> Objects);
}
