using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.AssSubsetter.Native;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Composes a libass image list into at most <see cref="PgsEncoder.MaxObjects"/> RGBA bitmaps, one per
///     well-separated screen region, reusing its buffers from frame to frame.
/// </summary>
/// <remarks>
///     A top sign and bottom dialogue share one bounding box that is mostly empty screen. Every byte of it is
///     cleared, scanned, quantized and run-length encoded, so two tight regions cost far less to build and to
///     decode. The regions never overlap, so each becomes its own PGS object in its own window.
/// </remarks>
internal sealed unsafe class SupFrameComposer
{
    private readonly byte[][] _canvases = [[], []];
    private readonly SupBitmap[] _bitmaps = new SupBitmap[PgsEncoder.MaxObjects];
    private Layer[] _layers = new Layer[64];
    private long[] _keys = new long[64];
    private Rect[] _prefix = new Rect[64];
    private Rect[] _suffix = new Rect[64];
    private int[] _prefixEnd = new int[64];
    private byte[] _groups = new byte[64];
    private int _bitmapCount;

    /// <summary>
    ///     Gets the regions of the last composed frame in no particular order, empty when nothing visible is on screen.
    ///     The next call reuses their pixel buffers.
    /// </summary>
    internal ReadOnlySpan<SupBitmap> Bitmaps => _bitmaps.AsSpan(0, _bitmapCount);

    /// <summary>Composes one rendered frame.</summary>
    /// <param name="firstImage">The first image of the libass image list.</param>
    /// <param name="width">The frame width that clips the layers.</param>
    /// <param name="height">The frame height that clips the layers.</param>
    /// <param name="allowSplit">Whether the layers may be split into two regions.</param>
    /// <returns>The composed regions, which are <see cref="Bitmaps"/>.</returns>
    internal ReadOnlySpan<SupBitmap> Compose(nint firstImage, int width, int height, bool allowSplit = true)
    {
        _bitmapCount = 0;
        var count = CollectLayers(firstImage, width, height);
        if (count == 0)
        {
            return Bitmaps;
        }

        var union = _layers[0].Bounds;
        for (var i = 1; i < count; i++)
        {
            union = union.Union(_layers[i].Bounds);
        }

        if (!allowSplit || count < 2 || !TrySplit(count, union, out var first, out var second))
        {
            _groups.AsSpan(0, count).Clear();
            _bitmaps[0] = ComposeRegion(0, union, count);
            _bitmapCount = 1;
            return Bitmaps;
        }

        _bitmaps[0] = ComposeRegion(0, first, count);
        _bitmaps[1] = ComposeRegion(1, second, count);
        _bitmapCount = 2;
        return Bitmaps;
    }

    private static void BlendLayer(byte* canvas, Rect region, Layer layer)
    {
        var image = (LibassNative.AssImage*)layer.Image;
        int r = (byte)(image->_color >> 24), g = (byte)(image->_color >> 16), b = (byte)(image->_color >> 8);
        var baseAlpha = 255 - (int)(image->_color & 0xFF); // ASS alpha is inverted
        ReadOnlySpan<byte> solid = [(byte)r, (byte)g, (byte)b, 255];
        var opaque = MemoryMarshal.Read<uint>(solid);
        var regionWidth = region.X1 - region.X0;
        var columns = layer.Bounds.X1 - layer.Bounds.X0;
        for (var y = layer.Bounds.Y0; y < layer.Bounds.Y1; y++)
        {
            var coverageRow = (byte*)image->_bitmap + ((nint)(y - image->_dstY) * image->_stride) + (layer.Bounds.X0 - image->_dstX);
            var row = canvas + ((((nint)(y - region.Y0) * regionWidth) + (layer.Bounds.X0 - region.X0)) * 4);
            for (var x = 0; x < columns; x++)
            {
                int coverage = coverageRow[x];
                if (coverage == 0)
                {
                    // Glyph boxes are mostly empty, so look at the next pixels eight at a time.
                    while (x + 8 < columns && Unsafe.ReadUnaligned<ulong>(coverageRow + x + 1) == 0)
                    {
                        x += 8;
                    }

                    continue;
                }

                var alpha = ((coverage * baseAlpha) + 127) / 255;
                if (alpha == 0)
                {
                    continue;
                }

                var pixel = row + (x * 4);
                int dstA = pixel[3];

                // Over an empty pixel, or with full alpha, the blend below yields exactly the layer color.
                if (alpha == 255)
                {
                    Unsafe.WriteUnaligned(pixel, opaque);
                    while (x + 8 < columns && Unsafe.ReadUnaligned<ulong>(coverageRow + x + 1) == ulong.MaxValue)
                    {
                        new Span<uint>(row + ((x + 1) * 4), 8).Fill(opaque);
                        x += 8;
                    }

                    continue;
                }

                if (dstA == 0)
                {
                    pixel[0] = (byte)r;
                    pixel[1] = (byte)g;
                    pixel[2] = (byte)b;
                    pixel[3] = (byte)alpha;
                    continue;
                }

                // Porter-Duff "over" in straight alpha, rounded. The colors are divided by the exact alpha, not the
                // rounded one: a weighted mean of bytes stays a byte, while the rounded alpha can be smaller than its
                // parts and would push a bright channel past 255, which wraps to black.
                var above = alpha * 255;
                var below = dstA * (255 - alpha);
                var total = above + below;
                pixel[0] = (byte)(((r * above) + (pixel[0] * below) + (total / 2)) / total);
                pixel[1] = (byte)(((g * above) + (pixel[1] * below) + (total / 2)) / total);
                pixel[2] = (byte)(((b * above) + (pixel[2] * below) + (total / 2)) / total);
                pixel[3] = (byte)((total + 127) / 255);
            }
        }
    }

