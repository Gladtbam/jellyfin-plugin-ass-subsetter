using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssToSupConverterTests : IDisposable
{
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

    private readonly string _tempDir = Path.Join(Path.GetTempPath(), $"ass-subsetter-sup-{Guid.NewGuid():N}");

    public AssToSupConverterTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Compose_ClipsAndBlendsInTheSubtitleRegion()
    {
        using var images = new AssImages();
        var top = images.Add(1, 3, 2, 3, 2, 0x0000FF7F, [255, 0, 255, 255, 255, 255]);
        var first = images.Add(-1, 2, 4, 2, 5, 0xFF000000, [255, 255, 0, 255, 199, 255, 255, 255, 255, 199], top);

        var bitmap = Assert.Single(new SupFrameComposer().Compose(first, 6, 5).ToArray());

        Assert.Equal((0, 2, 3, 3), (bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height));
        Assert.Equal<byte>(
            [
                255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 255,
                255, 0, 0, 255, 127, 0, 128, 255, 255, 0, 0, 255,
                0, 0, 0, 0, 0, 0, 255, 128, 0, 0, 255, 128
            ], bitmap.Pixels[..36]);
    }

    [Fact]
    public void Compose_SkipsFullyTransparentLayers()
    {
        using var images = new AssImages();
        var image = images.Add(2, 3, 1, 1, 1, 0xFFFFFFFF, [255]);

        Assert.True(new SupFrameComposer().Compose(image, 6, 5).IsEmpty);
    }

    [Theory]
    [InlineData(6, 0)]
    [InlineData(-2, 0)]
    [InlineData(0, 5)]
    [InlineData(0, -2)]
    public void Compose_FullyClippedLayerReturnsNothing(int imageX, int imageY)
    {
        using var images = new AssImages();
        var image = images.Add(imageX, imageY, 2, 2, 2, 0xFFFFFFFF, [255, 255, 255, 255]);

        Assert.True(new SupFrameComposer().Compose(image, 6, 5).IsEmpty);
    }

    [Fact]
    public void Compose_ShouldSplitATopSignFromBottomDialogue()
    {
        using var images = new AssImages();
        var sign = images.Add(10, 5, 100, 20, 100, 0xFFFFFF00, Filled(100 * 20));
        var dialogue = images.Add(20, 400, 80, 30, 80, 0xFFD70000, Filled(80 * 30), sign);

        var bitmaps = new SupFrameComposer().Compose(dialogue, 200, 480).ToArray();

        Assert.Equal([(10, 5, 100, 20), (20, 400, 80, 30)], bitmaps.Select(bitmap => (bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height)).Order());
    }

    [Fact]
    public void Compose_ShouldSplitSideBySideSignsAtAColumnGap()
    {
        using var images = new AssImages();
        var left = images.Add(5, 10, 40, 20, 40, 0xFFFFFF00, Filled(40 * 20));
        var right = images.Add(150, 12, 40, 16, 40, 0xFFFFFF00, Filled(40 * 16), left);

        var bitmaps = new SupFrameComposer().Compose(right, 200, 100).ToArray();

        Assert.Equal([(5, 10, 40, 20), (150, 12, 40, 16)], bitmaps.Select(bitmap => (bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height)).Order());
    }

    [Fact]
    public void Compose_ShouldKeepOneRegionWhenSplittingSavesLittle()
    {
        using var images = new AssImages();
        var upper = images.Add(0, 0, 100, 50, 100, 0xFFFFFF00, Filled(100 * 50));
        var lower = images.Add(0, 52, 100, 48, 100, 0xFFFFFF00, Filled(100 * 48), upper);

        var bitmap = Assert.Single(new SupFrameComposer().Compose(lower, 200, 200).ToArray());

        Assert.Equal((0, 0, 100, 100), (bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height));
    }

    [Fact]
    public void Compose_ShouldKeepAColorBlendedOverItself()
    {
        // Every pair of partial coverages: white glow under a white antialiased edge must not turn black.
        using var images = new AssImages();
        var above = new byte[255 * 255];
        var below = new byte[255 * 255];
        for (var i = 0; i < above.Length; i++)
        {
            above[i] = (byte)((i % 255) + 1);
            below[i] = (byte)((i / 255) + 1);
        }

        var edge = images.Add(0, 0, 255, 255, 255, 0xFFFEFD00, above);
        var glow = images.Add(0, 0, 255, 255, 255, 0xFFFEFD00, below, edge);

        var bitmap = Assert.Single(new SupFrameComposer().Compose(glow, 255, 255).ToArray());

        for (var offset = 0; offset < above.Length * 4; offset += 4)
        {
            Assert.Equal((255, 254, 253), (bitmap.Pixels[offset], bitmap.Pixels[offset + 1], bitmap.Pixels[offset + 2]));
        }
    }

    [Fact]
    public void Compose_ShouldMatchPerPixelBlendingInOneOrTwoRegions()
    {
        var random = new Random(20261205);
        var composer = new SupFrameComposer();
        var splits = 0;
        for (var frame = 0; frame < 400; frame++)
        {
            using var images = new AssImages();
            var first = IntPtr.Zero;
            for (var layer = random.Next(1, 6); layer > 0; layer--)
            {
                var width = random.Next(1, 40);
                var height = random.Next(1, 30);
                var stride = width + random.Next(0, 4);
                var coverage = RandomCoverage(random, stride * height);
                var alpha = random.Next(3) switch { 0 => 0u, 1 => 255u, _ => (uint)random.Next(256) };
                var color = ((uint)random.Next(1 << 24) << 8) | alpha;
                first = images.Add(random.Next(-20, 70), random.Next(-20, 55), width, height, stride, color, coverage, first);
            }

            var expected = ReferenceCompose(first, 64, 48, out var x, out var y, out var cropWidth, out var cropHeight);

            var single = composer.Compose(first, 64, 48, allowSplit: false).ToArray();
            Assert.Equal(expected.Length == 0 ? 0 : 1, single.Length);
            if (single.Length == 0)
            {
                continue;
            }

            Assert.Equal((x, y, cropWidth, cropHeight), (single[0].X, single[0].Y, single[0].Width, single[0].Height));
            Assert.Equal(expected, single[0].Pixels[..expected.Length]);

            // Split regions must be disjoint, inside the single region, and together hold exactly its pixels.
            var regions = composer.Compose(first, 64, 48).ToArray();
            Assert.InRange(regions.Length, 1, 2);
            splits += regions.Length - 1;
            if (regions.Length == 2)
            {
                var (a, b) = (regions[0], regions[1]);
                Assert.True(a.X + a.Width <= b.X || b.X + b.Width <= a.X || a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y);
            }

            var pasted = new byte[expected.Length];
            foreach (var region in regions)
            {
                Assert.True(region.X >= x && region.Y >= y && region.X + region.Width <= x + cropWidth && region.Y + region.Height <= y + cropHeight);
                for (var row = 0; row < region.Height; row++)
                {
                    region.Pixels.AsSpan(row * region.Width * 4, region.Width * 4)
                        .CopyTo(pasted.AsSpan((((region.Y - y + row) * cropWidth) + region.X - x) * 4));
                }
            }

            Assert.Equal(expected, pasted);
        }

        Assert.True(splits > 20, $"Only {splits} frames were split.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task EncodingQueue_ShouldWriteWhatOneWriterWrites(int encoders)
    {
        var random = new Random(20261222);
        using var expected = new MemoryStream();
        using var actual = new MemoryStream();
        var alone = new SupWriter(expected, 64, 48);
        var composer = new SupFrameComposer();
        await WithinAMinute(() =>
        {
            using var queue = new SupEncodingQueue(actual, 64, 48, encoders, TestContext.Current.CancellationToken);
            var time = 0;
            var (x, size) = (0, 4);
            for (var frame = 0; frame < 600; frame++)
            {
                // Some frames are empty and clear the screen, some stay on it. The others change in the windows of the
                // frame before or move to new ones. The large ones take much longer to encode than those after them, and
                // too much changes in them to share a bitmap, which makes a writer group fewer of the frames that follow.
                using var images = new AssImages();
                if (random.Next(5) == 0)
                {
                    (x, size) = (random.Next(3), random.Next(3) == 0 ? 40 : 4);
                }

                var image = IntPtr.Zero;
                if (random.Next(12) != 0)
                {
                    image = images.Add(x, 4, size, size, size, 0x20C0FF00u + (uint)random.Next(200), RandomCoverage(random, size * size));
                }

                var bitmaps = composer.Compose(image, 64, 48);
                if (bitmaps.IsEmpty)
                {
                    alone.Clear(time);
                }
                else
                {
                    alone.Show(time, bitmaps);
                }

                var queued = queue.Take();
                queued.Compose(image, 64, 48);
                queue.Add(time, queued);
                time += random.Next(10) == 0 ? 500 : 40;
            }

            alone.Clear(time);
            queue.Complete(time);
        });

        Assert.True(actual.Length > 0);
        Assert.Equal(expected.ToArray(), actual.ToArray());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(100, 1)]
    [InlineData(100, 3)]
    public async Task EncodingQueue_ShouldThrowTheErrorOfAFailedWrite(int frames, int encoders)
    {
        using var stream = new MemoryStream([], writable: false);
        await WithinAMinute(() => Assert.Throws<NotSupportedException>(() =>
        {
            using var images = new AssImages();
            var image = images.Add(0, 0, 1, 1, 1, 0xFFFFFF00, [255]);
            using var queue = new SupEncodingQueue(stream, 64, 48, encoders, TestContext.Current.CancellationToken);
            for (var frame = 0; frame < frames; frame++)
            {
                // Two frames each: the empty one makes the writer write what it holds back.
                var shown = queue.Take();
                shown.Compose(image, 64, 48);
                queue.Add(frame * 80, shown);
                var empty = queue.Take();
                empty.Compose(IntPtr.Zero, 64, 48);
                queue.Add((frame * 80) + 40, empty);
            }

            queue.Complete(frames * 80);
        }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task EncodingQueue_ShouldStopWhenCancelled(int encoders)
    {
        using var stream = new MemoryStream();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await WithinAMinute(() =>
        {
            using var images = new AssImages();
            var image = images.Add(0, 0, 1, 1, 1, 0xFFFFFF00, [255]);
            using var queue = new SupEncodingQueue(stream, 64, 48, encoders, cancellation.Token);
            var shown = queue.Take();
            shown.Compose(image, 64, 48);
            queue.Add(0, shown);
            cancellation.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(queue.Take);
            Assert.ThrowsAny<OperationCanceledException>(() => queue.Complete(40));
        });
    }

    [Fact]
    public void BuildTimePoints_StaticEventsNeedOnlyTheirBoundaries()
    {
        var timeline = Timeline((1000, 3000, ""), (2000, 5000, "{\\pos(10,10)\\org(5,5)\\frz10}static"));

        Assert.Equal([1000L, 2000, 3000, 5000], timeline.BuildTimePoints(24));
    }

    [Fact]
    public void BuildTimePoints_ShouldShareOneGridAcrossOverlappingAnimations()
    {
        // Thirty signs starting 7 ms apart used to be sampled on thirty interleaved grids.
        var timeline = new SupTimeline();
        for (var i = 0; i < 30; i++)
        {
            Add(timeline, i * 7, 5000 + (i * 7), $"{{\\move({i},0,{i + 100},50)}}sign");
        }

        var points = timeline.BuildTimePoints(24);

        Assert.Equal(24, points.Count(point => point is >= 2000 and < 3000));
        var grid = Enumerable.Range(0, 200).Select(frame => frame * 1000L / 24).ToHashSet();
        Assert.All(points.Where(point => point is >= 1000 and < 5000), point => Assert.Contains(point, grid));
        Assert.Equal(points.Order().Distinct(), points);
    }

    [Fact]
    public void BuildTimePoints_ShouldNotSampleCloseToABoundary()
    {
        var timeline = Timeline((0, 1000, "{\\move(0,0,100,100)}moving"), (501, 700, "static"));

        var points = timeline.BuildTimePoints(24);

        // A grid frame within half a frame of a boundary would be shown for a millisecond or two.
        Assert.Contains(501L, points);
        Assert.Contains(700L, points);
        Assert.DoesNotContain(points, point => point != 501 && Math.Abs(point - 501) < 21);
        Assert.DoesNotContain(points, point => point != 700 && Math.Abs(point - 700) < 21);
        Assert.DoesNotContain(999L, points);
    }

    [Fact]
    public void BuildTimePoints_ShouldShowAFinishedFadeInEvenNextToAnEarlierBoundary()
    {
        // The fade-in ends at 1290. The grid frame after it is within half a frame of the boundary at 1280, which still
        // shows the fade unfinished, so only the fade's own end shows the settled line before 2280.
        var timeline = Timeline((1000, 3000, "{\\fad(290,0)}fading"), (1280, 2280, "next"));

        var points = timeline.BuildTimePoints(24);

        Assert.Contains(1290L, points);
        Assert.Equal(points.Order().Distinct(), points);
    }

    [Fact]
    public void BuildTimePoints_ShouldSampleFadesOnlyWhileFading()
    {
        var timeline = Timeline((0, 10000, "{\\fad(500,1000)}fading"));

        var points = timeline.BuildTimePoints(24);

        Assert.DoesNotContain(points, point => point is > 600 and < 9000);
        Assert.Contains(points, point => point is >= 500 and < 542);
        Assert.True(points.Count(point => point is > 0 and < 500) >= 10);
        Assert.True(points.Count(point => point is > 9000 and < 10000) >= 20);
    }

    [Theory]
    [InlineData("", "{\\k20}ka{\\k30}ra", "Continuous")]
    [InlineData("", "{\\K20}ka", "Continuous")]
    [InlineData("", "{\\kf20}ka", "Continuous")]
    [InlineData("", "{\\ko20}ka", "Continuous")]
    [InlineData("", "{\\kt10\\k5}ka", "Continuous")]
    [InlineData("", "{\\ k10}spaced", "Continuous")]
    [InlineData("", "{\\t(\\frz30)}spin", "Continuous")]
    [InlineData("", "{\\move(0,0,10,10)}move", "Continuous")]
    [InlineData("", "{\\fade(255,0,255,0,100,200,300)}fade", "Continuous")]
    [InlineData("", "{\\fad(100,200)}{\\t(\\bord3)}both", "Continuous")]
    [InlineData("", "{\\fad(100,200)\\pos(1,2)}fade", "Fade")]
    [InlineData("", "{\\org(10,10)\\frz30}origin only", "None")]
    [InlineData("", "{\\fax0.1\\fs20\\fn move\\b1\\blur3\\clip(0,0,5,5)}look-alikes", "None")]
    [InlineData("", "\\move(0,0,1,1) outside a block", "None")]
    [InlineData("", "{unclosed \\move(0,0,1,1)", "None")]
    [InlineData("Banner;5", "text", "Continuous")]
    [InlineData("Scroll up;0;100;5", "text", "Continuous")]
    [InlineData("Scroll down;0;100;5", "text", "Continuous")]
    [InlineData("banner;5", "text", "None")]
    [InlineData("Karaoke", "text", "None")]
    public void Classify_ShouldFollowLibassTagsAndEffects(string effect, string text, string expected)
    {
        // The enum is internal, so the cases name it; a public test method cannot take it as a parameter.
        Assert.Equal(expected, SupTimeline.Classify(Encoding.UTF8.GetBytes(effect), Encoding.UTF8.GetBytes(text), out _, out _).ToString());
    }

    [Fact]
    public void Classify_ShouldReadFadeLengths()
    {
        Assert.Equal(SupTimeline.Animation.Fade, SupTimeline.Classify([], "{\\fad( 150 , 250 )}x"u8, out var fadeIn, out var fadeOut));
        Assert.Equal((150, 250), (fadeIn, fadeOut));
    }

    [Fact]
    public void LibassStructs_ShouldMatchTheCLayout()
    {
        var is64 = IntPtr.Size == 8;
        Assert.Equal(is64 ? 80 : 56, Marshal.SizeOf<LibassNative.AssEvent>());
        Assert.Equal(16, (int)Marshal.OffsetOf<LibassNative.AssEvent>(nameof(LibassNative.AssEvent._readOrder)));
        Assert.Equal(is64 ? 56 : 44, (int)Marshal.OffsetOf<LibassNative.AssEvent>(nameof(LibassNative.AssEvent._effect)));
        Assert.Equal(is64 ? 64 : 48, (int)Marshal.OffsetOf<LibassNative.AssEvent>(nameof(LibassNative.AssEvent._text)));
        Assert.Equal(8, (int)Marshal.OffsetOf<LibassNative.AssTrack>(nameof(LibassNative.AssTrack._nEvents)));
        Assert.Equal(is64 ? 24 : 20, (int)Marshal.OffsetOf<LibassNative.AssTrack>(nameof(LibassNative.AssTrack._events)));
    }

    [Fact]
    public void ReadTimeline_ShouldUseTheTimesLibassParsed()
    {
        SkipUnlessLibass();
        var script = Script(
            "Dialogue: 0,0:00:05.5,0:00:07.00,Default,,0,0,0,,one fraction digit is centiseconds × 10",
            "Dialogue: 0,0:00:05.500,0:00:12.00,Default,,0,0,0,Banner;5,three digits are read the same way",
            "Dialogue: 0,0:00:20.00,0:00:19.00,Default,,0,0,0,,never shown");
        var library = LibassNative.AssLibraryInit();
        var track = IntPtr.Zero;
        try
        {
            track = AssToSupConverter.ReadTrack(library, script);

            var timeline = AssToSupConverter.ReadTimeline(track);

            Assert.Equal(2, timeline.EventCount);
            Assert.Equal(12000, timeline.EndMs);
            var points = timeline.BuildTimePoints(24);
            Assert.Equal(5050, points[0]);
            Assert.Contains(7000L, points);
            Assert.Contains(10000L, points);
            Assert.Equal(12000, points[^1]);
            Assert.DoesNotContain(points, point => point is > 5050 and < 7000 or > 7000 and < 10000);
            Assert.Contains(points, point => point is > 10000 and < 12000);
        }
        finally
        {
            if (track != IntPtr.Zero)
            {
                LibassNative.AssFreeTrack(track);
            }

            LibassNative.AssLibraryDone(library);
        }
    }

    [Fact]
    public async Task ConvertAsync_ShouldWriteTimedTwoObjectDisplaySetsThatDecode()
    {
        SkipUnlessLibass();
        var sets = await ConvertAsync(
            "Dialogue: 0,0:00:00.5,0:00:01.00,Default,,0,0,0,,{\\an7\\pos(10,10)\\p1}m 0 0 l 40 0 40 20 0 20{\\p0}",
            "Dialogue: 0,0:00:00.5,0:00:01.00,Default,,0,0,0,,{\\an7\\pos(10,300)\\c&H00D7FF&\\p1}m 0 0 l 60 0 60 20 0 20{\\p0}",
            "Dialogue: 0,0:00:02.00,0:00:03.00,Default,,0,0,0,Banner;5,{\\p1}m 0 0 l 20 0 20 20 0 20{\\p0}",
            "Dialogue: 0,0:00:04.00,0:00:05.00,Default,,0,0,0,,{\\an7\\move(30,30,30,30)\\p1}m 0 0 l 20 0 20 20 0 20{\\p0}");

        // The first line starts at 50 ms as libass reads it, with the sign and dialogue as two objects. libass pads
        // its bitmaps to whole rasterizer tiles, so each object covers its drawing rather than matching it.
        var first = sets[0];
        Assert.Equal(50u * 90, first.Pts);
        var objects = first.Objects.OrderBy(o => o.Y).ToList();
        Assert.Equal(2, objects.Count);
        Assert.True(Covers(objects[0], new PgsWindow(10, 10, 40, 20)) && objects[0].Y + objects[0].Height < 300, $"{objects[0]}");
        Assert.True(Covers(objects[1], new PgsWindow(10, 300, 60, 20)), $"{objects[1]}");
        Assert.Equal(objects, first.Windows.OrderBy(window => window.Y));
        Assert.Equal((1000u * 90, 0), (sets[1].Pts, sets[1].Objects.Count));
        Assert.Equal(objects, sets[1].Windows.OrderBy(window => window.Y));

        // The banner moves on every frame of the shared grid, never closer together than half a frame.
        var banner = sets.Where(set => set.Pts >= 2000 * 90 && set.Pts < 3000 * 90).ToList();
        Assert.InRange(banner.Count, 20, 26);
        Assert.All(banner.Zip(banner.Skip(1)), pair => Assert.True(pair.Second.Pts - pair.First.Pts >= 20 * 90));
        Assert.Equal(banner.Count, banner.Select(set => set.Objects[0].X).Distinct().Count());

        // A \move that stays put renders the same image every frame, which libass reports as unchanged.
        Assert.Equal([4000 * 90, 5000 * 90], sets.Where(set => set.Pts >= 4000 * 90).Select(set => set.Pts));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    private static void SkipUnlessLibass()
    {
        if (!_libassAvailable.Value)
        {
            Assert.Skip("libass is not installed.");
        }
    }

    private static bool Covers(PgsWindow outer, PgsWindow inner)
        => outer.X <= inner.X && outer.Y <= inner.Y
            && outer.X + outer.Width >= inner.X + inner.Width && outer.Y + outer.Height >= inner.Y + inner.Height;

    private static string Script(params string[] events)
        => "[Script Info]\nScriptType: v4.00+\nPlayResX: 640\nPlayResY: 360\n\n[V4+ Styles]\n"
            + "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n"
            + "Style: Default,Deterministic Subset Fixture,32,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,2,10,10,10,1\n\n"
            + "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
            + string.Join('\n', events) + '\n';

    private static SupTimeline Timeline(params (long Start, long End, string Text)[] events)
    {
        var timeline = new SupTimeline();
        foreach (var (start, end, text) in events)
        {
            Add(timeline, start, end, text);
        }

        return timeline;
    }

    private static void Add(SupTimeline timeline, long start, long end, string text)
        => timeline.AddEvent(start, end - start, [], Encoding.UTF8.GetBytes(text));

    // Fails instead of hanging the run when two threads wait for each other.
    private static Task WithinAMinute(Action action)
        => Task.Run(action, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

    // Runs of empty, solid and mixed coverage, some of them longer than what is blended in one go.
    private static byte[] RandomCoverage(Random random, int length)
    {
        var coverage = new byte[length];
        for (var i = 0; i < length;)
        {
            var run = Math.Min(random.Next(2) == 0 ? 1 : random.Next(1, 30), length - i);
            coverage.AsSpan(i, run).Fill(random.Next(3) switch { 0 => 0, 1 => 255, _ => (byte)random.Next(256) });
            i += run;
        }

        return coverage;
    }

    private static byte[] Filled(int length) => Enumerable.Repeat((byte)255, length).ToArray();

    private async Task<List<DecodedSet>> ConvertAsync(params string[] events)
    {
        var artifact = new SubsetArtifact(Script(events), [new SubsetFontAttachment("fixture.ttf", "font/ttf", GeneratedAnalysisFont.Create())]);
        var output = Path.Join(_tempDir, "subtitle.sup");
        var converter = new AssToSupConverter(() => new PluginConfiguration(), NullLogger<AssToSupConverter>.Instance, new PreparedProcessor(artifact));

        Assert.True(await converter.ConvertAsync("not-read.ass", output, new VideoGeometry(640, 360), TestContext.Current.CancellationToken));

        var sets = new List<DecodedSet>();
        DecodedSet? current = null;
        foreach (var (type, pts, data) in PgsEncoderTests.ParseSegments(await File.ReadAllBytesAsync(output, TestContext.Current.CancellationToken)))
        {
            switch (type)
            {
                case 0x16:
                    current = new DecodedSet(pts, [], []);
                    for (var i = 0; i < data[10]; i++)
                    {
                        current.Objects.Add(new PgsWindow(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(15 + (i * 8))), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(17 + (i * 8))), 0, 0));
                    }

                    break;
                case 0x17:
                    for (var i = 0; i < data[0]; i++)
                    {
                        current!.Windows.Add(new PgsWindow(
                            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2 + (i * 9))),
                            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4 + (i * 9))),
                            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6 + (i * 9))),
                            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8 + (i * 9)))));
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

    // The per-pixel blend of the single-region composer. Layers that are fully transparent or fully clipped are
    // skipped: they add no pixel, and letting their clamped edges widen the region only made the object larger.
    private static byte[] ReferenceCompose(IntPtr firstImage, int width, int height, out int cropX, out int cropY, out int cropW, out int cropH)
    {
        int minX = width, minY = height, maxX = 0, maxY = 0;
        for (var current = firstImage; current != IntPtr.Zero;)
        {
            var img = Marshal.PtrToStructure<LibassNative.AssImage>(current);
            current = img._next;
            int x0 = Math.Max(img._dstX, 0), y0 = Math.Max(img._dstY, 0), x1 = Math.Min(img._dstX + img._w, width), y1 = Math.Min(img._dstY + img._h, height);
            if (img._w > 0 && img._h > 0 && img._bitmap != IntPtr.Zero && (img._color & 0xFF) != 0xFF && x1 > x0 && y1 > y0)
            {
                (minX, minY, maxX, maxY) = (Math.Min(minX, x0), Math.Min(minY, y0), Math.Max(maxX, x1), Math.Max(maxY, y1));
            }
        }

        if (maxX <= minX || maxY <= minY)
        {
            cropX = cropY = cropW = cropH = 0;
            return [];
        }

        (cropX, cropY, cropW, cropH) = (minX, minY, maxX - minX, maxY - minY);
        var canvas = new byte[cropW * cropH * 4];
        for (var current = firstImage; current != IntPtr.Zero;)
        {
            var img = Marshal.PtrToStructure<LibassNative.AssImage>(current);
            current = img._next;
            if (img._w <= 0 || img._h <= 0 || img._bitmap == IntPtr.Zero)
            {
                continue;
            }

            int r = (byte)(img._color >> 24), g = (byte)(img._color >> 16), b = (byte)(img._color >> 8), baseAlpha = (byte)(255 - (img._color & 0xFF));
            for (var y = 0; y < img._h; y++)
            {
                var dstY = img._dstY - cropY + y;
                for (var x = 0; x < img._w && dstY >= 0 && dstY < cropH; x++)
                {
                    var dstX = img._dstX - cropX + x;
                    var coverage = Marshal.ReadByte(img._bitmap, (y * img._stride) + x);
                    var alpha = ((coverage * baseAlpha) + 127) / 255;
                    if (dstX < 0 || dstX >= cropW || coverage == 0 || alpha == 0)
                    {
                        continue;
                    }

                    var offset = ((dstY * cropW) + dstX) * 4;
                    int dstR = canvas[offset], dstG = canvas[offset + 1], dstB = canvas[offset + 2], dstA = canvas[offset + 3];
                    var outA = alpha + (dstA * (255 - alpha) / 255m);
                    byte Blend(int above, int below) => checked((byte)Math.Round(((above * alpha) + (below * dstA * (255 - alpha) / 255m)) / outA, MidpointRounding.AwayFromZero));
                    canvas[offset] = Blend(r, dstR);
                    canvas[offset + 1] = Blend(g, dstG);
                    canvas[offset + 2] = Blend(b, dstB);
                    canvas[offset + 3] = (byte)Math.Round(outA, MidpointRounding.AwayFromZero);
                }
            }
        }

        return canvas;
    }

    private sealed record DecodedSet(uint Pts, List<PgsWindow> Objects, List<PgsWindow> Windows);

    private sealed class PreparedProcessor(SubsetArtifact artifact) : AssProcessor(
        (_, _, _) => Task.FromResult<Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.FontFileLease?>(null),
        () => "test", new AssDocumentParser(), NullLogger<AssProcessor>.Instance)
    {
        public override Task<SubsetArtifact?> GenerateSupArtifactAsync(string inputAssPath, CancellationToken cancellationToken = default)
            => Task.FromResult<SubsetArtifact?>(artifact);
    }

    private sealed class AssImages : IDisposable
    {
        private readonly List<IntPtr> _allocations = [];

        internal IntPtr Add(int x, int y, int width, int height, int stride, uint color, byte[] coverage, IntPtr next = default)
        {
            var bitmap = Marshal.AllocHGlobal(coverage.Length);
            _allocations.Add(bitmap);
            Marshal.Copy(coverage, 0, bitmap, coverage.Length);
            var address = Marshal.AllocHGlobal(Marshal.SizeOf<LibassNative.AssImage>());
            _allocations.Add(address);
            Marshal.StructureToPtr(new LibassNative.AssImage
            {
                _w = width,
                _h = height,
                _stride = stride,
                _bitmap = bitmap,
                _color = color,
                _dstX = x,
                _dstY = y,
                _next = next
            }, address, false);
            return address;
        }

        public void Dispose()
        {
            foreach (var address in _allocations)
            {
                Marshal.FreeHGlobal(address);
            }
        }
    }
}
