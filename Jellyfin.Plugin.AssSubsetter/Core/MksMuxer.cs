using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Packages rewritten ASS content and subset fonts into a Matroska subtitle container.
/// </summary>
public class MksMuxer
{
    private const int MaximumLoggedStderrLength = 8192;

    // Killing FFmpeg only requests its termination. Until it has exited it still holds the workspace and the partial
    // output open, and on Windows deleting them then fails, so cleanup waits this long for the exit.
    private static readonly TimeSpan _exitAfterKillTimeout = TimeSpan.FromSeconds(10);
    private readonly Func<string?> _ffmpegPathFactory;
    private readonly ILogger<MksMuxer> _logger;
    private readonly Func<ProcessStartInfo, CancellationToken, Task<int>> _processRunner;

    /// <summary>
    ///     Initializes a new instance of the <see cref="MksMuxer" /> class.
    /// </summary>
    /// <param name="logger">Logger instance.</param>
    /// <param name="ffmpegPathFactory">Optional FFmpeg locator override for tests.</param>
    /// <param name="processRunner">Optional process runner override for tests.</param>
    public MksMuxer(
        ILogger<MksMuxer> logger,
        Func<string?>? ffmpegPathFactory = null,
        Func<ProcessStartInfo, CancellationToken, Task<int>>? processRunner = null)
    {
        _logger = logger;
        _ffmpegPathFactory = ffmpegPathFactory ?? FfmpegLocator.FindPath;
        _processRunner = processRunner ?? RunProcessAsync;
    }

    /// <summary>
    ///     Packages an ASS subset artifact into an MKS file.
    /// </summary>
    /// <param name="artifact">Rewritten ASS and font attachments.</param>
    /// <param name="outputPath">Final cache output path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true" /> when a non-empty MKS was atomically promoted.</returns>
    public virtual async Task<bool> MuxAsync(SubsetArtifact artifact, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);

        var ffmpegPath = _ffmpegPathFactory();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            _logger.LogWarning("[AssSubsetter] Jellyfin FFmpeg could not be located; MKS generation is unavailable.");
            return false;
        }

        var fullOutputPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(fullOutputPath) ?? throw new InvalidOperationException("MKS output path has no parent directory.");
        Directory.CreateDirectory(outputDirectory);

        var operationId = Guid.NewGuid().ToString("N");
        var workspacePath = Path.Join(outputDirectory, $".mks-{operationId}");
        var partialPath = Path.Join(outputDirectory, $"{Path.GetFileName(fullOutputPath)}.{operationId}.partial.mks");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(workspacePath);

            var assPath = Path.Join(workspacePath, "subtitle.ass");
            await File.WriteAllTextAsync(assPath, artifact.AssContent, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

            var fontPaths = new List<string>(artifact.Fonts.Count);
            foreach (var font in artifact.Fonts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var safeName = Path.GetFileName(font.FileName);
                if (!string.Equals(safeName, font.FileName, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(safeName))
                {
                    _logger.LogWarning("[AssSubsetter] Rejected unsafe MKS attachment name: {FileName}", font.FileName);
                    return false;
                }

                // Attachment metadata is independent of its private workspace path.
                // An ordinal also protects against duplicate names and subtitle.ass collisions.
                var fontPath = Path.Join(workspacePath, $"attachment-{fontPaths.Count}.font");
                await File.WriteAllBytesAsync(fontPath, font.Data, cancellationToken).ConfigureAwait(false);
                fontPaths.Add(fontPath);
            }

            var arguments = BuildArguments(assPath, fontPaths, artifact.Fonts, partialPath);
            var startInfo = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = false,
                CreateNoWindow = true
            };

            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            var exitCode = await _processRunner(startInfo, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                _logger.LogWarning("[AssSubsetter] FFmpeg MKS muxing exited with code {ExitCode}.", exitCode);
                return false;
            }

            if (!File.Exists(partialPath) || new FileInfo(partialPath).Length == 0)
            {
                _logger.LogWarning("[AssSubsetter] FFmpeg did not produce a non-empty MKS output.");
                return false;
            }

            File.Move(partialPath, fullOutputPath, true);
            return true;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[AssSubsetter] MKS generation was cancelled.");
            return false;
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] IO error while generating MKS.");
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Permission error while generating MKS.");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Unexpected error while generating MKS.");
            return false;
        }
        finally
        {
            TryDeleteFile(partialPath);
            TryDeleteDirectory(workspacePath);
        }
    }

    /// <summary>
    ///     Builds the FFmpeg argument vector for MKS muxing.
    /// </summary>
    /// <param name="assPath">Temporary ASS input path.</param>
    /// <param name="fontPaths">Temporary font input paths.</param>
    /// <param name="fonts">Font attachment metadata.</param>
    /// <param name="outputPath">Temporary Matroska output path.</param>
    /// <returns>Ordered FFmpeg arguments.</returns>
    internal static IReadOnlyList<string> BuildArguments(
        string assPath,
        IReadOnlyList<string> fontPaths,
        IReadOnlyList<SubsetFontAttachment> fonts,
        string outputPath)
    {
        if (fontPaths.Count != fonts.Count)
        {
            throw new ArgumentException("Font paths and metadata counts must match.", nameof(fontPaths));
        }

        var arguments = new List<string>
        {
            "-nostdin",
            "-y",
            "-i",
            assPath,
            "-map",
            "0:s:0",
            "-c:s",
            "copy"
        };

        for (var index = 0; index < fonts.Count; index++)
        {
            arguments.Add("-attach");
            arguments.Add(fontPaths[index]);
            arguments.Add($"-metadata:s:t:{index}");
            arguments.Add($"filename={fonts[index].FileName}");
            arguments.Add($"-metadata:s:t:{index}");
            arguments.Add($"mimetype={fonts[index].MimeType}");
        }

        arguments.Add("-f");
        arguments.Add("matroska");
        arguments.Add(outputPath);
        return arguments;
    }

    private async Task<int> RunProcessAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start Jellyfin FFmpeg.");
        // The read ends when FFmpeg exits or is killed. Without a token of its own, a cancellation that arrives after a
        // successful exit cannot turn the finished MKS into a failure.
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!await TerminateAsync(process, _exitAfterKillTimeout).ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "[AssSubsetter] FFmpeg did not exit within {Timeout} after cancellation; its temporary MKS files are removed at the next server start.",
                    _exitAfterKillTimeout);
            }

            throw;
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0 && stderr.Length > 0)
        {
            var boundedStderr = stderr.Length <= MaximumLoggedStderrLength ? stderr : stderr[..MaximumLoggedStderrLength];
            _logger.LogWarning("[AssSubsetter] FFmpeg stderr: {Stderr}", boundedStderr);
        }

        return process.ExitCode;
    }

    /// <summary>Kills a process tree and waits, up to <paramref name="timeout" />, until it has exited.</summary>
    /// <param name="process">The process to stop.</param>
    /// <param name="timeout">How long to wait for the exit.</param>
    /// <returns><see langword="true" /> when the process has exited.</returns>
    internal static async Task<bool> TerminateAsync(Process process, TimeSpan timeout)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // It exited on its own meanwhile, or cannot be killed; either way only waiting can tell.
        }

        using var wait = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return process.HasExited;
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The cache quota does not count it, so say so; the next server start removes it.
            _logger.LogWarning(ex, "[AssSubsetter] Could not delete temporary MKS file {Path}.", path);
        }
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "[AssSubsetter] Could not delete temporary MKS workspace {Path}.", path);
        }
    }
}
