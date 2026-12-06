using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class SkiaFaceLoaderTests
{
    private static readonly uint _nameTag = OpenTypeTag.FromString("name");

    [Fact]
    public void CopyFace_ShouldHoldTheCollectionFacesTablesByteForByte()
    {
        var collection = TestFontBuilder.Collection(GeneratedAnalysisFont.Create(), DefaultFont());
        var face = OpenTypeFontReader.Read(collection).Faces[1];

        var copy = OpenTypeFontReader.Read(Assert.IsType<byte[]>(SkiaFaceLoader.CopyFace(face)));

        Assert.False(copy.IsCollection);
        var standalone = Assert.Single(copy.Faces);
        Assert.Equal(face.ScalerType, standalone.ScalerType);
        Assert.Equal(face.Tables.Keys.Order(), standalone.Tables.Keys.Order());
        Assert.All(face.Tables.Values, table =>
        {
            var copied = standalone.Tables[table.Tag];
            Assert.Equal(table.Checksum, copied.Checksum);
            Assert.Equal(table.Data.ToArray(), copied.Data.ToArray());
            Assert.Equal(0, copied.Offset % 4);
        });
        Assert.Equal(FontFingerprintBuilder.BuildStrictFingerprint(face).ToArray(), FontFingerprintBuilder.BuildStrictFingerprint(standalone).ToArray());
    }

    [Fact]
    public void CopyFace_ShouldKeepOneCopyOfTablesThatShareARange()
    {
        // Some fonts point two tags, such as bdat and EBDT, at the same bytes.
        var source = new byte[96];
        Random.Shared.NextBytes(source);
        var face = Face(source, ("EBDT", 16, 64), ("bdat", 16, 64), ("head", 80, 16));

        var copy = Assert.IsType<byte[]>(SkiaFaceLoader.CopyFace(face));

        var standalone = OpenTypeFontReader.Read(copy).Faces[0];
        Assert.Equal(standalone.Tables[OpenTypeTag.FromString("EBDT")].Offset, standalone.Tables[OpenTypeTag.FromString("bdat")].Offset);
        Assert.Equal(source.AsSpan(16, 64).ToArray(), standalone.Tables[OpenTypeTag.FromString("bdat")].Data.ToArray());
        Assert.Equal(source.AsSpan(80, 16).ToArray(), standalone.Tables[OpenTypeTag.FromString("head")].Data.ToArray());
        Assert.Equal(12 + (3 * 16) + 64 + 16, copy.Length);
    }

    [Fact]
    public void CopyFace_ShouldRefuseTablesThatOverlapBeyondTheBytesTheySpan()
    {
        // A crafted directory could otherwise make a small file expand into a copy many times its size.
        var source = new byte[128];
        var face = Face(source, ("glyf", 0, 128), ("loca", 1, 127), ("hmtx", 2, 126));

        Assert.Null(SkiaFaceLoader.CopyFace(face));
        Assert.Null(SkiaFaceLoader.OpenStandalone(face));
    }

    [Fact]
    public void OpenStandalone_ShouldOpenTheSameFaceAsSkiaOpensByIndex()
    {
        var first = GeneratedAnalysisFont.Create();
        var second = DefaultFont();
        var collection = TestFontBuilder.Collection(first, second);
        var faces = OpenTypeFontReader.Read(collection).Faces;
        using var data = SKData.CreateCopy(collection);
        using var byIndex = SKTypeface.FromData(data, 1);
        using var standalone = SkiaFaceLoader.OpenStandalone(faces[1]);
        using var opened = SkiaFaceLoader.Open(data, faces[1]);

        Assert.NotNull(standalone);
        Assert.NotNull(opened);
        Assert.Equal(faces[1].Tables[_nameTag].Data.ToArray(), standalone.GetTableData(_nameTag));
        Assert.Equal(faces[1].Tables[_nameTag].Data.ToArray(), opened.GetTableData(_nameTag));
        if (OperatingSystem.IsMacOS())
        {
            // The reason the loader exists: if this starts to pass, CoreText-backed Skia opens collection indexes itself.
            Assert.Null(byIndex);
            return;
        }

        // Where Skia opens the index itself, the standalone copy must give it the very same Face.
        Assert.NotNull(byIndex);
        Assert.Equal(byIndex.GetTableData(_nameTag), standalone.GetTableData(_nameTag));
        Assert.Equal(byIndex.GlyphCount, standalone.GlyphCount);
        Assert.Equal(byIndex.UnitsPerEm, standalone.UnitsPerEm);
        using var byIndexFont = new SKFont(byIndex, byIndex.UnitsPerEm);
        using var standaloneFont = new SKFont(standalone, standalone.UnitsPerEm);
        foreach (var character in "AaGg0@")
        {
            var glyph = byIndex.GetGlyph(character);
            Assert.NotEqual(0, glyph);
            Assert.Equal(glyph, standalone.GetGlyph(character));
            using var byIndexPath = byIndexFont.GetGlyphPath(glyph);
            using var standalonePath = standaloneFont.GetGlyphPath(glyph);
            Assert.Equal(byIndexPath?.ToSvgPathData(), standalonePath?.ToSvgPathData());
        }
    }

    [Fact]
    public void Open_ShouldOpenTheFirstFaceOfACollectionByIndex()
    {
        var collection = TestFontBuilder.Collection(DefaultFont(), GeneratedAnalysisFont.Create());
        var face = OpenTypeFontReader.Read(collection).Faces[0];
        using var data = SKData.CreateCopy(collection);

        using var typeface = SkiaFaceLoader.Open(data, face);

        Assert.NotNull(typeface);
        Assert.Equal(face.Tables[_nameTag].Data.ToArray(), typeface.GetTableData(_nameTag));
    }

    private static OpenTypeFace Face(byte[] source, params (string Tag, int Offset, int Length)[] tables)
    {
        var memory = new ReadOnlyMemory<byte>(source);
        return new OpenTypeFace(
            1,
            0,
            0x00010000,
            tables.ToDictionary(
                table => OpenTypeTag.FromString(table.Tag),
                table => new OpenTypeTable(OpenTypeTag.FromString(table.Tag), 0, table.Offset, table.Length, memory.Slice(table.Offset, table.Length))));
    }

    private static byte[] DefaultFont()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }
}
