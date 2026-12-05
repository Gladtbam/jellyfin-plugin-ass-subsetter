using System.Reflection;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Native;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssToSupConverterTests : IDisposable
{
    private static readonly ComposeFrame _compose = typeof(AssToSupConverter)
        .GetMethod("ComposeFrame", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<ComposeFrame>();
    private readonly string _tempDir = Path.Join(Path.GetTempPath(), $"ass-subsetter-sup-{Guid.NewGuid():N}");

    public AssToSupConverterTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ComposeFrame_ClipsAndBlendsInTheSubtitleRegion()
    {
        using var images = new AssImages();
        var top = images.Add(1, 3, 2, 3, 2, 0x0000FF7F, [255, 0, 255, 255, 255, 255]);
        var first = images.Add(-1, 2, 4, 2, 5, 0xFF000000, [255, 255, 0, 255, 199, 255, 255, 255, 255, 199], top);

        var rgba = Compose(first, 6, 5, out var x, out var y, out var width, out var height);

        Assert.Equal((0, 2, 3, 3), (x, y, width, height));
        Assert.Equal<byte>(
            [
                255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 255,
                255, 0, 0, 255, 127, 0, 128, 255, 255, 0, 0, 255,
                0, 0, 0, 0, 0, 0, 255, 128, 0, 0, 255, 128
            ], rgba);
    }

    [Fact]
    public void ComposeFrame_PreservesTransparentLayerBounds()
    {
        using var images = new AssImages();
        var image = images.Add(2, 3, 1, 1, 1, 0xFFFFFFFF, [255]);

        var rgba = Compose(image, 6, 5, out var x, out var y, out var width, out var height);

        Assert.Equal((2, 3, 1, 1), (x, y, width, height));
        Assert.Equal<byte>([0, 0, 0, 0], rgba);
    }

    [Theory]
    [InlineData(6, 0)]
    [InlineData(-2, 0)]
    [InlineData(0, 5)]
    [InlineData(0, -2)]
    public void ComposeFrame_FullyClippedLayerReturnsEmptyRegion(int imageX, int imageY)
    {
        using var images = new AssImages();
        var image = images.Add(imageX, imageY, 2, 2, 2, 0xFFFFFFFF, [255, 255, 255, 255]);

        var rgba = Compose(image, 6, 5, out var x, out var y, out var width, out var height);

        Assert.Equal((0, 0, 0, 0), (x, y, width, height));
        Assert.Empty(rgba);
    }

    [Fact]
    public async Task ParseEvents_PreservesAnimationAfterTextCommas()
    {
        var input = Path.Join(_tempDir, "animation.ass");
        await File.WriteAllTextAsync(input,
            "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:02.00,Default,,0,0,0,,Hello, {\\t(0,1000,\\fs60)}world",
            TestContext.Current.CancellationToken);
        var parse = typeof(AssToSupConverter).GetMethod("ParseAssEvents", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var events = (System.Collections.IEnumerable)parse.Invoke(null, [input])!;
        var ev = Assert.Single(events.Cast<object>());
        Assert.True((bool)ev.GetType().GetProperty("HasAnimation")!.GetValue(ev)!);
    }

    [Fact]
    public async Task ConvertAsync_ShouldPreserveExistingOutput_WhenConversionFails()
    {
        var input = Path.Join(_tempDir, "empty.ass");
        var output = Path.Join(_tempDir, "subtitle.sup");
        await File.WriteAllTextAsync(
            input,
            "[Events]\nFormat: Layer, Start, End, Style, Text",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(output, "old-cache", TestContext.Current.CancellationToken);
        using var converter = new AssToSupConverter(
            () => new PluginConfiguration(),
            NullLogger<AssToSupConverter>.Instance);

        var result = await converter.ConvertAsync(
            input,
            output,
            1920,
            1080,
            TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.Equal("old-cache", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.partial.sup"));
    }

    [Fact]
    public void ComposeFrame_ShouldMatchPerPixelBlendingOnARecycledCanvas()
    {
        var random = new Random(20261205);
        var canvas = Array.Empty<byte>();
        for (var frame = 0; frame < 400; frame++)
        {
            using var images = new AssImages();
            var first = IntPtr.Zero;
            for (var layer = random.Next(1, 6); layer > 0; layer--)
            {
                var width = random.Next(1, 40);
                var height = random.Next(1, 30);
                var stride = width + random.Next(0, 4);
                var coverage = new byte[stride * height];
                for (var i = 0; i < coverage.Length; i++)
                {
                    coverage[i] = random.Next(3) switch { 0 => 0, 1 => 255, _ => (byte)random.Next(256) };
                }

                var alpha = random.Next(3) switch { 0 => 0u, 1 => 255u, _ => (uint)random.Next(256) };
                var color = ((uint)random.Next(1 << 24) << 8) | alpha;
                first = images.Add(random.Next(-20, 70), random.Next(-20, 55), width, height, stride, color, coverage, first);
            }

            var expected = ReferenceCompose(first, 64, 48, out var x, out var y, out var cropWidth, out var cropHeight);
            var length = _compose(first, 64, 48, ref canvas, out var actualX, out var actualY, out var actualWidth, out var actualHeight);

            Assert.Equal((x, y, cropWidth, cropHeight), (actualX, actualY, actualWidth, actualHeight));
            Assert.Equal(expected, canvas[..length]);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    private static byte[] Compose(IntPtr firstImage, int width, int height, out int x, out int y, out int cropWidth, out int cropHeight)
    {
        var canvas = Array.Empty<byte>();
        var length = _compose(firstImage, width, height, ref canvas, out x, out y, out cropWidth, out cropHeight);
        return canvas[..length];
    }

    // The per-pixel blend the converter used before it clipped rows and recycled its canvas.
    private static byte[] ReferenceCompose(IntPtr firstImage, int width, int height, out int cropX, out int cropY, out int cropW, out int cropH)
    {
        int minX = width, minY = height, maxX = 0, maxY = 0;
        for (var current = firstImage; current != IntPtr.Zero;)
        {
            var img = Marshal.PtrToStructure<LibassNative.AssImage>(current);
            if (img._w > 0 && img._h > 0 && img._bitmap != IntPtr.Zero)
            {
                minX = Math.Min(minX, Math.Max(img._dstX, 0));
                minY = Math.Min(minY, Math.Max(img._dstY, 0));
                maxX = Math.Max(maxX, Math.Min(img._dstX + img._w, width));
                maxY = Math.Max(maxY, Math.Min(img._dstY + img._h, height));
            }

            current = img._next;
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
                    var outA = alpha + (((dstA * (255 - alpha)) + 127) / 255);
                    if (outA > 0)
                    {
                        canvas[offset] = (byte)(((r * alpha) + (dstR * dstA * (255 - alpha) / 255) + (outA / 2)) / outA);
                        canvas[offset + 1] = (byte)(((g * alpha) + (dstG * dstA * (255 - alpha) / 255) + (outA / 2)) / outA);
                        canvas[offset + 2] = (byte)(((b * alpha) + (dstB * dstA * (255 - alpha) / 255) + (outA / 2)) / outA);
                        canvas[offset + 3] = (byte)Math.Min(outA, 255);
                    }
                }
            }
        }

        return canvas;
    }

    private delegate int ComposeFrame(IntPtr firstImage, int width, int height, ref byte[] canvas, out int x, out int y, out int cropWidth, out int cropHeight);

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
