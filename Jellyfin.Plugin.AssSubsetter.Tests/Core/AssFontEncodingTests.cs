using System.Globalization;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class AssFontEncodingTests
{
    public static TheoryData<string> NewLines => ["\n", "\r\n"];

    [Theory]
    [MemberData(nameof(NewLines))]
    public async Task WriteEncodedFontAsync_MatchesThePreviousEncoderAndLibassDecodesEveryLength(string newLine)
    {
        // Every short length, every remainder of a group and of a line, and lengths around the encoder's write blocks.
        int[] lengths = [.. Enumerable.Range(0, 400), 30_719, 30_720, 30_721, 61_440 + 59, 100_003];
        var random = new Random(1234);
        foreach (var length in lengths)
        {
            var data = new byte[length];
            random.NextBytes(data);
            using var writer = new StringWriter { NewLine = newLine };

            await AssProcessor.WriteEncodedFontAsync(writer, data, TestContext.Current.CancellationToken);

            var encoded = writer.ToString();
            Assert.Equal(PreviousEncoding(data, newLine), encoded);
            Assert.Equal(data, DecodeFont(string.Concat(encoded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))));
            Assert.All(encoded.Split(newLine, StringSplitOptions.RemoveEmptyEntries), line => Assert.InRange(line.Length, 1, 80));
        }
    }

    [Fact]
    public async Task GenerateSubsetFontAsync_EmbedsEveryFontAsLibassReadsIt()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Join(Path.GetTempPath(), "AssFontEncodingTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fontPath = Path.Join(root, "source.ttf");
            using (var stream = SKTypeface.Default.OpenStream())
            using (var data = SKData.Create(stream))
            {
                await File.WriteAllBytesAsync(fontPath, data.ToArray(), token);
            }

            var input = Path.Join(root, "input.ass");
            const string Content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize, Bold, Italic\nStyle: Regular,Example,20,0,0\nStyle: Bold,Other,20,-1,0\n[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:00.00,0:00:01.00,Regular,Abc\nDialogue: 0,0:00:00.00,0:00:01.00,Bold,Xyz";
            await File.WriteAllTextAsync(input, Content, token);
            // Two families, so two attachments: one face shared by two requests of one family would be subset once.
            // Each generation names the two families in the same order, so both generations below use the same names.
            var family = 0;
            var processor = new AssProcessor(
                () => new PluginConfiguration(),
                (_, _, _) => Task.FromResult<FontFileLease?>(new FontFileLease(fontPath, 0, () => ValueTask.CompletedTask)),
                () => "FAMILY" + (family++ % 2).ToString(CultureInfo.InvariantCulture),
                new AssDocumentParser(),
                NullLogger<AssProcessor>.Instance);
            var artifact = await processor.GenerateSubsetArtifactAsync(input, token);
            Assert.NotNull(artifact);
            Assert.Equal(2, artifact.Fonts.Count);
            var output = Path.Join(root, "output.ass");

            Assert.True(await processor.GenerateSubsetFontAsync(input, output, token));

            // The document is followed by its [Fonts] section, which libass decodes back to the attachments.
            var written = await File.ReadAllTextAsync(output, token);
            var newLine = Environment.NewLine;
            Assert.StartsWith(artifact.AssContent + newLine + "[Fonts]" + newLine, written, StringComparison.Ordinal);
            var fonts = ReadFontsSection(written);
            Assert.Equal(artifact.Fonts.Select(font => font.FileName), fonts.Select(font => font.Name));
            for (var index = 0; index < fonts.Count; index++)
            {
                Assert.Equal(artifact.Fonts[index].Data, fonts[index].Data);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // The encoder this plugin used before encoding was streamed, kept to prove the output is byte-identical.
    private static string PreviousEncoding(byte[] fileData, string newLine)
    {
        var output = new StringBuilder();
        var line = new StringBuilder(80);
        for (var i = 0; i < fileData.Length; i += 3)
        {
            int b1 = fileData[i];
            var b2 = i + 1 < fileData.Length ? fileData[i + 1] : 0;
            var b3 = i + 2 < fileData.Length ? fileData[i + 2] : 0;
            var val = (b1 << 16) | (b2 << 8) | b3;
            line.Append((char)(((val >> 18) & 0x3F) + 33));
            line.Append((char)(((val >> 12) & 0x3F) + 33));
            if (i + 1 < fileData.Length)
            {
                line.Append((char)(((val >> 6) & 0x3F) + 33));
            }

            if (i + 2 < fileData.Length)
            {
                line.Append((char)((val & 0x3F) + 33));
            }

            if (line.Length >= 80)
            {
                output.Append(line).Append(newLine);
                line.Clear();
            }
        }

        if (line.Length > 0)
        {
            output.Append(line).Append(newLine);
        }

        return output.ToString();
    }

    // libass process_text and process_fonts_line: lines split at CR or LF, blank lines skipped, a "fontname:" line starts
    // a font and the lines after it are concatenated until the next font or section.
    private static List<(string Name, byte[] Data)> ReadFontsSection(string document)
    {
        var fonts = new List<(string Name, byte[] Data)>();
        var inFonts = false;
        string? name = null;
        var encoded = new StringBuilder();
        void Finish()
        {
            if (name is not null)
            {
                fonts.Add((name, DecodeFont(encoded.ToString())));
            }

            name = null;
            encoded.Clear();
        }

        foreach (var line in document.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('['))
            {
                Finish();
                inFonts = line.StartsWith("[Fonts]", StringComparison.OrdinalIgnoreCase);
            }
            else if (inFonts && line.StartsWith("fontname:", StringComparison.Ordinal))
            {
                Finish();
                name = line[9..].TrimStart(' ', '\t');
            }
            else if (inFonts)
            {
                Assert.NotNull(name);
                encoded.Append(line);
            }
        }

        Finish();
        return fonts;
    }

    // libass decode_font and decode_chars.
    private static byte[] DecodeFont(string encoded)
    {
        var size = encoded.Length;
        Assert.NotEqual(1, size % 4); // libass rejects this as "Bad encoded data size".
        var decoded = new List<byte>((size / 4 * 3) + Math.Max(size % 4, 1) - 1);
        var position = 0;
        for (; position + 4 <= size; position += 4)
        {
            DecodeChars(encoded.AsSpan(position, 4), decoded);
        }

        if (size % 4 is 2 or 3)
        {
            DecodeChars(encoded.AsSpan(position), decoded);
        }

        Assert.Equal((size / 4 * 3) + Math.Max(size % 4, 1) - 1, decoded.Count);
        return [.. decoded];
    }

    private static void DecodeChars(ReadOnlySpan<char> source, List<byte> destination)
    {
        uint value = 0;
        for (var index = 0; index < source.Length; index++)
        {
            Assert.InRange(source[index], '!', '`');
            value |= ((uint)(source[index] - 33) & 63) << (6 * (3 - index));
        }

        destination.Add((byte)(value >> 16));
        if (source.Length >= 3)
        {
            destination.Add((byte)((value >> 8) & 0xff));
        }

        if (source.Length >= 4)
        {
            destination.Add((byte)(value & 0xff));
        }
    }
}
