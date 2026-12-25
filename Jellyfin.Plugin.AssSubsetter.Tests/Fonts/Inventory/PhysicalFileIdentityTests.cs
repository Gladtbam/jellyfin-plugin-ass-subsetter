using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class PhysicalFileIdentityTests
{
    [Theory]
    [InlineData("unix:00000000:0000002a:0000000000000005", "unix:00000000:0000002b:0000000000000005", true)]
    [InlineData("mac:01000012:0000000000000005", "mac:01000014:0000000000000005", true)]
    [InlineData("unix:00000000:0000002a:0000000000000005", "unix:00000000:0000002a:0000000000000006", false)]
    [InlineData("win:0000002a:0000000000000005", "win:0000002b:0000000000000005", false)]
    [InlineData("/fonts/a.ttf", "/fonts/a.ttf", true)]
    [InlineData("/fonts/a.ttf", "/other/a.ttf", false)]
    [InlineData("", "", false)]
    [InlineData(null, "mac:01000012:0000000000000005", false)]
    public void IsSameFile_ShouldOverlookOnlyTheUnixDeviceNumber(string? stored, string? current, bool expected)
        => Assert.Equal(expected, PhysicalFileIdentity.IsSameFile(stored, current));

    // The identity the same file would have after its file system was mounted under another device number.
    internal static string OnAnotherDevice(string identity)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows identifies a volume by its serial number, which a remount keeps.");
        var parts = identity.Split(':');
        parts[^2] = parts[^2] == "0000abcd" ? "0000abce" : "0000abcd";
        return string.Join(':', parts);
    }
}
