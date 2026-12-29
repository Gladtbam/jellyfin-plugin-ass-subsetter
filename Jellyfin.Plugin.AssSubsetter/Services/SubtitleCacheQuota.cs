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

    // A subtitle nobody asked for yet takes the place only of entries that were not used for this long.
    private static readonly TimeSpan _idleAge = TimeSpan.FromDays(7);

    // The size of an output is known only once it is made, which takes minutes for a SUP. After one found no room, others
    // are taken to need as much for this long, so that a season added at once is not rendered only to be thrown away.
    private static readonly TimeSpan _refusalMemory = TimeSpan.FromHours(1);

    private static readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly Lock _gate = new();
    private long? _lastScanTimestamp;
    private long _currentBytes;
    private (long Bytes, long Timestamp)? _refused;

    /// <summary>Makes room for an output before it is generated.</summary>
    /// <param name="newBytes">The estimated size of the output.</param>
    /// <param name="limit">The cache limit in bytes.</param>
    /// <param name="wanted">
    ///     Whether someone is watching or about to watch the video. The output then replaces the entries used longest ago;
    ///     any other output replaces only idle entries, and nothing is deleted for it until its size is known.
    /// </param>
    /// <returns>Whether the output may be generated; always <see langword="true" /> for a wanted one.</returns>
    internal bool EnsureCapacity(long newBytes, long limit, bool wanted)
    {
        lock (_gate)
        {
            if (wanted)
            {
                MakeSpace(newBytes, limit, outputPath: null, wanted);
                return true;
            }

            if (_refused is { } refused && timeProvider.GetElapsedTime(refused.Timestamp) < _refusalMemory)
            {
                newBytes = Math.Max(newBytes, refused.Bytes);
            }

            var files = RefreshIfDue();
            return _currentBytes + newBytes <= limit || HasRoomBesideRecentFiles(files ?? ScanDirectory(), newBytes, limit, outputPath: null);
        }
    }

    /// <summary>Moves a finished output into the cache and deletes what it replaces.</summary>
    /// <param name="temporaryPath">The finished output.</param>
    /// <param name="outputPath">The path it is served from.</param>
    /// <param name="limit">The cache limit in bytes.</param>
    /// <param name="wanted">Whether someone is watching or about to watch the video, as in <see cref="EnsureCapacity" />.</param>
    /// <returns>Whether the output was published; always <see langword="true" /> for a wanted one.</returns>
    /// <remarks>
    ///     Takes no cancellation token: by the time an output is published it is complete, and dropping it would only make
    ///     the next request generate it again.
    /// </remarks>
    internal bool Publish(string temporaryPath, string outputPath, long limit, bool wanted)
    {
        lock (_gate)
        {
            long sizeChange = 0;
            try
            {
                var newBytes = new FileInfo(temporaryPath).Length;
                if (MakeSpace(newBytes, limit, outputPath, wanted) is not { } change)
                {
                    _refused = (newBytes, timeProvider.GetTimestamp());
                    return false;
                }

                sizeChange = change;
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

            return true;
        }
    }

    // Returns how much the output adds to the cache, or null, with nothing deleted, when there is no room for one that is
    // not wanted.
    private long? MakeSpace(long newBytes, long limit, string? outputPath, bool wanted)
    {
        var files = RefreshIfDue();
        if (files is null && File.Exists(outputPath))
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
                if (!wanted)
                {
                    if (!HasRoomBesideRecentFiles(files, newBytes, limit, outputPath))
                    {
                        return null;
                    }

                    // An idle entry that cannot be deleted must not cost a recent one its place.
                    files = [.. files.Where(IsIdle)];
                }

                Evict(files, sizeChange, limit, outputPath);
            }
        }

        return sizeChange;
    }

    // An output larger than the limit is kept as long as no recent entry has to make way for it.
    private bool HasRoomBesideRecentFiles(FileInfo[] files, long newBytes, long limit, string? outputPath)
    {
        var recentBytes = files.Where(file => !IsIdle(file) && !string.Equals(outputPath, file.FullName, _pathComparison)).Sum(file => file.Length);
        return recentBytes == 0 || recentBytes + newBytes <= limit;
    }

    private bool IsIdle(FileInfo file) => timeProvider.GetUtcNow().UtcDateTime - file.LastAccessTimeUtc >= _idleAge;

    private FileInfo[]? RefreshIfDue()
        => _lastScanTimestamp is not long timestamp || timeProvider.GetElapsedTime(timestamp) >= _recheckInterval ? ScanDirectory() : null;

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
