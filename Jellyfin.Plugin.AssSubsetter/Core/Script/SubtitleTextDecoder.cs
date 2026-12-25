using System;
using System.IO;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using UtfUnknown;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>Decodes subtitle files the way Jellyfin's own subtitle pipeline does before it serves them as UTF-8.</summary>
/// <remarks>
///     Every reader of subtitle text goes through this type, so the font requests, the rewritten subtitle and the
///     cache identity are all computed from the same characters. A byte order mark wins; otherwise text that is valid
///     UTF-8 is UTF-8; otherwise the charset is detected with the detector Jellyfin itself uses (UTF.Unknown).
/// </remarks>
internal static class SubtitleTextDecoder
{
    private const int Utf16SampleBytes = 4096;
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly UTF32Encoding _utf32BigEndian = new(bigEndian: true, byteOrderMark: false);

    private static ReadOnlySpan<byte> Utf8Mark => [0xEF, 0xBB, 0xBF];

    private static ReadOnlySpan<byte> Utf16LittleEndianMark => [0xFF, 0xFE];

    private static ReadOnlySpan<byte> Utf16BigEndianMark => [0xFE, 0xFF];

    private static ReadOnlySpan<byte> Utf32LittleEndianMark => [0xFF, 0xFE, 0x00, 0x00];

    private static ReadOnlySpan<byte> Utf32BigEndianMark => [0x00, 0x00, 0xFE, 0xFF];

    /// <summary>Reads and decodes a whole subtitle file.</summary>
    /// <param name="path">The subtitle path.</param>
    /// <returns>The decoded text without a byte order mark.</returns>
    internal static string ReadAllText(string path) => Decode(File.ReadAllBytes(path));

    /// <summary>Reads and decodes a whole subtitle file, noting whether it stayed unchanged while it was read.</summary>
    /// <param name="path">The subtitle path.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The decoded text and the file version it came from.</returns>
    internal static async Task<DecodedText> ReadAllTextAsync(string path, CancellationToken cancellationToken)
    {
        var version = SubtitleFileVersion.Read(path);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var text = Decode(bytes);
        return new DecodedText(text, bytes.Length == version.Length && SubtitleFileVersion.Read(path) == version ? version : null);
    }

    /// <summary>Decodes subtitle bytes.</summary>
    /// <remarks>
    /// NUL characters are left out. libass reads a script as a C string and would stop at one, never reaching the lines
    /// after it or the fonts appended to the script; other readers lose the rest of that line.
    /// </remarks>
    /// <param name="bytes">The whole file.</param>
    /// <returns>The decoded text without a byte order mark.</returns>
    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        var encoding = DetectEncoding(bytes, out var preamble);
        return encoding.GetString(bytes[preamble..]).Replace("\0", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>Chooses the encoding of subtitle bytes.</summary>
    /// <param name="bytes">The whole file.</param>
    /// <param name="preambleLength">Receives the length of the byte order mark to skip.</param>
    /// <returns>The encoding to decode with; invalid sequences decode to U+FFFD.</returns>
    internal static Encoding DetectEncoding(ReadOnlySpan<byte> bytes, out int preambleLength)
    {
        preambleLength = 0;
        if (bytes.StartsWith(Utf8Mark))
        {
            preambleLength = 3;
            return _utf8;
        }

        // UTF-32 LE starts with the UTF-16 LE mark, so it is checked first, as StreamReader does.
        if (bytes.StartsWith(Utf32LittleEndianMark))
        {
            preambleLength = 4;
            return Encoding.UTF32;
        }

        if (bytes.StartsWith(Utf16LittleEndianMark))
        {
            preambleLength = 2;
            return Encoding.Unicode;
        }

        if (bytes.StartsWith(Utf16BigEndianMark))
        {
            preambleLength = 2;
            return Encoding.BigEndianUnicode;
        }

        if (bytes.StartsWith(Utf32BigEndianMark))
        {
            preambleLength = 4;
            return _utf32BigEndian;
        }

        // NUL bytes are valid UTF-8, but text that is mostly ASCII with every other byte NUL is UTF-16 without a mark.
        if (bytes.Contains((byte)0) && DetectUnmarkedUtf16(bytes) is { } utf16)
        {
            return utf16;
        }

        if (Utf8.IsValid(bytes))
        {
            return _utf8;
        }

        // Jellyfin's subtitle encoder runs the same detector and decodes with its result. Like Jellyfin, a charset
        // .NET cannot decode, or no result at all, leaves the bytes as UTF-8.
        var detected = CharsetDetector.DetectFromBytes(bytes).Detected;
        var encoding = detected is null ? null : detected.Encoding ?? GetEncoding(detected.EncodingName);
        return encoding is null || encoding.CodePage is 65001 or 20127 ? _utf8 : encoding;
    }

    private static Encoding? DetectUnmarkedUtf16(ReadOnlySpan<byte> bytes)
    {
        // ASS headers, field separators and timestamps are ASCII, so one byte of most UTF-16 code units is zero.
        var sample = bytes[..(Math.Min(bytes.Length, Utf16SampleBytes) & ~1)];
        int evenZeros = 0, oddZeros = 0;
        for (var i = 0; i < sample.Length; i += 2)
        {
            evenZeros += sample[i] == 0 ? 1 : 0;
            oddZeros += sample[i + 1] == 0 ? 1 : 0;
        }

        var units = sample.Length / 2;
        if (oddZeros * 4 > units && evenZeros * 8 < oddZeros)
        {
            return Encoding.Unicode;
        }

        return evenZeros * 4 > units && oddZeros * 8 < evenZeros ? Encoding.BigEndianUnicode : null;
    }

    private static Encoding? GetEncoding(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        // Jellyfin registers the code-page provider at startup; resolving through it directly also works in hosts
        // that did not, without changing the process-wide encoding registry.
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(name);
        if (encoding is not null)
        {
            return encoding;
        }

        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A decoded subtitle and the file version it was read from.</summary>
    /// <param name="Text">The decoded text.</param>
    /// <param name="Version">The version, or <see langword="null"/> when the file changed while it was read.</param>
    internal sealed record DecodedText(string Text, SubtitleFileVersion? Version);
}
