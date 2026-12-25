using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class RuntimeFontIndexTests
{
    [Fact]
    public void Find_ShouldOrderStyleBeforeRetentionScore()
    {
        var index = new RuntimeFontIndex(
        [
            Face(1, italic: false, weight: 400, retention: 999),
            Face(2, italic: true, weight: 400, retention: 1)
        ]);

        var result = index.Find(new FontDescriptor("Example", 400, false, true));

        Assert.NotNull(result);
        Assert.Equal(2, result.FaceId);
    }

    [Fact]
    public void Find_ShouldPreferExactAliasOverLooseCandidate()
    {
        var index = new RuntimeFontIndex(
        [
            Face(1, name: "Example Sans Extended"),
            Face(2, name: "Example Sans")
        ]);

        var result = index.Find(new FontDescriptor("Example Sans", 400, false, false));

        Assert.NotNull(result);
        Assert.Equal(2, result.FaceId);
    }

    [Fact]
    public void Find_ShouldTreatPreNormalizedAndCombiningAliasesIdentically()
    {
        var index = new RuntimeFontIndex([Face(1, name: "Cafe\u0301")]);

        var result = index.Find(new FontDescriptor("Café", 400, false, false));

        Assert.NotNull(result);
        Assert.Equal(1, result.FaceId);
    }

    [Fact]
    public void Find_ShouldAcceptNamesThatCannotBeNormalized()
    {
        var odd = Face(1, "Odd\uFFFEName");
        var index = new RuntimeFontIndex([odd, Face(2, "Example")]);

        Assert.Same(odd, index.Find(new FontDescriptor("Odd\uFFFEName", null, false, false), _ => true));
        Assert.Null(index.Find(new FontDescriptor("\uFFFE", null, false, false), _ => true));
    }

    [Fact]
    public void Find_ShouldReturnTheOnlyExactFaceDespiteStyleMismatch()
    {
        var index = new RuntimeFontIndex([Face(1, italic: false, weight: 400)]);

        var result = index.Find(new FontDescriptor("Example", 700, true, true));

        Assert.NotNull(result);
        Assert.Equal(1, result.FaceId);
    }

    [Fact]
    public void Find_ShouldPreferFamilyAliasOverAnotherFacesFullName()
    {
        var family = new RuntimeFontFace(1, "/fonts/family.ttf", 0, "Example", "Bold", ["Example"], 700, 5, 0, false, false, "TrueType", 0, false);
        var collidingFullName = new RuntimeFontFace(2, "/fonts/full.ttf", 0, "Other", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, false);
        var index = new RuntimeFontIndex([family, collidingFullName]);

        var result = index.Find(new FontDescriptor("Example", 400, false, false));

        Assert.Equal(1, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldUseFullNameCandidateWhenFamilyCandidateIsInvalidated()
    {
        var family = new RuntimeFontFace(1, "/fonts/removed.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, false);
        var fullName = new RuntimeFontFace(2, "/fonts/available.ttf", 0, "Other", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 0, false);
        var index = new RuntimeFontIndex([family, fullName]);

        var result = index.Find(new FontDescriptor("Example", 400, false, false), face => face.FaceId != 1);

        Assert.Equal(2, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldFollowAnalysisPreferenceBeforeRawScore()
    {
        // Analysis already ranks copies of one font by quality, then preferred directory, then recency;
        // the newer copy's higher raw score is only its modification-time bonus.
        var newer = new RuntimeFontFace(1, "/fonts/newer.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 95, false);
        var preferred = new RuntimeFontFace(2, "/fonts/preferred.ttf", 0, "Example", "Regular", ["Example"], 400, 5, 0, false, false, "TrueType", 90, true);
        var index = new RuntimeFontIndex([newer, preferred]);

        var result = index.Find(new FontDescriptor("Example", 400, false, false));

        Assert.Equal(2, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldPreferItalicStyleLabelWhenMetadataTies()
    {
        var oblique = new RuntimeFontFace(1, "/fonts/a-oblique.ttf", 0, "Example", "Oblique", ["Example"], 400, 5, 1, true, false, "TrueType", 0, false);
        var italic = new RuntimeFontFace(2, "/fonts/z-italic.ttf", 0, "Example", "Italic", ["Example"], 400, 5, 1, true, false, "TrueType", 0, false);
        var index = new RuntimeFontIndex([oblique, italic]);

        var result = index.Find(new FontDescriptor("Example", 400, false, true));

        Assert.Equal(2, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldFilterLooseCandidatesBeforeBoundingThem()
    {
        RuntimeFontFace[] decoys =
        [
            .. Enumerable.Range(0, 256)
                .Select(i => new RuntimeFontFace(i + 1, $"/fonts/{i:D3}.ttf", 0, $"Example {i:D3}", "Regular", [$"Example {i:D3}"], 400, 5, 0, false, false, "TrueType", 0, false))
        ];
        var target = new RuntimeFontFace(1000, "/fonts/target.ttf", 0, "Example Sans", "Regular", ["Example Sans"], 400, 5, 0, false, false, "TrueType", 0, false);
        var index = new RuntimeFontIndex([.. decoys, target]);

        var result = index.Find(new FontDescriptor("Example Sans Extended", 400, false, false));

        Assert.Equal(1000, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldMatchWwsFamilyNameFromTypedEvidence()
    {
        var face = new RuntimeFontFace(
            1, "/fonts/wws.ttf", 0, "Preferred Family", "Regular", ["Preferred Family"],
            400, 5, 0, false, false, "TrueType", 0, false)
        {
            NameRecords = [new OpenTypeNameRecord(3, 1, 1033, 21, "WWS Family")]
        };
        var index = new RuntimeFontIndex([face]);

        var result = index.Find(new FontDescriptor("WWS Family", 400, false, false));

        Assert.Equal(1, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldPreferTheSameStyleFaceCoveringAllRequiredSubtitleCharacters()
    {
        var partial = Face(1, retention: 90) with { UnicodeCoverage = [new UnicodeRange('A', 'A')] };
        var complete = Face(2, retention: 10) with { UnicodeCoverage = [new UnicodeRange('A', 'B')] };
        var index = new RuntimeFontIndex([partial, complete]);

        var result = index.Find(new FontDescriptor("Example", 400, false, false), requiredCharacters: ['A', 'B']);

        Assert.Equal(2, result?.FaceId);
    }

    [Fact]
    public void Find_ShouldKeepExistingRankingWhenCoverageIsUnavailable()
    {
        var unknown = Face(1, retention: 90);
        var partial = Face(2, retention: 10) with { UnicodeCoverage = [new UnicodeRange('A', 'A')] };
        var index = new RuntimeFontIndex([unknown, partial]);

        var result = index.Find(new FontDescriptor("Example", 400, false, false), requiredCharacters: ['A', 'B']);

        Assert.Equal(1, result?.FaceId);
    }

    [Fact]
    public void Resolve_ShouldChooseStyleBeforeCoverageAndSupplyMissingCharactersFromTheFamily()
    {
        var regular = Face(1) with { UnicodeCoverage = [new UnicodeRange('A', 'A')] };
        var bold = Face(2, weight: 700) with { StyleName = "Bold", UnicodeCoverage = [new UnicodeRange('A', 'C')] };
        var black = Face(3, weight: 900) with { StyleName = "Black", UnicodeCoverage = [new UnicodeRange('A', 'D')] };
        var index = new RuntimeFontIndex([black, bold, regular]);

        var selection = index.Resolve(new FontDescriptor("Example", 400, false, false), requiredCharacters: ['D', 'B', 'A', 'C', 'E']);

        // E is covered by nobody and stays with the primary; B and C go to the next-best style, D to the one after.
        Assert.NotNull(selection);
        Assert.Equal(
            [(1L, "A,E"), (2L, "B,C"), (3L, "D")],
            selection.Parts.Select(part => (part.Face.FaceId, string.Join(',', part.Characters.Select(character => (char)character)))));
        Assert.Same(regular, index.Find(new FontDescriptor("Example", 400, false, false), requiredCharacters: ['A', 'B']));
    }

    [Fact]
    public void Resolve_ShouldNotSupplementLooseMatchesFromOtherFamilies()
    {
        var target = Face(1, name: "Example Sans") with { UnicodeCoverage = [new UnicodeRange('A', 'A')] };
        var other = Face(2, name: "Example Sans Display", weight: 700) with { UnicodeCoverage = [new UnicodeRange('A', 'B')] };
        var index = new RuntimeFontIndex([target, other]);

        var selection = index.Resolve(new FontDescriptor("Sans", 400, false, false), requiredCharacters: ['A', 'B']);

        Assert.Same(target, Assert.Single(selection!.Parts).Face);
    }

    [Fact]
    public void Find_ShouldApplyTheMaintenancePredicateToRepeatedLooseLookups()
    {
        var first = Face(1, name: "Example Sans");
        var second = Face(2, name: "Example Sans Display");
        var index = new RuntimeFontIndex([first, second]);
        var descriptor = new FontDescriptor("Sans", 400, false, false);

        Assert.Same(first, index.Find(descriptor));
        Assert.Same(second, index.Find(descriptor, face => face.FaceId != 1));
        Assert.Null(index.Find(descriptor, _ => false));
    }

    private static RuntimeFontFace Face(
        long id,
        string name = "Example",
        bool italic = false,
        int weight = 400,
        int retention = 0)
    {
        return new RuntimeFontFace(id, $"/fonts/{id}.ttf", 0, name, "Regular", [name], weight, 5, italic ? 1 : 0, italic, false, "TrueType", retention, false);
    }
}
