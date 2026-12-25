using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core.Script;

public sealed class AssFontReferenceRewriterTests
{
    private const string Styles = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,Old,20\n";
    private const string Events = "[Events]\nFormat: Layer, Start, End, Style, Text\n";
    private const string Dialogue = "Dialogue: 0,0:00:00.00,0:00:01.00,Default,";

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Rewrite_ShouldRenameFontsWithEveryLineEndingLibassAccepts(string newline)
    {
        // libass ends a line at CR or LF, so a file saved with classic Mac line endings still has separate lines.
        var content = (Styles + Events + Dialogue + @"{\fnOld}A" + "\n").ReplaceLineEndings(newline);

        Assert.Equal(content.Replace("Old", "NEW", StringComparison.Ordinal), Rewrite(content));
    }

    [Fact]
    public void Rewrite_ShouldKeepMixedLineEndingsAsTheyWere()
    {
        const string Content = "[V4+ Styles]\r\nFormat: Name, Fontname\rStyle: Default,Old\n[Events]\r\n"
            + "Format: Style, Text\rDialogue: Default,{\\fnOld}A\r\n\nDialogue: Default,B\r";

        Assert.Equal(Content.Replace("Old", "NEW", StringComparison.Ordinal), Rewrite(Content));
    }

    [Theory]
    [InlineData(@"{\t(0,100,\fnOld)}A", @"{\t(0,100,\fnNEW)}A")]
    [InlineData(@"{\t(\t(\fnOld))}A", @"{\t(\t(\fnNEW))}A")]
    [InlineData(@"{\fn @Old}A", @"{\fn @NEW}A")]
    [InlineData(@"{\fnOld  \b1}A", @"{\fnNEW  \b1}A")]
    [InlineData(@"{\fnOLD}A{\fnold}B", @"{\fnNEW}A{\fnNEW}B")]
    [InlineData(@"{\fnOther (Old)}A", @"{\fnOther (NEW)}A")]
    [InlineData(@"{\fnOldish}A", @"{\fnOldish}A")]
    [InlineData(@"{\FNOld}A", @"{\FNOld}A")]
    [InlineData(@"{\fn0}A", @"{\fn0}A")]
    [InlineData(@"\{\fnOld}A", @"\{\fnOld}A")]
    [InlineData(@"{\fnOld", @"{\fnOld")]
    public void Rewrite_ShouldRenameFontTagsWhereLibassReadsThem(string text, string expected)
    {
        var content = Styles.Replace("Old", "Arial", StringComparison.Ordinal) + Events + Dialogue + text + "\n";

        AssertRewritten(content.Replace(text, expected, StringComparison.Ordinal), content);
    }

    [Theory]
    [InlineData("Style: Default,Old,20", "Style: Default,NEW,20")]
    [InlineData("Style: Default,  old  ,20", "Style: Default,  NEW,20")]
    [InlineData("Style: Default,@Old,20", "Style: Default,@NEW,20")]
    [InlineData("Style: Default,Old Sans,20", "Style: Default,Old Sans,20")]
    public void Rewrite_ShouldRenameStyleFontsAsLibassReadsThem(string style, string expected)
    {
        var content = "[V4+ Styles]\nFormat: Name, Fontname, Fontsize\n" + style + "\n" + Events + Dialogue + "A\n";

        AssertRewritten(content.Replace(style, expected, StringComparison.Ordinal), content);
    }

    [Fact]
    public void Rewrite_ShouldUseTheStyleFormatLine()
    {
        const string Content = "[V4+ Styles]\nFormat: Fontname, Name, Fontsize\nStyle: Old,Old,20\n" + Events + Dialogue + "A\n";

        AssertRewritten("[V4+ Styles]\nFormat: Fontname, Name, Fontsize\nStyle: NEW,Old,20\n" + Events + Dialogue + "A\n", Content);
    }

    [Fact]
    public void Rewrite_ShouldLeaveLinesLibassDoesNotRenderUnchanged()
    {
        const string Content = Styles + Events
            + "Comment: 0,0:00:00.00,0:00:01.00,Default,{\\fnOld}A\n"
            + "; Dialogue: 0,0:00:00.00,0:00:01.00,Default,{\\fnOld}A\n"
            + "[Fonts]\nDialogue: 0,0:00:00.00,0:00:01.00,Default,{\\fnOld}A\n";

        AssertRewritten(Content.Replace("Default,Old,20", "Default,NEW,20", StringComparison.Ordinal), Content);
    }

    [Fact]
    public void Rewrite_ShouldKeepReadingEventsAfterAnUnknownSection()
    {
        // libass only switches sections at the headers it knows, so these events are still rendered.
        const string Content = Styles + Events + "[Aegisub Project Garbage]\nDialogue: 0,0:00:00.00,0:00:01.00,Default,{\\fnOld}A\n";

        AssertRewritten(Content.Replace("Old", "NEW", StringComparison.Ordinal), Content);
    }

    [Fact]
    public void Rewrite_ShouldReturnTheSameContentWhenNothingIsRenamed()
    {
        const string Content = Styles + Events + Dialogue + @"{\fnOther}A" + "\n";

        Assert.Same(Content, AssFontReferenceRewriter.Rewrite(Content, new Dictionary<string, string> { ["Missing"] = "NEW" }));
    }

    // Line endings have their own tests; CRLF, which the rewriter always wrote before, keeps these about names alone.
    private static void AssertRewritten(string expected, string content)
        => Assert.Equal(expected.ReplaceLineEndings("\r\n"), Rewrite(content.ReplaceLineEndings("\r\n")));

    private static string Rewrite(string content)
        => AssFontReferenceRewriter.Rewrite(content, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Old"] = "NEW" });
}
