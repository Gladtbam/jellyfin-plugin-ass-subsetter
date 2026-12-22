using System;
using System.IO;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Writes composed frames as a SUP stream. Frames in which only colours change, as while a line fades, share the
///     bitmap of the first one: each of them is a new palette instead of a full picture.
/// </summary>
/// <remarks>
///     <para>
///         Frames are held back until the group they belong to is complete, so output lags behind by up to
///         <see cref="PgsQuantizer.MaxFrames"/> frames until <see cref="End"/> or <see cref="Clear"/> is called.
///     </para>
///     <para>
///         A group is one PGS epoch, and a player that seeks into it shows nothing until the next one starts. A frame
///         that stays on screen therefore always starts an epoch, which leaves at most a fraction of a second of an
///         animation without subtitles.
///     </para>
///     <para>
///         Nothing but <see cref="CompositionNumber"/> carries over to frames in other windows, so
///         <see cref="SupEncodingQueue"/> can give them to another writer.
///     </para>
/// </remarks>
/// <param name="stream">The output stream.</param>
/// <param name="videoWidth">The full video frame width.</param>
/// <param name="videoHeight">The full video frame height.</param>
internal sealed class SupWriter(Stream stream, int videoWidth, int videoHeight)
{
    // A frame shown for longer than this counts as staying on screen. It is the frame interval at 10 fps, the lowest
    // rate animations are rendered at.
    private const int MaxAnimationIntervalMs = 100;

    // The mean squared error up to which frames share a bitmap. Rendered lines with blur or color changes reach about
    // two whether they share one or not, so sharing does not show.
    private const double MaxSharedError = 2.25;

    private readonly PgsQuantizer _quantizer = new();
    private readonly long[] _times = new long[PgsQuantizer.MaxFrames];
    private readonly PgsWindow[] _windows = new PgsWindow[PgsEncoder.MaxObjects];
    private readonly PgsObject[] _objects = new PgsObject[PgsEncoder.MaxObjects];
    private int _windowCount;

    // How many frames to group. Frames that cannot share a bitmap cost a quantization for nothing, so a failure halves
    // the groups that follow in the same windows and each full one that works doubles them again.
    private int _groupSize = PgsQuantizer.MaxFrames;
    private byte[] _indexed = [];
    private byte[] _rle = [];
    private byte[] _displaySet = [];

    /// <summary>
    ///     Gets or sets the number of the next display set. Every frame shown is one display set, and so is clearing the
    ///     screen.
    /// </summary>
    internal ushort CompositionNumber { get; set; }

    /// <summary>Shows a frame until the next call.</summary>
    /// <param name="timeMs">When it appears, in milliseconds, after every earlier call's time.</param>
    /// <param name="bitmaps">One or two non-overlapping bitmaps inside the video frame. They are not kept.</param>
    internal void Show(long timeMs, ReadOnlySpan<SupBitmap> bitmaps)
    {
        var frames = _quantizer.FrameCount;
        if (frames > 0 && !PgsWindow.Match(bitmaps, _windows.AsSpan(0, _windowCount)))
        {
            End(timeMs);
        }
        else if (frames > 1 && StaysOnScreen(frames - 1, timeMs))
        {
            WriteEpoch(0, frames - 1);
            _quantizer.KeepLast();
            _times[0] = _times[frames - 1];
        }

        if (_quantizer.FrameCount >= _groupSize || !_quantizer.TryAdd(bitmaps))
        {
            Flush(timeMs);
            _quantizer.TryAdd(bitmaps);
        }

        _times[_quantizer.FrameCount - 1] = timeMs;
        _windowCount = PgsWindow.Fill(bitmaps, _windows);
    }

    /// <summary>Writes everything held back. The next frame is in other windows, or shown by another writer.</summary>
    /// <param name="timeMs">When the last frame disappears, in milliseconds.</param>
    internal void End(long timeMs)
    {
        if (_quantizer.FrameCount > 0)
        {
            Flush(timeMs);
        }

        _groupSize = PgsQuantizer.MaxFrames;
    }

