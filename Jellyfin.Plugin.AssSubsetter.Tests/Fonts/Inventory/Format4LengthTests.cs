using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class Format4LengthTests
{
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    [Theory]
    [InlineData(0)]
    [InlineData(0xFFFE - 44)] // The glyph IDs end at 0xFFFE, as near 64 KiB as a length reaches.
    public void SubsetSource_ShouldDeclareTheLengthTheGlyphIdLookupsReachAndChangeNothingElse(int padding)
    {
        var cmap = CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x20, 1), (0x21, 3)], padding);
        var face = OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0];

        var repaired = OpenTypeFontReader.Read(Assert.IsType<SubsetSource>(SubsetSource.For(face)).Data).Faces[0];

        Assert.Equal(face.Tables.Keys.Order(), repaired.Tables.Keys.Order());
        Assert.All(face.Tables.Values.Where(table => table.Tag != _cmapTag), table => Assert.Equal(table.Data.ToArray(), repaired.Tables[table.Tag].Data.ToArray()));
        var expected = cmap.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(12 + 2), (ushort)(cmap.Length - 12));
        Assert.Equal(expected, repaired.Tables[_cmapTag].Data.ToArray());
        Assert.Equal(FontFaceInspector.Inspect(face).UnicodeMappings.OrderBy(pair => pair.Key), FontFaceInspector.Inspect(repaired).UnicodeMappings.OrderBy(pair => pair.Key));
    }

    [Theory]
    [InlineData(0)] // The subtable declares the length it uses.
    [InlineData(0xFFFE - 32)] // Its glyph ID lies past 64 KiB, which the Face's inspection refuses the subtable for.
    public void SubsetSource_ShouldLeaveAFaceNoLengthMakesHarfBuzzReadAsFreeTypeDoes(int padding)
    {
        var cmap = CmapTables.Format4ThroughGlyphArray((3, 1), padding == 0 ? 0 : 4, [(0x20, 1)], padding);

        Assert.Null(SubsetSource.For(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]));
    }

    [Fact]
    public void SubsetSource_ShouldCopyOnlyTheRequestedFaceOfACollection()
    {
        var collection = TestFontBuilder.Collection(
            GeneratedAnalysisFont.Create(),
            GeneratedAnalysisFont.Create(CmapTables.Format4ThroughGlyphArray((3, 1), 4, [(0x20, 1)])));

        Assert.Null(SubsetSource.For(collection, 0));
        Assert.Null(SubsetSource.For(collection, 2));
        Assert.Null(SubsetSource.For([1, 2, 3], 0));
        var repaired = OpenTypeFontReader.Read(Assert.IsType<SubsetSource>(SubsetSource.For(collection, 1)).Data);
        Assert.False(repaired.IsCollection);
        Assert.Equal([(0x20u, (ushort)1)], FontFaceInspector.Inspect(repaired.Faces[0]).UnicodeMappings.Select(pair => (pair.Key, pair.Value)));
    }
}
