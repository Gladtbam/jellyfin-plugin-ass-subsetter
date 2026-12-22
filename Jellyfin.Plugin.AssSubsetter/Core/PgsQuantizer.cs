using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Reduces composed RGBA frames to palette indexes. Consecutive frames of one layout can share a single index map
///     with a palette each, so that a fade or a colour change needs its bitmap stored only once. Buffers are reused.
/// </summary>
/// <remarks>
///     <para>
///         Pixels are told apart by the colours they take in every frame added, not by their colour in one of them: an
///         opaque outline over a shadow and one over nothing look alike until they fade. With at most 255 such
///         combinations every frame is kept exactly. Otherwise the palettes come from a median cut over them, weighted
///         by pixel count: the box with the largest squared error is split where that error drops most, and each entry
///         is the mean of its box. Moving every colour to its nearest entry afterwards lowered the error by under 3%
///         on rendered subtitles for 10% more time, so it is not done.
///     </para>
///     <para>
///         The cut works on premultiplied RGBA, four channels per frame. A subtitle pixel over video shows
///         <c>colour × alpha</c> plus the background times <c>1 − alpha</c>, so the premultiplied colour and the alpha
///         are exactly what a viewer can tell apart: the hue of a faint anti-aliased edge barely shows, and spending
///         entries on it would starve the solid text colours. Weighting by pixel count keeps large areas, such as the
///         fill of dialogue text, exact.
///     </para>
/// </remarks>
internal sealed class PgsQuantizer
{
    /// <summary>The most frames that share an index map: a PGS epoch has eight palettes, and each frame takes one.</summary>
    internal const int MaxFrames = 8;

    private const int MaxPaletteColors = 256;
    private const int MaxVisibleColors = MaxPaletteColors - 1;
    private const int ColorChannels = 4;
    private const int MaxChannels = ColorChannels * MaxFrames;
    private const int Bins = 256;

    // Fading and recoloring a line adds up to 5,000 combinations a frame at 1080p, about a twelfth of its pixels;
    // moving it adds 15,000 or more. Frames that move fit no shared palette, and finding that out by a cut over all
    // their combinations takes far longer than a cut over each frame.
    private const int MinAddedCombinations = 8192;
    private const int AddedCombinationsPerPixels = 8;
    private const int MaxAddedFactor = 4;

    // The longest stretch of empty pixels looked at in one go. The search covers the frame and the ids in turn, so
    // without a limit one of them could be searched to its end again and again for short gaps in the other.
    private const int MaxEmptyStretch = 256;

    // Median cut: the box ranges over _order, their weighted sums, and per-bin sums while a box is split.
    private readonly int[] _boxStart = new int[MaxVisibleColors];
    private readonly int[] _boxEnd = new int[MaxVisibleColors];
    private readonly long[] _boxWeight = new long[MaxVisibleColors];
    private readonly long[] _boxSums = new long[MaxVisibleColors * MaxChannels];
    private readonly long[] _boxSquares = new long[MaxVisibleColors * MaxChannels];
    private readonly double[] _boxErrors = new double[MaxVisibleColors];
    private readonly int[] _binCounts = new int[Bins];
    private readonly long[] _binWeights = new long[Bins];
    private readonly long[] _binSums = new long[Bins * MaxChannels];
    private readonly long[] _binSquares = new long[Bins * MaxChannels];

    private readonly uint[] _palettes = new uint[MaxPaletteColors * MaxFrames];

    // One level per frame. A pixel's id names its combination of colors up to the last frame; the level of that frame
    // holds the last color, and the parent leads to the level before. Id 0 is transparent in every frame.
    private readonly Level[] _levels = new Level[MaxFrames];
    private int[] _ids = [];
    private int[] _nextIds = [];
    private int _pixelCount;

    // Ids by parent and color: open addressing. A slot is in use when it carries the current stamp, so a new frame
    // starts without clearing the table.
    private int _slotBits = 12;
    private ulong[] _slotKeys = new ulong[1 << 12];
    private int[] _slotStamps = new int[1 << 12];
    private int[] _slotIds = new int[1 << 12];
    private int _stamp;

    // Scratch per combination: premultiplied coordinates, the order the boxes partition and the palette index.
    private int _channels = ColorChannels;
    private byte[] _coords = [];
    private int[] _order = [];
    private int[] _scratch = [];
    private byte[] _indexes = [];
    private byte[] _idIndexes = [];

    /// <summary>Initializes a new instance of the <see cref="PgsQuantizer"/> class.</summary>
    internal PgsQuantizer()
    {
        for (var i = 0; i < _levels.Length; i++)
        {
            _levels[i] = new Level();
        }
    }

