using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core.Script;

public sealed class AssDocumentParserTests : IDisposable
{
    private const string OverrideStyles = "[V4+ Styles]\nFormat: Name, Fontname, Bold, Italic\n"
        + "Style: Default,Arial,0,0\nStyle: Alt,Times New Roman,-1,-1\n";

    private readonly string _tempFile;
    private readonly AssDocumentParser _parser;

    public AssDocumentParserTests()
    {
        _tempFile = Path.GetTempFileName();
        _parser = new AssDocumentParser();
    }

    public void Dispose()
    {
        if (File.Exists(_tempFile))
        {
            File.Delete(_tempFile);
        }
    }

    private void WriteAss(string content)
    {
        File.WriteAllText(_tempFile, content);
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldExtractBasicTextWithDefaultStyle()
    {
        var assContent = @"
[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,2,2,10,10,10,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Hello
";
        WriteAss(assContent);

        var result = _parser.ExtractUsedCharacters(_tempFile);

        var desc = new FontDescriptor("Arial", null, false, false);
        Assert.True(result.TryGetValue(desc, out var codepoints));
        Assert.Contains((uint)'H', codepoints);
        Assert.Contains((uint)'e', codepoints);
        Assert.Contains((uint)'l', codepoints);
        Assert.Contains((uint)'o', codepoints);
        Assert.Equal(4, codepoints.Count); // 'H', 'e', 'l', 'o'
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldHandleFnOverride()
    {
        var assContent = @"
[V4+ Styles]
Format: Name, Fontname
Style: Default,Arial

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Hello {\fnComic Sans MS}World
";
        WriteAss(assContent);

        var result = _parser.ExtractUsedCharacters(_tempFile);

        var arialDesc = new FontDescriptor("Arial", null, false, false);
        var comicDesc = new FontDescriptor("Comic Sans MS", null, false, false);

        Assert.True(result.TryGetValue(arialDesc, out var arialChars));
        Assert.True(result.TryGetValue(comicDesc, out var comicChars));

        Assert.Contains((uint)'H', arialChars);
        Assert.Contains((uint)'e', arialChars);
        Assert.Contains((uint)'W', comicChars);
        Assert.Contains((uint)'o', comicChars);
        Assert.Contains((uint)'r', comicChars);
        Assert.Contains((uint)'l', comicChars);
        Assert.Contains((uint)'d', comicChars);
    }

    [Theory]
    [InlineData(@"{\bord2\b1}A", "Arial", true, false, null)]
    [InlineData(@"{\r\b1}A", "Arial", true, false, null)]
    [InlineData(@"{\b1\r}A", "Arial", false, false, null)]
    [InlineData(@"{\b0\b1\b0\b1}A", "Arial", true, false, null)]
    [InlineData(@"{\b1\b600}A", "Arial", false, false, 600)]
    [InlineData(@"{\b600\b0}A", "Arial", false, false, null)]
    [InlineData(@"{\iclip(0,0,10,10)\i1}A", "Arial", false, true, null)]
    [InlineData(@"{\i1\i0\i1}A", "Arial", false, true, null)]
    [InlineData(@"{\fnFirst\fn@Comic Sans MS}A", "Comic Sans MS", false, false, null)]
    [InlineData(@"{\fnFirst\fn}A", "Arial", false, false, null)]
    [InlineData(@"{\rAlt\b0\i0}A", "Times New Roman", false, false, null)]
    [InlineData(@"{\rAlt\r\b1}A", "Arial", true, false, null)]
    [InlineData(@"{\fnFirst\rMissing}A", "Arial", false, false, null)]
    [InlineData(@"{\blur1\bord2\be1\ishad1\pbo3\pos(1,2)}A", "Arial", false, false, null)]
    [InlineData(@"{comment\b1}A", "Arial", true, false, null)]
    [InlineData(@"{\ b1}A", "Arial", true, false, null)]
    public void ExtractUsedCharacters_ShouldApplyOverridesInOrder(string text, string fontName, bool bold, bool italic, int? weight)
    {
        var result = ParseOverride(text);

        var entry = Assert.Single(result);
        Assert.Equal(new FontDescriptor(fontName, weight, bold, italic), entry.Key);
        Assert.Equal(new uint[] { 'A' }, entry.Value);
    }

    [Theory]
    // libass parses the tags inside \t as tags; font, weight and slant changes apply whatever the progress.
    [InlineData(@"{\b1\t(0,100,\fnOther\i1\b0)}A", "Other", false, true, null)]
    [InlineData(@"{\t(0,100,\t(\fnOther)\i1)\b1}A", "Other", true, true, null)]
    [InlineData(@"{\t(\clip(0,0,10,10)\fnOther)\fnActual}A", "Actual", false, false, null)]
    [InlineData(@"{\t(\fnOther\b1}A", "Other", true, false, null)]
    [InlineData(@"{\t(0,500,\fscx120\rAlt)}A", "Times New Roman", true, true, null)]
    [InlineData(@"{\t(0,100,2,\fnOther)}A", "Other", false, false, null)]
    // Without a backslash, or with more than four arguments, \t applies nothing.
    [InlineData(@"{\t(0,100,1)}A", "Arial", false, false, null)]
    [InlineData(@"{\t(0,1,2,3,\fnOther)}A", "Arial", false, false, null)]
    public void ExtractUsedCharacters_ShouldApplyFontTagsInsideTransforms(string text, string fontName, bool bold, bool italic, int? weight)
    {
        var result = ParseOverride(text);

        var entry = Assert.Single(result);
        Assert.Equal(new FontDescriptor(fontName, weight, bold, italic), entry.Key);
    }

    [Theory]
    // Parenthesized arguments come before the name argument, so libass takes the family from the parentheses.
    [InlineData(@"{\fnFont (Display)}A", "Display")]
    [InlineData(@"{\fn(Other)}A", "Other")]
    // Only exactly "0" resets; a leading space makes it a family named "0".
    [InlineData(@"{\fnOther\fn0}A", "Arial")]
    [InlineData(@"{\fnOther\fn 0}A", "0")]
    [InlineData(@"{\fn  Spaced Font  }A", "Spaced Font")]
    [InlineData(@"{\fn @Vertical}A", "Vertical")]
    // An empty \fn returns to the current style's font, which \r may have changed.
    [InlineData(@"{\rAlt\fnOther\fn}A", "Times New Roman")]
    // Override tag names are case-sensitive in libass.
    [InlineData(@"{\FNOther}A", "Arial")]
    public void ExtractUsedCharacters_ShouldReadFontNamesAsLibass(string text, string fontName)
    {
        var result = ParseOverride(text);

        Assert.Equal(fontName, Assert.Single(result).Key.FontName);
    }

    [Theory]
    // An empty or out-of-range \b or \i returns to the current style's value; the line's style here is regular.
    [InlineData(@"{\b1\b}A", false, false)]
    [InlineData(@"{\b1\b2}A", false, false)]
    [InlineData(@"{\b1\b-1}A", false, false)]
    [InlineData(@"{\i1\i}A", false, false)]
    [InlineData(@"{\i1\i2}A", false, false)]
    // After \rAlt the current style is bold italic.
    [InlineData(@"{\rAlt\b0\b}A", true, true)]
    [InlineData(@"{\rAlt\i0\i5}A", true, true)]
    // libass reads text without digits as 0, a valid value that means regular.
    [InlineData(@"{\rAlt\babc}A", false, true)]
    // Override tag names are case-sensitive in libass.
    [InlineData(@"{\B1\I1}A", false, false)]
    public void ExtractUsedCharacters_ShouldResetWeightAndSlantToTheCurrentStyle(string text, bool bold, bool italic)
    {
        var result = ParseOverride(text);

        var descriptor = Assert.Single(result).Key;
        Assert.Equal(bold, descriptor.IsBoldRequest);
        Assert.Equal(italic, descriptor.IsItalic);
    }

    [Theory]
    [InlineData(@"{\p1\p0}A")]
    [InlineData(@"{\p0\p1}m 0 0 l 1 1{\p0}A")]
    [InlineData(@"{\p01}m 0 0{\p0}A")]
    [InlineData(@"{\p 1}m 0 0{\p0}A")]
    [InlineData(@"{\r\p1}m 0 0{\p0}A")]
    [InlineData(@"{\p1}m 0 0{\p}A")]
    [InlineData(@"{\p1}m 0 0{\p-3}A")]
    public void ExtractUsedCharacters_ShouldTrackDrawingTransitionsInOrder(string text)
    {
        var result = ParseOverride(text);

        var entry = Assert.Single(result);
        Assert.Equal(new FontDescriptor("Arial", null, false, false), entry.Key);
        Assert.Equal(new uint[] { 'A' }, entry.Value);
    }

    [Theory]
    // \r does not leave drawing mode in libass, and \p inside \t takes effect.
    [InlineData(@"{\p1}m 0 0{\r}A")]
    [InlineData(@"{\p1\r}A")]
    [InlineData(@"{\t(\p1)}A")]
    // In drawing mode the commands run to the next brace, so an escaped brace does not hide a block.
    [InlineData(@"{\p1}m 0 0 \{\p1}A")]
    public void ExtractUsedCharacters_ShouldKeepDrawingModeAsLibass(string text)
    {
        Assert.Empty(ParseOverride(text));
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldAssignCharactersAcrossOverrideBlocks()
    {
        var result = ParseOverride(@"A{\bord2\b1}B{\r\i1}C{\rAlt}D{\r}E");

        Assert.Equal(4, result.Count);
        Assert.True(result[new FontDescriptor("Arial", null, false, false)].SetEquals(['A', 'E']));
        Assert.Equal(new uint[] { 'B' }, result[new FontDescriptor("Arial", null, true, false)]);
        Assert.Equal(new uint[] { 'C' }, result[new FontDescriptor("Arial", null, false, true)]);
        Assert.Equal(new uint[] { 'D' }, result[new FontDescriptor("Times New Roman", null, true, true)]);
    }

    [Theory]
    // A brace opens an override block only when a closing brace follows it.
    [InlineData(@"ab{cd", "ab{cd")]
    [InlineData(@"a}b{c", "a}b{c")]
    // Escaped braces are literal characters.
    [InlineData(@"a\{b\}c", "a{b}c")]
    [InlineData(@"\{\b1}x", @"{\b1}x")]
    // The first closing brace ends a block, even an escaped one.
    [InlineData(@"{\b1\}x", "x")]
    // \N breaks the line without a glyph, \h is a no-break space and a tab is a space.
    [InlineData("a\\Nb\\hc\td", "ab\u00A0c d")]
    [InlineData(@"a\n", "a ")]
    // Unknown escapes keep the backslash; libass trims trailing spaces, tabs and CRs from the text.
    [InlineData(@"\x\", @"\x")]
    [InlineData("a b \t ", "a b")]
    public void ExtractUsedCharacters_ShouldReadTextCharactersAsLibass(string text, string expected)
    {
        var result = ParseOverride(text);

        Assert.True(new HashSet<uint>(expected.Select(c => (uint)c)).SetEquals(result.Values.SelectMany(set => set)));
    }

    [Theory]
    // \n is a soft break, a space, unless the wrap style is 2; libass uses the last WrapStyle in the file.
    [InlineData("[Script Info]\nWrapStyle: 2\n", "", @"a\nb", "ab")]
    [InlineData("", "\n[Script Info]\nWrapStyle: 2", @"a\nb", "ab")]
    [InlineData("[Script Info]\nWrapStyle: 1\n", "", @"a\nb", "a b")]
    [InlineData("[Script Info]\nWrapStyle: 1\n", "", @"{\q2}a\nb", "ab")]
    [InlineData("[Script Info]\nWrapStyle: 2\n", "", @"{\q0}a\nb", "a b")]
    [InlineData("[Script Info]\nWrapStyle: 2\n", "", @"{\q0\q9}a\nb", "ab")]
    public void ExtractUsedCharacters_ShouldTreatSoftBreaksByWrapStyle(string header, string trailer, string text, string expected)
    {
        WriteAss(header + OverrideStyles + "[Events]\nFormat: Style, Text\nDialogue: Default," + text + trailer);

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.True(new HashSet<uint>(expected.Select(c => (uint)c)).SetEquals(Assert.Single(result).Value));
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldBreakSoftBreaksInBannerEffects()
    {
        WriteAss(OverrideStyles + "[Events]\nFormat: Style, Effect, Text\nDialogue: Default,Banner;10,a\\nb\nDialogue: Default,Scroll up;1;2;3,c\\nd");

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.True(new HashSet<uint>("abc d".Select(c => (uint)c)).SetEquals(Assert.Single(result).Value));
    }

    [Theory]
    // An unknown style uses the last style named exactly "Default", not Arial.
    [InlineData("Style: Main,Main Font,0,0\nStyle: Default,First Default,0,0\nStyle: Default,Second Default,0,0\n", "Missing", "Second Default", 400)]
    [InlineData("Style: Main,Main Font,0,0\nStyle: default,Lower Default,0,0\n", "Missing", "Arial", 200)]
    // Style names are case-sensitive, except that any spelling of "Default" means "Default".
    [InlineData("Style: Default,Upper Default,0,0\nStyle: Main,Main Font,0,0\n", "main", "Upper Default", 400)]
    [InlineData("Style: default,Lower Default,0,0\nStyle: Default,Upper Default,0,0\n", "default", "Upper Default", 400)]
    // Leading '*' is dropped from both names; '@' is part of the name.
    [InlineData("Style: Default,Upper Default,0,0\nStyle: **Main,Main Font,0,0\n", "*Main", "Main Font", 400)]
    [InlineData("Style: Default,Upper Default,0,0\nStyle: @Main,Main Font,0,0\n", "Main", "Upper Default", 400)]
    [InlineData("Style: Default,Upper Default,0,0\nStyle: @Main,Main Font,0,0\n", "@Main", "Main Font", 400)]
    // Without any "Default" style libass falls back to its built-in one: Arial at weight 200.
    [InlineData("Style: Main,Main Font,0,0\n", "Missing", "Arial", 200)]
    public void ExtractUsedCharacters_ShouldResolveEventStylesAsLibass(string styles, string eventStyle, string fontName, int weight)
    {
        WriteAss("[V4+ Styles]\nFormat: Name, Fontname, Bold, Italic\n" + styles + "[Events]\nFormat: Style, Text\nDialogue: " + eventStyle + ",A");

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.Equal(new FontDescriptor(fontName, weight, false, false), Assert.Single(result).Key);
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldResolveEventStylesInFileOrderButResetsAgainstAllStyles()
    {
        // An event only sees the styles above it, but \r is resolved when rendering, after the whole file is read.
        WriteAss("[V4+ Styles]\nFormat: Name, Fontname, Bold, Italic\nStyle: Main,Early Font,0,0\n"
            + "[Events]\nFormat: Style, Text\nDialogue: Main,A\nDialogue: Late,B{\\rLate}C\n"
            + "[V4+ Styles]\nStyle: Main,Late Main Font,0,0\nStyle: Late,Late Font,0,0\n"
            + "[Events]\nDialogue: Main,D");

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.Equal(new uint[] { 'A' }, result[new FontDescriptor("Early Font", null, false, false)]);
        Assert.Equal(new uint[] { 'B' }, result[new FontDescriptor("Arial", 200, false, false)]);
        Assert.Equal(new uint[] { 'C' }, result[new FontDescriptor("Late Font", null, false, false)]);
        Assert.Equal(new uint[] { 'D' }, result[new FontDescriptor("Late Main Font", null, false, false)]);
    }

    [Theory]
    // libass keeps only whether Bold and Italic are non-zero.
    [InlineData("600", "0", true, false)]
    [InlineData("-1", "-1", true, true)]
    [InlineData("1", "5", true, true)]
    [InlineData("0", "0", false, false)]
    [InlineData("abc", "&H0", false, false)]
    [InlineData("&H1", "0x0", true, false)]
    public void ExtractUsedCharacters_ShouldReadStyleBoldAndItalicAsFlags(string bold, string italic, bool isBold, bool isItalic)
    {
        WriteAss($"[V4+ Styles]\nFormat: Name, Fontname, Bold, Italic\nStyle: Default,Example,{bold},{italic}\n[Events]\nFormat: Style, Text\nDialogue: Default,A");

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.Equal(new FontDescriptor("Example", null, isBold, isItalic), Assert.Single(result).Key);
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldMergeRequestsThatAskForTheSameFont()
    {
        // libass asks for weight 400 for \b0 and \b400, 700 for \b1 and \b700, and matches families ignoring case.
        var result = ParseOverride(@"{\b400}A{\b0}B{\b700}C{\b1}D{\fnarial\b0}E{\fnARIAL\b1}F");

        Assert.Equal(2, result.Count);
        Assert.True(result[new FontDescriptor("Arial", null, false, false)].SetEquals(['A', 'B', 'E']));
        Assert.True(result[new FontDescriptor("Arial", null, true, false)].SetEquals(['C', 'D', 'F']));
        Assert.Equal("Arial", result.Keys.First().FontName);
    }

    [Theory]
    // Section headers are case-insensitive prefixes; line keywords are case-sensitive.
    [InlineData("[events] trailing\nFormat: Style, Text\nDialogue: Default,A", true)]
    [InlineData("[Events]\nFormat: Style, Text\ndialogue: Default,A", false)]
    [InlineData("[Events]\nFormat: Style, Text\nComment: Default,A", false)]
    // An unknown section does not end the current one.
    [InlineData("[Events]\nFormat: Style, Text\n[Aegisub Extradata]\nDialogue: Default,A", true)]
    // An event that runs out of fields before Text is discarded.
    [InlineData("[Events]\nFormat: Layer, Style, Text\nDialogue: 0", false)]
    [InlineData("[Events]\nFormat: Style, Layer\nDialogue: Default,A", false)]
    public void ExtractUsedCharacters_ShouldReadLinesAsLibass(string events, bool used)
    {
        WriteAss(OverrideStyles + events);

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.Equal(used, result.Count > 0);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ExtractUsedCharacters_ShouldSplitLinesOnEitherLineBreak(string newLine)
    {
        WriteAss((OverrideStyles + "[Events]\nFormat: Style, Text\nDialogue: Alt,A\nDialogue: Default,B").Replace("\n", newLine, StringComparison.Ordinal));

        var result = _parser.ExtractUsedCharacters(_tempFile);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldStopAtNulInAScriptButReadPastOneInAFile()
    {
        const string Script = OverrideStyles + "[Events]\nFormat: Style, Text\nDialogue: Default,A\0B\nDialogue: Alt,C";
        WriteAss(Script);

        // libass stops there, so the NUL characters of a file are left out of the script made from it.
        Assert.Equal(new uint[] { 'A' }, Assert.Single(_parser.ExtractUsedCharacters(Script, TestContext.Current.CancellationToken)).Value);
        Assert.Equal([['A', 'B'], ['C']], _parser.ExtractUsedCharacters(_tempFile).Values.Select(characters => characters.Order().Select(character => (char)character).ToArray()));
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldParseSurrogatePairsCorrectly()
    {
        var assContent = @"
[V4+ Styles]
Format: Name, Fontname
Style: Default,Arial

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,𠮷野家
";
        WriteAss(assContent);

        var result = _parser.ExtractUsedCharacters(_tempFile);

        var desc = new FontDescriptor("Arial", null, false, false);
        Assert.True(result.TryGetValue(desc, out var codepoints));

        // '𠮷' is U+20BB7 (134071 in decimal)
        Assert.Contains((uint)0x20BB7, codepoints);
        // '野' is U+91CE
        Assert.Contains((uint)'野', codepoints);
        // '家' is U+5BB6
        Assert.Contains((uint)'家', codepoints);

        // Should not contain the high/low surrogate parts independently
        Assert.DoesNotContain((uint)0xD842, codepoints);
        Assert.DoesNotContain((uint)0xDFB7, codepoints);
    }

    [Theory]
    [InlineData("gb18030", "方正准圆_GBK", "我们今天去公园散步，天气非常好。你好世界，这是一个测试字幕。")]
    [InlineData("big5", "微軟正黑體", "我們今天去公園散步，天氣非常好。你好世界，這是一個測試字幕。")]
    [InlineData("shift_jis", "ＭＳ ゴシック", "今日はとても良い天気ですね。公園に行きましょう。こんにちは、世界。")]
    public void ExtractUsedCharacters_ShouldDecodeLegacyCharsets(string charset, string fontName, string text)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(charset)!;
        File.WriteAllBytes(_tempFile, encoding.GetBytes("[V4+ Styles]\r\nFormat: Name, Fontname\r\nStyle: Default," + fontName + "\r\n[Events]\r\nFormat: Style, Text\r\nDialogue: Default," + text + "\r\n"));

        var result = _parser.ExtractUsedCharacters(_tempFile);

        var entry = Assert.Single(result);
        Assert.Equal(fontName, entry.Key.FontName);
        Assert.True(new HashSet<uint>(text.Select(c => (uint)c)).SetEquals(entry.Value));
    }

    [Theory]
    [InlineData("Default,A", false)]
    [InlineData("Unknown,A", true)] // No style is named Default, so libass falls back to its built-in one.
    [InlineData("Unknown,{\\fnArial}A", false)]
    [InlineData("Unknown,{\\fnArial}{\\fn}A", true)]
    [InlineData("Unknown,{\\rMain}A", false)]
    [InlineData("Main,{\\rDefault}A", true)]
    [InlineData("Unknown,{\\p1}m 0 0", false)] // Nothing is looked up in the font.
    public void DrawsUnnamedFont_ShouldFindTextInAFamilyTheScriptDoesNotName(string fields, bool expected)
    {
        var defaultStyle = fields.StartsWith("Default", StringComparison.Ordinal) ? "Style: Default,Arial\n" : string.Empty;
        var script = "[V4+ Styles]\nFormat: Name, Fontname\nStyle: Main,Arial\n" + defaultStyle + "[Events]\nFormat: Style, Text\nDialogue: " + fields;

        Assert.Equal(expected, AssDocumentParser.DrawsUnnamedFont(script, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DrawsUnnamedFont_ShouldFindAStyleWhoseFormatHasNoFontname()
    {
        const string Script = "[V4+ Styles]\nFormat: Name, Bold\nStyle: Main,0\n[Events]\nFormat: Style, Text\nDialogue: Main,A";

        Assert.True(AssDocumentParser.DrawsUnnamedFont(Script, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ExtractUsedCharacters_ShouldReadEveryTagOfALongUnclosedTransition()
    {
        // libass reads the arguments of an unclosed \t( as tags of the block, each time to its end.
        const int Count = 20_000;
        var chain = string.Concat(Enumerable.Range(0, Count).Select(index => $"\\t(\\fnFont{index}"));

        var result = ParseOverride("{\\t(\\b1)" + chain + "}A{\\t(\\fnLast)}B");

        Assert.Equal([$"Font{Count - 1}:700:A", "Last:700:B"], result.Select(pair => $"{pair.Key.FontName}:{pair.Key.Weight}:{(char)pair.Value.Single()}").Order());
    }

    private Dictionary<FontDescriptor, HashSet<uint>> ParseOverride(string text)
    {
        WriteAss(OverrideStyles + "[Events]\nFormat: Style, Text\nDialogue: Default," + text);
        return _parser.ExtractUsedCharacters(_tempFile);
    }
}
