using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Quantizes composed RGBA frames and writes them as PGS display sets, reusing its buffers from frame to frame.
/// </summary>
/// <remarks>
///     <para>
///         A frame with at most 255 visible colours keeps them exactly. Otherwise the palette comes from a median
///         cut over the frame's colour histogram, weighted by pixel count: the box with the largest squared error is
///         split where that error drops most, and each entry is the mean of its box. Moving every colour to its
///         nearest entry afterwards lowered the error by under 3% on rendered subtitles for 10% more time, so it is
///         not done.
///     </para>
///     <para>
///         The cut works on premultiplied RGBA. A subtitle pixel over video shows <c>colour × alpha</c> plus the
///         background times <c>1 − alpha</c>, so the premultiplied colour and the alpha are exactly what a viewer can
///         tell apart: the hue of a faint anti-aliased edge barely shows, and spending entries on it would starve the
///         solid text colours. Weighting by pixel count keeps large areas, such as the fill of dialogue text, exact.
///     </para>
/// </remarks>
internal sealed class PgsFrameEncoder
{
    private const int MaxPaletteColors = 256;
    private const int MaxVisibleColors = MaxPaletteColors - 1;
    private const int Channels = 4;
    private const int Bins = 256;

    // Median cut: the box ranges over _order, their weighted sums, and per-bin sums while a box is split.
    private readonly int[] _boxStart = new int[MaxVisibleColors];
    private readonly int[] _boxEnd = new int[MaxVisibleColors];
    private readonly long[] _boxWeight = new long[MaxVisibleColors];
    private readonly long[] _boxSums = new long[MaxVisibleColors * Channels];
    private readonly long[] _boxSquares = new long[MaxVisibleColors * Channels];
    private readonly double[] _boxErrors = new double[MaxVisibleColors];
    private readonly int[] _binCounts = new int[Bins];
    private readonly long[] _binWeights = new long[Bins];
    private readonly long[] _binSums = new long[Bins * Channels];
    private readonly long[] _binSquares = new long[Bins * Channels];

    private readonly uint[] _palette = new uint[MaxPaletteColors];
    private readonly PgsObject[] _objects = new PgsObject[PgsEncoder.MaxObjects];
    private readonly PgsWindow[] _windows = new PgsWindow[PgsEncoder.MaxObjects];

    // Histogram: open addressing over the frame's visible colors. A slot is in use when it carries the frame's
    // stamp, so a new frame starts without clearing the table.
    private int _slotBits = 12;
    private uint[] _slotColors = new uint[1 << 12];
    private int[] _slotStamps = new int[1 << 12];
    private int[] _slotUniques = new int[1 << 12];
    private int _stamp;

    // The frame's distinct visible colors (big-endian RGBA), their pixel counts and their palette indexes.
    private uint[] _colors = new uint[1024];
    private long[] _weights = new long[1024];
    private byte[] _indexes = new byte[1024];
    private int _uniqueCount;

    // Median cut scratch, per distinct color: premultiplied coordinates and the order the boxes partition.
    private byte[] _coords = [];
    private int[] _order = [];
    private int[] _scratch = [];

    // Visible runs of one color found by the histogram pass: where they start, how long they are, and which of the
    // distinct colors they hold.
    private int[] _runStarts = new int[4096];
    private int[] _runLengths = new int[4096];
    private int[] _runColors = new int[4096];
    private int _runCount;

    private int _paletteCount;
    private int _windowCount;
    private byte[] _indexed = [];
    private byte[] _rle = [];
    private byte[] _displaySet = [];

    /// <summary>Maps each pixel of one bitmap to a palette index; index 0 is fully transparent.</summary>
    /// <param name="rgba">Big-endian RGBA pixels, at least as many as <paramref name="indexed"/> has bytes.</param>
    /// <param name="indexed">Receives one palette index per pixel.</param>
    /// <returns>The number of palette entries in use.</returns>
    internal int Quantize(ReadOnlySpan<byte> rgba, Span<byte> indexed)
    {
        BeginFrame();
        AddToHistogram(MemoryMarshal.Cast<byte, uint>(rgba)[..indexed.Length], 0);
        BuildPalette();
        MapToPalette(indexed);
        return _paletteCount;
    }

