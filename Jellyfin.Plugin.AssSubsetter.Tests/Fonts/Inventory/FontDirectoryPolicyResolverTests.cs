using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontDirectoryPolicyResolverTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "FontPolicyTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void GetPolicy_ShouldCombineResolvedCustomProtectedAndPreferredAncestors()
    {
        var custom = Path.Join(_root, "custom");
        var preferred = Path.Join(custom, "preferred");
        Directory.CreateDirectory(preferred);
        var resolver = new FontDirectoryPolicyResolver(custom, _root, preferred, includePlatformDefaults: false);

        var policy = resolver.GetPolicy(Path.Join(preferred, "example.otc"));

        Assert.True(policy.HasFlag(FontDirectoryPolicy.Custom));
        Assert.True(policy.HasFlag(FontDirectoryPolicy.Protected));
        Assert.True(policy.HasFlag(FontDirectoryPolicy.Preferred));
        Assert.True(FontDirectoryPolicyResolver.IsSupportedFont("example.otc"));
        Assert.True(FontDirectoryPolicyResolver.IsSupportedFont("Example.TTM"));
        Assert.True(FontDirectoryPolicyResolver.IsSupportedFont("example.dfont"));
        Assert.False(FontDirectoryPolicyResolver.IsSupportedFont("example.suit"));
    }

    [Fact]
    public void GetPolicy_ShouldKeepExistingDirectoryWithCommaAsOnePath()
    {
        var custom = Path.Join(_root, "custom");
        var protectedFonts = Path.Join(custom, "studio, archive");
        Directory.CreateDirectory(protectedFonts);
        var resolver = new FontDirectoryPolicyResolver(custom, protectedFonts, null, includePlatformDefaults: false);

        var policy = resolver.GetPolicy(Path.Join(protectedFonts, "example.ttf"));

        Assert.True(policy.HasFlag(FontDirectoryPolicy.Protected));
        Assert.Equal(2, resolver.ConfiguredRoots.Count);
    }

    [Fact]
    public void GetPolicy_ShouldStillSplitLegacyCommaSeparatedDirectories()
    {
        var first = Path.Join(_root, "first");
        var second = Path.Join(_root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var resolver = new FontDirectoryPolicyResolver($"{first},{second}", null, null, includePlatformDefaults: false);

        Assert.Equal(2, resolver.ConfiguredRoots.Count);
        Assert.True(resolver.GetPolicy(Path.Join(first, "a.ttf")).HasFlag(FontDirectoryPolicy.Custom));
        Assert.True(resolver.GetPolicy(Path.Join(second, "b.ttf")).HasFlag(FontDirectoryPolicy.Custom));
    }

    [Fact]
    public void GetPolicy_ShouldProtectWindowsPerUserFontDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The per-user font directory exists only on Windows.");
        }

        var userFonts = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "Windows",
            "Fonts");
        var resolver = new FontDirectoryPolicyResolver(userFonts, null, null);

        var policy = resolver.GetPolicy(Path.Join(userFonts, "user-font.ttf"));

        Assert.True(policy.HasFlag(FontDirectoryPolicy.Custom));
        Assert.True(policy.HasFlag(FontDirectoryPolicy.Protected));
    }

    [Fact]
    public void GetPolicy_ShouldKeepWindowsSystemFontDirectoryProtectedWhenItIsAlsoCustom()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Windows system font directory exists only on Windows.");
        }

        var systemFonts = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        var resolver = new FontDirectoryPolicyResolver(systemFonts, null, null);

        var policy = resolver.GetPolicy(Path.Join(systemFonts, "system-font.ttf"));

        Assert.True(policy.HasFlag(FontDirectoryPolicy.Custom));
        Assert.True(policy.HasFlag(FontDirectoryPolicy.Protected));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
