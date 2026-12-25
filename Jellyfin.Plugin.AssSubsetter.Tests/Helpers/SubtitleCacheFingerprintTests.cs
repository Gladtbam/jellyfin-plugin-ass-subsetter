using System;
using System.IO;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Helpers;

public sealed class SubtitleCacheFingerprintTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly string _subtitlePath;

    public SubtitleCacheFingerprintTests()
    {
        _tempDirectory = Path.Join(Path.GetTempPath(), "SubtitleCacheFingerprintTests_" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDirectory);
        _subtitlePath = Path.Join(_tempDirectory, "subtitle.ass");
        File.WriteAllText(_subtitlePath, "first version");
    }

    [Fact]
    public void Create_ShouldReturnStableFileNameSafeFingerprint()
    {
        var first = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting);
        var second = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting);

        Assert.Equal(first, second);
        Assert.Matches("^[A-Za-z0-9_-]{16}$", first);
    }

    [Fact]
    public void Create_ShouldChangeWhenSourceMetadataChanges()
    {
        var first = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting);

        File.AppendAllText(_subtitlePath, " and a longer second version");
        var second = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Create_ShouldChangeWhenTheFileBehindALinkChanges()
    {
        var link = Path.Join(_tempDirectory, "link.ass");
        SymbolicLinks.CreateOrSkip(link, _subtitlePath, directory: false);
        var first = SubtitleCacheFingerprint.Create(link, SubtitleProcessingMode.Subsetting);

        File.AppendAllText(_subtitlePath, " and a longer second version");
        var edited = SubtitleCacheFingerprint.Create(link, SubtitleProcessingMode.Subsetting);
        File.Delete(_subtitlePath);
        var gone = SubtitleCacheFingerprint.Create(link, SubtitleProcessingMode.Subsetting);

        Assert.Equal(3, new[] { first, edited, gone }.Distinct().Count());
    }

    [Fact]
    public void SubtitleFileVersion_ShouldFollowARelativeLinkReachedThroughALinkedFolder()
    {
        // The library shows /tv, a link to /pool/tv, whose subtitle links to ../downloads: that is /pool/downloads.
        var show = Directory.CreateDirectory(Path.Join(_tempDirectory, "pool", "tv"));
        var target = Path.Join(Directory.CreateDirectory(Path.Join(_tempDirectory, "pool", "downloads")).FullName, "sub.ass");
        File.WriteAllText(target, "subtitle");
        SymbolicLinks.CreateOrSkip(Path.Join(show.FullName, "sub.ass"), Path.Join("..", "downloads", "sub.ass"), directory: false);
        var library = Path.Join(_tempDirectory, "tv");
        SymbolicLinks.CreateOrSkip(library, show.FullName, directory: true);

        Assert.Equal(SubtitleFileVersion.Read(target), SubtitleFileVersion.Read(Path.Join(library, "sub.ass")));
        File.Delete(target);
        Assert.Equal(new SubtitleFileVersion(-1, 0), SubtitleFileVersion.Read(Path.Join(library, "sub.ass")));
        Assert.Equal(new SubtitleFileVersion(-1, 0), SubtitleFileVersion.Read(Path.Join(library, "none.ass")));
    }

    [Fact]
    public void Create_ShouldChangeForSupRenderingParametersOnlyInSupMode()
    {
        var sup = SubtitleCacheFingerprint.Create(
            _subtitlePath,
            SubtitleProcessingMode.ConvertToSup,
            width: 1920,
            height: 1080,
            frameRate: 24);
        var differentWidth = SubtitleCacheFingerprint.Create(
            _subtitlePath,
            SubtitleProcessingMode.ConvertToSup,
            width: 1280,
            height: 1080,
            frameRate: 24);
        var differentFrameRate = SubtitleCacheFingerprint.Create(
            _subtitlePath,
            SubtitleProcessingMode.ConvertToSup,
            width: 1920,
            height: 1080,
            frameRate: 30);
        var assWithParameters = SubtitleCacheFingerprint.Create(
            _subtitlePath,
            SubtitleProcessingMode.Subsetting,
            width: 1280,
            height: 720,
            frameRate: 60);
        var assWithoutParameters = SubtitleCacheFingerprint.Create(
            _subtitlePath,
            SubtitleProcessingMode.Subsetting);

        Assert.NotEqual(sup, differentWidth);
        Assert.NotEqual(sup, differentFrameRate);
        Assert.Equal(assWithoutParameters, assWithParameters);
    }

    [Fact]
    public void Create_ShouldNameAnAspectCorrectedSupApartWithoutRenamingOtherEntries()
    {
        var square = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.ConvertToSup, 1440, 1080, 24, "fonts");
        var corrected = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.ConvertToSup, 1440, 1080, 24, "fonts", 1.3333);

        Assert.Equal(square, SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.ConvertToSup, 1440, 1080, 24, "fonts", null));
        Assert.NotEqual(square, corrected);
        Assert.NotEqual(corrected, SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.ConvertToSup, 1440, 1080, 24, "fonts", 1.35));
        Assert.Equal(
            SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting, fontDependencies: "fonts"),
            SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting, 1440, 1080, 24, "fonts", 1.3333));
    }

    [Fact]
    public void Create_ShouldNotReuseEntriesWrittenByTheOlderOutputVersion()
    {
        var current = SubtitleCacheFingerprint.Create(_subtitlePath, SubtitleProcessingMode.Subsetting, fontDependencies: "fonts");

        // The reconstruction matches the current version, so it also reproduces the names the previous version wrote.
        Assert.Equal(VersionedFingerprint("v6"), current);
        Assert.NotEqual(VersionedFingerprint("v5"), current);
    }

    private string VersionedFingerprint(string version)
    {
        var source = new FileInfo(_subtitlePath);
        var path = OperatingSystem.IsWindows() ? Path.GetFullPath(_subtitlePath).ToUpperInvariant() : Path.GetFullPath(_subtitlePath);
        var canonical = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{version}\0{path}\0{source.Length}\0{source.LastWriteTimeUtc.Ticks}\0{(int)SubtitleProcessingMode.Subsetting}\0\0fonts");
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return Convert.ToBase64String(hash, 0, 12).Replace('+', '-').Replace('/', '_');
    }

    public void Dispose()
    {
        Directory.Delete(_tempDirectory, recursive: true);
        GC.SuppressFinalize(this);
    }
}
