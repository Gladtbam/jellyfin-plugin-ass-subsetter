using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>Writes the [Fonts] section that embeds fonts in an ASS script.</summary>
internal static class AssFontSection
{
    internal static async Task AppendAsync(TextWriter writer, IReadOnlyList<SubsetFontAttachment> fonts, CancellationToken cancellationToken)
    {
        if (fonts.Count == 0)
        {
            return;
        }

        await writer.WriteLineAsync().ConfigureAwait(false);
        await writer.WriteLineAsync("[Fonts]").ConfigureAwait(false);

        foreach (var font in fonts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync($"fontname: {font.FileName}").ConfigureAwait(false);
            await WriteFontAsync(writer, font.Data, cancellationToken).ConfigureAwait(false);
            await writer.WriteLineAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Writes font binary data in the ASS [Fonts] encoding: every 3 bytes become 4 characters of 6 bits plus 33, a
    ///     final 1 or 2 bytes become 2 or 3 characters, and each line holds 80 characters, the encoding of 60 bytes.
    /// </summary>
    /// <remarks>
    ///     Encodes straight into a reused buffer of whole lines instead of building a string per line, so a multi-megabyte
    ///     font costs a few writes and no per-line allocations.
    /// </remarks>
    /// <param name="writer">Receives the encoded lines, each ended with its <see cref="TextWriter.NewLine" />.</param>
    /// <param name="fileData">The font file.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when every line is written.</returns>
    internal static async Task WriteFontAsync(TextWriter writer, ReadOnlyMemory<byte> fileData, CancellationToken cancellationToken)
    {
        // A line holds 80 characters, the encoding of 60 bytes, as Aegisub writes them.
        const int EncodedFontLineBytes = 60;

        // Each write covers whole lines, so EncodeFontLines never has to continue a line across writes.
        const int LinesPerWrite = 512;
        const int BytesPerWrite = LinesPerWrite * EncodedFontLineBytes;
        const int LineChars = EncodedFontLineBytes / 3 * 4;
        var newLine = writer.NewLine;
        var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(LinesPerWrite * (LineChars + newLine.Length));
        try
        {
            for (var offset = 0; offset < fileData.Length; offset += BytesPerWrite)
            {
                var block = fileData.Slice(offset, Math.Min(BytesPerWrite, fileData.Length - offset));
                var length = EncodeFontLines(block.Span, buffer, newLine);
                await writer.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(buffer);
        }
    }

    // Only the font's last line can end with a short group, because every other line is a whole number of groups.
    private static int EncodeFontLines(ReadOnlySpan<byte> source, Span<char> destination, string newLine)
    {
        const int EncodedFontLineBytes = 60;
        var written = 0;
        while (!source.IsEmpty)
        {
            var line = source[..Math.Min(EncodedFontLineBytes, source.Length)];
            source = source[line.Length..];
            for (var index = 0; index < line.Length; index += 3)
            {
                var remaining = line.Length - index;
                var value = (line[index] << 16) | (remaining > 1 ? line[index + 1] << 8 : 0) | (remaining > 2 ? line[index + 2] : 0);
                destination[written++] = (char)(((value >> 18) & 0x3F) + 33);
                destination[written++] = (char)(((value >> 12) & 0x3F) + 33);
                if (remaining > 1)
                {
                    destination[written++] = (char)(((value >> 6) & 0x3F) + 33);
                }

                if (remaining > 2)
                {
                    destination[written++] = (char)((value & 0x3F) + 33);
                }
            }

            newLine.CopyTo(destination[written..]);
            written += newLine.Length;
        }

        return written;
    }
}
