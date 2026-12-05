namespace Jellyfin.Plugin.AssSubsetter.Tests;

/// <summary>
/// The plugin treats paths as case-sensitive everywhere but Windows. On another system whose volume ignores case,
/// such as macOS with its default APFS, a case-only rename finds its own file at the target path and is skipped as
/// target-occupied. Tests of case-only renames only apply where that assumption holds.
/// </summary>
internal static class CaseOnlyRenameSupport
{
    private static readonly Lazy<bool> _unsupported = new(VolumeIgnoresCaseOutsideWindows);

    internal static void SkipWhereUnsupported()
        => Assert.SkipWhen(_unsupported.Value, "Case-only renames are skipped as target-occupied on a volume that ignores case outside Windows, such as macOS APFS.");

    private static bool VolumeIgnoresCaseOutsideWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        var name = "case-probe-" + Guid.NewGuid().ToString("N");
        var path = Path.Join(Path.GetTempPath(), name);
        File.WriteAllBytes(path, []);
        try
        {
            return File.Exists(Path.Join(Path.GetTempPath(), name.ToUpperInvariant()));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
