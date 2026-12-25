using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class RuntimeFontIndexInstanceTests
{
    private static readonly uint _weightTag = OpenTypeTag.FromString("wght");
    private static readonly uint _italicTag = OpenTypeTag.FromString("ital");
    private static readonly FontVariationAxis _weightAxis = new(_weightTag, 150, 400, 700, 0, 256);

    [Theory]
    [InlineData("MiSans Semibold")]
    [InlineData("MiSans-Semibold")]
    [InlineData("misans  semibold")]
    public void Resolve_ShouldFindANamedInstanceByItsFullOrPostScriptName(string name)
    {
        var index = new RuntimeFontIndex([MiSans()]);

        // A bold request draws the named instance, as libass draws a full-name match, and fakes bold on top.
        var face = index.Find(new FontDescriptor(name, 700, true, false));

        Assert.NotNull(face);
        Assert.Equal((1, 600, "Semibold"), (face.Instance?.Index, face.Weight, face.StyleName));
        Assert.Equal([new FontAxisLocation(_weightTag, 600)], face.Instance!.Coordinates);
    }

    [Theory]
    [InlineData(400, FontNamedInstance.DefaultIndex, 400)]
    [InlineData(500, FontNamedInstance.DefaultIndex, 400)]
    [InlineData(600, 1, 600)]
    [InlineData(700, 2, 700)]
    [InlineData(900, 2, 700)]
    public void Resolve_ShouldRankAFamilyRequestByTheNearestInstance(int weight, int expectedIndex, float expectedWeight)
    {
        var index = new RuntimeFontIndex([MiSans()]);

        var face = index.Find(new FontDescriptor("MiSans", weight, false, false));

        Assert.NotNull(face?.Instance);
        Assert.Equal(expectedIndex, face.Instance.Index);
        Assert.Equal([new FontAxisLocation(_weightTag, expectedWeight)], face.Instance.Coordinates);
    }

    [Fact]
    public void Resolve_ShouldFindTheDefaultInstanceByTheNamesOfAnInstanceAtTheDefault()
    {
        var index = new RuntimeFontIndex([MiSans()]);

        var face = index.Find(new FontDescriptor("MiSans Book", 700, true, false));

        Assert.Equal(FontNamedInstance.DefaultIndex, face?.Instance?.Index);
    }

    [Fact]
    public void Resolve_ShouldPreferAnItalicInstanceForAnItalicRequest()
    {
        var italicAxis = new FontVariationAxis(_italicTag, 0, 0, 1, 0, 257);
        var face = Variable(1, "Example", [_weightAxis, italicAxis], Named(0, "Example", "Italic", 400, [400, 1], italic: true));
        var index = new RuntimeFontIndex([face]);

        Assert.Equal(0, index.Find(new FontDescriptor("Example", 400, false, true))?.Instance?.Index);
        Assert.Equal(FontNamedInstance.DefaultIndex, index.Find(new FontDescriptor("Example", 400, false, false))?.Instance?.Index);
    }

    [Fact]
    public void Resolve_ShouldRankAWeightRangeByTheNearestWeightItReachesAndPinIt()
    {
        var range = Variable(1, "Example", [new FontVariationAxis(_weightTag, 100, 400, 900, 0, 256)]);
        var medium = new RuntimeFontFace(2, "/fonts/medium.ttf", 0, "Example", "Medium", ["Example Medium"], 500, 5, 0, false, false, "TrueType", 0, false);
        var index = new RuntimeFontIndex([range, medium]);

        // By its default weight of 400 the range would lose to the static Medium.
        var heavy = index.Find(new FontDescriptor("Example", 800, false, false));
        var black = index.Find(new FontDescriptor("Example", 950, false, false));

        Assert.Equal((1L, FontNamedInstance.WeightIndex, 800), (heavy?.FaceId, heavy?.Instance?.Index, heavy?.Weight));
        Assert.Equal([new FontAxisLocation(_weightTag, 800)], heavy!.Instance!.Coordinates);
        Assert.Equal([new FontAxisLocation(_weightTag, 900)], black?.Instance?.Coordinates);
        Assert.Same(heavy, index.Find(new FontDescriptor("Example", 800, false, false)));
    }

    [Fact]
    public void Resolve_ShouldKeepAWeightAxisOffTheWeightScaleAtItsDefaultForFamilyRequests()
    {
        // Skia's wght runs from 0.48 to 3.2, so its instances all carry the Face's own weight class.
        var axis = new FontVariationAxis(_weightTag, 0.48f, 1, 3.2f, 0, 256);
        var skia = Variable(1, "Skia", [axis], Named(0, "Skia", "Black", 400, [3.2f]), Named(1, "Skia", "Bold", 400, [1.95f]));
        var index = new RuntimeFontIndex([skia]);

        var bold = index.Find(new FontDescriptor("Skia", 700, true, false));
        var named = index.Find(new FontDescriptor("Skia Black", 400, false, false));

        Assert.Equal(FontNamedInstance.DefaultIndex, bold?.Instance?.Index);
        Assert.Equal([new FontAxisLocation(_weightTag, 1)], bold!.Instance!.Coordinates);
        Assert.Equal(0, named?.Instance?.Index);
    }

    [Fact]
    public void Resolve_ShouldNotPinARangeOffTheWeightScale()
    {
        var skia = Variable(1, "Skia", [new FontVariationAxis(_weightTag, 0.48f, 1, 3.2f, 0, 256)]);
        var index = new RuntimeFontIndex([skia]);

        Assert.Null(index.Find(new FontDescriptor("Skia", 700, true, false))?.Instance);
    }

    [Fact]
    public void Resolve_ShouldLeaveACff2FaceUnpinnedButFindItByItsInstanceNames()
    {
        var index = new RuntimeFontIndex([MiSans() with { Technology = FontFaceInspector.Cff2Technology }]);

        var named = index.Find(new FontDescriptor("MiSans Semibold", 400, false, false));
        var family = index.Find(new FontDescriptor("MiSans", 700, true, false));

        Assert.Equal(1L, named?.FaceId);
        Assert.Null(named?.Instance);
        Assert.Equal(1L, family?.FaceId);
        Assert.Null(family?.Instance);
    }

    [Fact]
    public void Resolve_ShouldLeaveSkiaAtItsDefaultInstanceForAPlainRequest()
    {
        const string Path = "/System/Library/Fonts/Supplemental/Skia.ttf";
        Assert.SkipUnless(File.Exists(Path), "Skia ships only with macOS.");
        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(File.ReadAllBytes(Path)).Faces[0]);
        var index = new RuntimeFontIndex([VariableFontFixture.Publish(inspected, 1, Path)]);

        foreach (var weight in new[] { 200, 400, 700 })
        {
            var face = index.Find(new FontDescriptor("Skia", weight, weight >= 700, false));
            Assert.Equal(FontNamedInstance.DefaultIndex, face?.Instance?.Index);
            Assert.True(RuntimeFontIndex.IsDefaultInstance(face!.Instance!, inspected.VariationAxes));
        }

        Assert.Equal("Skia Black", index.Find(new FontDescriptor("Skia Black", 400, false, false))?.Instance?.FullName);
    }

    /// <summary>A MiSans-like variable Face: Regular by default, with Semibold and Bold, and Book naming the default.</summary>
    private static RuntimeFontFace MiSans() => Variable(
        1,
        "MiSans",
        [_weightAxis],
        Named(0, "MiSans", "Book", 400, [400]),
        Named(1, "MiSans", "Semibold", 600, [600]),
        Named(2, "MiSans", "Bold", 700, [700]));

    private static RuntimeFontFace Variable(long id, string family, FontVariationAxis[] axes, params FontNamedInstance[] instances)
        => new(id, $"/fonts/{id}.ttf", 0, family, "Regular", [family + " Regular", family + "-Regular"], 400, 5, 0, false, false, "TrueType", 0, false)
        {
            NameRecords = [new OpenTypeNameRecord(3, 1, 0x409, 1, family)],
            VariationAxes = axes,
            NamedInstances = instances
        };

    private static FontNamedInstance Named(int index, string family, string style, int weight, float[] coordinates, bool italic = false) => new()
    {
        Index = index,
        SubfamilyName = style,
        FullName = family + " " + style,
        PostScriptName = family + "-" + style,
        Coordinates = [.. coordinates.Select((value, axis) => new FontAxisLocation(axis == 0 ? _weightTag : _italicTag, value))],
        Weight = weight,
        Width = 5,
        IsItalic = italic
    };
}