    /// <summary>Gets the number of frames added.</summary>
    internal int FrameCount { get; private set; }

    /// <summary>Gets the number of entries in each palette of the last quantization, the transparent one included.</summary>
    internal int PaletteCount { get; private set; }

    /// <summary>Drops every frame.</summary>
    internal void Clear() => FrameCount = 0;

    /// <summary>Adds the next frame. The first one is always accepted.</summary>
    /// <param name="bitmaps">The bitmaps of the frame, of the same sizes as those of the frames already added.</param>
    /// <returns>
    ///     <see langword="false"/>, with the frames already added kept, when there is no palette left for the frame or
    ///     it changes too many pixels in too many ways to share an index map with them.
    /// </returns>
    internal bool TryAdd(ReadOnlySpan<SupBitmap> bitmaps)
    {
        if (FrameCount == MaxFrames)
        {
            return false;
        }

        var pixelCount = 0;
        foreach (var bitmap in bitmaps)
        {
            pixelCount = checked(pixelCount + (bitmap.Width * bitmap.Height));
        }

        EnsureLength(ref _nextIds, pixelCount);
        if (FrameCount == 0)
        {
            EnsureLength(ref _ids, pixelCount);
            _ids.AsSpan(0, pixelCount).Clear();
            _pixelCount = pixelCount;
        }

        var limit = int.MaxValue;
        if (FrameCount > 0)
        {
            var previous = _levels[FrameCount - 1];
            var added = (int)Math.Max(MinAddedCombinations, previous.Pixels / AddedCombinationsPerPixels);
            limit = Math.Min(previous.Count + added, _levels[0].Count + (added * MaxAddedFactor));
        }

        var level = _levels[FrameCount];
        BeginLevel(level);
        var offset = 0;
        foreach (var bitmap in bitmaps)
        {
            var pixels = MemoryMarshal.Cast<byte, uint>(bitmap.Pixels.AsSpan(0, bitmap.Width * bitmap.Height * 4));
            if (!AddPixels(pixels, _ids.AsSpan(offset, pixels.Length), _nextIds.AsSpan(offset, pixels.Length), level, limit))
            {
                return false;
            }

            offset += pixels.Length;
        }

        (_ids, _nextIds) = (_nextIds, _ids);
        FrameCount++;
        return true;
    }

    /// <summary>Drops every frame but the last, as if it had been added alone.</summary>
    internal void KeepLast()
    {
        if (FrameCount <= 1)
        {
            return;
        }

        var last = _levels[FrameCount - 1];
        var only = _levels[0];
        BeginLevel(only);
        EnsureLength(ref _scratch, last.Count);
        _scratch[0] = 0;
        for (var id = 1; id < last.Count; id++)
        {
            _scratch[id] = last.Colors[id] == 0 ? 0 : Intern(only, 0, last.Colors[id], last.Weights[id]);
        }

        foreach (ref var id in _ids.AsSpan(0, _pixelCount))
        {
            id = _scratch[id];
        }

        FrameCount = 1;
    }

    /// <summary>Maps the pixels to one index map for a range of the frames, with a palette for each.</summary>
    /// <param name="first">The first frame of the range.</param>
    /// <param name="count">The number of frames.</param>
    /// <param name="indexed">Receives one palette index per pixel, bitmap after bitmap; index 0 is transparent.</param>
    /// <returns>
    ///     The mean squared error of a visible pixel's premultiplied channel, in the frame where it is largest.
    /// </returns>
    internal double Quantize(int first, int count, Span<byte> indexed)
    {
        var last = first + count - 1;
        var level = _levels[last];
        _channels = count * ColorChannels;
        EnsureLength(ref _indexes, level.Count);
        _indexes[0] = 0;
        var visible = CollectCombinations(first, last);
        var error = 0.0;
        for (var frame = 0; frame < count; frame++)
        {
            _palettes[frame * MaxPaletteColors] = 0;
        }

        if (visible <= MaxVisibleColors)
        {
            // Few enough to keep them all exactly, in the order they first appear.
            for (var i = 0; i < visible; i++)
            {
                var id = _order[i];
                _indexes[id] = (byte)(i + 1);
                for (var frame = last; frame >= first; frame--)
                {
                    _palettes[((frame - first) * MaxPaletteColors) + i + 1] = _levels[frame].Colors[id];
                    id = _levels[frame].Parents[id];
                }
            }

            PaletteCount = visible + 1;
        }
        else
        {
            var boxes = MedianCut(level.Weights, visible);
            error = LargestFrameError(level.Weights, visible, boxes);
            BuildEntries(boxes);
        }

        MapToPalette(last, indexed);
        return error;
    }