    /// <summary>Gets the palette entries filled by the last quantization.</summary>
    /// <param name="count">The entry count it returned.</param>
    /// <returns>The RGBA palette entries.</returns>
    internal ReadOnlySpan<uint> Palette(int count) => _palette.AsSpan(0, count);

    /// <summary>
    ///     Quantizes the bitmaps to one shared palette, run-length encodes them and writes them as one epoch-start
    ///     display set, each bitmap an object in its own window.
    /// </summary>
    /// <param name="stream">The output stream.</param>
    /// <param name="pts90">Presentation timestamp in 90kHz ticks.</param>
    /// <param name="videoWidth">Full video frame width.</param>
    /// <param name="videoHeight">Full video frame height.</param>
    /// <param name="bitmaps">One or two non-overlapping bitmaps inside the video frame.</param>
    /// <param name="compositionNumber">Sequence number for this composition.</param>
    internal void WriteDisplaySet(
        Stream stream,
        long pts90,
        int videoWidth,
        int videoHeight,
        ReadOnlySpan<SupBitmap> bitmaps,
        ushort compositionNumber)
    {
        var pixelCount = 0;
        var rleCapacity = 0;
        BeginFrame();
        foreach (var bitmap in bitmaps)
        {
            var pixels = bitmap.Width * bitmap.Height;
            pixelCount = checked(pixelCount + pixels);
            rleCapacity = checked(rleCapacity + PgsEncoder.GetMaxRleLength(bitmap.Width, bitmap.Height));
            AddToHistogram(MemoryMarshal.Cast<byte, uint>(bitmap.Pixels.AsSpan(0, pixels * 4)), pixelCount - pixels);
        }

        BuildPalette();
        EnsureLength(ref _indexed, pixelCount);
        EnsureLength(ref _rle, rleCapacity);
        MapToPalette(_indexed.AsSpan(0, pixelCount));
        var rleLength = 0;
        var offset = 0;
        for (var i = 0; i < bitmaps.Length; i++)
        {
            var bitmap = bitmaps[i];
            var indexed = _indexed.AsSpan(offset, bitmap.Width * bitmap.Height);
            offset += indexed.Length;
            var length = PgsEncoder.RleEncode(indexed, bitmap.Width, bitmap.Height, _rle.AsSpan(rleLength));
            _objects[i] = new PgsObject(bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height, rleLength, length);
            _windows[i] = new PgsWindow(bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height);
            rleLength += length;
        }

        _windowCount = bitmaps.Length;
        var objects = _objects.AsSpan(0, bitmaps.Length);
        EnsureLength(ref _displaySet, PgsEncoder.GetDisplaySetLength(objects, _paletteCount));
        var written = PgsEncoder.WriteDisplaySet(
            _displaySet,
            pts90,
            videoWidth,
            videoHeight,
            compositionNumber,
            objects,
            _rle.AsSpan(0, rleLength),
            Palette(_paletteCount));
        stream.Write(_displaySet, 0, written);
    }

    /// <summary>Writes a display set that clears the windows of the last display set.</summary>
    /// <param name="stream">The output stream.</param>
    /// <param name="pts90">Presentation timestamp in 90kHz ticks.</param>
    /// <param name="videoWidth">Full video frame width.</param>
    /// <param name="videoHeight">Full video frame height.</param>
    /// <param name="compositionNumber">Sequence number for this composition.</param>
    internal void WriteClearSet(Stream stream, long pts90, int videoWidth, int videoHeight, ushort compositionNumber)
        => PgsEncoder.WriteClearSet(stream, pts90, videoWidth, videoHeight, compositionNumber, _windows.AsSpan(0, _windowCount));

    private static void EnsureLength<T>(ref T[] array, int length)
    {
        if (array.Length < length)
        {
            array = new T[Math.Max(length, array.Length * 2)];
        }
    }

