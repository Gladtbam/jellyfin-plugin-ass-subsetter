using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Durable file operations shared by the stores that keep one immutable manifest and one JSON-lines journal per batch.</summary>
internal static class ManifestFiles
{
    /// <summary>Reads a file that a save may be appending to or replacing meanwhile.</summary>
    /// <param name="path">The file to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The content, or <see langword="null"/> when there is no such file.</returns>
    public static async Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                return buffer.ToArray();
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Parses the journal's complete lines one at a time, so a caller can stop before the rest is parsed.</summary>
    /// <typeparam name="T">The journal line.</typeparam>
    /// <param name="journal">The journal's content.</param>
    /// <param name="options">The options the lines were written with.</param>
    /// <returns>Each line with the offset just past it.</returns>
    /// <exception cref="InvalidDataException">A line other than the last one is unreadable.</exception>
    public static IEnumerable<(T? Line, int End)> ReadLines<T>(byte[] journal, JsonSerializerOptions options)
    {
        var start = 0;
        while (Array.IndexOf(journal, (byte)'\n', start) is >= 0 and var end)
        {
            T? line;
            try
            {
                line = JsonSerializer.Deserialize<T>(journal.AsSpan(start, end - start), options);
            }
            catch (JsonException exception)
            {
                if (Array.IndexOf(journal, (byte)'\n', end + 1) >= 0)
                {
                    throw new InvalidDataException("A manifest journal line is unreadable.", exception);
                }

                // Only the last line can be an append a crash cut short, and the save that wrote it never returned.
                yield break;
            }

            start = end + 1;
            yield return (line, start);
        }
    }

    /// <summary>Encodes one journal line with its terminator.</summary>
    /// <typeparam name="T">The journal line.</typeparam>
    /// <param name="line">The line to encode.</param>
    /// <param name="options">The options that <see cref="ReadLines{T}"/> reads the lines with.</param>
    /// <returns>The encoded line.</returns>
    public static byte[] EncodeLine<T>(T line, JsonSerializerOptions options) => [.. JsonSerializer.SerializeToUtf8Bytes(line, options), (byte)'\n'];

    /// <summary>Appends complete lines and flushes them to disk.</summary>
    /// <param name="path">The journal, which is created when it does not exist.</param>
    /// <param name="length">The length of the complete lines already stored. Anything past it, such as a line an interrupted append left unfinished, is dropped.</param>
    /// <param name="lines">The encoded lines.</param>
    /// <returns>The new length of the journal.</returns>
    public static async Task<long> AppendAsync(string path, long length, byte[] lines)
    {
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            stream.SetLength(length);
            stream.Position = length;
            await stream.WriteAsync(lines, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            RandomAccess.FlushToDisk(stream.SafeFileHandle);
        }

        return length + lines.Length;
    }

    /// <summary>Writes a whole file beside its final path, flushes it to disk and moves it into place.</summary>
    /// <param name="path">The final path.</param>
    /// <param name="content">The complete content.</param>
    /// <param name="overwrite">Whether an existing file is replaced; otherwise it is an error.</param>
    /// <param name="cancellationToken">Cancels before the file is moved into place.</param>
    /// <returns>A task representing the durable write.</returns>
    public static async Task WriteAsync(string path, byte[] content, bool overwrite, CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                RandomAccess.FlushToDisk(stream.SafeFileHandle);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    /// <summary>Gets a file's current length.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The length, or zero when there is no such file.</returns>
    public static long Length(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }
}