    /// <summary>Gets the palette of one frame of the last quantization.</summary>
    /// <param name="frame">The frame, counted from the first of the range.</param>
    /// <returns>The straight RGBA palette entries; index 0 is transparent.</returns>
    internal ReadOnlySpan<uint> Palette(int frame) => _palettes.AsSpan(frame * MaxPaletteColors, PaletteCount);

    private static void EnsureLength<T>(ref T[] array, int length)
    {
        if (array.Length < length)
        {
            array = new T[Math.Max(length, array.Length * 2)];
        }
    }

    private static uint ToColor(uint raw) => BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(raw) : raw;

    private void BeginLevel(Level level)
    {
        if (++_stamp == 0)
        {
            Array.Clear(_slotStamps);
            _stamp = 1;
        }

        level.Count = 1;
        level.Pixels = 0;
    }

    // Gives each pixel the id of its previous id and new color, run by run. Stops when the level exceeds the limit.
    private bool AddPixels(ReadOnlySpan<uint> pixels, ReadOnlySpan<int> ids, Span<int> nextIds, Level level, int limit)
    {
        for (var i = 0; i < pixels.Length;)
        {
            var raw = pixels[i];
            var parent = ids[i];
            if (raw == 0 && parent == 0)
            {
                // Composed frames are mostly empty space between glyphs.
                var stretch = pixels.Slice(i, Math.Min(MaxEmptyStretch, pixels.Length - i));
                var empty = stretch.IndexOfAnyExcept(0u);
                empty = empty < 0 ? stretch.Length : empty;
                var known = ids.Slice(i, empty).IndexOfAnyExcept(0);
                empty = known < 0 ? empty : known;
                nextIds.Slice(i, empty).Clear();
                i += empty;
                continue;
            }

            var end = i + 1;
            while (end < pixels.Length && pixels[end] == raw && ids[end] == parent)
            {
                end++;
            }

            var color = ToColor(raw);
            if ((color & 0xFF) == 0)
            {
                color = 0;
            }

            var id = parent == 0 && color == 0 ? 0 : Intern(level, parent, color, end - i);
            if (level.Count > limit)
            {
                return false;
            }

            if (end - i == 1)
            {
                nextIds[i] = id;
            }
            else
            {
                nextIds[i..end].Fill(id);
            }

            i = end;
        }

        return true;
    }

    private int Slot(ulong key) => (int)((((uint)key ^ ((uint)(key >> 32) * 0x85EBCA6Bu)) * 0x9E3779B1u) >> (32 - _slotBits));

    // Returns the slot that holds the key, or the empty one where it belongs.
    private int FindSlot(ulong key)
    {
        var mask = (1 << _slotBits) - 1;
        var slot = Slot(key);
        while (_slotStamps[slot] == _stamp && _slotKeys[slot] != key)
        {
            slot = (slot + 1) & mask;
        }

        return slot;
    }

    private int Intern(Level level, int parent, uint color, long weight)
    {
        level.Pixels += weight;
        var key = ((ulong)(uint)parent << 32) | color;
        var slot = FindSlot(key);
        if (_slotStamps[slot] == _stamp)
        {
            var known = _slotIds[slot];
            level.Weights[known] += weight;
            return known;
        }

        if ((level.Count + 1) * 2 > _slotStamps.Length)
        {
            GrowTable(level);
            slot = FindSlot(key);
        }

        var id = level.Add(parent, color, weight);
        Occupy(slot, key, id);
        return id;
    }

    private void Occupy(int slot, ulong key, int id)
    {
        _slotStamps[slot] = _stamp;
        _slotKeys[slot] = key;
        _slotIds[slot] = id;
    }

    private void GrowTable(Level level)
    {
        _slotBits++;
        _slotKeys = new ulong[1 << _slotBits];
        _slotStamps = new int[1 << _slotBits];
        _slotIds = new int[1 << _slotBits];
        for (var id = 1; id < level.Count; id++)
        {
            var key = ((ulong)(uint)level.Parents[id] << 32) | level.Colors[id];
            Occupy(FindSlot(key), key, id);
        }
    }

