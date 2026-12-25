using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FreeTypeTrickyFontsTests
{
    [Theory]
    [InlineData("DFKai-SB", "DFKai-SB")]
    [InlineData("PMingLiU", "MingLiU")]
    [InlineData("ABCD1234-MingLiU", "MingLiU")]
    [InlineData("DFHei-Md-HK-BF", "DFHei")]
    [InlineData("mingliu", null)]
    [InlineData("Arial", null)]
    [InlineData("", null)]
    public void Match_ShouldFindTheNamesFreeTypeRecognisesAsSubstrings(string familyName, string? expected)
    {
        Assert.Equal(expected, FreeTypeTrickyFonts.Match(familyName));
    }

    [Fact]
    public void BorrowedName_ShouldBeOneFreeTypeRecognisesAfterAPrefix()
    {
        Assert.Equal(FreeTypeTrickyFonts.BorrowedName, FreeTypeTrickyFonts.Match("ABCD1234-" + FreeTypeTrickyFonts.BorrowedName));
    }

    [Theory]
    [InlineData("DFKai-SB", true)]
    [InlineData("MingLiU", true)]
    [InlineData("Ming(for ISO10646)", false)]
    [InlineData("HuaTianKaiTi?", false)]
    public void CanFollowFamilyName_ShouldRefuseNamesThatWouldBreakAnOverrideTag(string name, bool expected)
    {
        Assert.Equal(expected, FreeTypeTrickyFonts.CanFollowFamilyName(name));
    }

    [Fact]
    public void IsTricky_ShouldReadFreeTypesFaceFlag()
    {
        Assert.SkipUnless(FreeTypeNative.IsAvailable, "FreeType is not installed.");

        Assert.True(FreeTypeNative.IsTricky(Named("SHAREDFAMILY-DFKai-SB"), 0));
        Assert.False(FreeTypeNative.IsTricky(Named("SHAREDFAMILY"), 0));
        Assert.False(FreeTypeNative.IsTricky([], 0));
    }

    internal static byte[] Named(string family, Action<SortedDictionary<string, byte[]>>? modify = null)
    {
        var names = TestFontBuilder.Sfnt().WithNames((1, family), (2, "Regular"), (6, family)).Build();
        return GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["name"] = OpenTypeFontReader.Read(names).Faces[0].Tables[OpenTypeTag.FromString("name")].Data.ToArray();
            modify?.Invoke(tables);
        });
    }
}
