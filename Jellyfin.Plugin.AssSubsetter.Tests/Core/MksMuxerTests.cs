using System.Diagnostics;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class MksMuxerTests : IDisposable
{
    private readonly string _tempPath = Path.Join(Path.GetTempPath(), "MksMuxerTests_" + Guid.NewGuid().ToString("N"));

    public MksMuxerTests()
    {
        Directory.CreateDirectory(_tempPath);
    }

    [Fact]
    public void BuildArguments_ShouldCopyAssAndDescribeEveryAttachment()
    {
        var fonts = new[]
        {
            new SubsetFontAttachment("A B.ttf", "font/ttf", [1]),
            new SubsetFontAttachment("C.otf", "font/otf", [2])
        };

        var args = MksMuxer.BuildArguments(
            "C:\\work dir\\sub.ass",
            ["C:\\work dir\\A B.ttf", "C:\\work dir\\C.otf"],
            fonts,
            "C:\\cache dir\\out.partial.mks");

        Assert.Contains("-c:s", args);
        Assert.Contains("copy", args);
        Assert.Equal(2, args.Count(value => value == "-attach"));
        Assert.Contains("-metadata:s:t:0", args);
        Assert.Contains("filename=A B.ttf", args);
        Assert.Contains("mimetype=font/otf", args);
        Assert.Contains("-metadata:s:t:1", args);
        Assert.Contains("-f", args);
        Assert.Contains("matroska", args);
        Assert.DoesNotContain(args, value => value.Contains('"', StringComparison.Ordinal));
    }

    [Fact]
    public async Task MuxAsync_ShouldPromoteNonEmptyOutput_WhenRunnerSucceeds()
    {
        var output = Path.Join(_tempPath, "subtitle.mks");
        var artifact = CreateArtifact();
        var muxer = CreateMuxer(async (startInfo, token) =>
        {
            await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "mks-data", token);
            return 0;
        });

        var result = await muxer.MuxAsync(artifact, output, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Equal("mks-data", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task MuxAsync_ShouldNotPromoteOutput_WhenRunnerFails()
    {
        var output = Path.Join(_tempPath, "subtitle.mks");
        var muxer = CreateMuxer(async (startInfo, token) =>
        {
            await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "partial-data", token);
            return 1;
        });

        var result = await muxer.MuxAsync(CreateArtifact(), output, TestContext.Current.CancellationToken);

        Assert.False(result);
        Assert.False(File.Exists(output));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task MuxAsync_ShouldCleanUp_WhenCancelled()
    {
        var output = Path.Join(_tempPath, "subtitle.mks");
        await File.WriteAllTextAsync(output, "previous-cache", TestContext.Current.CancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var partialWritten = false;
        var muxer = CreateMuxer(async (startInfo, token) =>
        {
            // FFmpeg has already written part of the output and the workspace holds the inputs when the request is cancelled.
            await File.WriteAllTextAsync(startInfo.ArgumentList[^1], "partial-data", token);
            partialWritten = File.Exists(startInfo.ArgumentList[^1]) && Directory.EnumerateDirectories(_tempPath, ".mks-*").Any();
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
            return 0;
        });

        var result = await muxer.MuxAsync(CreateArtifact(), output, cancellation.Token);

        Assert.True(partialWritten);
        Assert.False(result);
        Assert.Equal("previous-cache", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
        AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData("SAME.ttf", "SAME.ttf")]
    [InlineData("Same.ttf", "same.ttf")]
    [InlineData("subtitle.ass", "attachment-0.font")]
    public async Task MuxAsync_ShouldPreserveEveryPayloadAndMetadata_WhenAttachmentNamesCollide(string firstName, string secondName)
    {
        var artifact = new SubsetArtifact("[Script Info]\nScriptType: v4.00+",
        [
            new SubsetFontAttachment(firstName, "font/ttf", [1, 2, 3]),
            new SubsetFontAttachment(secondName, "font/otf", [4, 5, 6])
        ]);
        var paths = new List<string>();
        var payloads = new List<byte[]>();
        string? assContent = null;
        string[] arguments = [];
        var muxer = CreateMuxer(async (startInfo, token) =>
        {
            arguments = [.. startInfo.ArgumentList];
            assContent = await File.ReadAllTextAsync(arguments[Array.IndexOf(arguments, "-i") + 1], token);
            for (var index = 0; index < arguments.Length; index++)
            {
                if (arguments[index] == "-attach")
                {
                    paths.Add(arguments[index + 1]);
                    payloads.Add(await File.ReadAllBytesAsync(arguments[index + 1], token));
                }
            }

            await File.WriteAllTextAsync(arguments[^1], "mks-data", token);
            return 0;
        });

        Assert.True(await muxer.MuxAsync(artifact, Path.Join(_tempPath, "subtitle.mks"), TestContext.Current.CancellationToken));
        Assert.Equal(artifact.AssContent, assContent);
        Assert.Equal(2, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(2, payloads.Count);
        for (var index = 0; index < artifact.Fonts.Count; index++)
        {
            Assert.Equal(artifact.Fonts[index].Data, payloads[index]);
            var metadataIndex = Array.IndexOf(arguments, $"-metadata:s:t:{index}");
            Assert.True(metadataIndex >= 0);
            Assert.Equal($"filename={artifact.Fonts[index].FileName}", arguments[metadataIndex + 1]);
            Assert.Equal($"-metadata:s:t:{index}", arguments[metadataIndex + 2]);
            Assert.Equal($"mimetype={artifact.Fonts[index].MimeType}", arguments[metadataIndex + 3]);
        }

        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task TerminateAsync_ReturnsOnlyOnceTheProcessHasExited()
    {
        // Kill only requests termination; on Windows the process holds its files until it has exited, so cleanup must wait.
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
            : new ProcessStartInfo("/bin/sleep", "60");
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        using var process = Process.Start(startInfo)!;

        var exited = await MksMuxer.TerminateAsync(process, TimeSpan.FromSeconds(10));

        Assert.True(exited);
        Assert.True(process.HasExited);
    }

    private static SubsetArtifact CreateArtifact()
    {
        return new SubsetArtifact(
            "[Script Info]\nScriptType: v4.00+",
            [new SubsetFontAttachment("TESTFONT.ttf", "font/ttf", [1, 2, 3])]);
    }

    private static MksMuxer CreateMuxer(Func<ProcessStartInfo, CancellationToken, Task<int>> runner)
    {
        return new MksMuxer(NullLogger<MksMuxer>.Instance, () => "ffmpeg", runner);
    }

    private void AssertNoTemporaryFiles()
    {
        Assert.Empty(Directory.EnumerateFiles(_tempPath, "*.partial.mks"));
        Assert.Empty(Directory.EnumerateDirectories(_tempPath, ".mks-*"));
    }

    public void Dispose()
    {
        Directory.Delete(_tempPath, true);
    }
}
