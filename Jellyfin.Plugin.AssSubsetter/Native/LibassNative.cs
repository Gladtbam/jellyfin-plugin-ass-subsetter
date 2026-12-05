using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>
///     P/Invoke bindings for libass (the ASS/SSA subtitle rendering library).
///     Automatically resolves the libass shared library from jellyfin-ffmpeg's directory.
/// </summary>
internal static partial class LibassNative
{
    private const string LibassLibrary = "libass";
    private static readonly Lock _resolverLock = new();
    private static bool _resolverRegistered;

    /// <summary>
    ///     Log callback delegate for libass messages.
    /// </summary>
    /// <param name="level">Log level (0=FATAL .. 7=DEBUG).</param>
    /// <param name="fmt">Format string (printf-style).</param>
    /// <param name="va">va_list pointer (not easily consumed in managed code).</param>
    /// <param name="userData">User data pointer.</param>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void AssLogCallback(int level, nint fmt, nint va, nint userData);

    /// <summary>
    ///     Initializes the libass library.
    /// </summary>
    /// <returns>ASS_Library handle, or <see cref="IntPtr.Zero" /> on failure.</returns>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_library_init")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nint AssLibraryInit();

    /// <summary>
    ///     Gets the loaded libass version.
    /// </summary>
    /// <returns>The version encoded like <c>LIBASS_VERSION</c>, for example <c>0x01703000</c>.</returns>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_library_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int AssLibraryVersion();

    /// <summary>
    ///     Destroys a libass library instance.
    /// </summary>
    /// <param name="library">ASS_Library handle to destroy.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_library_done")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssLibraryDone(nint library);

    /// <summary>
    ///     Initializes a renderer for the given library.
    /// </summary>
    /// <param name="library">ASS_Library handle.</param>
    /// <returns>ASS_Renderer handle, or <see cref="IntPtr.Zero" /> on failure.</returns>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_renderer_init")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nint AssRendererInit(nint library);

    /// <summary>
    ///     Destroys a renderer instance.
    /// </summary>
    /// <param name="renderer">ASS_Renderer handle to destroy.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_renderer_done")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssRendererDone(nint renderer);

    /// <summary>
    ///     Sets the frame (canvas) size for the renderer.
    /// </summary>
    /// <param name="renderer">ASS_Renderer handle.</param>
    /// <param name="w">Frame width in pixels.</param>
    /// <param name="h">Frame height in pixels.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_set_frame_size")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssSetFrameSize(nint renderer, int w, int h);

    /// <summary>
    ///     Sets the storage (source) video size for the renderer.
    /// </summary>
    /// <param name="renderer">ASS_Renderer handle.</param>
    /// <param name="w">Storage width in pixels.</param>
    /// <param name="h">Storage height in pixels.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_set_storage_size")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssSetStorageSize(nint renderer, int w, int h);

    /// <summary>
    ///     Sets the pixel aspect ratio correction: how much wider than square the video's pixels are, which libass
    ///     applies to glyphs and drawings unless the script sets LayoutResX/LayoutResY.
    /// </summary>
    /// <param name="renderer">ASS_Renderer handle.</param>
    /// <param name="par">Pixel aspect ratio, or 0 to derive it from the frame and storage sizes.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_set_pixel_aspect")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssSetPixelAspect(nint renderer, double par);

