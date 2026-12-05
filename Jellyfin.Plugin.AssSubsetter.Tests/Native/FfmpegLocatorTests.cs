using Jellyfin.Plugin.AssSubsetter.Native;
using MediaBrowser.Controller.MediaEncoding;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Native;

public class FfmpegLocatorTests
{
    [Fact]
    public void FindPath_ShouldPreferEnvironmentOption()
    {
        var result = FfmpegLocator.FindPath(
            "--ffmpeg=\"C:\\Jellyfin FFmpeg\\ffmpeg.exe\" --other=value",
            ["server", "--ffmpeg=C:\\command\\ffmpeg.exe"],
            path => path is "C:\\Jellyfin FFmpeg\\ffmpeg.exe" or "C:\\command\\ffmpeg.exe");

        Assert.Equal("C:\\Jellyfin FFmpeg\\ffmpeg.exe", result);
    }

    [Theory]
    [InlineData("--ffmpeg=/opt/jellyfin/ffmpeg", "/opt/jellyfin/ffmpeg")]
    [InlineData("--ffmpeg=\"C:\\Program Files\\Jellyfin\\ffmpeg.exe\"", "C:\\Program Files\\Jellyfin\\ffmpeg.exe")]
    public void FindPath_ShouldParseCommandLineArgument(string argument, string expected)
    {
        var result = FfmpegLocator.FindPath(null, ["server", argument], path => path == expected);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void FindPath_ShouldPreserveSpacesInSingleCommandLineArgument()
    {
        const string Expected = "C:\\Program Files\\Jellyfin\\ffmpeg.exe";

        var result = FfmpegLocator.FindPath(null, ["server", $"--ffmpeg={Expected}"], path => path == Expected);

        Assert.Equal(Expected, result);
    }

    [Fact]
    public void FindPath_ShouldUseWellKnownPathAsLastFallback()
    {
        var result = FfmpegLocator.FindPath(null, ["server"], path => path == "/usr/lib/jellyfin-ffmpeg/ffmpeg");

        Assert.Equal("/usr/lib/jellyfin-ffmpeg/ffmpeg", result);
    }

    [Fact]
    public void FindPath_ShouldReturnNull_WhenNoCandidateExists()
    {
        var result = FfmpegLocator.FindPath("--ffmpeg=/missing/ffmpeg", ["server"], _ => false);

        Assert.Null(result);
    }

    [Fact]
    public void ResolveJellyfinEncoderPath_ShouldUseAnExistingFilePath()
    {
        var encoder = Path.Join(Path.GetTempPath(), "custom-ffmpeg", "ffmpeg");

        var result = FfmpegLocator.ResolveJellyfinEncoderPath(encoder, null, path => path == encoder);

        Assert.Equal(encoder, result);
    }

    [Fact]
    public void ResolveJellyfinEncoderPath_ShouldResolveABareNameOnPath()
    {
        var first = Path.Join(Path.GetTempPath(), "first-bin");
        var second = Path.Join(Path.GetTempPath(), "second-bin");
        var expected = Path.Join(second, "ffmpeg");

        var result = FfmpegLocator.ResolveJellyfinEncoderPath("ffmpeg", $"{first}{Path.PathSeparator}{second}", path => path == expected);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/missing/ffmpeg")]
    [InlineData("ffmpeg")]
    public void ResolveJellyfinEncoderPath_ShouldReturnNull_WhenJellyfinHasNoUsableEncoder(string? encoder)
    {
        var result = FfmpegLocator.ResolveJellyfinEncoderPath(encoder, Path.GetTempPath(), _ => false);

        Assert.Null(result);
    }

    [Fact]
    public async Task StartupService_ShouldMakeJellyfinsEncoderTheFirstChoice()
    {
        var token = TestContext.Current.CancellationToken;
        var encoder = Path.Join(Path.GetTempPath(), "jellyfin-ffmpeg-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(encoder, string.Empty, token);
        var mediaEncoder = new Mock<IMediaEncoder>();
        mediaEncoder.SetupGet(value => value.EncoderPath).Returns(encoder);
        var service = new JellyfinFfmpegPathStartupService(mediaEncoder.Object);
        try
        {
            await service.StartAsync(token);

            Assert.Equal(encoder, FfmpegLocator.FindPath());
        }
        finally
        {
            await service.StopAsync(token);
            File.Delete(encoder);
        }

        Assert.NotEqual(encoder, FfmpegLocator.FindPath());
    }
}
