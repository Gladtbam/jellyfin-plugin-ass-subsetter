using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Services;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class FontFallbackIndexTests
{
    private static readonly UnicodeRange _latin = new('A', 'z');
    private static readonly UnicodeRange _cjk = new(0x4E00, 0x9FFF);

    [Fact]
    public void Plan_ShouldPreferAPlainRegularUprightFaceOverBroaderStyledOnes()
    {
        var regular = Face("regular.ttf", [_latin]);
        var index = new FontFallbackIndex(
        [
            Face("italic.ttf", [_latin, _cjk], isItalic: true),
            Face("bold.ttf", [_latin, _cjk], weight: 700),
            Face("mono.ttf", [_latin, _cjk], isFixedPitch: true),
            Face("condensed.ttf", [_latin, _cjk], width: 2),
            regular
        ]);

        var plan = index.Plan(['A', 'b'], null);

        Assert.Same(regular, Assert.Single(plan.Parts).Face);
        Assert.Empty(plan.Uncovered);
    }

    [Fact]
    public void Plan_ShouldPreferTheRuntimePreferredCopyThenTheNearestRegularThenTheBroadest()
    {
        var narrow = Face("a-narrow.ttf", [_latin]);
        var broad = Face("b-broad.ttf", [_latin, _cjk]);
        var light = Face("c-light.ttf", [_latin, _cjk], weight: 350);
        var preferred = Face("d-preferred.ttf", [_latin], preferred: true);

        Assert.Same(broad, new FontFallbackIndex([narrow, broad, light]).Plan(['A'], null).Parts.Single().Face);
        Assert.Same(preferred, new FontFallbackIndex([narrow, broad, light, preferred]).Plan(['A'], null).Parts.Single().Face);
    }

    [Fact]
    public void Plan_ShouldAddFacesUntilEveryCharacterIsCoveredAndReportTheRest()
    {
        var latin = Face("latin.ttf", [_latin]);
        var cjk = Face("cjk.ttf", [_cjk]);
        var index = new FontFallbackIndex([cjk, latin]);

        var plan = index.Plan(['A', 'b', 0x4E00, 0x1F600], null);

        Assert.Equal([latin, cjk], plan.Parts.Select(part => part.Face));
        Assert.Equal<uint>(['A', 'b'], plan.Parts[0].Characters);
        Assert.Equal<uint>([0x4E00], plan.Parts[1].Characters);
        Assert.Equal<uint>([0x1F600], plan.Uncovered);
        Assert.Equal("LATIN:0[65,98]+CJK:0[19968]", plan.Identity(face => face.ContentHash));
    }

    [Fact]
    public void Plan_ShouldEmbedNoMoreThanTheMaximumNumberOfFaces()
    {
        var faces = Enumerable.Range(0, FontFallbackIndex.MaximumFaces + 2)
            .Select(offset => Face($"face{offset}.ttf", [new UnicodeRange((uint)('A' + offset), (uint)('A' + offset))]))
            .ToArray();
        uint[] characters = [.. Enumerable.Range(0, faces.Length).Select(offset => (uint)('A' + offset))];

        var plan = new FontFallbackIndex(faces).Plan(characters, null);

        Assert.Equal(FontFallbackIndex.MaximumFaces, plan.Parts.Count);
        Assert.Equal(2, plan.Uncovered.Count);
    }

    [Fact]
    public void Plan_ShouldNotChooseSymbolOutlinelessOrUnmeasuredFaces()
    {
        var index = new FontFallbackIndex(
        [
            Face("symbol.ttf", [new UnicodeRange(0x20, 0xFF), new UnicodeRange(0xF020, 0xF0FF)]),
            Face("bitmap.ttf", [_latin], technology: "OpenType"),
            Face("unmeasured.ttf", [])
        ]);

        var plan = index.Plan(['A'], null);

        Assert.True(plan.IsEmpty);
        Assert.Equal<uint>(['A'], plan.Uncovered);
        Assert.Equal(string.Empty, plan.Identity(face => face.ContentHash));
    }

    [Fact]
    public void Plan_ShouldPassOverTrickyFonts()
    {
        var plain = Face("plain.ttf", [_cjk]);
        var index = new FontFallbackIndex([Face("MingLiU.ttf", [_latin, _cjk], preferred: true), plain]);

        Assert.Same(plain, index.Plan(['中'], null).Parts.Single().Face);
    }

    [Fact]
    public void Plan_ShouldPassOverAFaceMaintenanceExcludedAfterThePlanWasMemoized()
    {
        var first = Face("a.ttf", [_latin]);
        var second = Face("b.ttf", [_latin]);
        var index = new FontFallbackIndex([first, second]);
        Assert.Same(first, index.Plan(['A'], null).Parts.Single().Face);

        var plan = index.Plan(['A'], face => !ReferenceEquals(face, first));

        Assert.Same(second, plan.Parts.Single().Face);
        Assert.Same(first, index.Plan(['A'], _ => true).Parts.Single().Face);
    }

    [Fact]
    public void UncoveredCharacters_ShouldCollectUnmatchedRequestsAndCharactersSelectedFacesLack()
    {
        var latin = Face("latin.ttf", [_latin]);
        var unmeasured = Face("unmeasured.ttf", []);
        var matched = new FontSelection([new FontSelectionPart(latin, ['A', 0x4E00])]);
        var assumedComplete = new FontSelection([new FontSelectionPart(unmeasured, [0x4E01])]);

        var characters = FontFallbackIndex.UncoveredCharacters(
        [
            (new uint[] { 'B', 0x4E00 }, null),
            (new uint[] { 'A', 0x4E00 }, matched),
            (new uint[] { 0x4E01 }, assumedComplete)
        ]);

        Assert.Equal<uint>(['B', 0x4E00], characters);
    }

    private static RuntimeFontFace Face(
        string path,
        IReadOnlyList<UnicodeRange> coverage,
        int weight = 400,
        int width = 5,
        bool isItalic = false,
        bool isFixedPitch = false,
        bool preferred = false,
        string technology = "TrueType")
        => new(0, path, 0, path, "Regular", [path], weight, width, 0, isItalic, isFixedPitch, technology, 0, preferred)
        {
            ContentHash = System.IO.Path.GetFileNameWithoutExtension(path).ToUpperInvariant(),
            UnicodeCoverage = [.. coverage]
        };
}