    private static uint ToColor(uint raw) => BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(raw) : raw;

    private int Hash(uint color) => (int)((color * 0x9E3779B1u) >> (32 - _slotBits));

    private void BeginFrame()
    {
        if (++_stamp == 0)
        {
            Array.Clear(_slotStamps);
            _stamp = 1;
        }

        _uniqueCount = 0;
        _runCount = 0;
    }

    // Counts the visible colors of the pixels, which start at the offset in the frame's indexed buffer, and notes
    // each run of one color so that mapping needs no second lookup.
    private void AddToHistogram(ReadOnlySpan<uint> pixels, int offset)
    {
        for (var i = 0; i < pixels.Length;)
        {
            var raw = pixels[i];
            if (raw == 0)
            {
                // Composed frames are mostly empty space between glyphs.
                var run = pixels[i..].IndexOfAnyExcept(0u);
                i = run < 0 ? pixels.Length : i + run;
                continue;
            }

            var end = i + 1;
            while (end < pixels.Length && pixels[end] == raw)
            {
                end++;
            }

            var color = ToColor(raw);
            if ((color & 0xFF) != 0)
            {
                var unique = Find(color);
                if (unique >= 0)
                {
                    _weights[unique] += end - i;
                }
                else
                {
                    unique = Insert(color, ~unique, end - i);
                }

                if (_runCount == _runStarts.Length)
                {
                    Array.Resize(ref _runStarts, _runCount * 2);
                    Array.Resize(ref _runLengths, _runCount * 2);
                    Array.Resize(ref _runColors, _runCount * 2);
                }

                _runStarts[_runCount] = offset + i;
                _runLengths[_runCount] = end - i;
                _runColors[_runCount++] = unique;
            }

            i = end;
        }
    }

    // Returns the color's unique index, or the complement of the empty slot where it belongs.
    private int Find(uint color)
    {
        var mask = (1 << _slotBits) - 1;
        for (var slot = Hash(color); ; slot = (slot + 1) & mask)
        {
            if (_slotStamps[slot] != _stamp)
            {
                return ~slot;
            }

            if (_slotColors[slot] == color)
            {
                return _slotUniques[slot];
            }
        }
    }

    private int Insert(uint color, int slot, long weight)
    {
        if ((_uniqueCount + 1) * 2 > _slotStamps.Length)
        {
            GrowTable();
            slot = ~Find(color);
        }

        if (_uniqueCount == _colors.Length)
        {
            Array.Resize(ref _colors, _colors.Length * 2);
            Array.Resize(ref _weights, _weights.Length * 2);
            Array.Resize(ref _indexes, _indexes.Length * 2);
        }

        _slotStamps[slot] = _stamp;
        _slotColors[slot] = color;
        _slotUniques[slot] = _uniqueCount;
        _colors[_uniqueCount] = color;
        _weights[_uniqueCount] = weight;
        return _uniqueCount++;
    }

    private void GrowTable()
    {
        _slotBits++;
        _slotColors = new uint[1 << _slotBits];
        _slotStamps = new int[1 << _slotBits];
        _slotUniques = new int[1 << _slotBits];
        for (var u = 0; u < _uniqueCount; u++)
        {
            var slot = ~Find(_colors[u]);
            _slotStamps[slot] = _stamp;
            _slotColors[slot] = _colors[u];
            _slotUniques[slot] = u;
        }
    }

    private void MapToPalette(Span<byte> indexed)
    {
        indexed.Clear();
        for (var run = 0; run < _runCount; run++)
        {
            var index = _indexes[_runColors[run]];
            if (_runLengths[run] == 1)
            {
                indexed[_runStarts[run]] = index;
            }
            else
            {
                indexed.Slice(_runStarts[run], _runLengths[run]).Fill(index);
            }
        }
    }

