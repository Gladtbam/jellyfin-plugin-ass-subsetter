using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class LibassFontVerifierTests
{
    private const string ProbeFamily = "AssSubsetterQualityProbe";
    private const uint TypeOneScaler = 0x74797031; // 'typ1'

    [Fact]
    public void StandaloneProbeFace_ShouldBeTheRenamedStandaloneCopyOfEachFace()
    {
        // The Mac-only names grow the name table when renamed, and the tables after it move.
        var macNames = NameTable(TestFontBuilder.Sfnt().WithNameRecords((1, 0, 0, 1, "Mac Only"), (1, 0, 0, 4, "Mac Only Regular")));
        var collection = TestFontBuilder.Collection(
            GeneratedAnalysisFont.Create(),
            GeneratedAnalysisFont.Create(modify: tables => tables["name"] = macNames));
        var container = OpenTypeFontReader.Read(collection);

        for (var index = 0; index < container.Faces.Count; index++)
        {
            var expected = FontNameRewriter.RenameFontFamily(StandaloneFace.Copy(container.Faces[index])!, ProbeFamily);

            Assert.NotNull(expected);
            Assert.Equal(expected, LibassFontVerifier.StandaloneProbeFace(collection, index));
        }
    }

    [Fact]
    public void StandaloneProbeFace_ShouldRejectFacesTheRenamerCannotRename()
    {
        Assert.Null(LibassFontVerifier.StandaloneProbeFace(GeneratedAnalysisFont.Create(modify: tables => tables.Remove("name")), 0));
        Assert.Null(LibassFontVerifier.StandaloneProbeFace(GeneratedAnalysisFont.Create(modify: tables => tables["name"] = [0, 0, 0]), 0));
        Assert.Null(LibassFontVerifier.StandaloneProbeFace(TestFontBuilder.Sfnt().WithScalerType(TypeOneScaler).WithHead(0).WithName("Type One").Build(), 0));
        Assert.Null(LibassFontVerifier.StandaloneProbeFace(GeneratedAnalysisFont.Create(), 1));
        Assert.Null(LibassFontVerifier.StandaloneProbeFace([1, 2, 3], 0));
    }

    private static byte[] NameTable(TestFontBuilder builder)
        => OpenTypeFontReader.Read(builder.Build()).Faces[0].Tables[OpenTypeTag.FromString("name")].Data.ToArray();
}
