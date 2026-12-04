using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>
///     Locates the FFmpeg executable configured for the Jellyfin server process.
/// </summary>
internal static class FfmpegLocator
{
    private const string FfmpegOption = "--ffmpeg=";
    private const string WellKnownPath = "/usr/lib/jellyfin-ffmpeg/ffmpeg";
    private static Func<string?>? _jellyfinEncoderPath;

    /// <summary>
    ///     Sets where to read the FFmpeg path Jellyfin itself uses; it is tried before every other source.
    /// </summary>
    /// <param name="encoderPath">Reads Jellyfin's current encoder path, or <see langword="null" /> to stop using it.</param>
    internal static void UseJellyfinEncoderPath(Func<string?>? encoderPath) => Volatile.Write(ref _jellyfinEncoderPath, encoderPath);

    /// <summary>
    ///     Locates Jellyfin's FFmpeg executable using the current process environment.
    /// </summary>
    /// <returns>The executable path, or <see langword="null" /> when it cannot be found.</returns>
    internal static string? FindPath()
    {
        return ResolveJellyfinEncoderPath(
                Volatile.Read(ref _jellyfinEncoderPath)?.Invoke(),
                Environment.GetEnvironmentVariable("PATH"),
                File.Exists)
            ?? FindPath(
                Environment.GetEnvironmentVariable("JELLYFIN_FFMPEG_OPT"),
                Environment.GetCommandLineArgs(),
                File.Exists);
    }

    /// <summary>
    ///     Resolves the encoder path Jellyfin reports to an executable file.
    /// </summary>
    /// <param name="encoderPath">Jellyfin's encoder path: a file path, or a bare command name when Jellyfin runs FFmpeg from PATH.</param>
    /// <param name="searchPath">The PATH environment variable.</param>
    /// <param name="fileExists">File existence predicate.</param>
    /// <returns>The executable path, or <see langword="null" /> when Jellyfin has no usable encoder path.</returns>
    internal static string? ResolveJellyfinEncoderPath(string? encoderPath, string? searchPath, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(encoderPath))
        {
            return null;
        }

        if (!StringComparer.Ordinal.Equals(Path.GetFileName(encoderPath), encoderPath))
        {
            return fileExists(encoderPath) ? encoderPath : null;
        }

        // A bare name such as "ffmpeg" is resolved the way the OS resolves it for Jellyfin's own processes,
        // because libass is located relative to the executable's directory.
        string[] names = OperatingSystem.IsWindows() && !Path.HasExtension(encoderPath)
            ? [encoderPath, encoderPath + ".exe"]
            : [encoderPath];
        foreach (string directory in (searchPath ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (string name in names)
            {
                string candidate = Path.Join(directory, name);
                if (fileExists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     Locates Jellyfin's FFmpeg executable using explicit inputs.
    /// </summary>
    /// <param name="ffmpegOptions">The value of JELLYFIN_FFMPEG_OPT.</param>
    /// <param name="commandLineArgs">Server process command-line arguments.</param>
    /// <param name="fileExists">File existence predicate.</param>
    /// <returns>The executable path, or <see langword="null" /> when it cannot be found.</returns>
    internal static string? FindPath(
        string? ffmpegOptions,
        IReadOnlyList<string> commandLineArgs,
        Func<string, bool> fileExists)
    {
        string? candidate = ExtractOption(ffmpegOptions);
        if (candidate is not null && fileExists(candidate))
        {
            return candidate;
        }

        foreach (string argument in commandLineArgs)
        {
            candidate = ExtractCommandLineOption(argument);
            if (candidate is not null && fileExists(candidate))
            {
                return candidate;
            }
        }

        return fileExists(WellKnownPath) ? WellKnownPath : null;
    }

    private static string? ExtractOption(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        int optionIndex = value.IndexOf(FfmpegOption, StringComparison.OrdinalIgnoreCase);
        if (optionIndex < 0)
        {
            return null;
        }

        ReadOnlySpan<char> remainder = value.AsSpan(optionIndex + FfmpegOption.Length).TrimStart();
        if (remainder.IsEmpty)
        {
            return null;
        }

        if (remainder[0] == '"')
        {
            remainder = remainder[1..];
            int closingQuote = remainder.IndexOf('"');
            return closingQuote >= 0 ? remainder[..closingQuote].ToString() : null;
        }

        int separator = remainder.IndexOfAny(' ', '\t');
        return (separator >= 0 ? remainder[..separator] : remainder).ToString();
    }

    private static string? ExtractCommandLineOption(string argument)
    {
        if (!argument.StartsWith(FfmpegOption, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string path = argument[FfmpegOption.Length..].Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1];
        }

        return path.Length == 0 ? null : path;
    }
}