    private void BuildPalette()
    {
        _palette[0] = 0;
        if (_uniqueCount <= MaxVisibleColors)
        {
            // Few enough colors to keep them all exactly, in the order they first appear.
            for (var u = 0; u < _uniqueCount; u++)
            {
                _indexes[u] = (byte)(u + 1);
                _palette[u + 1] = _colors[u];
            }

            _paletteCount = _uniqueCount + 1;
            return;
        }

        BuildEntries(MedianCut());
    }

    private int MedianCut()
    {
        var count = _uniqueCount;
        EnsureLength(ref _coords, count * Channels);
        EnsureLength(ref _order, count);
        EnsureLength(ref _scratch, count);
        for (var u = 0; u < count; u++)
        {
            var color = _colors[u];
            var alpha = (int)(color & 0xFF);
            var coords = _coords.AsSpan(u * Channels, Channels);
            coords[0] = (byte)((((int)(color >> 24) * alpha) + 127) / 255);
            coords[1] = (byte)((((int)((color >> 16) & 0xFF) * alpha) + 127) / 255);
            coords[2] = (byte)((((int)((color >> 8) & 0xFF) * alpha) + 127) / 255);
            coords[3] = (byte)alpha;
            _order[u] = u;
        }

        _boxStart[0] = 0;
        _boxEnd[0] = count;
        _boxWeight[0] = 0;
        _boxSums.AsSpan(0, Channels).Clear();
        _boxSquares.AsSpan(0, Channels).Clear();
        for (var u = 0; u < count; u++)
        {
            var weight = _weights[u];
            _boxWeight[0] += weight;
            for (var c = 0; c < Channels; c++)
            {
                long value = _coords[(u * Channels) + c];
                _boxSums[c] += weight * value;
                _boxSquares[c] += weight * value * value;
            }
        }

        _boxErrors[0] = BoxError(0);
        var boxes = 1;
        while (boxes < MaxVisibleColors)
        {
            // Split the box with the largest weighted squared error. Two distinct integer colors give an error of
            // at least a half, so smaller values are rounding noise of a box with one color.
            var target = -1;
            var largest = 0.25;
            for (var b = 0; b < boxes; b++)
            {
                if (_boxErrors[b] > largest && _boxEnd[b] - _boxStart[b] > 1)
                {
                    largest = _boxErrors[b];
                    target = b;
                }
            }

            if (target < 0)
            {
                break;
            }

            SplitBox(target, boxes++);
        }

        return boxes;
    }

    private double BoxError(int box)
    {
        var error = 0.0;
        for (var c = 0; c < Channels; c++)
        {
            double sum = _boxSums[(box * Channels) + c];
            error += _boxSquares[(box * Channels) + c] - (sum * sum / _boxWeight[box]);
        }

        return error;
    }

