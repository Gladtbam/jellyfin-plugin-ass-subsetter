using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Opens the exact font Face and checks one Unicode mapping through FreeType when it is installed.</summary>
internal static class FreeTypeFontVerifier
{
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

    internal static unsafe FontVerificationStatus Verify(byte[] data, int faceIndex, InspectedFontFace inspected)
    {
        var native = _native.Value;
        if (native is null)
        {
            return FontVerificationStatus.Unknown;
        }

        if (data.Length == 0 || inspected.UnicodeMappings.Count == 0)
        {
            return FontVerificationStatus.Failed;
        }

        if (native.Init(out var library) != 0 || library == nint.Zero)
        {
            return FontVerificationStatus.Failed;
        }

        try
        {
            fixed (byte* pointer = data)
            {
                if (native.NewMemoryFace(library, pointer, data.LongLength, faceIndex, out var face) != 0 || face == nint.Zero)
                {
                    return FontVerificationStatus.Failed;
                }

                try
                {
                    foreach (var mapping in inspected.UnicodeMappings)
                    {
                        if (mapping.Value != 0)
                        {
                            // FT_Load_Glyph can terminate the host on some TTC fonts.
                            // Skia and HarfBuzz provide separate glyph-loading evidence.
                            return native.GetCharIndex(face, (nuint)mapping.Key) == mapping.Value
                                ? FontVerificationStatus.Passed
                                : FontVerificationStatus.Failed;
                        }
                    }

                    return FontVerificationStatus.Failed;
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
                ? ["libfreetype.dylib"]
                : ["/usr/lib/jellyfin-ffmpeg/lib/libfreetype.so.6", "libfreetype.so.6", "libfreetype.so"];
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
