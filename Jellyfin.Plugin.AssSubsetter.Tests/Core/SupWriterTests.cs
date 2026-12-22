using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Core;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class SupWriterTests
{
    private const int Width = 96;
    private const int Height = 24;

    [Fact]
    public void Show_ShouldStoreTheBitmapOfAFadeOnce()
    {
        var line = Line();
        Frame[] frames = [.. Enumerable.Range(1, 6).Select(step => new Frame(step * 40, [Faded(line, step * 255 / 6)]))];

        var sets = Play(frames, 280);

        Assert.Equal([1, 0, 0, 0, 0, 0, 0], sets.Select(set => set.Bitmaps));
        Assert.Equal([true, false, false, false, false, false, false], sets.Select(set => set.StartsEpoch));
        Assert.Equal([0, 1, 2, 3, 4, 5, 0], sets.Select(set => set.PaletteId));
        AssertShows(frames, sets, 1);
    }

    [Fact]
    public void Show_ShouldTellApartPixelsThatOnlyLookAlikeInSomeFrames()
    {
        // An opaque outline hides the shadow below its left half until it fades; recoloring then swaps the halves.
        Frame[] frames =
        [
            new(0, [Halves(0x101010FF, 0x101010FF)]),
            new(40, [Halves(0x101010C0, 0x10101080)]),
            new(80, [Halves(0xFF0000FF, 0x0000FFFF)]),
            new(120, [Halves(0x0000FFFF, 0xFF0000FF)])
        ];

        var sets = Play(frames, 160);

        Assert.Equal(1, sets.Sum(set => set.Bitmaps));
        AssertShows(frames, sets, 0);
    }

    [Fact]
    public void Show_ShouldStartAnEpochWithEveryFrameThatStaysOnScreen()
    {
        // A fade-in, two seconds of the finished line, a fade-out, and the next line right after it.
        var line = Line();
        Frame[] frames =
        [
            .. Enumerable.Range(1, 4).Select(step => new Frame(step * 40, [Faded(line, step * 60)])),
            new(200, [line]),
            .. Enumerable.Range(1, 4).Select(step => new Frame(2200 + (step * 40), [Faded(line, 255 - (step * 60))])),
            new(3000, [Faded(line, 200)]),
            new(3040, [line])
        ];

        var sets = Play(frames, 5000);

        // The finished line carries its own bitmap, which the fade-out reuses. So does the end of the fade-out, which
        // stays until the next line fades in from it, and the finished second line.
        Assert.Equal([40L, 200, 2360, 3040], sets.Where(set => set.StartsEpoch).Select(set => set.TimeMs));
        var shown = sets.Where(set => set.Windows.Count > 0).ToList();
        Assert.All(shown.Zip(sets.Skip(1)), pair => Assert.True(pair.First.StartsEpoch || pair.Second.TimeMs - pair.First.TimeMs <= 100));
        AssertShows(frames, sets, 1);
    }

    [Fact]
    public void Show_ShouldUseEachPaletteOfAnEpochOnce()
    {
        var line = Line();
        Frame[] frames = [.. Enumerable.Range(0, 20).Select(step => new Frame(step * 40, [Faded(line, 60 + (step * 9))]))];

        var sets = Play(frames, 800);

        Assert.Equal([0L, 320, 640], sets.Where(set => set.StartsEpoch).Select(set => set.TimeMs));
        Assert.Equal([.. Enumerable.Range(0, 20).Select(step => step % 8), 0], sets.Select(set => set.PaletteId));
        AssertShows(frames, sets, 1);
    }

    [Fact]
    public void Show_ShouldStartAnEpochWhenTheWindowsChange()
    {
        var line = Line();
        var below = line with { Y = 900 };
        Frame[] frames =
        [
            new(0, [line]),
            new(40, [line with { X = 11 }]),
            new(80, [line, below]),
            new(120, [Faded(line, 128), below]),
            new(160, [below])
        ];

        var sets = Play(frames, 200);

        Assert.Equal([1, 1, 2, 0, 1, 0], sets.Select(set => set.Bitmaps));
        AssertShows(frames, sets, 1);
    }

    [Fact]
    public void Show_ShouldKeepEveryFrameCloseWhenTheyDoNotFitOneBitmap()
    {
        // Gradients that change direction, noise, a fade of the noise and plain frames, in one window.
        var random = new Random(20261222);
        var noise = Bitmap((_, _) => (uint)random.NextInt64(1L << 32) | 0x80);
        List<SupBitmap> bitmaps = [];
        for (var i = 0; i < 40; i++)
        {
            var turn = i;
            bitmaps.Add((i / 5 % 4) switch
            {
                0 => Bitmap((x, y) => Color(x * 2, (y * 9) + turn, 255 - x, 255)),
                1 => Bitmap((x, y) => Color((x * turn) % 256, (y * x) % 256, turn * 6, 40 + (((x * 7) + (y * turn)) % 200))),
                2 => Faded(noise, 255 - ((i % 5) * 40)),
                _ => Halves((uint)random.NextInt64(1L << 32), (uint)random.NextInt64(1L << 32))
            });
        }

        Frame[] frames = [.. bitmaps.Select((bitmap, i) => new Frame(i * 40, [bitmap]))];

        var sets = Play(frames, 1600);

        Assert.InRange(sets.Sum(set => set.Bitmaps), 10, 39);
        for (var i = 0; i < frames.Length; i++)
        {
            // Not much worse than the frame gets with a palette and bitmap of its own.
            var alone = MeanSquaredError(frames[i], Play([frames[i]], 5000)[0]);
            Assert.InRange(MeanSquaredError(frames[i], sets[i]), 0, Math.Max(alone * 1.1, 3));
        }
    }

    [Fact]
    public void Clear_ShouldWriteNothingWhenNothingIsShown()
    {
        using var stream = new MemoryStream();
        var writer = new SupWriter(stream, 1920, 1080);

        writer.Clear(0);
        Assert.Equal(0, stream.Length);

        writer.Show(10, [Line()]);
        writer.Clear(1000);
        var length = stream.Length;
        writer.Clear(2000);

        Assert.True(length > 0);
        Assert.Equal(length, stream.Length);
    }

    [Fact]
    public void Quantizer_ShouldRefuseFramesThatMoveAndKeepTheOnesItHas()
    {
        // A plain box, then every pixel in a color of its own, which is what blurred text moving over it comes to.
        const int Side = 256;
        var plain = new SupBitmap(0, 0, Side, Side, [.. Enumerable.Repeat((byte)255, Side * Side * 4)]);
        var moved = plain with { Pixels = new byte[Side * Side * 4] };
        new Random(7).NextBytes(moved.Pixels);
        var quantizer = new PgsQuantizer();
        var alone = new PgsQuantizer();
        Assert.True(alone.TryAdd([plain]));
        Assert.True(quantizer.TryAdd([plain]));

        Assert.False(quantizer.TryAdd([moved]));

        var expected = new byte[Side * Side];
        var actual = new byte[Side * Side];
        Assert.Equal(1, quantizer.FrameCount);
        Assert.Equal(alone.Quantize(0, 1, expected), quantizer.Quantize(0, 1, actual));
        Assert.Equal(expected, actual);
        Assert.Equal(alone.Palette(0).ToArray(), quantizer.Palette(0).ToArray());
    }

    [Fact]
    public void Quantizer_ShouldTreatTheLastFrameKeptAsIfItWereAddedAlone()
    {
        var gradient = Bitmap((x, y) => Color(x * 2, y * 10, 255 - x, 40 + (y * 8)));
        var last = Faded(gradient, 200);
        var quantizer = new PgsQuantizer();
        var alone = new PgsQuantizer();
        Assert.True(quantizer.TryAdd([gradient]));
        Assert.True(quantizer.TryAdd([Line()]));
        Assert.True(quantizer.TryAdd([last]));
        Assert.True(alone.TryAdd([last]));

        quantizer.KeepLast();

        var expected = new byte[Width * Height];
        var actual = new byte[Width * Height];
        alone.Quantize(0, 1, expected);
        quantizer.Quantize(0, 1, actual);
        Assert.Equal(1, quantizer.FrameCount);
        Assert.Equal(expected, actual);
        Assert.Equal(alone.Palette(0).ToArray(), quantizer.Palette(0).ToArray());
    }

    [Fact]
    public void Quantizer_ShouldNotMixUpColorsWithThoseOfEarlierFrames()
    {
        // The same colors follow each other in every frame and again after a clear, but not in the same places.
        uint red = Color(255, 0, 0, 255), blue = Color(0, 0, 255, 255), white = Color(255, 255, 255, 255), green = Color(0, 255, 0, 255);
        SupBitmap[] first = [Halves(red, blue), Halves(white, green), Halves(white, green)];
        SupBitmap[] second = [Halves(blue, red), Halves(white, green), Halves(green, white)];
        var quantizer = new PgsQuantizer();
        foreach (var frames in new[] { first, second, first })
        {
            quantizer.Clear();
            Assert.All(frames, frame => Assert.True(quantizer.TryAdd([frame])));

            var indexed = new byte[Width * Height];
            Assert.Equal(0, quantizer.Quantize(0, frames.Length, indexed));
            for (var i = 0; i < frames.Length; i++)
            {
                var pixels = frames[i].Pixels;
                Assert.Equal(
                    Enumerable.Range(0, indexed.Length).Select(pixel => BinaryPrimitives.ReadUInt32BigEndian(pixels.AsSpan(pixel * 4))),
                    indexed.Select(index => quantizer.Palette(i)[index]));
            }
        }
    }

    private static uint Color(int r, int g, int b, int a) => ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | (uint)a;

    private static SupBitmap Bitmap(Func<int, int, uint> color)
    {
        var pixels = new byte[Width * Height * 4];
        for (var i = 0; i < Width * Height; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(pixels.AsSpan(i * 4), color(i % Width, i / Width));
        }

        return new SupBitmap(10, 20, Width, Height, pixels);
    }

    private static SupBitmap Halves(uint left, uint right) => Bitmap((x, _) => x < Width / 2 ? left : right);

    // White strokes with a dark anti-aliased outline, and empty space around them.
    private static SupBitmap Line() => Bitmap((x, y) =>
    {
        var distance = Math.Abs((x % 16) - 8) + (Math.Abs(y - (Height / 2)) / 4);
        var fill = Math.Clamp((5 - distance) * 100, 0, 255);
        return distance > 7 ? 0 : Color(fill, fill, fill, Math.Clamp((8 - distance) * 90, 0, 255));
    });

    private static SupBitmap Faded(SupBitmap bitmap, int opacity)
    {
        var pixels = bitmap.Pixels.ToArray();
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(pixels[i] * opacity / 255);
        }

        return bitmap with { Pixels = pixels };
    }

    private static List<PlayedSet> Play(Frame[] frames, long endMs)
    {
        using var stream = new MemoryStream();
        var writer = new SupWriter(stream, 1920, 1080);
        foreach (var frame in frames)
        {
            writer.Show(frame.TimeMs, frame.Bitmaps);
        }

        writer.Clear(endMs);
        var sets = Play(stream.ToArray());
        Assert.Equal([.. frames.Select(frame => frame.TimeMs), endMs], sets.Select(set => set.TimeMs));
        Assert.Empty(sets[^1].Windows);
        return sets;
    }

    // Plays a SUP by the rules of both ffmpeg's decoder and libpgs: an epoch start drops everything, IDs are looked up
    // among what the epoch defined, and neither an object nor a palette may be defined twice, since ffmpeg would take
    // the last definition while libpgs joins the objects and takes the first palette.
    private static List<PlayedSet> Play(byte[] sup)
    {
        var sets = new List<PlayedSet>();
        var palettes = new Dictionary<int, (int R, int G, int B, int A)?[]>();
        var objects = new Dictionary<int, (int Width, int Height, byte[] Indexed)>();
        byte[] pcs = [];
        var bitmaps = 0;
        foreach (var (type, pts, data) in PgsEncoderTests.ParseSegments(sup))
        {
            switch (type)
            {
                case 0x16:
                    pcs = data;
                    bitmaps = 0;
                    Assert.Equal(sets.Count, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(5)));
                    if (data[7] == 0x80)
                    {
                        palettes.Clear();
                        objects.Clear();
                    }

                    break;
                case 0x14:
                    Assert.InRange(data[0], 0, 7);
                    var palette = new (int, int, int, int)?[256];
                    for (var entry = 2; entry < data.Length; entry += 5)
                    {
                        var (r, g, b) = PgsEncoderTests.FfmpegYcbcrToRgb(data[entry + 1], data[entry + 2], data[entry + 3], true);
                        palette[data[entry]] = (r, g, b, data[entry + 4]);
                    }

                    palettes.Add(data[0], palette);
                    break;
                case 0x15:
                    Assert.Equal(0xC0, data[3]);
                    bitmaps++;
                    var (width, height) = (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(7)), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(9)));
                    objects.Add(BinaryPrimitives.ReadUInt16BigEndian(data), (width, height, PgsEncoderTests.StrictRleDecode(data.AsSpan(11), width, height)));
                    break;
                case 0x80:
                    // The update flag promises that only the palette is new.
                    Assert.Equal(pcs[7] == 0 && pcs[10] > 0 ? 0x80 : 0, pcs[8]);
                    var windows = new List<(PgsWindow, (int, int, int, int)[])>();
                    for (var i = 0; i < pcs[10]; i++)
                    {
                        var entry = pcs.AsSpan(11 + (i * 8));
                        var shown = objects[BinaryPrimitives.ReadUInt16BigEndian(entry)];
                        var window = new PgsWindow(BinaryPrimitives.ReadUInt16BigEndian(entry[4..]), BinaryPrimitives.ReadUInt16BigEndian(entry[6..]), shown.Width, shown.Height);
                        windows.Add((window, [.. shown.Indexed.Select(index => palettes[pcs[9]][index]!.Value)]));
                    }

                    sets.Add(new PlayedSet(pts / 90, pcs[7] == 0x80, pcs[9], bitmaps, windows));
                    break;
            }
        }

        return sets;
    }

    // The tolerance is per channel, premultiplied, on top of the two steps the palette's limited-range YCbCr costs.
    private static void AssertShows(Frame[] frames, List<PlayedSet> sets, int tolerance)
    {
        for (var i = 0; i < frames.Length; i++)
        {
            foreach (var (expected, actual) in Channels(frames[i], sets[i]))
            {
                Assert.InRange(actual, expected - tolerance - 2.5, expected + tolerance + 2.5);
            }
        }
    }

    private static double MeanSquaredError(Frame frame, PlayedSet set) => Channels(frame, set).Average(pair => (pair.Expected - pair.Actual) * (pair.Expected - pair.Actual));

    private static IEnumerable<(double Expected, double Actual)> Channels(Frame frame, PlayedSet set)
    {
        Assert.Equal(frame.Bitmaps.Select(bitmap => new PgsWindow(bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height)), set.Windows.Select(window => window.Window));
        foreach (var (bitmap, (_, pixels)) in frame.Bitmaps.Zip(set.Windows))
        {
            for (var i = 0; i < pixels.Length; i++)
            {
                var source = bitmap.Pixels.AsSpan(i * 4, 4).ToArray();
                var (r, g, b, a) = pixels[i];
                yield return (source[3], a);
                yield return (source[0] * source[3] / 255.0, r * a / 255.0);
                yield return (source[1] * source[3] / 255.0, g * a / 255.0);
                yield return (source[2] * source[3] / 255.0, b * a / 255.0);
            }
        }
    }

    private sealed record Frame(long TimeMs, SupBitmap[] Bitmaps);

    private sealed record PlayedSet(long TimeMs, bool StartsEpoch, int PaletteId, int Bitmaps, List<(PgsWindow Window, (int R, int G, int B, int A)[] Pixels)> Windows);
}
