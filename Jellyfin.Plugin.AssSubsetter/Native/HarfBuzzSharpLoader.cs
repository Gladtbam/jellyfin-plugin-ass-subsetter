using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>Loads libHarfBuzzSharp on glibc so that the calls between its own functions stay inside it.</summary>
/// <remarks>
///     FreeType 2.14 and later, as jellyfin-ffmpeg and Debian build it, loads libharfbuzz.so.0 with RTLD_GLOBAL when a
///     FreeType library is initialized. libHarfBuzzSharp exports the same function names and binds the calls between its
///     own functions lazily, so each one it makes for the first time after that goes to the other HarfBuzz, which reads
///     libHarfBuzzSharp's objects with its own layout: hb_subset then jumps through a garbage pointer and takes the
///     whole Jellyfin process down. RTLD_DEEPBIND makes the library look its own symbols up first. A library that
///     Jellyfin itself loaded earlier keeps the flags it was loaded with.
/// </remarks>
internal static unsafe class HarfBuzzSharpLoader
{
    /// <summary>The name the plugin's HarfBuzz imports give libHarfBuzzSharp.</summary>
    internal const string LibraryName = "libHarfBuzzSharp";

    // <dlfcn.h> on glibc.
    private const int RtldNow = 0x2;
    private const int RtldNoLoad = 0x4;
    private const int RtldDeepBind = 0x8;

    private static readonly Lock _lock = new();
    private static bool _attempted;
    private static nint _handle;

    /// <summary>Loads libHarfBuzzSharp from where the runtime would find it, bound to its own symbols.</summary>
    /// <param name="assembly">The assembly whose import is being resolved.</param>
    /// <returns>The library handle, or zero to leave the search to the runtime.</returns>
    internal static nint Load(Assembly assembly)
    {
        if (!OperatingSystem.IsLinux())
        {
            // Windows DLLs and macOS two-level namespaces bind each import to the library that provides it.
            return nint.Zero;
        }

        lock (_lock)
        {
            if (!_attempted)
            {
                _handle = LoadDeepBound(assembly);
                _attempted = true;
            }

            return _handle;
        }
    }

    private static nint LoadDeepBound(Assembly assembly)
    {
        // libdl.so.2 exists on every glibc; elsewhere the runtime loads the library as it always did.
        if (!NativeLibrary.TryLoad("libdl.so.2", out var libdl) || !NativeLibrary.TryGetExport(libdl, "dlopen", out var export))
        {
            return nint.Zero;
        }

        var dlopen = (delegate* unmanaged<byte*, int, nint>)export;
        foreach (var path in SearchDirectories(assembly).Select(directory => Path.Join(directory, LibraryName + ".so")))
        {
            if (!File.Exists(path))
            {
                continue;
            }

            fixed (byte* name = Encoding.UTF8.GetBytes(path + '\0'))
            {
                // RTLD_NOLOAD hands back a copy that is already loaded instead of loading it again.
                var loaded = dlopen(name, RtldNow | RtldNoLoad);
                return loaded != nint.Zero ? loaded : dlopen(name, RtldNow | RtldDeepBind);
            }
        }

        return nint.Zero;
    }

    private static IEnumerable<string> SearchDirectories(Assembly assembly)
    {
        // The runtime looks in the application's native directories before the importing assembly's own directory.
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string directories)
        {
            foreach (var directory in directories.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                yield return directory;
            }
        }

        if (Path.GetDirectoryName(assembly.Location) is { Length: > 0 } own)
        {
            yield return own;
        }
    }
}
