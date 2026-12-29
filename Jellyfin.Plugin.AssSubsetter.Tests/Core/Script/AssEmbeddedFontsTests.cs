using System.Text;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core.Script;

public sealed class AssEmbeddedFontsTests
{
    // A font's length decides whether its last group has 2, 3 or 4 characters.
    [Theory]
    [InlineData("Kai")]
    [InlineData("Kai A")]
    [InlineData("Kai AB")]
    [InlineData("Kai ABC")]
    public async Task ReadNames_ShouldFindEveryNameOfEveryEmbeddedFont(string family)
    {
        var script = "[Script Info]\n[Fonts]\n"
            + await EmbedAsync("first.ttf", TestFontBuilder.Sfnt().WithNames((1, family), (4, family + " Bold"), (6, "Kai-Bold"), (16, "Kai Type")).Build())
            + await EmbedAsync("second.ttf", TestFontBuilder.Sfnt().WithName("Song").Build())
            + "[Events]\nfontname: not-a-font\n";

        var names = AssEmbeddedFonts.ReadNames(script);

        Assert.Equal(new[] { family, family + " Bold", "Kai-Bold", "Kai Type", "Song" }.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
        Assert.Contains(family.ToUpperInvariant(), names);
    }

    [Fact]
    public async Task ReadNames_ShouldIgnoreBrokenFontsAndKeepTheOthers()
    {
        var font = TestFontBuilder.Sfnt().WithName("Song").Build();
        var script = "[fonts]\nstray data\nfontname: empty.ttf\nfontname: text.ttf\n!!!!!\nfontname: truncated.ttf\n"
            + Encode(font[..(font.Length / 2)])
            + await EmbedAsync("good.ttf", font);

        Assert.Equal(["Song"], AssEmbeddedFonts.ReadNames(script));
    }

    [Fact]
    public void ReadNames_ShouldRejectAFontWithOneCharacterLeftOver()
    {
        var font = TestFontBuilder.Sfnt().WithName("Song").Build();
        var encoded = "[Fonts]\nfontname: song.ttf\n" + Encode([.. font, .. new byte[(3 - (font.Length % 3)) % 3]]);

        Assert.Equal(["Song"], AssEmbeddedFonts.ReadNames(encoded));
        Assert.Empty(AssEmbeddedFonts.ReadNames(encoded + "!\n"));
    }

    [Fact]
    public async Task ReadNames_ShouldReadOnlyTheFontsSection()
    {
        var font = await EmbedAsync("song.ttf", TestFontBuilder.Sfnt().WithName("Song").Build());

        Assert.Empty(AssEmbeddedFonts.ReadNames("[Graphics]\n" + font + "[Fonts]\n[Events]\n" + font));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Script Info]\n[Events]\nDialogue: 0\n")]
    [InlineData("[Fonts]\n")]
    public void ReadNames_ShouldFindNothingWithoutFonts(string script) => Assert.Empty(AssEmbeddedFonts.ReadNames(script));

    private static async Task<string> EmbedAsync(string fileName, byte[] font)
    {
        await using var writer = new StringWriter { NewLine = "\n" };
        await AssFontSection.WriteFontAsync(writer, font, TestContext.Current.CancellationToken);
        return $"fontname: {fileName}\n{writer}\n";
    }

    private static string Encode(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder();
        foreach (var group in data.ToArray().Chunk(3).Where(group => group.Length == 3))
        {
            var value = (group[0] << 16) | (group[1] << 8) | group[2];
            text.Append((char)((value >> 18) + 33)).Append((char)(((value >> 12) & 63) + 33)).Append((char)(((value >> 6) & 63) + 33)).Append((char)((value & 63) + 33));
        }

        return text.Append('\n').ToString();
    }
}
