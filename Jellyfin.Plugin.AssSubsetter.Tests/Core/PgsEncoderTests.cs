using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Core;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class PgsEncoderTests
{
    [Fact]
    public void Quantize_KeepsTransparentAndFirstSeenColors()
    {
        byte[] rgba = [255, 0, 0, 255, 1, 2, 3, 0, 0, 0, 255, 128, 255, 0, 0, 255];

        var (indexed, palette) = Quantize(rgba);

        Assert.Equal<byte>([1, 0, 2, 1], indexed);
        Assert.Equal<uint>([0, 0xFF0000FF, 0x0000FF80], palette);
    }

    [Fact]
    public void Quantize_ShouldGiveLateDialogueItsOwnColorWhenAnEarlierSignHasManyColors()
    {
        // A blurred sign fills the top rows with thousands of colors before the gold dialogue below appears.
        const int Width = 64;
        var rgba = new byte[Width * 80 * 4];
        for (var y = 0; y < 60; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                SetPixel(rgba, Width, x, y, (byte)(x * 4), (byte)(y * 4), (byte)(255 - (x * 2)), (byte)(16 + (((x + y) * 7) % 240)));
            }
        }

        for (var y = 60; y < 80; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var gold = x is > 4 and < 59 && y is > 64 and < 76;
                SetPixel(rgba, Width, x, y, gold ? (byte)255 : (byte)16, gold ? (byte)215 : (byte)16, gold ? (byte)0 : (byte)16, 255);
            }
        }

        var (indexed, palette) = Quantize(rgba);

        Assert.True(palette.Length <= 256);
        var goldEntry = palette[indexed[(70 * Width) + 30]];
        Assert.Equal(0xFFD700FFu, goldEntry);
        Assert.Equal(0x101010FFu, palette[indexed[(62 * Width) + 1]]);

        // About 7 here; filling the palette in first-seen order left the dialogue a sign color, at about 106.
        var error = MeanPremultipliedError(rgba, indexed, palette);
        Assert.True(error < 10, $"Mean error {error}");
    }

    [Fact]
    public void Quantize_ShouldKeepSmoothGradientsClose()
    {
        // Anti-aliased, blurred and shadowed text yields thousands of colors along a few gradients.
        const int Width = 256;
        var rgba = new byte[Width * 64 * 4];
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                SetPixel(rgba, Width, x, y, (byte)x, (byte)(255 - x), (byte)(y * 4), (byte)(64 + (y * 3)));
            }
        }

        var (indexed, palette) = Quantize(rgba);

        // About 7 here, near the best 255 cells can do on this spread; the first-seen palette gave about 155.
        var error = MeanPremultipliedError(rgba, indexed, palette);
        Assert.True(error < 10, $"Mean error {error}");
    }

    [Fact]
    public void Quantize_ShouldNotDependOnEarlierFrames()
    {
        var random = new Random(20261205);
        var recycled = new PgsQuantizer();
        var indexed = new byte[4096];
        for (var frame = 0; frame < 60; frame++)
        {
            // Few colors keep them exact; many need the median cut. Shared colors across frames meet stale tables.
            var distinct = random.Next(3) switch { 0 => random.Next(1, 200), 1 => random.Next(256, 600), _ => random.Next(2000, 20000) };
            var pixels = random.Next(1, indexed.Length + 1);
            var rgba = new byte[pixels * sizeof(uint)];
            for (var i = 0; i < pixels;)
            {
                var color = (uint)random.Next(distinct) * 2654435761u;
                if (random.Next(5) == 0)
                {
                    color &= 0xFFFFFF00;
                }

                for (var run = random.Next(1, 8); run > 0 && i < pixels; run--, i++)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(rgba.AsSpan(i * sizeof(uint)), color);
                }
            }

            var (expectedIndexed, expectedPalette) = Quantize(rgba);
            recycled.Clear();
            Assert.True(recycled.TryAdd([new SupBitmap(0, 0, pixels, 1, rgba)]));
            recycled.Quantize(0, 1, indexed.AsSpan(0, pixels));

            Assert.Equal(expectedPalette, recycled.Palette(0).ToArray());
            Assert.Equal(expectedIndexed, indexed[..pixels]);
            Assert.Equal(0u, expectedPalette[0]);
            for (var i = 0; i < pixels; i++)
            {
                // Only transparent pixels take the transparent entry, and every index is in the palette.
                Assert.Equal(rgba[(i * 4) + 3] == 0, expectedIndexed[i] == 0);
                Assert.True(expectedIndexed[i] < recycled.PaletteCount);
            }
        }
    }

    [Fact]
    public void RleEncode_ShouldWriteShortColorRunsAsBareBytes()
    {
        byte[] indexed = [5, 7, 7, 9, 9, 9, 0];
        var destination = new byte[PgsEncoder.GetMaxRleLength(indexed.Length, 1)];

        var length = PgsEncoder.RleEncode(indexed, indexed.Length, 1, destination);

        // One pixel is CC and two are CC CC; 00 8L CC is only defined for three to 63 pixels.
        Assert.Equal<byte>([5, 7, 7, 0x00, 0x83, 9, 0x00, 0x01, 0x00, 0x00], destination[..length]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200)]
    public void RleEncode_ShouldDecodeExactlyForEveryRunLength(byte color)
    {
        // Each run sits alone, after a different pixel, and before one, so it starts and ends lines and runs.
        int[] lengths = [.. Enumerable.Range(1, 130), 16381, 16382, 16383, 16384, 16385, 16386, 32766, 32767, 32768];
        foreach (var length in lengths)
        {
            foreach (var (before, after) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                var other = color == 3 ? (byte)4 : (byte)3;
                var row = new List<byte>();
                if (before)
                {
                    row.Add(other);
                }

                row.AddRange(Enumerable.Repeat(color, length));
                if (after)
                {
                    row.Add(other);
                }

                var indexed = row.Concat(row).ToArray();
                var destination = new byte[PgsEncoder.GetMaxRleLength(row.Count, 2)];
                var written = PgsEncoder.RleEncode(indexed, row.Count, 2, destination);

                Assert.Equal(indexed, StrictRleDecode(destination.AsSpan(0, written), row.Count, 2));
            }
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(64, 3)]
    [InlineData(200, 40)]
    [InlineData(20000, 2)]
    public void RleEncode_ShouldDecodeExactlyAndFitTheMaximumLength(int width, int height)
    {
        var random = new Random(width ^ height);
        foreach (var pattern in new[] { 0, 1, 2 })
        {
            var indexed = new byte[width * height];
            for (var i = 0; i < indexed.Length;)
            {
                // Random runs straddling the 3-, 64- and 16384-pixel limits; alternating single pixels, the worst case.
                var run = pattern switch
                {
                    0 => random.Next(4) switch { 0 => random.Next(1, 4), 1 => random.Next(60, 68), 2 => random.Next(16380, 16390), _ => random.Next(1, 300) },
                    _ => 1
                };
                var color = pattern switch
                {
                    0 => random.Next(2) == 0 ? (byte)0 : (byte)random.Next(1, 256),
                    1 => i % 2 == 0 ? (byte)0 : (byte)9,
                    _ => (byte)(1 + (i % 2))
                };
                indexed.AsSpan(i, Math.Min(run, indexed.Length - i)).Fill(color);
                i += run;
            }

            var destination = new byte[PgsEncoder.GetMaxRleLength(width, height)];
            var length = PgsEncoder.RleEncode(indexed, width, height, destination);

            Assert.Equal(indexed, StrictRleDecode(destination.AsSpan(0, length), width, height));
        }
    }

    [Theory]
    [InlineData(1080, 0, 255, 0)]
    [InlineData(1080, 255, 215, 0)]
    [InlineData(1080, 255, 0, 0)]
    [InlineData(1080, 0, 0, 255)]
    [InlineData(1080, 255, 255, 255)]
    [InlineData(720, 30, 144, 255)]
    [InlineData(2160, 0, 255, 0)]
    [InlineData(576, 0, 255, 0)]
    [InlineData(480, 255, 215, 0)]
    [InlineData(480, 0, 0, 0)]
    public void WriteDisplaySet_ShouldEncodePalettesInTheMatrixFfmpegDecodes(int height, byte red, byte green, byte blue)
    {
        var color = ((uint)red << 24) | ((uint)green << 16) | ((uint)blue << 8) | 0xFF;
        var pixels = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(pixels, color);
        using var stream = new MemoryStream();

        Write(stream, 1920, height, 0, [new SupBitmap(0, 0, 1, 1, pixels)]);

        var entry = ParseSegments(stream.ToArray()).Single(segment => segment.Type == 0x14).Data.AsSpan(2 + 5, 5);
        Assert.Equal(1, entry[0]);
        var (r, g, b) = FfmpegYcbcrToRgb(entry[1], entry[2], entry[3], height > 576);
        Assert.InRange(r, red - 2, red + 2);
        Assert.InRange(g, green - 2, green + 2);
        Assert.InRange(b, blue - 2, blue + 2);
        Assert.Equal(255, entry[4]);
    }

    [Fact]
    public void WriteDisplaySet_ShouldShowEachBitmapAsAnObjectInItsOwnWindow()
    {
        byte[] top = [.. Pixel(0xFFFFFFFF), .. Pixel(0), .. Pixel(0x000000FF), .. Pixel(0xFFFFFFFF)];
        byte[] bottom = [.. Pixel(0xFFD700FF), .. Pixel(0xFFD700FF), .. Pixel(0x000000FF)];
        using var stream = new MemoryStream();

        Write(stream, 1920, 1080, 10, [new SupBitmap(100, 40, 2, 2, top), new SupBitmap(300, 1000, 3, 1, bottom)]);

        var segments = ParseSegments(stream.ToArray())[..^3];
        Assert.Equal<byte>([0x16, 0x17, 0x14, 0x15, 0x15, 0x80], segments.Select(segment => segment.Type));
        Assert.All(segments, segment => Assert.Equal(900u, segment.Pts));
        var pcs = segments[0].Data;
        Assert.Equal((1920, 1080, 0, 0x80, 2), (Read16(pcs, 0), Read16(pcs, 2), Read16(pcs, 5), (int)pcs[7], (int)pcs[10]));
        Assert.Equal((0, 0, 100, 40), (Read16(pcs, 11), (int)pcs[13], Read16(pcs, 15), Read16(pcs, 17)));
        Assert.Equal((1, 1, 300, 1000), (Read16(pcs, 19), (int)pcs[21], Read16(pcs, 23), Read16(pcs, 25)));
        Assert.Equal([new PgsWindow(100, 40, 2, 2), new PgsWindow(300, 1000, 3, 1)], ParseWindows(segments[1].Data));

        var palette = segments[2].Data;
        Assert.Equal(2 + (4 * 5), palette.Length);
        var topObject = segments[3].Data;
        var bottomObject = segments[4].Data;
        Assert.Equal((0, 0xC0, 2, 2), (Read16(topObject, 0), (int)topObject[3], Read16(topObject, 7), Read16(topObject, 9)));
        Assert.Equal((1, 0xC0, 3, 1), (Read16(bottomObject, 0), (int)bottomObject[3], Read16(bottomObject, 7), Read16(bottomObject, 9)));
        Assert.Equal<byte>([1, 0, 2, 1], StrictRleDecode(topObject.AsSpan(11), 2, 2));
        Assert.Equal<byte>([3, 3, 2], StrictRleDecode(bottomObject.AsSpan(11), 3, 1));

        static byte[] Pixel(uint rgba)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, rgba);
            return bytes;
        }
    }

    [Fact]
    public void WriteClearSet_ShouldNameTheWindowsOfTheEpoch()
    {
        using var stream = new MemoryStream();
        Write(stream, 1920, 1080, 0, [new SupBitmap(10, 20, 2, 1, new byte[8]), new SupBitmap(30, 900, 1, 3, new byte[12])]);

        var segments = ParseSegments(stream.ToArray())[^3..];
        Assert.Equal<byte>([0x16, 0x17, 0x80], segments.Select(segment => segment.Type));
        Assert.Equal((0x00, 0), ((int)segments[0].Data[7], (int)segments[0].Data[10]));
        Assert.Equal([new PgsWindow(10, 20, 2, 1), new PgsWindow(30, 900, 1, 3)], ParseWindows(segments[1].Data));
    }

    [Fact]
    public void WriteDisplaySet_ShouldWriteTheDisplaySetInOneWrite()
    {
        using var stream = new CountingStream();
        var pixels = new byte[300 * 200 * 4];
        new Random(5).NextBytes(pixels);

        Write(stream, 1920, 1080, 0, [new SupBitmap(0, 0, 300, 200, pixels)]);

        // One for the picture and one for the display set that clears it.
        Assert.Equal(2, stream.Writes);
    }

    [Fact]
    public void WriteDisplaySet_ShouldFragmentLargeObjects()
    {
        // Alternating colors leave no runs, so the encoding needs three object fragments.
        const int Width = 400;
        const int Height = 400;
        var pixels = new byte[Width * Height * 4];
        for (var i = 0; i < Width * Height; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(pixels.AsSpan(i * 4), i % 2 == 0 ? 0xFF0000FFu : 0x0000FFFFu);
        }

        using var stream = new MemoryStream();
        Write(stream, 1920, 1080, 0, [new SupBitmap(0, 0, Width, Height, pixels)]);

        var fragments = ParseSegments(stream.ToArray()).Where(segment => segment.Type == 0x15).ToList();
        Assert.Equal<byte>([0x80, 0x00, 0x40], fragments.Select(fragment => fragment.Data[3]));
        Assert.All(fragments, fragment => Assert.True(fragment.Data.Length <= 65535));
        var rle = fragments[0].Data.AsSpan(11).ToArray().Concat(fragments.Skip(1).SelectMany(fragment => fragment.Data.Skip(4))).ToArray();
        var declared = (fragments[0].Data[4] << 16) | (fragments[0].Data[5] << 8) | fragments[0].Data[6];
        Assert.Equal(rle.Length + 4, declared);
        var decoded = StrictRleDecode(rle, Width, Height);
        Assert.All(decoded.Select((index, i) => (index, i)), pair => Assert.Equal(pair.i % 2 == 0 ? 1 : 2, pair.index));
    }

    private static (byte[] Indexed, uint[] Palette) Quantize(byte[] rgba)
    {
        var quantizer = new PgsQuantizer();
        var indexed = new byte[rgba.Length / 4];
        Assert.True(quantizer.TryAdd([new SupBitmap(0, 0, indexed.Length, 1, rgba)]));
        quantizer.Quantize(0, 1, indexed);
        return (indexed, quantizer.Palette(0).ToArray());
    }

    // Writes one frame and the display set that clears it a second later.
    private static void Write(Stream stream, int videoWidth, int videoHeight, long timeMs, ReadOnlySpan<SupBitmap> bitmaps)
    {
        var writer = new SupWriter(stream, videoWidth, videoHeight);
        writer.Show(timeMs, bitmaps);
        writer.Clear(timeMs + 1000);
    }

    private static void SetPixel(byte[] rgba, int width, int x, int y, byte r, byte g, byte b, byte a)
    {
        var offset = ((y * width) + x) * 4;
        (rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]) = (r, g, b, a);
    }

    // Mean distance in premultiplied RGBA, which is what differs on screen over an unknown background.
    private static double MeanPremultipliedError(byte[] rgba, byte[] indexed, uint[] palette)
    {
        var sum = 0.0;
        var count = 0;
        for (var i = 0; i < indexed.Length; i++)
        {
            var source = BinaryPrimitives.ReadUInt32BigEndian(rgba.AsSpan(i * 4));
            var entry = palette[indexed[i]];
            if ((source & 0xFF) == 0)
            {
                continue;
            }

            double sourceAlpha = source & 0xFF, entryAlpha = entry & 0xFF, squares = 0;
            for (var shift = 24; shift >= 8; shift -= 8)
            {
                var difference = (((source >> shift) & 0xFF) * sourceAlpha / 255) - (((entry >> shift) & 0xFF) * entryAlpha / 255);
                squares += difference * difference;
            }

            sum += Math.Sqrt(squares + ((sourceAlpha - entryAlpha) * (sourceAlpha - entryAlpha)));
            count++;
        }

        return sum / count;
    }

    // Decodes PGS RLE, rejecting every code the format does not define: 00 8L CC below three pixels, the long forms
    // below 64 pixels, empty runs other than the end of line, and lines of the wrong length.
    internal static byte[] StrictRleDecode(ReadOnlySpan<byte> rle, int width, int height)
    {
        var pixels = new byte[width * height];
        int offset = 0, x = 0, y = 0;
        while (y < height)
        {
            var first = rle[offset++];
            if (first != 0)
            {
                pixels[(y * width) + x++] = first;
                continue;
            }

            var flags = rle[offset++];
            if (flags == 0)
            {
                Assert.Equal(width, x);
                (x, y) = (0, y + 1);
                continue;
            }

            var length = (flags & 0x40) != 0 ? ((flags & 0x3F) << 8) | rle[offset++] : flags & 0x3F;
            var color = (flags & 0x80) != 0 ? rle[offset++] : (byte)0;
            Assert.True((flags & 0x40) == 0 ? length is >= 1 and < 64 : length is >= 64 and < 16384, $"Bad run length {length}");
            Assert.True(length >= 3 || (flags & 0x80) == 0, "A one- or two-pixel color run must use the bare color byte.");
            Assert.True(color != 0 || (flags & 0x80) == 0, "A transparent run must use the transparent form.");
            Assert.True(x + length <= width);
            pixels.AsSpan((y * width) + x, length).Fill(color);
            x += length;
        }

        Assert.Equal(rle.Length, offset);
        return pixels;
    }

    internal static (int R, int G, int B) FfmpegYcbcrToRgb(byte y1, byte cr1, byte cb1, bool bt709)
    {
        // libavcodec/pgssubdec.c: YUV_TO_RGB1_CCIR(_BT709) and YUV_TO_RGB2_CCIR from libavutil/colorspace.h.
        static int Fix(double x) => (int)((x * 1024) + 0.5);
        int cb = cb1 - 128, cr = cr1 - 128;
        var rAdd = (Fix((bt709 ? 1.5747 : 1.40200) * 255.0 / 224.0) * cr) + 512;
        var gAdd = (-Fix((bt709 ? 0.1873 : 0.34414) * 255.0 / 224.0) * cb) - (Fix((bt709 ? 0.4682 : 0.71414) * 255.0 / 224.0) * cr) + 512;
        var bAdd = (Fix((bt709 ? 1.8556 : 1.77200) * 255.0 / 224.0) * cb) + 512;
        var y = (y1 - 16) * Fix(255.0 / 219.0);
        return (Math.Clamp((y + rAdd) >> 10, 0, 255), Math.Clamp((y + gAdd) >> 10, 0, 255), Math.Clamp((y + bAdd) >> 10, 0, 255));
    }

    private static int Read16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));

    private static PgsWindow[] ParseWindows(byte[] wds)
        => [.. Enumerable.Range(0, wds[0]).Select(i => new PgsWindow(Read16(wds, 2 + (i * 9)), Read16(wds, 4 + (i * 9)), Read16(wds, 6 + (i * 9)), Read16(wds, 8 + (i * 9))))];

    internal static List<(byte Type, uint Pts, byte[] Data)> ParseSegments(byte[] sup)
    {
        var segments = new List<(byte, uint, byte[])>();
        for (var offset = 0; offset < sup.Length;)
        {
            Assert.Equal(0x5047, BinaryPrimitives.ReadUInt16BigEndian(sup.AsSpan(offset)));
            var size = BinaryPrimitives.ReadUInt16BigEndian(sup.AsSpan(offset + 11));
            segments.Add((sup[offset + 10], BinaryPrimitives.ReadUInt32BigEndian(sup.AsSpan(offset + 2)), sup.AsSpan(offset + 13, size).ToArray()));
            offset += 13 + size;
        }

        return segments;
    }

    private sealed class CountingStream : MemoryStream
    {
        internal int Writes { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes++;
            base.Write(buffer, offset, count);
        }

        // A derived MemoryStream hands spans on to the array overload, which would count them again.
        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

        public override void WriteByte(byte value)
        {
            Writes++;
            base.WriteByte(value);
        }
    }
}
