using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using static Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures.VariableFontFixture;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontNamedInstanceInspectionTests
{
    private static readonly uint _weightTag = OpenTypeTag.FromString("wght");

    [Fact]
    public void Inspect_ShouldNameEachInstanceAsFontconfigAndFreeTypeDo()
    {
        var font = Create(
            [new Axis("wght", 100, 400, 900), new Axis("wdth", 75, 100, 100)],
            [
                new Instance(260, [300, 100]),
                new Instance(2, [400, 100], 6),
                new Instance(257, [600, 100], 259),
                new Instance(258, [700, 100]),
                new Instance(261, [400, 75]),
                new Instance(999, [900, 100])
            ],
            // fontconfig sorts records by language within a platform, so the Chinese family comes first; the full
            // name still takes the English one.
            (3, 1, 0x0404, 1, "範例"),
            English(1, "Example"),
            English(2, "Regular"),
            English(6, "Example-Regular"),
            English(257, "SemiBold"),
            English(258, "Bold Italic"),
            English(259, "ExampleSB"),
            English(260, "Light"),
            English(261, "Condensed"));

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]);

        // The instance whose style has no name is left out, as fontconfig leaves it out.
        Assert.Equal(
            [
                (0, "Example Light", "Example-Light", 300, 5, false),
                (1, "Example Regular", "Example-Regular", 400, 5, false),
                (2, "Example SemiBold", "ExampleSB", 600, 5, false),
                (3, "Example Bold Italic", "Example-BoldItalic", 700, 5, true),
                (4, "Example Condensed", "Example-Condensed", 400, 3, false)
            ],
            inspected.NamedInstances.Select(instance => (instance.Index, instance.FullName, instance.PostScriptName, instance.Weight, instance.Width, instance.IsItalic)));
        Assert.Equal([new FontAxisLocation(_weightTag, 600), new FontAxisLocation(OpenTypeTag.FromString("wdth"), 100)], inspected.NamedInstances[2].Coordinates);
        Assert.Equal("SemiBold", inspected.NamedInstances[2].SubfamilyName);
    }

    [Fact]
    public void Inspect_ShouldNotScaleTheWeightByAnAxisOffTheWeightScale()
    {
        // Skia's wght runs from 0.48 to 3.2, where fontconfig's scaling would make Black weigh 1280.
        var font = Create([new Axis("wght", 0.48f, 1, 3.2f)], [new Instance(257, [3.2f])], English(1, "Skia"), English(2, "Regular"), English(257, "Black"));

        var instance = Assert.Single(FontFaceInspector.Inspect(OpenTypeFontReader.Read(font).Faces[0]).NamedInstances);

        Assert.Equal("Skia Black", instance.FullName);
        Assert.Equal(400, instance.Weight);
    }

    [Fact]
    public void Inspect_ShouldReadTheInstancesOfSanFranciscoMonoAsFontconfigListsThem()
    {
        const string Path = "/System/Library/Fonts/SFNSMono.ttf";
        Assert.SkipUnless(File.Exists(Path), "SF Mono ships only with macOS.");

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(File.ReadAllBytes(Path)).Faces[0]);

        // fc-query 2.18 lists the same full names, PostScript names and weights.
        var semibold = Assert.Single(inspected.NamedInstances, instance => instance.FullName == ".SF NS Mono Semibold");
        Assert.Equal((".SFNSMono-Semibold", 572), (semibold.PostScriptName, semibold.Weight));
        Assert.Equal(400, Assert.Single(inspected.NamedInstances, instance => instance.FullName == ".SF NS Mono Regular").Weight);
        Assert.True(RuntimeFontIndex.IsDefaultInstance(Assert.Single(inspected.NamedInstances, instance => instance.FullName == ".SF NS Mono Light"), inspected.VariationAxes));
    }

    [Fact]
    public void Inspect_ShouldReadTheInstancesOfBahnschrift()
    {
        var path = System.IO.Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "bahnschrift.ttf");
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(path), "Bahnschrift ships only with Windows.");

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(File.ReadAllBytes(path)).Faces[0]);

        var semibold = Assert.Single(inspected.NamedInstances, instance => instance.FullName == "Bahnschrift SemiBold");
        Assert.InRange(semibold.Weight, 550, 650);
    }

    [Fact]
    public void Inspect_ShouldKeepSkiasInstancesAtItsOwnWeightClass()
    {
        const string Path = "/System/Library/Fonts/Supplemental/Skia.ttf";
        Assert.SkipUnless(File.Exists(Path), "Skia ships only with macOS.");

        var inspected = FontFaceInspector.Inspect(OpenTypeFontReader.Read(File.ReadAllBytes(Path)).Faces[0]);

        var black = Assert.Single(inspected.NamedInstances, instance => instance.FullName == "Skia Black");
        Assert.Equal(3.2f, black.Coordinates.Single(location => location.Tag == _weightTag).Value, 0.01f);
        Assert.All(inspected.NamedInstances, instance => Assert.Equal(inspected.Weight, instance.Weight));
    }
}
