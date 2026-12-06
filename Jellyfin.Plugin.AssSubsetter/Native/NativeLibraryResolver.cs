using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>Resolves the native libraries the plugin's imports name: libass and libHarfBuzzSharp.</summary>
internal static class NativeLibraryResolver
{
    private static readonly Lock _lock = new();
    private static bool _registered;

    /// <summary>
    ///     Registers the plugin assembly's import resolver once. It must run before the first call into HarfBuzz, so
    ///     that <see cref="HarfBuzzSharpLoader"/> is the one that loads libHarfBuzzSharp.
    /// </summary>
    /// <param name="logger">Logger for diagnostic messages.</param>
    internal static void Register(ILogger? logger = null)
    {
        lock (_lock)
        {
            if (_registered)
            {
                return;
            }

            NativeLibrary.SetDllImportResolver(
                typeof(NativeLibraryResolver).Assembly,
                (name, assembly, _) => name switch
                {
                    LibassNative.LibassLibrary => LibassNative.Locate(logger),
                    HarfBuzzSharpLoader.LibraryName => HarfBuzzSharpLoader.Load(assembly),
                    _ => nint.Zero
                });
            _registered = true;
        }
    }
}
