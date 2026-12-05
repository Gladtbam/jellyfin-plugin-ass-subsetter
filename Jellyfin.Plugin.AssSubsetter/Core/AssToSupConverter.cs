using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Service that converts ASS subtitle files to SUP (PGS) format
///     using libass for rendering and a pure C# PGS encoder for output.
/// </summary>
public partial class AssToSupConverter : IDisposable
{
    private readonly Func<PluginConfiguration> _configFactory;
    private readonly ILogger<AssToSupConverter> _logger;
    private readonly AssProcessor? _assProcessor;
    private bool _disposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="AssToSupConverter" /> class.
    /// </summary>
    /// <param name="configFactory">The plugin configuration factory.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="assProcessor">Published, leased font artifact producer. Conversion fails closed when absent.</param>
    public AssToSupConverter(Func<PluginConfiguration> configFactory, ILogger<AssToSupConverter> logger, AssProcessor? assProcessor = null)
    {
        _configFactory = configFactory;
        _logger = logger;
        _assProcessor = assProcessor;
    }

    private PluginConfiguration Config => _configFactory();

    /// <summary>Runs converter cleanup and suppresses finalization.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Converts an ASS subtitle file to SUP (PGS) format using libass rendering.
    /// </summary>
    /// <param name="inputAssPath">Path to the input ASS file.</param>
    /// <param name="outputSupPath">Path for the output SUP file.</param>
    /// <param name="videoWidth">Video frame width in pixels.</param>
    /// <param name="videoHeight">Video frame height in pixels.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if conversion succeeded.</returns>
    public async Task<bool> ConvertAsync(
        string inputAssPath,
        string outputSupPath,
        int videoWidth,
        int videoHeight,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Starting ASS to SUP conversion for {File} ({Width}x{Height})...", inputAssPath, videoWidth, videoHeight);
            }

            var artifact = _assProcessor is null
                ? null
                : await _assProcessor.GenerateSubsetArtifactAsync(inputAssPath, cancellationToken).ConfigureAwait(false);
            if (artifact is null || artifact.HasMissingFonts || artifact.Fonts.Any(font => font.Data.Length == 0))
            {
                return false;
            }