    // Splits along the channel with the largest variance, at the point that leaves the least total squared error.
    private void SplitBox(int box, int newBox)
    {
        var start = _boxStart[box];
        var end = _boxEnd[box];
        var weight = _boxWeight[box];
        var axis = 0;
        var widest = -1.0;
        for (var c = 0; c < Channels; c++)
        {
            double sum = _boxSums[(box * Channels) + c];
            var variance = _boxSquares[(box * Channels) + c] - (sum * sum / weight);
            if (variance > widest)
            {
                widest = variance;
                axis = c;
            }
        }

        // The bins are all zero between splits; only those from first to last are touched, and cleared again below.
        var first = Bins;
        var last = -1;
        for (var i = start; i < end; i++)
        {
            var u = _order[i];
            var bin = _coords[(u * Channels) + axis];
            var w = _weights[u];
            first = Math.Min(first, bin);
            last = Math.Max(last, bin);
            _binCounts[bin]++;
            _binWeights[bin] += w;
            for (var c = 0; c < Channels; c++)
            {
                long value = _coords[(u * Channels) + c];
                _binSums[(bin * Channels) + c] += w * value;
                _binSquares[(bin * Channels) + c] += w * value * value;
            }
        }

        // Pick the split between bins that maximizes sum²/weight on both sides, which minimizes their error.
        Span<double> left = stackalloc double[Channels];
        var leftWeight = 0L;
        var leftCount = 0;
        var bestScore = double.NegativeInfinity;
        var bestBin = -1;
        var bestCount = 0;
        for (var bin = first; bin <= last; bin++)
        {
            if (_binCounts[bin] == 0)
            {
                continue;
            }

            leftCount += _binCounts[bin];
            if (leftCount == end - start)
            {
                break;
            }

            leftWeight += _binWeights[bin];
            var score = 0.0;
            for (var c = 0; c < Channels; c++)
            {
                left[c] += _binSums[(bin * Channels) + c];
                var right = _boxSums[(box * Channels) + c] - left[c];
                score += (left[c] * left[c] / leftWeight) + (right * right / (weight - leftWeight));
            }

            if (score > bestScore)
            {
                (bestScore, bestBin, bestCount) = (score, bin, leftCount);
            }
        }

        // Counting sort of the range along the axis, so each side is contiguous.
        var offset = start;
        for (var bin = first; bin <= last; bin++)
        {
            var binCount = _binCounts[bin];
            _binCounts[bin] = offset;
            offset += binCount;
        }

        for (var i = start; i < end; i++)
        {
            var u = _order[i];
            _scratch[_binCounts[_coords[(u * Channels) + axis]]++] = u;
        }

        _scratch.AsSpan(start, end - start).CopyTo(_order.AsSpan(start));

        var middle = start + bestCount;
        _boxEnd[box] = middle;
        _boxStart[newBox] = middle;
        _boxEnd[newBox] = end;
        _boxWeight[newBox] = weight;
        for (var c = 0; c < Channels; c++)
        {
            _boxSums[(newBox * Channels) + c] = _boxSums[(box * Channels) + c];
            _boxSquares[(newBox * Channels) + c] = _boxSquares[(box * Channels) + c];
        }

        _boxWeight[box] = 0;
        _boxSums.AsSpan(box * Channels, Channels).Clear();
        _boxSquares.AsSpan(box * Channels, Channels).Clear();
        for (var bin = first; bin <= bestBin; bin++)
        {
            _boxWeight[box] += _binWeights[bin];
            for (var c = 0; c < Channels; c++)
            {
                _boxSums[(box * Channels) + c] += _binSums[(bin * Channels) + c];
                _boxSquares[(box * Channels) + c] += _binSquares[(bin * Channels) + c];
            }
        }

        _boxWeight[newBox] -= _boxWeight[box];
        for (var c = 0; c < Channels; c++)
        {
            _boxSums[(newBox * Channels) + c] -= _boxSums[(box * Channels) + c];
            _boxSquares[(newBox * Channels) + c] -= _boxSquares[(box * Channels) + c];
        }

        _boxErrors[box] = BoxError(box);
        _boxErrors[newBox] = BoxError(newBox);
        var used = last - first + 1;
        _binCounts.AsSpan(first, used).Clear();
        _binWeights.AsSpan(first, used).Clear();
        _binSums.AsSpan(first * Channels, used * Channels).Clear();
        _binSquares.AsSpan(first * Channels, used * Channels).Clear();
    }

    // Makes each box's entry the pixel-weighted mean of its colors, back in straight alpha.
    private void BuildEntries(int boxes)
    {
        var next = 1;
        for (var b = 0; b < boxes; b++)
        {
            var weight = _boxWeight[b];
            var alphaSum = _boxSums[(b * Channels) + 3];
            var alpha = (alphaSum + (weight / 2)) / weight;
            var index = (byte)0;
            if (alpha > 0)
            {
                var color = (uint)alpha;
                for (var c = 0; c < 3; c++)
                {
                    var straight = Math.Min(((_boxSums[(b * Channels) + c] * 255) + (alphaSum / 2)) / alphaSum, 255);
                    color |= (uint)straight << (24 - (c * 8));
                }

                _palette[next] = color;
                index = (byte)next++;
            }

            for (var i = _boxStart[b]; i < _boxEnd[b]; i++)
            {
                _indexes[_order[i]] = index;
            }
        }

        _paletteCount = next;
    }
}
