using System.Runtime.CompilerServices;

namespace Jellyfin.Plugin.AssSubsetter.Tests;

/// <summary>
/// The plugin refuses to rename, quarantine or restore fonts below a symbolic link, by design.
/// macOS gives processes TMPDIR=/var/folders/..., and /var links to /private/var, so every test that builds
/// a font library under <see cref="Path.GetTempPath"/> would hit that guard instead of the behaviour it tests.
/// Before any test runs, point TMPDIR at the same directory with its links resolved.
/// </summary>
internal static class TestTemporaryRoot
{
    [ModuleInitializer]
    internal static void UseResolvedTemporaryRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var resolved = ResolveLinks(temporary);
        if (!string.Equals(resolved, temporary, StringComparison.Ordinal))
        {
            Environment.SetEnvironmentVariable("TMPDIR", resolved + Path.DirectorySeparatorChar);
        }
    }

    internal static string ResolveLinks(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var resolved = Path.GetPathRoot(full)!;
        foreach (var part in full[resolved.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Join(resolved, part);
            if (new DirectoryInfo(resolved).ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                // The final target's own ancestors may be links too.
                resolved = ResolveLinks(target.FullName);
            }
        }

        return resolved;
    }
}
