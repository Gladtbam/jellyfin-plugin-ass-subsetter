using BenchmarkDotNet.Attributes;
using Jellyfin.Plugin.AssSubsetter.Core;

namespace Jellyfin.Plugin.AssSubsetter.Benchmarks;

/// <summary>
///     Measures encoding composed SUP frames: palettes, RLE and the display sets, for one frame and for eight in which
///     it fades in. Rendering and composition need libass, so they are left out; encoding is about two thirds of a
///     static conversion.
/// </summary>
[MemoryDiagnoser]
public class SupEncodingBenchmarks
{
    private readonly SupWriter _writer = new(Stream.Null, 1920, 1080);
    private SupBitmap[][] _fade = [];

    /// <summary>Gets or sets the synthetic frame.</summary>
    [Params("Dialogue", "BlurredSign", "SignAndDialogue")]
    public string Frame { get; set; } = "Dialogue";

    /// <summary>Builds the frame outside the timed operation.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var dialogue = new SupBitmap(260, 930, 1400, 110, CreateDialogue(1400, 110));
        var sign = new SupBitmap(600, 80, 640, 220, CreateBlurredSign(640, 220));
        SupBitmap[] bitmaps = Frame switch
        {
            "Dialogue" => [dialogue],
            "BlurredSign" => [sign],
            _ => [sign, dialogue]
        };
        _fade = [.. Enumerable.Range(1, 8).Select(step => bitmaps.Select(bitmap => bitmap with { Pixels = Faded(bitmap.Pixels, step) }).ToArray())];
    }

    /// <summary>Encodes the frame alone.</summary>
    [Benchmark]
    public void WriteFrame()
    {
        _writer.Show(0, _fade[^1]);
        _writer.Clear(1000);
    }

    /// <summary>Encodes the eight frames of the fade.</summary>
    [Benchmark]
    public void WriteFade()
    {
        for (var i = 0; i < _fade.Length; i++)
        {
            _writer.Show(i * 40, _fade[i]);
        }

        _writer.Clear(_fade.Length * 40);
    }

    private static byte[] Faded(byte[] pixels, int step)
    {
        var faded = pixels.ToArray();
        for (var i = 3; i < faded.Length; i += 4)
        {
            faded[i] = (byte)(faded[i] * step / 8);
        }

        return faded;
    }

    // White strokes with a black anti-aliased outline: a few hundred colors, as libass draws plain dialogue.
    private static byte[] CreateDialogue(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var cell = x % 46;
                var stroke = Math.Min(Math.Abs(cell - 12), Math.Abs(cell - 30)) + (Math.Abs(y - (height / 2)) / 6.0);
                var alpha = Math.Clamp((int)((9 - stroke) * 64), 0, 255);
                var fill = Math.Clamp((int)((5 - stroke) * 96), 0, 255);
                var offset = ((y * width) + x) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = (byte)fill;
                pixels[offset + 3] = (byte)(x / 46 % 7 == 6 ? 0 : alpha);
            }
        }

        return pixels;
    }

    // A blurred, gradient-filled sign: thousands of colors, which need the median cut.
    private static byte[] CreateBlurredSign(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var edge = Math.Min(Math.Min(x, width - 1 - x), Math.Min(y, height - 1 - y));
                var offset = ((y * width) + x) * 4;
                pixels[offset] = (byte)(255 * x / width);
                pixels[offset + 1] = (byte)(200 - (150 * y / height));
                pixels[offset + 2] = (byte)(64 + (128 * (x + y) / (width + height)));
                pixels[offset + 3] = (byte)Math.Min(255, edge * 12);
            }
        }

        return pixels;
    }
}
