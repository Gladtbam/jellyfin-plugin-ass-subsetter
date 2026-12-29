using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Helpers;

internal static class AtomicCacheFile
{
    /// <summary>Writes a file under a temporary name and moves it into place only once the writer has succeeded.</summary>
    /// <param name="outputPath">The final path.</param>
    /// <param name="writer">Writes the temporary file and reports whether the output is usable.</param>
    /// <param name="logger">Logs cleanup failures.</param>
    /// <param name="cancellationToken">Cancels the writer. Once the writer has succeeded the output is published regardless.</param>
    /// <param name="publish">
    ///     Moves the temporary file to the final path, replacing <see cref="File.Move(string, string, bool)" />, and returns
    ///     whether it did; the output is dropped otherwise.
    /// </param>
    /// <returns><see langword="true" /> when the output was published.</returns>
    internal static async Task<bool> WriteAsync(
        string outputPath,
        Func<string, CancellationToken, Task<bool>> writer,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<string, string, bool>? publish = null)
    {
        var fullOutputPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(fullOutputPath)
            ?? throw new InvalidOperationException("Cache output path has no parent directory.");
        Directory.CreateDirectory(outputDirectory);

        var extension = Path.GetExtension(fullOutputPath);
        var partialPath = Path.Join(
            outputDirectory,
            $"{Path.GetFileNameWithoutExtension(fullOutputPath)}.{Guid.NewGuid():N}.partial{extension}");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var success = await writer(partialPath, cancellationToken).ConfigureAwait(false);
            if (!success || !File.Exists(partialPath))
            {
                return false;
            }

            // The output is complete. A cancellation arriving now, such as a client that gave up, would only throw it away
            // and make the next request generate it again, so it is published regardless.
            FlushToDisk(partialPath);
            if (publish is not null)
            {
                return publish(partialPath, fullOutputPath);
            }

            File.Move(partialPath, fullOutputPath, true);
            return true;
        }
        finally
        {
            try
            {
                File.Delete(partialPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The cache quota does not count it, so say so; the next server start removes it.
                logger.LogWarning(ex, "[AssSubsetter] Failed to remove partial cache file {PartialPath}.", partialPath);
            }
        }
    }

    // A rename is atomic for the name only. Without this the file system may persist the rename before the data,
    // and a power loss then leaves the final name on an empty or truncated file that later counts as a cache hit.
    private static void FlushToDisk(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        stream.Flush(flushToDisk: true);
    }
}