    // Lists the combinations of the range that are visible in at least one of its frames, with their coordinates.
    // The others, which are only visible in earlier frames, get the transparent index.
    private int CollectCombinations(int first, int last)
    {
        var level = _levels[last];
        EnsureLength(ref _coords, checked(level.Count * _channels));
        EnsureLength(ref _order, level.Count);
        EnsureLength(ref _scratch, level.Count);
        var visible = 0;
        for (var i = 1; i < level.Count; i++)
        {
            var id = i;
            var seen = 0u;
            for (var frame = last; frame >= first; frame--)
            {
                var color = _levels[frame].Colors[id];
                id = _levels[frame].Parents[id];
                var alpha = (int)(color & 0xFF);
                seen |= color;
                var coords = _coords.AsSpan((i * _channels) + ((frame - first) * ColorChannels), ColorChannels);
                coords[0] = (byte)((((int)(color >> 24) * alpha) + 127) / 255);
                coords[1] = (byte)((((int)((color >> 16) & 0xFF) * alpha) + 127) / 255);
                coords[2] = (byte)((((int)((color >> 8) & 0xFF) * alpha) + 127) / 255);
                coords[3] = (byte)alpha;
            }

            if (seen == 0)
            {
                _indexes[i] = 0;
            }
            else
            {
                _order[visible++] = i;
            }
        }

        return visible;
    }

    private void MapToPalette(int last, Span<byte> indexed)
    {
        // The pixels carry the ids of the last frame added; lead them back to the last frame of the range.
        var ids = _levels[FrameCount - 1].Count;
        EnsureLength(ref _idIndexes, ids);
        for (var i = 0; i < ids; i++)
        {
            var id = i;
            for (var frame = FrameCount - 1; frame > last; frame--)
            {
                id = _levels[frame].Parents[id];
            }

            _idIndexes[i] = _indexes[id];
        }

        var pixels = _ids.AsSpan(0, indexed.Length);
        for (var i = 0; i < pixels.Length; i++)
        {
            indexed[i] = _idIndexes[pixels[i]];
        }
    }

    private int MedianCut(long[] weights, int count)
    {
        var channels = _channels;
        _boxStart[0] = 0;
        _boxEnd[0] = count;
        _boxWeight[0] = 0;
        _boxSums.AsSpan(0, channels).Clear();
        _boxSquares.AsSpan(0, channels).Clear();
        for (var i = 0; i < count; i++)
        {
            var u = _order[i];
            var weight = weights[u];
            _boxWeight[0] += weight;
            for (var c = 0; c < channels; c++)
            {
                long value = _coords[(u * channels) + c];
                _boxSums[c] += weight * value;
                _boxSquares[c] += weight * value * value;
            }
        }

        _boxErrors[0] = BoxError(0, 0, channels);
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

            SplitBox(weights, target, boxes++);
        }

