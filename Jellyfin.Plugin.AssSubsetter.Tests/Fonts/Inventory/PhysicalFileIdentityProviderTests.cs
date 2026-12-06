using System.Runtime.InteropServices;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class PhysicalFileIdentityProviderTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "FontIdentityTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void GetIdentity_ShouldMatchHardLinkedPaths()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Join(_root, "first.ttf");
        var second = Path.Join(_root, "second.ttf");
        File.WriteAllBytes(first, [1, 2, 3]);
        CreateHardLink(second, first);
        var provider = new PlatformPhysicalFileIdentityProvider();

        Assert.Equal(provider.GetIdentity(first), provider.GetIdentity(second));
    }

    [Fact]
    public void GetLinkCount_ShouldCountEveryHardLink()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Join(_root, "first.ttf");
        var second = Path.Join(_root, "second.ttf");
        File.WriteAllBytes(first, [1, 2, 3]);
        var provider = new PlatformPhysicalFileIdentityProvider();

        Assert.Equal(1u, provider.GetLinkCount(first));
        CreateHardLink(second, first);
        Assert.Equal(2u, provider.GetLinkCount(first));
        Assert.Equal(2u, provider.GetLinkCount(second));
        File.Delete(second);
        Assert.Equal(1u, provider.GetLinkCount(first));
        Assert.Null(provider.GetLinkCount(second));
    }

    [Fact]
    public void GetIdentity_ShouldUseNativeIdentityThatSurvivesRename()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Join(_root, "first.ttf");
        var second = Path.Join(_root, "second.ttf");
        var renamed = Path.Join(_root, "renamed.ttf");
        File.WriteAllBytes(first, [1, 2, 3]);
        File.WriteAllBytes(second, [1, 2, 3]);
        var provider = new PlatformPhysicalFileIdentityProvider();
        var identity = provider.GetIdentity(first);

        Assert.NotEqual(Path.GetFullPath(first), identity);
        Assert.NotEqual(identity, provider.GetIdentity(second));
        File.Move(first, renamed);
        Assert.Equal(identity, provider.GetIdentity(renamed));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    internal static void CreateHardLink(string newPath, string existingPath)
    {
        var result = OperatingSystem.IsWindows()
            ? CreateHardLinkWindows(newPath, existingPath, IntPtr.Zero) ? 0 : Marshal.GetLastPInvokeError()
            : LinkUnix(existingPath, newPath);
        Assert.Equal(0, result);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string newFileName, string existingFileName, IntPtr securityAttributes);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix([MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);
}