    /// <summary>
    ///     Sets font settings for the renderer.
    /// </summary>
    /// <param name="renderer">ASS_Renderer handle.</param>
    /// <param name="defaultFont">Default font path, or null.</param>
    /// <param name="defaultFamily">Default font family name, or null.</param>
    /// <param name="dfp">Default font provider (1 = autodetect).</param>
    /// <param name="config">Fontconfig config path, or null.</param>
    /// <param name="update">Whether to update fontconfig cache (1 = yes).</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_set_fonts", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssSetFonts(
        IntPtr renderer,
        string? defaultFont,
        string? defaultFamily,
        int dfp,
        string? config,
        int update);

    /// <summary>
    ///     Sets the fonts directory for the library.
    /// </summary>
    /// <param name="library">ASS_Library handle.</param>
    /// <param name="fontsDir">Path to directory containing font files.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_set_fonts_dir", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssSetFontsDir(
        IntPtr library,
        string fontsDir);

    /// <summary>Registers a font attachment supplied in memory.</summary>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_add_font", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial void AssAddFont(IntPtr library, string name, byte* data, int dataSize);

    /// <summary>Reads an ASS subtitle script from memory.</summary>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_read_memory", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial IntPtr AssReadMemory(IntPtr library, byte* data, nuint dataSize, string? codepage);

    /// <summary>
    ///     Reads a subtitle file and creates an ASS_Track.
    /// </summary>
    /// <param name="library">ASS_Library handle.</param>
    /// <param name="fname">Path to the ASS/SSA subtitle file.</param>
    /// <param name="codepage">Character encoding, or null for auto-detection.</param>
    /// <returns>ASS_Track handle, or <see cref="IntPtr.Zero" /> on failure.</returns>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_read_file", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial IntPtr AssReadFile(
        IntPtr library,
        string fname,
        string? codepage);

    /// <summary>
    ///     Frees an ASS_Track.
    /// </summary>
    /// <param name="track">ASS_Track handle to free.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_free_track")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssFreeTrack(nint track);

    /// <summary>
    ///     Renders a frame at the given timestamp.
    /// </summary>
    /// <param name="renderer">ASS_Renderer handle.</param>
    /// <param name="track">ASS_Track handle.</param>
    /// <param name="now">Timestamp in milliseconds.</param>
    /// <param name="detectChange">Output: non-zero if the rendered image changed.</param>
    /// <returns>Pointer to the first ASS_Image in a linked list, or <see cref="IntPtr.Zero" />.</returns>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_render_frame")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial IntPtr AssRenderFrame(
        IntPtr renderer,
        IntPtr track,
        long now,
        out int detectChange);

    /// <summary>
    ///     Sets the logging callback for libass.
    /// </summary>
    /// <param name="library">ASS_Library handle.</param>
    /// <param name="callback">Log callback delegate, or null to disable logging.</param>
    /// <param name="userData">User data pointer passed to the callback.</param>
    [LibraryImport(LibassLibrary, EntryPoint = "ass_set_message_cb")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void AssSetMessageCb(
        IntPtr library,
        AssLogCallback? callback,
        IntPtr userData);

    /// <summary>
    ///     Registers a custom DLL import resolver to locate libass from the jellyfin-ffmpeg directory.
    ///     Should be called once during plugin initialization.
    /// </summary>
    /// <param name="logger">Logger for diagnostic messages.</param>
    internal static void RegisterResolver(ILogger? logger = null)
    {
        lock (_resolverLock)
        {
            if (_resolverRegistered)
            {
                return;
            }

            NativeLibrary.SetDllImportResolver(
                typeof(LibassNative).Assembly,
                (name, assembly, searchPath) =>
                {
                    if (!string.Equals(name, LibassLibrary, StringComparison.Ordinal))
                    {
                        return nint.Zero;
                    }

                    // Strategy 1: Derive from ffmpeg path
                    var ffmpegPath = FfmpegLocator.FindPath();
                    if (!string.IsNullOrEmpty(ffmpegPath))
                    {
                        var ffmpegDir = Path.GetDirectoryName(ffmpegPath) ?? string.Empty;
                        var libassPath = Path.Join(ffmpegDir, "lib", GetPlatformLibName());
                        if (File.Exists(libassPath) && NativeLibrary.TryLoad(libassPath, out var handle1))
                        {
                            if (logger?.IsEnabled(LogLevel.Information) == true)
                            {
                                logger.LogInformation("[AssSubsetter] Loaded libass from ffmpeg directory: {Path}", libassPath);
                            }

                            return handle1;
                        }

                        libassPath = Path.Join(ffmpegDir, GetPlatformLibName());
                        if (File.Exists(libassPath) && NativeLibrary.TryLoad(libassPath, out var handle2))
                        {
                            if (logger?.IsEnabled(LogLevel.Information) == true)
                            {
                                logger.LogInformation("[AssSubsetter] Loaded libass from ffmpeg directory: {Path}", libassPath);
                            }

                            return handle2;
                        }
                    }

                    // Strategy 2: Well-known paths
                    string[] wellKnownPaths =
                    [
                        "/usr/lib/jellyfin-ffmpeg/lib/libass.so",
                        "/usr/lib/jellyfin-ffmpeg/lib/libass.so.9",
                        "/usr/lib/x86_64-linux-gnu/libass.so",
                        "/usr/lib/x86_64-linux-gnu/libass.so.9",
                        "/usr/lib/libass.so",
                        "/usr/lib/libass.so.9",

                        // Homebrew prefixes, which the macOS loader does not search by default.
                        "/opt/homebrew/lib/libass.dylib",
                        "/usr/local/lib/libass.dylib"
                    ];

                    foreach (var path in wellKnownPaths)
                    {
                        if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle3))
                        {
                            if (logger?.IsEnabled(LogLevel.Information) == true)
                            {
                                logger.LogInformation("[AssSubsetter] Loaded libass from well-known path: {Path}", path);
                            }

                            return handle3;
                        }
                    }

                    // Strategy 3: System default search
                    if (NativeLibrary.TryLoad(GetPlatformLibName(), out var handle4))
                    {
                        logger?.LogInformation("[AssSubsetter] Loaded libass via system default search.");
                        return handle4;
                    }

                    logger?.LogWarning("[AssSubsetter] Failed to locate libass shared library. ASS to SUP conversion will not be available.");
                    return nint.Zero;
                });

            _resolverRegistered = true;
        }
    }

    private static string GetPlatformLibName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "libass.dll";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "libass.dylib";
        }

        return "libass.so";
    }

    /// <summary>
    ///     The leading fields of the public ASS_Track structure from ass_types.h, up to the event array.
    ///     libass allocates the track and may append fields in ABI-compatible releases, so only read it through a
    ///     pointer the library returned, never allocate or copy it by value.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct AssTrack
    {
        /// <summary>Number of styles in use.</summary>
        public int _nStyles;

        /// <summary>Number of styles allocated.</summary>
        public int _maxStyles;

        /// <summary>Number of events in use.</summary>
        public int _nEvents;

        /// <summary>Number of events allocated.</summary>
        public int _maxEvents;

        /// <summary>Pointer to the ASS_Style array.</summary>
        public nint _styles;

        /// <summary>Pointer to the ASS_Event array, <see cref="_nEvents"/> of them in use.</summary>
        public nint _events;
    }

    /// <summary>
    ///     The public ASS_Event structure from ass_types.h, one per Dialogue line, with times already parsed by libass.
    ///     Unlike ASS_Track it has no room for new fields: callers index the event array by its size, so the layout is
    ///     part of the ABI. Every field is declared, and the pointer-sized fields give the C padding on 32-bit and
    ///     64-bit targets alike (80 bytes with Effect at 56 and Text at 64 on 64-bit).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct AssEvent
    {
        /// <summary>Start time in milliseconds.</summary>
        public long _start;

        /// <summary>Duration in milliseconds.</summary>
        public long _duration;

        /// <summary>Order the line was read in.</summary>
        public int _readOrder;

        /// <summary>Layer number.</summary>
        public int _layer;

        /// <summary>Index into the track's style array.</summary>
        public int _style;

        /// <summary>UTF-8 Name column.</summary>
        public nint _name;

        /// <summary>Left margin override.</summary>
        public int _marginL;

        /// <summary>Right margin override.</summary>
        public int _marginR;

        /// <summary>Vertical margin override.</summary>
        public int _marginV;

        /// <summary>UTF-8 Effect column, such as <c>Banner;10</c>.</summary>
        public nint _effect;

        /// <summary>UTF-8 Text column with its override tags.</summary>
        public nint _text;

        /// <summary>libass-private render state.</summary>
        public nint _renderPriv;
    }

    /// <summary>
    ///     ASS_Image structure returned by ass_render_frame.
    ///     Each element represents a rendered bitmap layer (character/outline/shadow).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct AssImage
    {
        /// <summary>Bitmap width.</summary>
        public int _w;

        /// <summary>Bitmap height.</summary>
        public int _h;

        /// <summary>Bitmap stride (bytes per row).</summary>
        public int _stride;

        /// <summary>Pointer to 1-byte-per-pixel alpha buffer.</summary>
        public nint _bitmap;

        /// <summary>
        ///     Bitmap color and alpha, RGBA format.
        ///     Note: ASS alpha is inverted (0 = opaque, 255 = transparent).
        /// </summary>
        public uint _color;

        /// <summary>Destination X coordinate on the video frame.</summary>
        public int _dstX;

        /// <summary>Destination Y coordinate on the video frame.</summary>
        public int _dstY;

        /// <summary>Pointer to next ASS_Image in linked list, or IntPtr.Zero.</summary>
        public nint _next;

        /// <summary>Image type: 0=CHARACTER, 1=OUTLINE, 2=SHADOW.</summary>
        public int _type;
    }
}
