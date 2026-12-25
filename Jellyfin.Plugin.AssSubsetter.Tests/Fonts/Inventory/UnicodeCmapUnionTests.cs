using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class UnicodeCmapUnionTests
{
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");

    [Fact]
    public void SubsetSource_ShouldMapACharacterOnlyThePlatform0SubtableHasThroughTheOneLibassDraws()
    {
        // As in Songti: libass draws through the Windows subtable, which lacks U+0022.
        var font = GeneratedAnalysisFont.Create(CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)]), ((3, 1), [(0x20, 0x21, 1)])));
        var face = OpenTypeFontReader.Read(font).Faces[0];

        var copy = Assert.IsType<SubsetSource>(SubsetSource.For(face));

        Assert.False(copy.KeepsHinting);
        var united = OpenTypeFontReader.Read(copy.Data).Faces[0];
        Assert.Equal([((ushort)3, (ushort)1)], Records(united));
        Assert.Equal(FontFaceInspector.Inspect(face).UnicodeMappings.OrderBy(pair => pair.Key), FontFaceInspector.Inspect(united).UnicodeMappings.OrderBy(pair => pair.Key));
        Assert.All(face.Tables.Values.Where(table => table.Tag != _cmapTag), table => Assert.Equal(table.Data.ToArray(), united.Tables[table.Tag].Data.ToArray()));

        var subset = HarfBuzzSubsetNative.SubsetFont(copy.Data, 0, [0x22], NullLogger.Instance);
        var drawn = OpenTypeFontReader.Read(Assert.IsType<byte[]>(subset)).Faces[0];
        Assert.Equal([((ushort)3, (ushort)1)], Records(drawn));
        Assert.Contains(0x22U, FontFaceInspector.Inspect(drawn).UnicodeMappings.Keys);
    }

    [Fact]
    public void SubsetSource_ShouldKeepTheGlyphLibassDrawsWhereSubtablesDisagree()
    {
        // As in Phosphate: both subtables map U+0021, to different glyphs, and only platform 0 maps U+0022.
        var face = OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)]), ((3, 1), [(0x20, 0x20, 1), (0x21, 0x21, 3)])))).Faces[0];
        Assert.DoesNotContain(0x21U, FontFaceInspector.Inspect(face).UnicodeMappings.Keys);

        var copy = Assert.IsType<SubsetSource>(SubsetSource.For(face));

        Assert.Equal(
            [(0x20U, (ushort)1), (0x21U, (ushort)3), (0x22U, (ushort)3)],
            FontFaceInspector.Inspect(OpenTypeFontReader.Read(copy.Data).Faces[0]).UnicodeMappings.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));
    }

    [Fact]
    public void SubsetSource_ShouldKeepTheVariationSequencesOfAUnitedCmap()
    {
        var variations = VariationSubtable(0x21, 3);
        var cmap = WithVariations(CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)]), ((3, 1), [(0x20, 0x21, 1)])), variations);
        var face = OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0];

        var united = OpenTypeFontReader.Read(Assert.IsType<SubsetSource>(SubsetSource.For(face)).Data).Faces[0];

        Assert.Equal([((ushort)0, (ushort)5), ((ushort)3, (ushort)1)], Records(united));
        Assert.Equal(variations, CmapReader.VariationSubtable(united.Tables[_cmapTag].Data.Span).ToArray());
        Assert.NotEmpty(FontFaceInspector.Inspect(face).VariationMappings);
        Assert.Equal(FontFaceInspector.Inspect(face).VariationMappings, FontFaceInspector.Inspect(united).VariationMappings);
    }

    [Fact]
    public void SubsetSource_ShouldUniteACmapWhoseVariationRecordPointsToAnOrdinarySubtable()
    {
        var face = OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)]), ((0, 5), [(0x20, 0x22, 1)]), ((3, 1), [(0x20, 0x21, 1)])))).Faces[0];

        var united = OpenTypeFontReader.Read(Assert.IsType<SubsetSource>(SubsetSource.For(face)).Data).Faces[0];

        Assert.Equal([((ushort)3, (ushort)1)], Records(united));
        Assert.Contains(0x22U, FontFaceInspector.Inspect(united).UnicodeMappings.Keys);
    }

    [Theory]
    [InlineData("windows-has-all")]
    [InlineData("shared-subtable")]
    [InlineData("symbol")]
    [InlineData("one-subtable")]
    [InlineData("broken-variations")]
    public void SubsetSource_ShouldLeaveACmapLibassAlreadyDrawsInFull(string variant)
    {
        var both = CmapTables.Format4(((0, 3), [(0x20, 0x21, 1)]), ((3, 1), [(0x20, 0x22, 1)]));
        if (variant == "shared-subtable")
        {
            both.AsSpan(16, 4).CopyTo(both.AsSpan(8));
        }

        var cmap = variant switch
        {
            "symbol" => CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)]), ((3, 0), [(0xF020, 0xF021, 1)])),
            "one-subtable" => CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)])),
            "broken-variations" => WithVariations(CmapTables.Format4(((0, 3), [(0x20, 0x22, 1)]), ((3, 1), [(0x20, 0x21, 1)])), [0, 14, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0]),
            _ => both
        };

        Assert.Null(SubsetSource.For(OpenTypeFontReader.Read(GeneratedAnalysisFont.Create(cmap)).Faces[0]));
    }

    private static (ushort Platform, ushort Encoding)[] Records(OpenTypeFace face)
    {
        var cmap = face.Tables[_cmapTag].Data;
        return
        [
            .. Enumerable.Range(0, BinaryPrimitives.ReadUInt16BigEndian(cmap.Span[2..]))
                .Select(index => (BinaryPrimitives.ReadUInt16BigEndian(cmap.Span[(4 + (index * 8))..]), BinaryPrimitives.ReadUInt16BigEndian(cmap.Span[(6 + (index * 8))..])))
        ];
    }

    // Adds a (0,5) record for the subtable, which goes to the end of the table.
    private static byte[] WithVariations(byte[] cmap, byte[] variations)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(2));
        var result = new byte[cmap.Length + 8 + variations.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)(count + 1));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6), 5);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), (uint)(cmap.Length + 8));
        cmap.AsSpan(4).CopyTo(result.AsSpan(12));
        for (var index = 0; index < count; index++)
        {
            var offset = result.AsSpan(16 + (index * 8));
            BinaryPrimitives.WriteUInt32BigEndian(offset, BinaryPrimitives.ReadUInt32BigEndian(offset) + 8);
        }

        variations.CopyTo(result.AsSpan(cmap.Length + 8));
        return result;
    }

    // Format 14 with one non-default sequence: the character followed by U+FE0F.
    private static byte[] VariationSubtable(byte character, byte glyph)
        => [0, 14, 0, 0, 0, 30, 0, 0, 0, 1, 0, 0xFE, 0x0F, 0, 0, 0, 0, 0, 0, 0, 21, 0, 0, 0, 1, 0, 0, character, 0, glyph];
}
