using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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
public class AssToSupConverter : IDisposable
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
    public Task<bool> ConvertAsync(
        string inputAssPath,
        string outputSupPath,
        int videoWidth,
        int videoHeight,
        CancellationToken cancellationToken = default)
        => ConvertAsync(inputAssPath, outputSupPath, new VideoGeometry(videoWidth, videoHeight), cancellationToken);

    /// <summary>
    ///     Converts an ASS subtitle file to SUP (PGS) format using libass rendering.
    /// </summary>
    /// <param name="inputAssPath">Path to the input ASS file.</param>
    /// <param name="outputSupPath">Path for the output SUP file.</param>
    /// <param name="video">The video's stored size and pixel shape, which decide the canvas.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if conversion succeeded.</returns>
    public async Task<bool> ConvertAsync(
        string inputAssPath,
        string outputSupPath,
        VideoGeometry video,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        try
        {
            var canvas = video.SupCanvas;
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Starting ASS to SUP conversion for {File} ({Width}x{Height})...", inputAssPath, canvas.Width, canvas.Height);
            }

            // Missing fonts and characters no requested font covers are drawn with the artifact's fallback fonts, as a
            // client's own libass draws them with its system fonts; only what no font in the library covers is blank.
            var artifact = _assProcessor is null
                ? null
                : await _assProcessor.GenerateSupArtifactAsync(inputAssPath, cancellationToken).ConfigureAwait(false);
            if (artifact is null || artifact.Fonts.Any(font => font.Data.Length == 0))
            {
                return false;
            }

            if (artifact.UncoveredCharacterCount > 0 && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] {Count} distinct characters in {File} are in no font of the library and render blank in the SUP.", artifact.UncoveredCharacterCount, inputAssPath);
            }

            var result = await AtomicCacheFile.WriteAsync(
                outputSupPath,
                async (partialPath, token) =>
                {
                    // Run the CPU-intensive rendering on a thread pool thread
                    var rendered = await Task.Run(
                        () => RenderAndEncode(artifact, inputAssPath, partialPath, canvas, token),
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

    /// <summary>Reads the events of a libass track into a render timeline.</summary>
    /// <param name="trackHandle">An ASS_Track returned by libass.</param>
    /// <returns>The timeline, with timing and text exactly as libass parsed them.</returns>
    internal static unsafe SupTimeline ReadTimeline(nint trackHandle)
    {
        var timeline = new SupTimeline();
        var track = (LibassNative.AssTrack*)trackHandle;
        var events = (LibassNative.AssEvent*)track->_events;
        for (var i = 0; events != null && i < track->_nEvents; i++)
        {
            var evt = events + i;
            timeline.AddEvent(evt->_start, evt->_duration, ReadCString(evt->_effect), ReadCString(evt->_text));
        }

        return timeline;
    }

    // Applies the canvas geometry and fonts. Only the prepared attachments are available, with no system font
    // provider. The fallback attachments' family is the default family, which libass's font selection tries both for
    // a family no attachment has and for a glyph the matched family lacks, before giving up on the glyph.
    private static void ConfigureRenderer(nint renderer, (int Width, int Height, double? PixelAspect) canvas, string? defaultFamily)
    {
        LibassNative.AssSetFrameSize(renderer, canvas.Width, canvas.Height);
        LibassNative.AssSetStorageSize(renderer, canvas.Width, canvas.Height);
        if (canvas.PixelAspect is { } pixelAspect)
        {
            LibassNative.AssSetPixelAspect(renderer, pixelAspect);
        }

        LibassNative.AssSetFonts(renderer, null, defaultFamily, 0, null, 0);
    }

    /// <summary>Loads a script into libass as UTF-8.</summary>
    /// <param name="library">The libass library handle.</param>
    /// <param name="assContent">The script.</param>
    /// <returns>The track handle, or zero when libass rejects the script.</returns>
    internal static unsafe nint ReadTrack(nint library, string assContent)
    {
        var assBytes = Encoding.UTF8.GetBytes(assContent);
        fixed (byte* data = assBytes)
        {
            return LibassNative.AssReadMemory(library, data, (nuint)assBytes.Length, null);
        }
    }

    private static unsafe ReadOnlySpan<byte> ReadCString(nint value)
        => value == nint.Zero ? default : MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)value);

    private unsafe bool RenderAndEncode(
        SubsetArtifact artifact,
        string inputAssPath,
        string outputSupPath,
        (int Width, int Height, double? PixelAspect) canvas,
        CancellationToken cancellationToken)
    {
        var (videoWidth, videoHeight, _) = canvas;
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

            renderer = LibassNative.AssRendererInit(library);
            if (renderer == nint.Zero)
            {
                _logger.LogError("[AssSubsetter] Failed to initialize libass renderer.");
                return false;
            }

            ConfigureRenderer(renderer, canvas, artifact.FallbackFamily);

            track = ReadTrack(library, artifact.AssContent);
            if (track == nint.Zero)
            {
                _logger.LogError("[AssSubsetter] Failed to load prepared ASS artifact.");
                return false;
            }

            var timeline = ReadTimeline(track);
            if (timeline.EventCount == 0)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("[AssSubsetter] No dialogue events found in {File}. Skipping conversion.", inputAssPath);
                }

                return false;
            }

            var timePoints = timeline.BuildTimePoints(Math.Clamp(Config.AssToSupFrameRate, 10, 60));
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[AssSubsetter] Processing {Count} time points for rendering...", timePoints.Count);
            }

            using var fileStream = new FileStream(outputSupPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            var composer = new SupFrameComposer();
            var encoder = new PgsFrameEncoder();
            ushort compositionNumber = 0;
            var visible = false;
            foreach (var timeMs in timePoints)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // libass compares each frame with its previous render, which is the previous time point here, so an
                // unchanged frame needs no display set whether or not anything is on screen.
                var imagePtr = LibassNative.AssRenderFrame(renderer, track, timeMs, out var changed);
                if (changed == 0)
                {
                    continue;
                }

                var bitmaps = composer.Compose(imagePtr, videoWidth, videoHeight);
                var pts90 = timeMs * 90; // Convert ms to 90kHz ticks
                if (bitmaps.IsEmpty)
                {
                    if (visible)
                    {
                        encoder.WriteClearSet(fileStream, pts90, videoWidth, videoHeight, compositionNumber++);
                        visible = false;
                    }

                    continue;
                }

                encoder.WriteDisplaySet(fileStream, pts90, videoWidth, videoHeight, bitmaps, compositionNumber++);
                visible = true;
            }

            // The last time point is the end of the last event, so this only guards against libass still drawing there.
            if (visible)
            {
                encoder.WriteClearSet(fileStream, timeline.EndMs * 90, videoWidth, videoHeight, compositionNumber);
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
}