    private static long Area(Rect rect) => (long)(rect.X1 - rect.X0) * (rect.Y1 - rect.Y0);

    private int CollectLayers(nint firstImage, int width, int height)
    {
        var count = 0;
        for (var current = firstImage; current != nint.Zero; current = ((LibassNative.AssImage*)current)->_next)
        {
            var image = (LibassNative.AssImage*)current;

            // A fully transparent or fully clipped layer adds no pixel, so it must not widen the region either.
            if (image->_w <= 0 || image->_h <= 0 || image->_bitmap == nint.Zero || (image->_color & 0xFF) == 0xFF)
            {
                continue;
            }

            var bounds = new Rect(
                Math.Max(image->_dstX, 0),
                Math.Max(image->_dstY, 0),
                (int)Math.Min((long)image->_dstX + image->_w, width),
                (int)Math.Min((long)image->_dstY + image->_h, height));
            if (bounds.X1 <= bounds.X0 || bounds.Y1 <= bounds.Y0)
            {
                continue;
            }

            if (count == _layers.Length)
            {
                Grow();
            }

            _layers[count++] = new Layer(bounds, current);
        }

        return count;
    }

    private void Grow()
    {
        var size = _layers.Length * 2;
        Array.Resize(ref _layers, size);
        _keys = new long[size];
        _prefix = new Rect[size];
        _suffix = new Rect[size];
        _prefixEnd = new int[size];
        _groups = new byte[size];
    }

    // Finds the gap between rows (or columns) of layers that leaves the smallest pair of bounding boxes, and takes
    // it when that saves at least a fifth of the single box: two objects carry a little more header, and strict
    // decoders gain nothing from a split that hardly shrinks the area.
    private bool TrySplit(int count, Rect union, out Rect first, out Rect second)
    {
        first = second = default;
        var bestArea = Area(union) * 4 / 5;
        var bestAxis = -1;
        for (var axis = 0; axis < 2; axis++)
        {
            for (var i = 0; i < count; i++)
            {
                var bounds = _layers[i].Bounds;
                _keys[i] = ((long)(axis == 0 ? bounds.Y0 : bounds.X0) << 32) | (uint)i;
            }

            var keys = _keys.AsSpan(0, count);
            keys.Sort();
            for (var i = 0; i < count; i++)
            {
                var bounds = _layers[(int)keys[i]].Bounds;
                var end = axis == 0 ? bounds.Y1 : bounds.X1;
                _prefix[i] = i == 0 ? bounds : _prefix[i - 1].Union(bounds);
                _prefixEnd[i] = i == 0 ? end : Math.Max(_prefixEnd[i - 1], end);
            }

            for (var i = count - 1; i >= 0; i--)
            {
                var bounds = _layers[(int)keys[i]].Bounds;
                _suffix[i] = i == count - 1 ? bounds : _suffix[i + 1].Union(bounds);
            }

            for (var i = 1; i < count; i++)
            {
                // Every layer before i ends where layer i, and so every later layer, starts or earlier.
                if (_prefixEnd[i - 1] > (int)(keys[i] >> 32))
                {
                    continue;
                }

                var area = Area(_prefix[i - 1]) + Area(_suffix[i]);
                if (area < bestArea)
                {
                    (bestArea, bestAxis) = (area, axis);
                    (first, second) = (_prefix[i - 1], _suffix[i]);
                }
            }
        }

        if (bestAxis < 0)
        {
            return false;
        }

        // Group the layers by the side of the gap they start on; the sort above may be for the other axis.
        for (var i = 0; i < count; i++)
        {
            var bounds = _layers[i].Bounds;
            var start = bestAxis == 0 ? bounds.Y0 : bounds.X0;
            _groups[i] = (byte)(start >= (bestAxis == 0 ? second.Y0 : second.X0) ? 1 : 0);
        }

        return true;
    }

    private SupBitmap ComposeRegion(int group, Rect region, int count)
    {
        var width = region.X1 - region.X0;
        var height = region.Y1 - region.Y0;
        var length = checked(width * height * 4);
        ref var canvas = ref _canvases[group];
        if (canvas.Length < length)
        {
            canvas = new byte[length];
        }

        canvas.AsSpan(0, length).Clear();
        fixed (byte* pixels = canvas)
        {
            // libass lists layers in blend order; the regions are disjoint, so each keeps its own order.
            for (var i = 0; i < count; i++)
            {
                if (_groups[i] == group)
                {
                    BlendLayer(pixels, region, _layers[i]);
                }
            }
        }

        return new SupBitmap(region.X0, region.Y0, width, height, canvas);
    }

    private readonly record struct Layer(Rect Bounds, nint Image);

    private readonly record struct Rect(int X0, int Y0, int X1, int Y1)
    {
        internal Rect Union(Rect other)
            => new(Math.Min(X0, other.X0), Math.Min(Y0, other.Y0), Math.Max(X1, other.X1), Math.Max(Y1, other.Y1));
    }
}
