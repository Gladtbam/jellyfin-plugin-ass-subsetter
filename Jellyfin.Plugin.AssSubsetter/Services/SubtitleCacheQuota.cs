using System;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Core;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Tracks committed subtitle cache bytes and serializes publication with eviction.</summary>
/// <param name="directory">The subtitle cache directory.</param>
/// <param name="logger">The cache diagnostics logger.</param>
/// <param name="timeProvider">The clock used to measure the interval between scans.</param>
internal sealed class SubtitleCacheQuota(string directory, ILogger logger, TimeProvider timeProvider)
{
    private static readonly TimeSpan _recheckInterval = TimeSpan.FromSeconds(30);
    private static readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly Lock _gate = new();
    private long? _lastScanTimestamp;
    private long _currentBytes;

    internal void EnsureCapacity(long newBytes, long limit)
    {
        lock (_gate)
        {
            MakeSpace(newBytes, limit, outputPath: null);
        }
    }

    // Takes no cancellation token: by the time an output is published it is complete, and dropping it would only make
    // the next request generate it again.
    internal void Publish(string temporaryPath, string outputPath, long limit)
    {
        lock (_gate)
        {
            long sizeChange = 0;
            try
            {
                sizeChange = MakeSpace(new FileInfo(temporaryPath).Length, limit, outputPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _lastScanTimestamp = null;
                logger.LogError(exception, "[AssSubsetter] Could not check the cache quota before publishing {Path}.", outputPath);
            }

            File.Move(temporaryPath, outputPath, overwrite: true);
            if (_lastScanTimestamp is not null)
            {
                _currentBytes += sizeChange;
            }
        }
    }

    private long MakeSpace(long newBytes, long limit, string? outputPath)
    {
        FileInfo[]? files = null;
        if (_lastScanTimestamp is not long timestamp || timeProvider.GetElapsedTime(timestamp) >= _recheckInterval || File.Exists(outputPath))
        {
            files = ScanDirectory();
        }

        var sizeChange = newBytes - GetReplacedBytes(files, outputPath);
        if (_currentBytes + sizeChange > limit)
        {
            // Refresh file sizes and access times before deleting entries.
            if (files is null)
            {
                files = ScanDirectory();
                sizeChange = newBytes - GetReplacedBytes(files, outputPath);
            }

            if (_currentBytes + sizeChange > limit)
            {
                Evict(files, sizeChange, limit, outputPath);
            }
        }

        return sizeChange;
    }

    private FileInfo[] ScanDirectory()
    {
        _lastScanTimestamp = null;
        var started = timeProvider.GetTimestamp();
        FileInfo[] files = [.. new DirectoryInfo(directory).EnumerateFiles().Where(IsManagedCacheFile)];
        _currentBytes = files.Sum(file => file.Length);
        _lastScanTimestamp = timeProvider.GetTimestamp();
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "[AssSubsetter] Scanned subtitle cache directory. Files: {Count}, bytes: {Bytes}, elapsed ms: {ElapsedMs}.",
                files.Length,
                _currentBytes,
                timeProvider.GetElapsedTime(started, _lastScanTimestamp.Value).TotalMilliseconds);
        }

        return files;
    }

    private void Evict(FileInfo[] files, long sizeChange, long limit, string? outputPath)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[AssSubsetter] Cache folder quota exceeded. CurrentBytes: {CurrentBytes}; LimitBytes: {LimitBytes}. Running LRU eviction.", _currentBytes, limit);
        }

        foreach (var file in files.OrderBy(file => file.LastAccessTimeUtc))
        {
            if (_currentBytes + sizeChange <= limit)
            {
                break;
            }

            if (string.Equals(outputPath, file.FullName, _pathComparison))
            {
                continue;
            }

            try
            {
                var fileSize = file.Length;
                file.Delete();
                _currentBytes -= fileSize;
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("[AssSubsetter] LRU evicted oldest cache file: {Name}.", file.Name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "[AssSubsetter] Failed to delete evicted cache file {Name}.", file.Name);
            }
        }
    }

    /// <summary>
    ///     Deletes the temporary files and MKS workspaces a crash, or an FFmpeg that outlived its cancellation, left in the
    ///     cache directory. The quota does not count them and nothing else removes them.
    /// </summary>
    /// <param name="directory">The subtitle cache directory.</param>
    /// <param name="olderThanUtc">
    ///     Only entries last written before this are removed. A generation keeps writing its temporary files, so an entry
    ///     an in-flight generation owns is always newer.
    /// </param>
    /// <param name="logger">The cache diagnostics logger.</param>
    /// <returns>The number of entries removed.</returns>
    internal static int RemoveStaleTemporaryFiles(string directory, DateTime olderThanUtc, ILogger logger)
    {
        FileSystemInfo[] entries;
        try
        {
            entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos().Where(entry => IsTemporary(entry) && entry.LastWriteTimeUtc < olderThanUtc)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "[AssSubsetter] Could not look for abandoned temporary files in {Directory}.", directory);
            return 0;
        }

        var removed = 0;
        foreach (var entry in entries)
        {
            try
            {
                if (entry is DirectoryInfo workspace)
                {
                    workspace.Delete(recursive: true);
                }
                else
                {
                    entry.Delete();
                }

                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "[AssSubsetter] Could not remove abandoned temporary cache entry {Name}.", entry.Name);
            }
        }

        if (removed > 0 && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("[AssSubsetter] Removed {Count} abandoned temporary cache entries.", removed);
        }

        return removed;
    }

    private static long GetReplacedBytes(FileInfo[]? files, string? outputPath)
        => outputPath is null ? 0 : files?.FirstOrDefault(file => string.Equals(outputPath, file.FullName, _pathComparison))?.Length ?? 0;

    private static bool IsManagedCacheFile(FileInfo file) => HasCacheExtension(file.Name) && !IsPartialFile(file.Name);

    // MksMuxer stages its inputs in ".mks-*" directories; every cache writer names its temporary output "*.partial.<ext>".
    private static bool IsTemporary(FileSystemInfo entry) => entry is DirectoryInfo
        ? entry.Name.StartsWith(".mks-", StringComparison.Ordinal)
        : HasCacheExtension(entry.Name) && IsPartialFile(entry.Name);

    private static bool HasCacheExtension(ReadOnlySpan<char> name)
    {
        var extension = Path.GetExtension(name);
        return extension.Equals(".ass", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sup", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mks", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPartialFile(ReadOnlySpan<char> name) => Path.GetFileNameWithoutExtension(name).EndsWith(".partial", StringComparison.OrdinalIgnoreCase);
}
