using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Core;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class PgsEncoderTests
{
    [Fact]
    public void QuantizeToPalette_KeepsTransparentAndFirstSeenColors()
    {
        byte[] rgba = [255, 0, 0, 255, 1, 2, 3, 0, 0, 0, 255, 128, 255, 0, 0, 255];

        PgsEncoder.QuantizeToPalette(rgba, 4, 1, out var indexed, out var palette);

        Assert.Equal<byte>([1, 0, 2, 1], indexed);
        Assert.Equal<uint>([0, 0xFF0000FF, 0x0000FF80], palette);
    }

    [Fact]
    public void QuantizeToPalette_PreservesClosestIndicesAcrossRepeatedOverflowColors()
    {
        const int paletteColors = 255;
        const int overflowColors = 1280;
        var indexedExpected = new byte[paletteColors + overflowColors + 3];
        var rgba = new byte[indexedExpected.Length * sizeof(uint)];
        var paletteExpected = new uint[paletteColors + 1];

        for (var i = 0; i < paletteColors; i++)
        {
            var red = (uint)(i % 128 * 2);
            var green = (uint)(64 + (i / 128 * 8));
            var color = (red << 24) | (green << 16) | 255u;
            WritePixel(i, color);
            indexedExpected[i] = (byte)(i + 1);
            paletteExpected[i + 1] = color;
        }

        for (var i = 0; i < overflowColors; i++)
        {
            // Each red component is midway between two palette entries. The earlier entry wins.
            var red = (i % 2 == 0) ? 1u : 3u;
            var blue = (uint)(i % 256);
            var alpha = (uint)(250 + (i / 256));
            WritePixel(paletteColors + i, (red << 24) | 0x00400000u | (blue << 8) | alpha);
            indexedExpected[paletteColors + i] = (byte)(i % 2 + 1);
        }

        WritePixel(paletteColors + overflowColors, 0x014000FA);
        WritePixel(paletteColors + overflowColors + 1, 0x0340FFFE);
        WritePixel(paletteColors + overflowColors + 2, 0xFFFFFF00);
        indexedExpected[^3] = 1;
        indexedExpected[^2] = 2;

        PgsEncoder.QuantizeToPalette(rgba, rgba.Length / sizeof(uint), 1, out var indexed, out var palette);

        Assert.Equal(indexedExpected, indexed);
        Assert.Equal(paletteExpected, palette);

        void WritePixel(int index, uint color) => BinaryPrimitives.WriteUInt32BigEndian(rgba.AsSpan(index * sizeof(uint)), color);
    }

    [Fact]
    public void Quantize_ShouldMatchTheDictionaryQuantizerAcrossRecycledFrames()
    {
        var random = new Random(20261205);
        var encoder = new PgsFrameEncoder();
        var indexed = new byte[4096];
        for (var frame = 0; frame < 200; frame++)
        {
            // Few colors keep the palette open; many overflow it. Shared colors across frames meet a stale cache.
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

                // Runs of the same color, as composed subtitles have.
                for (var run = random.Next(1, 8); run > 0 && i < pixels; run--, i++)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(rgba.AsSpan(i * sizeof(uint)), color);
                }
            }

            ReferenceQuantize(rgba, pixels, out var expectedIndexed, out var expectedPalette);
            var count = encoder.Quantize(rgba, indexed.AsSpan(0, pixels));

            Assert.Equal(expectedPalette, encoder.Palette(count).ToArray());
            Assert.Equal(expectedIndexed, indexed[..pixels]);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(64, 3)]
    [InlineData(200, 40)]
    [InlineData(20000, 2)]
    public void RleEncode_ShouldMatchTheStreamEncoder(int width, int height)
    {
        var random = new Random(width ^ height);
        var indexed = new byte[width * height];
        for (var i = 0; i < indexed.Length;)
        {
            // Run lengths straddle the 64-pixel and 16383-pixel encoding limits.
            var run = random.Next(4) switch { 0 => 1, 1 => random.Next(60, 68), 2 => random.Next(16380, 16390), _ => random.Next(1, 300) };
            var color = random.Next(2) == 0 ? (byte)0 : (byte)random.Next(1, 256);
            indexed.AsSpan(i, Math.Min(run, indexed.Length - i)).Fill(color);
            i += run;
        }

        var destination = new byte[PgsEncoder.GetMaxRleLength(width, height)];
        var length = PgsEncoder.RleEncode(indexed, width, height, destination);

        Assert.Equal(ReferenceRleEncode(indexed, width, height), destination[..length]);
    }

    // The dictionary quantizer the encoder used before it recycled its buffers and cached overflow colors per frame.
    private static void ReferenceQuantize(byte[] rgba, int pixels, out byte[] indexed, out uint[] palette)
    {
        var colorToIndex = new Dictionary<uint, byte> { [0] = 0 };
        indexed = new byte[pixels];
        for (var i = 0; i < pixels; i++)
        {
            var color = BinaryPrimitives.ReadUInt32BigEndian(rgba.AsSpan(i * sizeof(uint)));
            if ((color & 0xFF) == 0)
            {
                continue;
            }

            if (!colorToIndex.TryGetValue(color, out var index))
            {
                if (colorToIndex.Count < 256)
                {
                    index = (byte)colorToIndex.Count;
                    colorToIndex[color] = index;
                }
                else
                {
                    var minDistance = int.MaxValue;
                    foreach (var (candidate, candidateIndex) in colorToIndex)
                    {
                        var dr = (byte)(candidate >> 24) - (byte)(color >> 24);
                        var dg = (byte)(candidate >> 16) - (byte)(color >> 16);
                        var db = (byte)(candidate >> 8) - (byte)(color >> 8);
                        var da = (byte)candidate - (byte)color;
                        var distance = (dr * dr) + (dg * dg) + (db * db) + (da * da);
                        if (distance < minDistance)
                        {
                            minDistance = distance;
                            index = candidateIndex;
                        }
                    }
                }
            }

            indexed[i] = index;
        }

        palette = [.. colorToIndex.OrderBy(entry => entry.Value).Select(entry => entry.Key)];
    }

    // The byte-at-a-time encoder the PGS writer used before it encoded into a recycled buffer.
    private static byte[] ReferenceRleEncode(byte[] indexed, int width, int height)
    {
        using var output = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width;)
            {
                var color = indexed[(y * width) + x];
                var run = 1;
                while (x + run < width && indexed[(y * width) + x + run] == color && run < 16383)
                {
                    run++;
                }

                byte[] code = (color, run < 64) switch
                {
                    (0, true) => [0, (byte)run],
                    (0, false) => [0, (byte)(0x40 | (run >> 8)), (byte)run],
                    (_, true) => [0, (byte)(0x80 | run), color],
                    _ => [0, (byte)(0xC0 | (run >> 8)), (byte)run, color]
                };
                output.Write(code);
                x += run;
            }

            output.Write([0, 0]);
        }

        return output.ToArray();
    }
}
