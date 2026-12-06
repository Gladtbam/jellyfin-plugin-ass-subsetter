using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class SkiaFaceLoaderTests
{
    private static readonly uint _nameTag = OpenTypeTag.FromString("name");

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

    private static byte[] DefaultFont()
    {
        using var stream = SKTypeface.Default.OpenStream();
        using var data = SKData.Create(stream);
        return data.ToArray();
    }
}
