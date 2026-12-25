using System;
using System.IO;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>The size and last write time that tell one version of a subtitle file from another.</summary>
/// <param name="Length">The file size in bytes, or -1 when there is no such file.</param>
/// <param name="LastWriteTicks">The last write time in UTC ticks, or 0 when there is no such file.</param>
internal readonly record struct SubtitleFileVersion(long Length, long LastWriteTicks)
{
    /// <summary>Reads the current version of a file, through any links to it: a link's own size and time never change with its target.</summary>
    /// <param name="path">The subtitle path.</param>
    /// <returns>The version.</returns>
    /// <exception cref="IOException">The path is a link that leads back to itself.</exception>
    internal static SubtitleFileVersion Read(string path)
    {
        var missing = new SubtitleFileVersion(-1, 0);
        var file = new FileInfo(path);
        if (file.LinkTarget is null)
        {
            return file.Exists ? new SubtitleFileVersion(file.Length, file.LastWriteTimeUtc.Ticks) : missing;
        }

        try
        {
            // The system follows the link. .NET resolves a relative target against the path as it is spelled, which is
            // another place when a folder on that path is a link too.
            using var target = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new SubtitleFileVersion(RandomAccess.GetLength(target), File.GetLastWriteTimeUtc(target).Ticks);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return missing;
        }
    }
}
