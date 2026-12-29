using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class UnifiedSupFontTests
{
    private const string Ass = "[Script Info]\nScriptType: v4.00+\nPlayResX: 640\nPlayResY: 360\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\nStyle: Default,DejaVu Sans,32,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,1,0,2,10,10,10,1\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,Hello";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteArtifactPreservesOutput(bool missing)
    {
        var output = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(output, "existing", TestContext.Current.CancellationToken);
            // A missing font no longer stops a SUP, which draws it with a fallback; a font whose bytes are lost still does.
            var artifact = missing ? new SubsetArtifact(Ass, [new SubsetFontAttachment("empty.ttf", "font/ttf", [])]) : null;
            var converter = new AssToSupConverter(() => new PluginConfiguration(), NullLogger<AssToSupConverter>.Instance, new PreparedProcessor(artifact));
            Assert.False(await converter.ConvertAsync("not-read.ass", output, new VideoGeometry(640, 360), TestContext.Current.CancellationToken));
            Assert.Equal("existing", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(output); }
    }

    [Fact]
    public async Task ProcessorValidatesMissingAndReadFontsBeforeSubsetting()
    {
        var input = Path.GetTempFileName();
        var font = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(input, Ass, TestContext.Current.CancellationToken);
            byte[] bytes = [1, 2, 3];
            await File.WriteAllBytesAsync(font, bytes, TestContext.Current.CancellationToken);
            foreach (var missing in new[] { true, false })
            {
                var released = false;
                await using var lease = missing ? null : new Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.FontFileLease(font, 0, () => { released = true; return ValueTask.CompletedTask; });
                var observer = new RecordingFontDependencyObserver((request, selection) =>
                {
                    Assert.Equal("DejaVu Sans", request.Descriptor.FontName);
                    Assert.Contains((uint)'H', request.Characters);
                    Assert.Equal(missing, selection is null);
                    throw new IOException("Dependency mismatch");
                });
                var processor = new AssProcessor((_, _, _) => Task.FromResult(lease),
                    () => "test", new AssDocumentParser(), NullLogger<AssProcessor>.Instance, observer);
                Assert.Null(await processor.GenerateSubsetArtifactAsync(input, TestContext.Current.CancellationToken));
                Assert.Single(observer.Requests);
                Assert.Equal(missing ? [] : [Convert.ToHexString(SHA256.HashData(bytes))], observer.Files.Select(file => file.ContentHash));
                Assert.Equal(!missing, released);
            }
        }
        finally
        {
            File.Delete(input);
            File.Delete(font);
        }
    }

    [Fact]
    public async Task NativeLinuxMksPreservesFontPayloads()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("ASS_SUBSETTER_NATIVE_SUP_TEST") != "1")
        {
            Assert.Skip("Opt in with ASS_SUBSETTER_NATIVE_SUP_TEST=1 on Linux with ffmpeg and mkvextract installed.");
        }

        var directory = Path.Join(Path.GetTempPath(), "native-mks-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var font = await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable("ASS_SUBSETTER_TEST_FONT")!, TestContext.Current.CancellationToken);
            var artifact = new SubsetArtifact(Ass,
                [new SubsetFontAttachment("same.ttf", "font/ttf", font), new SubsetFontAttachment("same.ttf", "font/ttf", [1, 2, 3, 4])]);
            var output = Path.Join(directory, "subtitle.mks");
            var muxer = new MksMuxer(NullLogger<MksMuxer>.Instance, () => "/usr/lib/jellyfin-ffmpeg/ffmpeg");
            Assert.True(await muxer.MuxAsync(artifact, output, TestContext.Current.CancellationToken));
            var start = new System.Diagnostics.ProcessStartInfo("mkvextract") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { output, "attachments", "1:" + Path.Join(directory, "one.ttf"), "2:" + Path.Join(directory, "two.ttf") })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0, await stdout + await stderr);
            Assert.Equal(font, await File.ReadAllBytesAsync(Path.Join(directory, "one.ttf"), TestContext.Current.CancellationToken));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(Path.Join(directory, "two.ttf"), TestContext.Current.CancellationToken));
            Assert.Empty(Directory.GetDirectories(directory, ".mks-*"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task NativeLinuxRendersOnlySuppliedFont()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("ASS_SUBSETTER_NATIVE_SUP_TEST") != "1")
        {
            Assert.Skip("Opt in on Linux with ASS_SUBSETTER_NATIVE_SUP_TEST=1 and ASS_SUBSETTER_TEST_FONT pointing to DejaVuSans.ttf.");
        }

        var data = await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable("ASS_SUBSETTER_TEST_FONT")!, TestContext.Current.CancellationToken);
        var output = Path.Join(Path.GetTempPath(), Guid.NewGuid() + ".sup");
        try
        {
            var converter = new AssToSupConverter(() => new PluginConfiguration(), NullLogger<AssToSupConverter>.Instance,
                new PreparedProcessor(new SubsetArtifact(Ass, [new SubsetFontAttachment("font.ttf", "font/ttf", data)])));
            Assert.True(await converter.ConvertAsync("does-not-exist.ass", output, new VideoGeometry(640, 360), TestContext.Current.CancellationToken));
            Assert.Contains(await DecodeAsync(output), set => set.Objects.Count > 0);
            File.Delete(output);

            // The same font is installed on the system, which must not be used: without it in the artifact the text is blank.
            var empty = new AssToSupConverter(() => new PluginConfiguration(), NullLogger<AssToSupConverter>.Instance,
                new PreparedProcessor(new SubsetArtifact(Ass, [])));
            Assert.True(await empty.ConvertAsync("does-not-exist.ass", output, new VideoGeometry(640, 360), TestContext.Current.CancellationToken));
            Assert.DoesNotContain(await DecodeAsync(output), set => set.Objects.Count > 0);

            var input = output + ".ass";
            try
            {
                await File.WriteAllTextAsync(input, Ass, TestContext.Current.CancellationToken);
                var released = false;
                var observer = new RecordingFontDependencyObserver((_, selection) => Assert.NotNull(selection));
                var processor = new AssProcessor((_, _, _) => Task.FromResult<Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.FontFileLease?>(
                        new(Environment.GetEnvironmentVariable("ASS_SUBSETTER_TEST_FONT")!, 0, () => { released = true; return ValueTask.CompletedTask; })),
                    () => "SUPINTEGRATION", new AssDocumentParser(), NullLogger<AssProcessor>.Instance, observer);
                var shared = new AssToSupConverter(() => new PluginConfiguration(), NullLogger<AssToSupConverter>.Instance, processor);
                Assert.True(await shared.ConvertAsync(input, output, new VideoGeometry(640, 360), TestContext.Current.CancellationToken));
                Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), Assert.Single(observer.Files).ContentHash);
                Assert.Single(observer.Requests);
                Assert.True(released);
                Assert.True(new FileInfo(output).Length > 0);
            }
            finally
            {
                File.Delete(input);
            }
        }
        finally { File.Delete(output); }
    }

    private static async Task<List<LibassSupRenderingTests.DecodedSet>> DecodeAsync(string sup)
        => LibassSupRenderingTests.Decode(await File.ReadAllBytesAsync(sup, TestContext.Current.CancellationToken));

    private sealed class PreparedProcessor(SubsetArtifact? artifact) : AssProcessor(
        (_, _, _) => Task.FromResult<Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.FontFileLease?>(null),
        () => "test", new AssDocumentParser(), NullLogger<AssProcessor>.Instance)
    {
        public override Task<SubsetArtifact?> GenerateSupArtifactAsync(string inputAssPath, CancellationToken cancellationToken = default)
            => Task.FromResult(artifact);
    }
}
