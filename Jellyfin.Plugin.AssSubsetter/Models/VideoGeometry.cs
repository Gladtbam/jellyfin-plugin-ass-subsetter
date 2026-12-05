using System;
using System.Globalization;

namespace Jellyfin.Plugin.AssSubsetter.Models;

/// <summary>
///     The stored size of a video and the shape of its pixels, which decide the canvas a SUP is rendered on.
/// </summary>
public sealed record VideoGeometry
{
    // Jellyfin snaps display aspect ratios to common values (16:9 within 3%), so a square-pixel video can come out a
    // fraction of a percent off; anything this close to square is treated as square.
    private const double SquareTolerance = 0.01;

    /// <summary>Initializes a new instance of the <see cref="VideoGeometry" /> class.</summary>
    /// <param name="width">The stored frame width in pixels, or 0 when unknown.</param>
    /// <param name="height">The stored frame height in pixels, or 0 when unknown.</param>
    /// <param name="pixelAspectRatio">How much wider than tall each stored pixel is displayed; 1 for square pixels.</param>
    public VideoGeometry(int width, int height, double pixelAspectRatio = 1)
    {
        Width = width;
        Height = height;
        IsAnamorphic = double.IsFinite(pixelAspectRatio) && pixelAspectRatio > 0 && Math.Abs(pixelAspectRatio - 1) >= SquareTolerance;

        // Rounded so the value that names a cache entry is exactly the value it was rendered with.
        PixelAspectRatio = IsAnamorphic ? Math.Round(pixelAspectRatio, 4) : 1;
    }

    /// <summary>Gets the stored frame width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the stored frame height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets how much wider than tall each stored pixel is displayed, rounded to four decimals.</summary>
    public double PixelAspectRatio { get; }

    /// <summary>Gets a value indicating whether the pixels are displayed other than square.</summary>
    public bool IsAnamorphic { get; }

    /// <summary>
    ///     Gets the PGS canvas a SUP of this video is drawn on, and the pixel aspect ratio libass draws it with, or
    ///     <see langword="null" /> when libass keeps its default.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Players place a PGS canvas in one of two ways. ExoPlayer, VLC, ffplay and Jellyfin's own burn-in stretch it
    ///     over the displayed video, like the video's pixels. mpv letterboxes it with square pixels, except over
    ///     720x480 and 720x576 video, where it applies the video's pixel aspect ratio as DVD players do.
    ///     </para>
    ///     <para>
    ///     So an SD frame keeps its stored size, which every player stretches like the video. Any other anamorphic
    ///     video gets a canvas of its displayed shape, which both kinds of player show unchanged, and libass is given
    ///     the video's pixel aspect ratio for it, as libass documents for a frame of the displayed size. Glyphs then
    ///     look as VSFilter and mpv draw them over the stretched video, and a script with LayoutResX/LayoutResY gets
    ///     libass's own correction instead. Drawing on the stored frame and also correcting would stretch twice.
    ///     </para>
    /// </remarks>
    internal (int Width, int Height, double? PixelAspect) SupCanvas
        => !IsAnamorphic || (Width == 720 && Height is 480 or 576)
            ? (Width, Height, null)
            : ((int)Math.Round(Width * PixelAspectRatio, MidpointRounding.AwayFromZero), Height, PixelAspectRatio);

    /// <summary>
    ///     Creates the geometry of a video from the size and display aspect ratio Jellyfin recorded for its video stream.
    /// </summary>
    /// <param name="width">The stored frame width.</param>
    /// <param name="height">The stored frame height.</param>
    /// <param name="displayAspectRatio">The display aspect ratio as Jellyfin records it, such as "16:9" or "2.35:1".</param>
    /// <param name="isAnamorphic">Whether ffprobe reported non-square samples.</param>
    /// <returns>The geometry; square unless the stream is anamorphic and its display ratio is readable.</returns>
    public static VideoGeometry FromDisplayAspectRatio(int width, int height, string? displayAspectRatio, bool? isAnamorphic)
    {
        if (isAnamorphic != true || width <= 0 || height <= 0 || string.IsNullOrEmpty(displayAspectRatio))
        {
            return new VideoGeometry(width, height);
        }

        var separator = displayAspectRatio.IndexOf(':', StringComparison.Ordinal);
        return separator > 0
            && double.TryParse(displayAspectRatio.AsSpan(0, separator), NumberStyles.Float, CultureInfo.InvariantCulture, out var displayWidth)
            && double.TryParse(displayAspectRatio.AsSpan(separator + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var displayHeight)
            && displayWidth > 0
            && displayHeight > 0
                ? new VideoGeometry(width, height, displayWidth / displayHeight * height / width)
                : new VideoGeometry(width, height);
    }
}
