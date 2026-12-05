using System;
using System.Text;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Decodes OpenType name strings by their platform and encoding, as fontconfig does, so that names a subtitle author saw
/// on Windows or macOS for a legacy CJK or Macintosh font match the names in the inventory.
/// </summary>
internal static class FontNameDecoder
{
    /// <summary>Decodes one name record, or returns <see langword="null"/> when its bytes are invalid for its encoding.</summary>
    /// <param name="platformId">The OpenType platform identifier.</param>
    /// <param name="encodingId">The platform-specific encoding identifier.</param>
    /// <param name="languageId">The platform-specific language identifier.</param>
    /// <param name="data">The raw string bytes.</param>
    /// <returns>The decoded string, or null.</returns>
    public static string? Decode(ushort platformId, ushort encodingId, ushort languageId, ReadOnlySpan<byte> data)
    {
        switch (platformId)
        {
            case 0:
                return DecodeUtf16(data);
            case 1:
                return DecodeCodePage(MacintoshCodePage(encodingId, languageId), data);
            case 2:
                // The deprecated ISO platform: 7-bit ASCII, ISO 10646 and ISO 8859-1.
                return encodingId switch
                {
                    0 => DecodeCodePage(20127, data),
                    1 => DecodeUtf16(data),
                    2 => Encoding.Latin1.GetString(data),
                    _ => null
                };
            case 3:
                return encodingId switch
                {
                    // Symbol, Unicode BMP and full Unicode names are all UTF-16BE.
                    0 or 1 or 10 => DecodeUtf16(data),
                    2 => DecodeWindowsMultibyte(932, data),
                    3 => DecodeWindowsMultibyte(936, data),
                    4 => DecodeWindowsMultibyte(950, data),
                    5 => DecodeWindowsMultibyte(949, data),
                    6 => DecodeWindowsMultibyte(1361, data),
                    _ => null
                };
            default:
                return null;
        }
    }

    private static string? DecodeUtf16(ReadOnlySpan<byte> data)
        => data.Length % 2 == 0 ? Encoding.BigEndianUnicode.GetString(data) : null;

    /// <summary>
    /// Windows names in ShiftJIS, GBK, Big5, Wansung or Johab are usually stored as 16-bit big-endian units whose high
    /// byte is zero for single-byte characters. Dropping those zero bytes yields the code-page byte stream, and leaves a
    /// tightly packed stream unchanged.
    /// </summary>
    private static string? DecodeWindowsMultibyte(int codePage, ReadOnlySpan<byte> data)
    {
        if (data.Length % 2 != 0)
        {
            return DecodeCodePage(codePage, data);
        }

        var packed = data.Length <= 512 ? stackalloc byte[data.Length] : new byte[data.Length];
        var length = 0;
        for (var index = 0; index < data.Length; index += 2)
        {
            if (data[index] != 0)
            {
                packed[length++] = data[index];
            }

            packed[length++] = data[index + 1];
        }

        return DecodeCodePage(codePage, packed[..length]);
    }

    private static string? DecodeCodePage(int codePage, ReadOnlySpan<byte> data)
    {
        if (codePage == 0)
        {
            return null;
        }

        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            ?? (codePage == 20127 ? Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) : null);
        if (encoding is null)
        {
            return null;
        }

        try
        {
            return encoding.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Maps a Macintosh script code, and the languages that use a variant of Mac Roman or Cyrillic, to its code page.</summary>
    private static int MacintoshCodePage(ushort encodingId, ushort languageId) => encodingId switch
    {
        0 => languageId switch
        {
            15 => 10079, // Icelandic
            17 => 10081, // Turkish
            18 => 10082, // Croatian
            37 => 10010, // Romanian
            _ => 10000
        },
        1 => 10001,
        2 => 10002,
        3 => 10003,
        4 => 10004,
        5 => 10005,
        6 => 10006,
        7 => languageId == 45 ? 10017 : 10007, // Ukrainian uses its own Cyrillic variant.
        21 => 10021,
        25 => 10008,
        29 => 10029,
        _ => 0
    };
}
