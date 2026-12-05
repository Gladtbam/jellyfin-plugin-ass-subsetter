using System.Text;
using Jellyfin.Plugin.AssSubsetter.Core;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

public sealed class SubtitleTextDecoderTests
{
    private const string Header = "[Script Info]\r\nScriptType: v4.00+\r\n\r\n[V4+ Styles]\r\nFormat: Name, Fontname, Fontsize\r\nStyle: Default,{0},20\r\n\r\n"
        + "[Events]\r\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\r\n";

    public static TheoryData<string, string, string> LegacyScripts => new()
    {
        { "gb18030", "方正准圆_GBK", "我们今天去公园散步，天气非常好。\\N你好世界，这是一个测试字幕。" },
        { "big5", "微軟正黑體", "我們今天去公園散步，天氣非常好。\\N你好世界，這是一個測試字幕。" },
        { "shift_jis", "ＭＳ ゴシック", "今日はとても良い天気ですね。\\N公園に行きましょう。こんにちは、世界。" },
    };

    [Theory]
    [MemberData(nameof(LegacyScripts))]
    public void Decode_ShouldDetectLegacyCharsetsAsJellyfinDoes(string charset, string fontName, string text)
    {
        var script = Script(fontName, text);

        var decoded = SubtitleTextDecoder.Decode(CodePagesEncodingProvider.Instance.GetEncoding(charset)!.GetBytes(script));

        Assert.Equal(script, decoded);
        Assert.DoesNotContain('�', decoded);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    [InlineData("utf-32BE")]
    public void Decode_ShouldHonourByteOrderMarks(string name)
    {
        var encoding = Encoding.GetEncoding(name);
        var script = Script("方正准圆_GBK", "你好");

        var decoded = SubtitleTextDecoder.Decode([.. encoding.GetPreamble(), .. encoding.GetBytes(script)]);

        Assert.Equal(script, decoded);
    }

    [Theory]
    [InlineData("微软雅黑", "中文")]
    [InlineData("Arial", "Café")]
    [InlineData("Arial", "über")]
    [InlineData("Arial", "中")]
    public void Decode_ShouldPreferValidUtf8(string fontName, string text)
    {
        // A script whose only non-ASCII text is one short line: the detector guesses windows-1250, IBM852 or ISO-8859-7
        // for the last three, so text that is valid UTF-8 is read as UTF-8 before it is asked.
        var script = Header.Replace("{0}", fontName, StringComparison.Ordinal) + "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,," + text + "\r\n";

        Assert.Equal(script, SubtitleTextDecoder.Decode(Encoding.UTF8.GetBytes(script)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decode_ShouldRecognizeUtf16WithoutByteOrderMark(bool bigEndian)
    {
        var script = Script("方正准圆_GBK", "你好世界");
        var encoding = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;

        Assert.Equal(script, SubtitleTextDecoder.Decode(encoding.GetBytes(script)));
    }

    [Fact]
    public void Decode_ShouldDecodeDetectedSingleByteCharsets()
    {
        var script = Script("Arial", "Ça va très bien, merci beaucoup. Où est la gare? Déjà vu, voilà.");

        Assert.Equal(script, SubtitleTextDecoder.Decode(CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes(script)));
    }

    [Fact]
    public async Task ReadAllTextAsync_ShouldReportTheFileVersionItRead()
    {
        var path = Path.GetTempFileName();
        try
        {
            var bytes = CodePagesEncodingProvider.Instance.GetEncoding("gb18030")!.GetBytes(Script("方正准圆_GBK", "你好世界，这是一个测试字幕。"));
            await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

            var decoded = await SubtitleTextDecoder.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

            Assert.Contains("你好世界", decoded.Text, StringComparison.Ordinal);
            Assert.Equal(bytes.Length, decoded.Length);
            Assert.Equal(File.GetLastWriteTimeUtc(path).Ticks, decoded.LastWriteTicks);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Script(string fontName, string text)
        => Header.Replace("{0}", fontName, StringComparison.Ordinal)
            + "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,," + text + "\r\n"
            + "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,," + text + "\r\n";
}