    /// <summary>Clears the screen and writes everything held back. Does nothing when nothing is shown.</summary>
    /// <param name="timeMs">When the screen is cleared, in milliseconds.</param>
    internal void Clear(long timeMs)
    {
        if (_quantizer.FrameCount == 0)
        {
            return;
        }

        End(timeMs);
        PgsEncoder.WriteClearSet(stream, Pts(timeMs), videoWidth, videoHeight, CompositionNumber++, _windows.AsSpan(0, _windowCount));
    }

    private static long Pts(long timeMs) => timeMs * 90;

    private static void EnsureLength(ref byte[] array, int length)
    {
        if (array.Length < length)
        {
            array = new byte[Math.Max(length, array.Length * 2)];
        }
    }

    private bool StaysOnScreen(int frame, long untilMs) => untilMs - _times[frame] > MaxAnimationIntervalMs;

    private void Flush(long nextTimeMs)
    {
        var frames = _quantizer.FrameCount;
        if (frames > 1 && StaysOnScreen(frames - 1, nextTimeMs))
        {
            WriteEpoch(0, frames - 1);
            WriteEpoch(frames - 1, 1);
        }
        else
        {
            WriteEpoch(0, frames);
        }

        _quantizer.Clear();
    }

    // Writes held frames as one epoch, or as several when one bitmap cannot show them all closely enough.
    private void WriteEpoch(int first, int count)
    {
        var pixelCount = 0;
        var rleCapacity = 0;
        var windows = _windows.AsSpan(0, _windowCount);
        foreach (var window in windows)
        {
            pixelCount = checked(pixelCount + (window.Width * window.Height));
            rleCapacity = checked(rleCapacity + PgsEncoder.GetMaxRleLength(window.Width, window.Height));
        }

        EnsureLength(ref _indexed, pixelCount);
        if (_quantizer.Quantize(first, count, _indexed.AsSpan(0, pixelCount)) > MaxSharedError && count > 1)
        {
            _groupSize = count / 2;
            WriteEpoch(first, count / 2);
            WriteEpoch(first + (count / 2), count - (count / 2));
            return;
        }

        if (count == _groupSize)
        {
            _groupSize = Math.Min(_groupSize * 2, PgsQuantizer.MaxFrames);
        }

        EnsureLength(ref _rle, rleCapacity);
        var rleLength = 0;
        var offset = 0;
        for (var i = 0; i < windows.Length; i++)
        {
            var (x, y, width, height) = windows[i];
            var length = PgsEncoder.RleEncode(_indexed.AsSpan(offset, width * height), width, height, _rle.AsSpan(rleLength));
            _objects[i] = new PgsObject(x, y, width, height, rleLength, length);
            offset += width * height;
            rleLength += length;
        }

        var objects = _objects.AsSpan(0, windows.Length);
        EnsureLength(ref _displaySet, PgsEncoder.GetDisplaySetLength(objects, _quantizer.PaletteCount));
        var written = PgsEncoder.WriteDisplaySet(
            _displaySet,
            Pts(_times[first]),
            videoWidth,
            videoHeight,
            CompositionNumber++,
            objects,
            _rle.AsSpan(0, rleLength),
            _quantizer.Palette(0));
        stream.Write(_displaySet, 0, written);

        EnsureLength(ref _displaySet, PgsEncoder.GetPaletteUpdateLength(objects.Length, _quantizer.PaletteCount));
        for (var frame = 1; frame < count; frame++)
        {
            written = PgsEncoder.WritePaletteUpdate(
                _displaySet,
                Pts(_times[first + frame]),
                videoWidth,
                videoHeight,
                CompositionNumber++,
                frame,
                objects,
                _quantizer.Palette(frame));
            stream.Write(_displaySet, 0, written);
        }
    }
}
