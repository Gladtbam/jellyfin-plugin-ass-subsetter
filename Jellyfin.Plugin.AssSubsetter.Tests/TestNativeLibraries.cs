using System.Runtime.CompilerServices;
using Jellyfin.Plugin.AssSubsetter.Native;

namespace Jellyfin.Plugin.AssSubsetter.Tests;

/// <summary>
/// The plugin registers its native library resolver before anything calls into HarfBuzz, and so must the tests.
/// Otherwise the first test that subsets a font loads libHarfBuzzSharp without protection, and on Linux with
/// FreeType 2.14 its calls end up in the system's HarfBuzz and take the test process down.
/// </summary>
internal static class TestNativeLibraries
{
    [ModuleInitializer]
    internal static void RegisterResolver() => NativeLibraryResolver.Register();
}