        return boxes;
    }

    // The squared error of a box over some of its channels, summed over its pixels.
    private double BoxError(int box, int firstChannel, int channels)
    {
        var error = 0.0;
        var offset = (box * _channels) + firstChannel;
        for (var c = offset; c < offset + channels; c++)
        {
            double sum = _boxSums[c];
            error += _boxSquares[c] - (sum * sum / _boxWeight[box]);
        }

        return error;
    }

    private double LargestFrameError(long[] weights, int count, int boxes)
    {
        var largest = 0.0;
        for (var channel = 0; channel < _channels; channel += ColorChannels)
        {
            var pixels = 0L;
            for (var i = 0; i < count; i++)
            {
                var u = _order[i];
                pixels += _coords[(u * _channels) + channel + 3] == 0 ? 0 : weights[u];
            }

            var error = 0.0;
            for (var b = 0; b < boxes; b++)
            {
                error += BoxError(b, channel, ColorChannels);
            }

            largest = Math.Max(largest, error / (ColorChannels * Math.Max(pixels, 1)));
        }

        return largest;
    }

    // Splits along the channel with the largest variance, at the point that leaves the least total squared error.
    private void SplitBox(long[] weights, int box, int newBox)
    {
        var channels = _channels;
        var start = _boxStart[box];
        var end = _boxEnd[box];
        var weight = _boxWeight[box];
        var axis = 0;
        var widest = -1.0;
        for (var c = 0; c < channels; c++)
        {
            double sum = _boxSums[(box * channels) + c];
            var variance = _boxSquares[(box * channels) + c] - (sum * sum / weight);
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
            var bin = _coords[(u * channels) + axis];
            var w = weights[u];
            first = Math.Min(first, bin);
            last = Math.Max(last, bin);
            _binCounts[bin]++;
            _binWeights[bin] += w;
            for (var c = 0; c < channels; c++)
            {
                long value = _coords[(u * channels) + c];
                _binSums[(bin * channels) + c] += w * value;
                _binSquares[(bin * channels) + c] += w * value * value;
            }
        }

        // Pick the split between bins that maximizes sum²/weight on both sides, which minimizes their error.
        Span<double> left = stackalloc double[MaxChannels];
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
            for (var c = 0; c < channels; c++)
            {
                left[c] += _binSums[(bin * channels) + c];
                var right = _boxSums[(box * channels) + c] - left[c];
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
            _scratch[_binCounts[_coords[(u * channels) + axis]]++] = u;
        }

        _scratch.AsSpan(start, end - start).CopyTo(_order.AsSpan(start));

        var middle = start + bestCount;
        _boxEnd[box] = middle;
        _boxStart[newBox] = middle;
        _boxEnd[newBox] = end;
        _boxWeight[newBox] = weight;
        for (var c = 0; c < channels; c++)
        {
            _boxSums[(newBox * channels) + c] = _boxSums[(box * channels) + c];
            _boxSquares[(newBox * channels) + c] = _boxSquares[(box * channels) + c];
        }

        _boxWeight[box] = 0;
        _boxSums.AsSpan(box * channels, channels).Clear();
        _boxSquares.AsSpan(box * channels, channels).Clear();
        for (var bin = first; bin <= bestBin; bin++)
        {
            _boxWeight[box] += _binWeights[bin];
            for (var c = 0; c < channels; c++)
            {
                _boxSums[(box * channels) + c] += _binSums[(bin * channels) + c];
                _boxSquares[(box * channels) + c] += _binSquares[(bin * channels) + c];
            }
        }

        _boxWeight[newBox] -= _boxWeight[box];
        for (var c = 0; c < channels; c++)
        {
            _boxSums[(newBox * channels) + c] -= _boxSums[(box * channels) + c];
            _boxSquares[(newBox * channels) + c] -= _boxSquares[(box * channels) + c];
        }

        _boxErrors[box] = BoxError(box, 0, channels);
        _boxErrors[newBox] = BoxError(newBox, 0, channels);
        var used = last - first + 1;
        _binCounts.AsSpan(first, used).Clear();
        _binWeights.AsSpan(first, used).Clear();
        _binSums.AsSpan(first * channels, used * channels).Clear();
        _binSquares.AsSpan(first * channels, used * channels).Clear();
    }

    // Makes each box's entries the pixel-weighted mean of its colors, back in straight alpha.
    private void BuildEntries(int boxes)
    {
        var next = 1;
        for (var b = 0; b < boxes; b++)
        {
            var weight = _boxWeight[b];
            var seen = 0u;
            for (var channel = 0; channel < _channels; channel += ColorChannels)
            {
                var sums = _boxSums.AsSpan((b * _channels) + channel, ColorChannels);
                var alpha = (sums[3] + (weight / 2)) / weight;
                var color = (uint)alpha;
                for (var c = 0; alpha > 0 && c < 3; c++)
                {
                    var straight = Math.Min(((sums[c] * 255) + (sums[3] / 2)) / sums[3], 255);
                    color |= (uint)straight << (24 - (c * 8));
                }

                _palettes[(channel / ColorChannels * MaxPaletteColors) + next] = color;
                seen |= color;
            }

            // A box that rounds to nothing in every frame needs no entry; the next box overwrites it.
            var index = seen == 0 ? (byte)0 : (byte)next++;
            for (var i = _boxStart[b]; i < _boxEnd[b]; i++)
            {
                _indexes[_order[i]] = index;
            }
        }

        PaletteCount = next;
    }

    // The combinations of colors up to one frame, by id: the color in that frame (big-endian RGBA, zero when
    // transparent), the id up to the frame before, and the number of pixels. Id 0 is never written and stays zero.
    private sealed class Level
    {
        internal uint[] Colors { get; private set; } = new uint[1024];

        internal int[] Parents { get; private set; } = new int[1024];

        internal long[] Weights { get; private set; } = new long[1024];

        internal int Count { get; set; }

        // The pixels that are visible in any frame up to this one.
        internal long Pixels { get; set; }

        internal int Add(int parent, uint color, long weight)
        {
            if (Count == Colors.Length)
            {
                (Colors, Parents, Weights) = (Grow(Colors), Grow(Parents), Grow(Weights));
            }

            Colors[Count] = color;
            Parents[Count] = parent;
            Weights[Count] = weight;
            return Count++;
        }

        private static T[] Grow<T>(T[] array)
        {
            Array.Resize(ref array, array.Length * 2);
            return array;
        }
    }
}
