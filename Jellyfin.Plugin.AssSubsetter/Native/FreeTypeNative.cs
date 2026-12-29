using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>Opens font Faces with FreeType when it is installed.</summary>
internal static class FreeTypeNative
{
    // FT_FACE_FLAG_TRICKY, in face_flags: the third FT_Long of FT_FaceRec.
    private const int TrickyFaceFlag = 1 << 13;
    private const int FaceFlagsField = 2;

    private static readonly Lazy<Bindings?> _native = new(LoadBindings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitDelegate(out nint library);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int NewMemoryFaceDelegate(nint library, byte* data, long size, long faceIndex, out nint face);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetCharIndexDelegate(nint face, nuint charCode);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DoneFaceDelegate(nint face);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DoneLibraryDelegate(nint library);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LibraryVersionDelegate(nint library, out int major, out int minor, out int patch);

    internal static bool IsAvailable => _native.Value is not null;

    /// <summary>Gets the loaded FreeType version, or <see langword="null"/> when FreeType or its version export is unavailable.</summary>
    internal static string? NativeVersion => _native.Value?.Version;

    /// <summary>Looks a character up in a Face.</summary>
    /// <param name="data">The font file.</param>
    /// <param name="faceIndex">The Face index.</param>
    /// <param name="character">The Unicode character.</param>
    /// <returns>Its glyph, zero when the Face has none, or <see langword="null"/> when FreeType is unavailable or cannot open the Face.</returns>
    internal static uint? GlyphOf(byte[] data, int faceIndex, uint character)

        // FT_Load_Glyph can terminate the host on some TTC fonts.
        // Skia and HarfBuzz provide separate glyph-loading evidence.
        => WithFace<uint?>(data, faceIndex, (native, face) => native.GetCharIndex(face, character), null);

    /// <summary>
    ///     Whether FreeType treats a Face as tricky: it then runs the Face's hinting programs even when libass asks for
    ///     no hinting, because they assemble the glyphs.
    /// </summary>
    /// <param name="data">The font file.</param>
    /// <param name="faceIndex">The Face index.</param>
    /// <returns>Whether the Face is tricky; false when FreeType is unavailable or cannot open it.</returns>
    internal static unsafe bool IsTricky(ReadOnlySpan<byte> data, int faceIndex)

        // FT_Long is a C long: 32 bits on Windows, 64 elsewhere.
        => WithFace(data, faceIndex, static (_, face) => (((CLong*)face)[FaceFlagsField].Value & TrickyFaceFlag) != 0, false);

    private static unsafe T WithFace<T>(ReadOnlySpan<byte> data, int faceIndex, Func<Bindings, nint, T> read, T unopened)
    {
        var native = _native.Value;
        if (native is null || data.Length == 0 || native.Init(out var library) != 0 || library == nint.Zero)
        {
            return unopened;
        }

        try
        {
            fixed (byte* pointer = data)
            {
                if (native.NewMemoryFace(library, pointer, data.Length, faceIndex, out var face) != 0 || face == nint.Zero)
                {
                    return unopened;
                }

                try
                {
                    return read(native, face);
                }
                finally
                {
                    native.DoneFace(face);
                }
            }
        }
        finally
        {
            native.DoneLibrary(library);
        }
    }

    private static Bindings? LoadBindings()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["freetype.dll", "freetype6.dll", "libfreetype-6.dll"]
            : OperatingSystem.IsMacOS()
                ? ["libfreetype.dylib", "/opt/homebrew/lib/libfreetype.dylib", "/usr/local/lib/libfreetype.dylib"]

                // The system copy, which fontconfig has already loaded for Skia. jellyfin-ffmpeg's FreeType 2.14 puts its
                // own HarfBuzz into the process's global symbol scope when initialized, and its calls into FreeType then
                // land in that system copy.
                : ["libfreetype.so.6", "libfreetype.so"];
        foreach (var candidate in candidates)
        {
            if (!NativeLibrary.TryLoad(candidate, out var handle))
            {
                continue;
            }

            if (NativeLibrary.TryGetExport(handle, "FT_Init_FreeType", out var init)
                && NativeLibrary.TryGetExport(handle, "FT_New_Memory_Face", out var newFace)
                && NativeLibrary.TryGetExport(handle, "FT_Get_Char_Index", out var getCharIndex)
                && NativeLibrary.TryGetExport(handle, "FT_Done_Face", out var doneFace)
                && NativeLibrary.TryGetExport(handle, "FT_Done_FreeType", out var doneLibrary))
            {
                var initLibrary = Marshal.GetDelegateForFunctionPointer<InitDelegate>(init);
                var doneLibraryDelegate = Marshal.GetDelegateForFunctionPointer<DoneLibraryDelegate>(doneLibrary);
                var version = NativeLibrary.TryGetExport(handle, "FT_Library_Version", out var libraryVersion)
                    ? ReadVersion(initLibrary, Marshal.GetDelegateForFunctionPointer<LibraryVersionDelegate>(libraryVersion), doneLibraryDelegate)
                    : null;
                return new Bindings(
                    initLibrary,
                    Marshal.GetDelegateForFunctionPointer<NewMemoryFaceDelegate>(newFace),
                    Marshal.GetDelegateForFunctionPointer<GetCharIndexDelegate>(getCharIndex),
                    Marshal.GetDelegateForFunctionPointer<DoneFaceDelegate>(doneFace),
                    doneLibraryDelegate,
                    version);
            }

            NativeLibrary.Free(handle);
        }

        return null;
    }

    private static string? ReadVersion(InitDelegate init, LibraryVersionDelegate libraryVersion, DoneLibraryDelegate done)
    {
        if (init(out var library) != 0 || library == nint.Zero)
        {
            return null;
        }

        try
        {
            libraryVersion(library, out var major, out var minor, out var patch);
            return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}");
        }
        finally
        {
            done(library);
        }
    }

    private sealed record Bindings(
        InitDelegate Init,
        NewMemoryFaceDelegate NewMemoryFace,
        GetCharIndexDelegate GetCharIndex,
        DoneFaceDelegate DoneFace,
        DoneLibraryDelegate DoneLibrary,
        string? Version);
}
