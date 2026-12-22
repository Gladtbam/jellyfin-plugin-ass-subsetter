using System;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>A PGS window: the screen area a display set may draw in for the rest of its epoch.</summary>
/// <param name="X">The left edge on screen.</param>
/// <param name="Y">The top edge on screen.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
internal readonly record struct PgsWindow(int X, int Y, int Width, int Height)
{
    /// <summary>Gets the windows of a frame, one per bitmap.</summary>
    /// <param name="bitmaps">The bitmaps of the frame.</param>
    /// <param name="windows">Receives the windows.</param>
    /// <returns>The number of windows.</returns>
    internal static int Fill(ReadOnlySpan<SupBitmap> bitmaps, Span<PgsWindow> windows)
    {
        for (var i = 0; i < bitmaps.Length; i++)
        {
            windows[i] = Of(bitmaps[i]);
        }

        return bitmaps.Length;
    }

    /// <summary>Gets whether a frame has exactly these windows.</summary>
    /// <param name="bitmaps">The bitmaps of the frame.</param>
    /// <param name="windows">The windows to compare with.</param>
    /// <returns><see langword="true"/> when every bitmap covers its window.</returns>
    internal static bool Match(ReadOnlySpan<SupBitmap> bitmaps, ReadOnlySpan<PgsWindow> windows)
    {
        var same = bitmaps.Length == windows.Length;
        for (var i = 0; same && i < bitmaps.Length; i++)
        {
            same = Of(bitmaps[i]) == windows[i];
        }

        return same;
    }

    private static PgsWindow Of(SupBitmap bitmap) => new(bitmap.X, bitmap.Y, bitmap.Width, bitmap.Height);
}