            var events = ParseArtifactEvents(artifact.AssContent);
            if (events.Count == 0)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("[AssSubsetter] No dialogue events found in {File}. Skipping conversion.", inputAssPath);
                }

                return false;
            }

            var result = await AtomicCacheFile.WriteAsync(
                outputSupPath,
                async (partialPath, token) =>
                {
                    // Run the CPU-intensive rendering on a thread pool thread
                    var rendered = await Task.Run(
                        () => RenderAndEncode(artifact, partialPath, videoWidth, videoHeight, events, token),
                        token).ConfigureAwait(false);

                    return rendered &&
                           File.Exists(partialPath) &&
                           new FileInfo(partialPath).Length > 0;
                },
                _logger,
                cancellationToken).ConfigureAwait(false);

            if (result && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] ASS to SUP conversion completed successfully: {Output}", outputSupPath);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("[AssSubsetter] ASS to SUP conversion was cancelled for {File}.", inputAssPath);
            return false;
        }
        catch (DllNotFoundException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] libass shared library not found. ASS to SUP conversion is not available on this system.");
            return false;
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] IO error during ASS to SUP conversion.");
            return false;
        }

        // codeql[cs/catch-of-all-exceptions] Justification: Native interop with libass can throw unpredictable exceptions.
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Unexpected error during ASS to SUP conversion.");
            return false;
        }
    }

    private unsafe bool RenderAndEncode(
        SubsetArtifact artifact,
        string outputSupPath,
        int videoWidth,
        int videoHeight,
        List<AssEvent> events,
        CancellationToken cancellationToken)
    {
        var library = nint.Zero;
        var renderer = nint.Zero;
        var track = nint.Zero;

        try
        {
            // Initialize libass
            library = LibassNative.AssLibraryInit();
            if (library == nint.Zero)
            {
                _logger.LogError("[AssSubsetter] Failed to initialize libass library.");
                return false;
            }

            // Consume only bytes prepared under the published font selection's leases.
            foreach (var font in artifact.Fonts)
            {
                fixed (byte* data = font.Data)
                {
                    LibassNative.AssAddFont(library, font.FileName, data, font.Data.Length);
                }
            }

            // Initialize renderer
            renderer = LibassNative.AssRendererInit(library);
            if (renderer == nint.Zero)
            {
                _logger.LogError("[AssSubsetter] Failed to initialize libass renderer.");
                return false;
            }

            // Configure renderer
            LibassNative.AssSetFrameSize(renderer, videoWidth, videoHeight);
            LibassNative.AssSetStorageSize(renderer, videoWidth, videoHeight);

            // Disable system font discovery; only prepared attachments are available.
            LibassNative.AssSetFonts(renderer, null, null, 0, null, 0);

            // Load ASS file
            var assBytes = Encoding.UTF8.GetBytes(artifact.AssContent);
            fixed (byte* data = assBytes)
            {
                track = LibassNative.AssReadMemory(library, data, (nuint)assBytes.Length, null);
            }

            if (track == nint.Zero)
            {
                _logger.LogError("[AssSubsetter] Failed to load prepared ASS artifact.");
                return false;
            }

            // Render and encode
            var frameIntervalMs = 1000 / Math.Clamp(Config.AssToSupFrameRate, 10, 60);

            using var fileStream = new FileStream(outputSupPath, FileMode.Create, FileAccess.Write, FileShare.None);

            ushort compositionNumber = 0;
            var wasVisible = false;
            var canvas = Array.Empty<byte>();
            var encoder = new PgsFrameEncoder();

            // Build sorted list of all interesting time points
            var timePoints = BuildTimePoints(events, frameIntervalMs);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[AssSubsetter] Processing {Count} time points for rendering...", timePoints.Count);
            }

            foreach (var timeMs in timePoints)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Render frame at this timestamp
                var imagePtr = LibassNative.AssRenderFrame(renderer, track, timeMs, out var changed);

                if (changed == 0 && wasVisible)
                {
                    // No change - skip this frame
                    continue;
                }

                if (imagePtr == nint.Zero)
                {
                    // No subtitle at this time
                    if (wasVisible)
                    {
                        // Write clear set
                        var pts90 = timeMs * 90; // Convert ms to 90kHz ticks
                        PgsEncoder.WriteClearSet(fileStream, pts90, videoWidth, videoHeight, compositionNumber);
                        compositionNumber++;
                        wasVisible = false;
                    }

                    continue;
                }

                var croppedLength = ComposeFrame(
                    imagePtr,
                    videoWidth,
                    videoHeight,
                    ref canvas,
                    out var cropX,
                    out var cropY,
                    out var cropW,
                    out var cropH);

                if (cropW <= 0 || cropH <= 0)
                {
                    // Empty frame after cropping
                    if (wasVisible)
                    {
                        var pts90 = timeMs * 90;
                        PgsEncoder.WriteClearSet(fileStream, pts90, videoWidth, videoHeight, compositionNumber);
                        compositionNumber++;
                        wasVisible = false;
                    }

                    continue;
                }

                // Write display set
                var displayPts90 = timeMs * 90;
                encoder.WriteDisplaySet(
                    fileStream,
                    displayPts90,
                    videoWidth,
                    videoHeight,
                    canvas.AsSpan(0, croppedLength),
                    cropX,
                    cropY,
                    cropW,
                    cropH,
                    compositionNumber);

                compositionNumber++;
                wasVisible = true;
            }

            // Final clear if still visible
            if (wasVisible && events.Count > 0)
            {
                var endMs = events.Max(e => e.EndMs);
                var endPts90 = endMs * 90;
                PgsEncoder.WriteClearSet(fileStream, endPts90, videoWidth, videoHeight, compositionNumber);
            }

            return true;
        }
        finally
        {
            // Cleanup native resources
            if (track != nint.Zero)
            {
                LibassNative.AssFreeTrack(track);
            }

            if (renderer != nint.Zero)
            {
                LibassNative.AssRendererDone(renderer);
            }

            if (library != nint.Zero)
            {
                LibassNative.AssLibraryDone(library);
            }
        }
    }

    /// <summary>
    ///     Composes all ASS_Image layers into an RGBA bitmap covering only the clipped subtitle region.
    /// </summary>
    /// <param name="firstImage">The first image of the libass image list.</param>
    /// <param name="width">The frame width that clips the layers.</param>
    /// <param name="height">The frame height that clips the layers.</param>
    /// <param name="canvas">The reusable RGBA buffer the region is composed into.</param>
    /// <param name="cropX">The left edge of the composed region.</param>
    /// <param name="cropY">The top edge of the composed region.</param>
    /// <param name="cropW">The width of the composed region.</param>
    /// <param name="cropH">The height of the composed region.</param>
    /// <returns>The byte length of the composed region at the start of <paramref name="canvas"/>, grown as needed.</returns>
    internal static int ComposeFrame(
        nint firstImage,
        int width,
        int height,
        ref byte[] canvas,
        out int cropX,
        out int cropY,
        out int cropW,
        out int cropH)
    {
        int minX = width, minY = height, maxX = 0, maxY = 0;
        var current = firstImage;
        while (current != nint.Zero)
        {
            var img = Marshal.PtrToStructure<LibassNative.AssImage>(current);

            if (img._w > 0 && img._h > 0 && img._bitmap != nint.Zero)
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
            return 0;
        }

        cropX = minX;
        cropY = minY;
        cropW = maxX - minX;
        cropH = maxY - minY;
        var length = cropW * cropH * 4;
        if (canvas.Length < length)
        {
            canvas = new byte[length];
        }

        var rgba = canvas.AsSpan(0, length);
        rgba.Clear();

        // Translate each layer into crop coordinates while retaining libass's blend order and source stride.
        current = firstImage;
        while (current != nint.Zero)
        {
            var img = Marshal.PtrToStructure<LibassNative.AssImage>(current);
            if (img._w > 0 && img._h > 0 && img._bitmap != nint.Zero)
            {
                var r = (byte)((img._color >> 24) & 0xFF);
                var g = (byte)((img._color >> 16) & 0xFF);
                var b = (byte)((img._color >> 8) & 0xFF);
                var a = (byte)(255 - (img._color & 0xFF)); // ASS alpha is inverted
                img._dstX -= cropX;
                img._dstY -= cropY;
                BlendImage(rgba, cropW, cropH, img, r, g, b, a);
            }

            current = img._next;
        }

        return length;
    }

    /// <summary>
    ///     Alpha-blends a single ASS_Image layer onto the RGBA canvas.
    /// </summary>
    private static unsafe void BlendImage(
        Span<byte> canvas,
        int canvasWidth,
        int canvasHeight,
        LibassNative.AssImage img,
        byte r,
        byte g,
        byte b,
        byte baseAlpha)
    {
        // Clip the layer to the canvas once instead of testing every pixel.
        var firstX = Math.Max(0, -img._dstX);
        var endX = Math.Min(img._w, canvasWidth - img._dstX);
        var firstY = Math.Max(0, -img._dstY);
        var endY = Math.Min(img._h, canvasHeight - img._dstY);
        if (firstX >= endX)
        {
            return;
        }

        var bitmap = (byte*)img._bitmap;
        for (var y = firstY; y < endY; y++)
        {
            var coverageRow = new ReadOnlySpan<byte>(bitmap + ((nint)y * img._stride) + firstX, endX - firstX);
            var row = canvas.Slice((((img._dstY + y) * canvasWidth) + img._dstX + firstX) * 4, coverageRow.Length * 4);
            for (var x = 0; x < coverageRow.Length; x++)
            {
                var coverage = coverageRow[x];
                if (coverage == 0)
                {
                    continue;
                }

                // Calculate effective alpha
                var alpha = ((coverage * baseAlpha) + 127) / 255;
                if (alpha == 0)
                {
                    continue;
                }

                var pixel = row.Slice(x * 4, 4);
                var dstA = pixel[3];

                // Over an empty pixel, or with full alpha, the blend below yields exactly the layer color.
                if (dstA == 0 || alpha == 255)
                {
                    pixel[0] = r;
                    pixel[1] = g;
                    pixel[2] = b;
                    pixel[3] = (byte)alpha;
                    continue;
                }

                var dstR = pixel[0];
                var dstG = pixel[1];
                var dstB = pixel[2];

                // Alpha compositing (Porter-Duff "over" operation)
                var outA = alpha + (((dstA * (255 - alpha)) + 127) / 255);
                pixel[0] = (byte)(((r * alpha) + (dstR * dstA * (255 - alpha) / 255) + (outA / 2)) / outA);
                pixel[1] = (byte)(((g * alpha) + (dstG * dstA * (255 - alpha) / 255) + (outA / 2)) / outA);
                pixel[2] = (byte)(((b * alpha) + (dstB * dstA * (255 - alpha) / 255) + (outA / 2)) / outA);
                pixel[3] = (byte)outA;
            }
        }
    }

    /// <summary>
    ///     Builds a sorted list of all time points that need to be rendered.
    ///     Combines event start/end times with animation frame sampling.
    /// </summary>
    private static List<long> BuildTimePoints(List<AssEvent> events, int frameIntervalMs)
    {
        var timeSet = new SortedSet<long>();

        foreach (var evt in events)
        {
            // Add event boundaries
            timeSet.Add(evt.StartMs);
            timeSet.Add(evt.EndMs);

            // Add 1ms before end to ensure we capture the last frame
            if (evt.EndMs > evt.StartMs)
            {
                timeSet.Add(evt.EndMs - 1);
            }

            // Sample intermediate frames for animation support
            var hasAnimation = evt.HasAnimation;
            if (hasAnimation)
            {
                for (var t = evt.StartMs + frameIntervalMs; t < evt.EndMs; t += frameIntervalMs)
                {
                    timeSet.Add(t);
                }
            }
            else
            {
                // For static subtitles, only sample start + a bit after
                timeSet.Add(evt.StartMs + 1);
            }
        }

        return [.. timeSet];
    }

    /// <summary>
    ///     Parses ASS dialogue events to extract timing information.
    /// </summary>
    /// <param name="assFilePath">The ASS file to read.</param>
    /// <returns>The dialogue events in file order.</returns>
    internal static List<AssEvent> ParseAssEvents(string assFilePath)
        => ParseArtifactEvents(File.ReadAllText(assFilePath));

    private static List<AssEvent> ParseArtifactEvents(string assContent)
    {
        var events = new List<AssEvent>();
        var inEvents = false;
        var startIdx = -1;
        var endIdx = -1;
        var textIdx = -1;

        foreach (var rawLine in assContent.Split('\n'))
        {
            var line = rawLine.Trim();

            if (line.StartsWith('['))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents)
            {
                continue;
            }

            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var columns = line[7..].Split(',').Select(s => s.Trim().ToLowerInvariant()).ToList();
                startIdx = columns.IndexOf("start");
                endIdx = columns.IndexOf("end");
                textIdx = columns.IndexOf("text");
                continue;
            }

            if (startIdx < 0 || endIdx < 0)
            {
                continue;
            }

            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = line[9..];
            // Split by comma, but only up to the text field (text can contain commas)
            var maxSplits = Math.Max(startIdx, Math.Max(endIdx, textIdx >= 0 ? textIdx : 0));
            var parts = content.Split(',', maxSplits + 1);

            if (parts.Length <= Math.Max(startIdx, endIdx))
            {
                continue;
            }

            var start = ParseAssTimestamp(parts[startIdx].Trim());
            var end = ParseAssTimestamp(parts[endIdx].Trim());

            if (start < 0 || end <= start)
            {
                continue;
            }

            var hasAnimation = false;
            if (textIdx >= 0 && parts.Length > textIdx)
            {
                var text = parts[textIdx];
                // Check for animation tags
                hasAnimation = text.Contains("\\t(", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("\\move(", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("\\fad(", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("\\fade(", StringComparison.OrdinalIgnoreCase) ||
                               text.Contains("\\org(", StringComparison.OrdinalIgnoreCase);
            }

            events.Add(new AssEvent(start, end, hasAnimation));
        }

        return events;
    }

    /// <summary>
    ///     Parses an ASS timestamp string (H:MM:SS.CC) to milliseconds.
    /// </summary>
    private static long ParseAssTimestamp(string timestamp)
    {
        var match = AssTimestampRegex().Match(timestamp);
        if (!match.Success)
        {
            return -1;
        }

        var hours = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var seconds = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var centiseconds = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);

        return (((hours * 3600L) + (minutes * 60L) + seconds) * 1000L) + (centiseconds * 10L);
    }

    [GeneratedRegex(@"(\d+):(\d{2}):(\d{2})\.(\d{2})")]
    private static partial Regex AssTimestampRegex();

    /// <summary>
    ///     Releases resources.
    /// </summary>
    /// <param name="disposing">Whether managed resources should be released.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
    }

    /// <summary>
    ///     Represents a parsed ASS dialogue event with timing information.
    /// </summary>
    internal sealed record AssEvent(long StartMs, long EndMs, bool HasAnimation);
}
