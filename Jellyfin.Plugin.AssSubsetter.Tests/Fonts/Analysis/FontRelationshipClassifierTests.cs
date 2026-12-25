using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class FontRelationshipClassifierTests
{
    private readonly FontRelationshipClassifier _classifier = new();

    public static TheoryData<FontFaceEvidence, FontFaceEvidence, FontRelationshipKind> RelationshipCases()
    {
        var basis = Face();
        return new TheoryData<FontFaceEvidence, FontFaceEvidence, FontRelationshipKind>
        {
            { basis, basis with { PhysicalFileId = "right.ttf" }, FontRelationshipKind.IdenticalFileHash },
            { basis, basis with { FileHash = Bytes("other-file"), PhysicalFileId = "right.ttf" }, FontRelationshipKind.StrictFaceDuplicate },
            { basis, basis with { FileHash = Bytes("other-file"), StrictFingerprint = Bytes("other-strict"), PhysicalFileId = "right.ttf" }, FontRelationshipKind.RenderingAndLayoutEquivalent },
            { basis, MetadataVariant(basis), FontRelationshipKind.MetadataOnlyDifference },
            { Face(coverage: Range(0, 100)), DistinctContainer(Face(coverage: Range(0, 99), marker: "right")), FontRelationshipKind.CoverageSuperset },
            // CoverageVariant and SmallGlyphDifference come next; the threshold theories below cover them.
            { basis, SemanticVariant(basis, FontSemanticGroup.Layout, "layout-b"), FontRelationshipKind.LayoutOnlyDifference },
            { basis, SemanticVariant(basis, FontSemanticGroup.Hinting, "hint-b"), FontRelationshipKind.HintingOnlyDifference },
            { VersionedConflict(basis, 1m), VersionedConflict(basis, 2m, "right"), FontRelationshipKind.VersionConflict },
            { SemanticVariant(basis, FontSemanticGroup.OutlinesAndMetrics, "outline-b"), SemanticVariant(basis, FontSemanticGroup.OutlinesAndMetrics, "outline-c", "right"), FontRelationshipKind.SameIdentityContentConflict },
            { basis, ConflictingIdentity(basis, samePostScript: true), FontRelationshipKind.PostScriptNameConflict },
            { basis, ConflictingIdentity(basis, samePostScript: false, crossName: true), FontRelationshipKind.CrossNameConflict },
            { basis, ConflictingIdentity(basis, samePostScript: false), FontRelationshipKind.Independent }
        };
    }

    [Theory]
    [MemberData(nameof(RelationshipCases))]
    public void Classify_ShouldReturnFirstMatchingRelationship(
        FontFaceEvidence left,
        FontFaceEvidence right,
        FontRelationshipKind expected)
    {
        var result = _classifier.Classify(left, right);

        Assert.Equal(expected, result.Kind);
        Assert.NotEmpty(result.EvidenceKeys);
    }

    [Fact]
    public void Classify_ShouldNotMatchDifferentFacesInsideSameIdenticalContainer()
    {
        var left = Face();
        var right = left with { PhysicalFileId = "right.ttc", FaceIndex = 1 };

        var result = _classifier.Classify(left, right);

        Assert.NotEqual(FontRelationshipKind.IdenticalFileHash, result.Kind);
    }

    [Fact]
    public void Classify_ShouldReturnUnclassifiableBeforeHashEvidence()
    {
        var left = Face() with { IsClassifiable = false, ClassificationError = "Malformed cmap." };

        var result = _classifier.Classify(left, Face(marker: "right"));

        Assert.Equal(FontRelationshipKind.Unclassifiable, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_ExactContentShouldOnlyNeedTheKeptCopyToLoad()
    {
        // FreeType or libass not installed, or a layout table the validator cannot read, leaves the strict gate unmet.
        var left = Face() with { IsFunctionallyVerified = false, IsDeepEvidenceComplete = false };
        var right = left with { PhysicalFileId = "right.ttf" };
        var unloadable = right with { IsLoadVerified = false };

        var identical = _classifier.Classify(left, right);
        var strict = _classifier.Classify(left, right with { FileHash = Bytes("other-file") });
        var oneLoads = _classifier.Classify(left, unloadable);
        var nonExact = _classifier.Classify(left, MetadataVariant(left));

        Assert.Equal(FontRelationshipKind.IdenticalFileHash, identical.Kind);
        Assert.True(identical.LeftCanReplaceRight);
        Assert.True(identical.RightCanReplaceLeft);
        Assert.Equal(FontRelationshipKind.StrictFaceDuplicate, strict.Kind);
        Assert.True(strict.LeftCanReplaceRight);
        Assert.True(strict.RightCanReplaceLeft);
        Assert.Equal(FontRelationshipKind.IdenticalFileHash, oneLoads.Kind);
        Assert.True(oneLoads.LeftCanReplaceRight); // The copy that loads may stay...
        Assert.False(oneLoads.RightCanReplaceLeft); // ...the one that does not may never be the one kept.
        Assert.Contains("verification.load-incomplete", oneLoads.EvidenceKeys);
        Assert.Equal(FontRelationshipKind.Unclassifiable, nonExact.Kind);
        Assert.Contains("verification.incomplete", nonExact.EvidenceKeys);
    }

    [Fact]
    public void Classify_ShouldNeverLetOnePhysicalFileReplaceItself()
    {
        // A symlink and its target are one physical file: quarantining either path removes both.
        var target = Face();
        var link = target with { FileId = 2, FaceId = 2 };
        var equivalent = target with { FaceId = 3, FileHash = Bytes("other-file"), StrictFingerprint = Bytes("other-strict") };

        var exact = _classifier.Classify(target, link);
        var verified = _classifier.Classify(target, equivalent);

        Assert.Equal(FontRelationshipKind.StrictFaceDuplicate, exact.Kind);
        Assert.False(exact.LeftCanReplaceRight);
        Assert.False(exact.RightCanReplaceLeft);
        Assert.Contains("file.same-physical", exact.EvidenceKeys);
        Assert.Equal(FontRelationshipKind.RenderingAndLayoutEquivalent, verified.Kind);
        Assert.False(verified.LeftCanReplaceRight);
        Assert.False(verified.RightCanReplaceLeft);
        Assert.Contains("file.same-physical", verified.EvidenceKeys);
    }

    [Fact]
    public void Classify_CoverageSupersetShouldRequireTheSameGlyphIdsForSharedCharacters()
    {
        // GSUB and GPOS rules are keyed by glyph ID, so an identical outline under another glyph ID can shape differently.
        var larger = Face(coverage: Range(0, 100)) with { GlyphMap = GlyphMap(Range(0, 100), shift: 1) };
        var smaller = DistinctContainer(Face(coverage: Range(0, 99), marker: "right"));

        var result = _classifier.Classify(larger, smaller);

        Assert.NotEqual(FontRelationshipKind.CoverageSuperset, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_ShouldReturnUnclassifiableWhenDeepGlyphEvidenceIsIncomplete()
    {
        // A layout-only difference is a report that compares rendered glyphs, so it needs every fingerprint.
        var right = SemanticVariant(Face(marker: "right"), FontSemanticGroup.Layout, "layout-b") with
        {
            CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>()
        };
        var unmapped = DistinctContainer(Face(marker: "right")) with { GlyphMap = ReadOnlyMemory<byte>.Empty };

        var result = _classifier.Classify(Face(), right);
        var unmappedResult = _classifier.Classify(Face(), unmapped);

        Assert.Equal(FontRelationshipKind.Unclassifiable, result.Kind);
        Assert.Contains("glyphs.incomplete", result.EvidenceKeys);
        Assert.Equal(FontRelationshipKind.Unclassifiable, unmappedResult.Kind);
        Assert.Contains("glyphs.incomplete", unmappedResult.EvidenceKeys);
    }

    [Fact]
    public void Classify_ShouldNotTreatFunctionalStyleFieldsAsMetadata()
    {
        var left = Face();
        var right = MetadataVariant(left) with
        {
            Identity = MetadataVariant(left).Identity with { Weight = 700 }
        };

        var result = _classifier.Classify(left, right);

        Assert.NotEqual(FontRelationshipKind.MetadataOnlyDifference, result.Kind);
    }

    [Theory]
    [InlineData(95, FontRelationshipKind.CoverageVariant)]
    [InlineData(94, FontRelationshipKind.SameIdentityContentConflict)]
    public void Classify_ShouldEnforceCoverageVariantIntersectionThreshold(int intersection, FontRelationshipKind expected)
    {
        var result = _classifier.Classify(
            Face(coverage: VariantLeft()),
            DistinctContainer(Face(coverage: VariantRight(intersection), marker: "right")));

        Assert.Equal(expected, result.Kind);
    }

    [Theory]
    [InlineData(16, FontRelationshipKind.SmallGlyphDifference)]
    [InlineData(17, FontRelationshipKind.SameIdentityContentConflict)]
    public void Classify_ShouldEnforceBothSmallGlyphDifferenceLimits(int differences, FontRelationshipKind expected)
    {
        var left = Face(coverage: Range(0, 1599));
        var right = GlyphVariant(Face(coverage: Range(0, 1599), marker: "right"), differences);

        var result = _classifier.Classify(left, right);

        Assert.Equal(expected, result.Kind);
        if (expected == FontRelationshipKind.SmallGlyphDifference)
        {
            Assert.Equal(differences, result.DifferingCodePoints.Count);
        }
    }

    [Fact]
    public void Classify_ShouldNotCallLayoutAndHintingChangesEitherOnlyDifference()
    {
        var right = SemanticVariant(
            SemanticVariant(Face(marker: "right"), FontSemanticGroup.Layout, "layout-b"),
            FontSemanticGroup.Hinting,
            "hint-b");

        var result = _classifier.Classify(Face(), right);

        Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, result.Kind);
    }

    [Fact]
    public void Classify_ShouldUseVersionConflictOnlyWhenBothVersionsAreReliable()
    {
        var left = VersionedConflict(Face(), 1m);
        var reliable = VersionedConflict(Face(marker: "right"), 2m);
        var unreliable = reliable with
        {
            Identity = reliable.Identity with { Version = new FontVersionEvidence(null, false, ["name.5"]) }
        };

        Assert.Equal(FontRelationshipKind.VersionConflict, _classifier.Classify(left, reliable).Kind);
        Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, _classifier.Classify(left, unreliable).Kind);
    }

    [Fact]
    public void Classify_ShouldKeepDistinctStylesInSameFamilyIndependent()
    {
        var bold = Face() with
        {
            Identity = Identity("APARAJITA-BOLD", "APARAJITA", "BOLD") with { Weight = 700 }
        };
        var boldItalic = SemanticVariant(Face(marker: "italic") with
        {
            Identity = Identity("APARAJITA-BOLDITALIC", "APARAJITA", "BOLD ITALIC") with
            {
                Weight = 700,
                Slant = 1
            }
        }, FontSemanticGroup.OutlinesAndMetrics, "italic-outline", "italic");

        var result = _classifier.Classify(bold, boldItalic);

        Assert.Equal(FontRelationshipKind.Independent, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_ShouldNotTreatSharedSubfamilyAsCrossNameConflict()
    {
        var first = Face() with
        {
            Identity = Identity("FIRST-BOLD", "FIRST", "BOLD") with
            {
                AllNames = new HashSet<string> { "FIRST", "BOLD", "FIRST BOLD", "FIRST-BOLD" },
                LookupNames = new HashSet<string> { "FIRST", "BOLD", "FIRST BOLD", "FIRST-BOLD" }
            }
        };
        var second = SemanticVariant(Face(marker: "second") with
        {
            Identity = Identity("SECOND-BOLD", "SECOND", "BOLD") with
            {
                AllNames = new HashSet<string> { "SECOND", "BOLD", "SECOND BOLD", "SECOND-BOLD" },
                LookupNames = new HashSet<string> { "SECOND", "BOLD", "SECOND BOLD", "SECOND-BOLD" }
            }
        }, FontSemanticGroup.OutlinesAndMetrics, "second-outline", "second");

        Assert.Equal(FontRelationshipKind.Independent, _classifier.Classify(first, second).Kind);
    }

    [Fact]
    public void Classify_ShouldKeepFaceSpecificAliasCollisionAsCrossNameConflict()
    {
        var bold = Face() with
        {
            Identity = Identity("APARAJITA-BOLD", "APARAJITA", "BOLD")
        };
        var boldItalic = SemanticVariant(Face(marker: "italic") with
        {
            Identity = WithLookupAlias(Identity("APARAJITA-BOLDITALIC", "APARAJITA", "BOLD ITALIC"), "APARAJITA BOLD")
        }, FontSemanticGroup.OutlinesAndMetrics, "italic-outline", "italic");

        Assert.Equal(FontRelationshipKind.CrossNameConflict, _classifier.Classify(bold, boldItalic).Kind);
    }

    [Theory]
    [InlineData(3, "FontMonger:Alps Extended Bold Italic", FontRelationshipKind.Independent)] // As in AlpsExtBold.otf.
    [InlineData(4, "Alps Extended Bold Italic", FontRelationshipKind.CrossNameConflict)]
    public void Classify_ShouldReportOnlySharedNamesRuntimeLookupFindsAFaceBy(ushort nameId, string sharedName, FontRelationshipKind expected)
    {
        // Runtime lookup never reads Name ID 3, so a unique ID copied from the Bold Italic cannot send a request to the
        // wrong Face; a full name the Bold also carries, here in German, can.
        var bold = Face() with
        {
            Identity = LookupIdentity(700, 0,
                Name(1, "Alps Extended"), Name(2, "Bold"), Name(4, "Alps Extended Bold"), Name(6, "AlpsExtendedBold"),
                Name(nameId, sharedName, 0x0407))
        };
        var boldItalic = SemanticVariant(Face(marker: "italic") with
        {
            Identity = LookupIdentity(700, 1,
                Name(1, "Alps Extended"), Name(2, "Bold Italic"), Name(3, "FontMonger:Alps Extended Bold Italic"),
                Name(4, "Alps Extended Bold Italic"), Name(6, "AlpsExtendedBoldItalic"))
        }, FontSemanticGroup.OutlinesAndMetrics, "italic-outline", "italic");

        Assert.Equal(expected, _classifier.Classify(bold, boldItalic).Kind);
        Assert.Equal(expected, _classifier.Classify(boldItalic, bold).Kind);
    }

    [Fact]
    public void Classify_ShouldCompareEveryIdentityNameOfEvidenceWithoutLookupRoles()
    {
        // Without lookup roles nothing tells which names lookup uses, so a shared unique ID still conflicts.
        var bold = Face() with
        {
            Identity = ResolvedIdentity(700, 0,
                (1, "Alps Extended"), (2, "Bold"), (3, "FontMonger:Alps Extended Bold Italic"), (4, "Alps Extended Bold"), (6, "AlpsExtendedBold"))
        };
        var boldItalic = SemanticVariant(Face(marker: "italic") with
        {
            Identity = ResolvedIdentity(700, 1,
                (1, "Alps Extended"), (2, "Bold Italic"), (3, "FontMonger:Alps Extended Bold Italic"), (4, "Alps Extended Bold Italic"), (6, "AlpsExtendedBoldItalic"))
        }, FontSemanticGroup.OutlinesAndMetrics, "italic-outline", "italic");

        Assert.Equal(FontRelationshipKind.CrossNameConflict, _classifier.Classify(bold, boldItalic).Kind);
    }

    [Fact]
    public void Classify_ShouldKeepStylesSharingLegacyFamilyIndependent()
    {
        var italic = Face() with
        {
            Identity = ResolvedIdentity(900, 1,
                (1, "Segoe UI Black"), (2, "Italic"), (4, "Segoe UI Black Italic"),
                (6, "SegoeUIBlack-Italic"), (16, "Segoe UI"), (17, "Black Italic"))
        };
        var upright = SemanticVariant(Face(marker: "upright") with
        {
            Identity = ResolvedIdentity(900, 0,
                (1, "Segoe UI Black"), (2, "Regular"), (4, "Segoe UI Black"),
                (6, "SegoeUIBlack"), (16, "Segoe UI"), (17, "Black"))
        }, FontSemanticGroup.OutlinesAndMetrics, "upright-outline", "upright");

        Assert.Equal(FontRelationshipKind.Independent, _classifier.Classify(italic, upright).Kind);
    }

    [Fact]
    public void Classify_ShouldIgnoreSharedLegacyStyleWhenPreferredStylesDiffer()
    {
        var semilight = Face() with
        {
            Identity = ResolvedIdentity(350, 0,
                (1, "Leelawadee UI Semilight"), (2, "Regular"), (4, "Leelawadee UI Semilight"),
                (6, "LeelawadeeUI-Semilight"), (16, "Leelawadee UI"), (17, "Semilight"))
        };
        var regular = SemanticVariant(Face(marker: "regular") with
        {
            Identity = ResolvedIdentity(400, 0,
                (1, "Leelawadee UI"), (2, "Regular"), (4, "Leelawadee UI"),
                (6, "LeelawadeeUI"))
        }, FontSemanticGroup.OutlinesAndMetrics, "regular-outline", "regular");

        Assert.Equal(FontRelationshipKind.Independent, _classifier.Classify(semilight, regular).Kind);
    }

    [Fact]
    public void Classify_ShouldRefuseEquivalenceWhenUnknownFunctionalEvidenceDiffers()
    {
        var left = SemanticVariant(Face(), FontSemanticGroup.OtherFunctional, "unknown-a");
        var right = SemanticVariant(Face(marker: "right"), FontSemanticGroup.OtherFunctional, "unknown-b");

        var result = _classifier.Classify(left, right);

        Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, result.Kind);
    }

    [Fact]
    public void Classify_ShouldSetDirectionalReplacementFlags()
    {
        var identical = _classifier.Classify(Face(), Face(marker: "right"));
        var superset = _classifier.Classify(
            Face(coverage: Range(0, 100)),
            DistinctContainer(Face(coverage: Range(0, 99), marker: "right")));

        Assert.True(identical.LeftCanReplaceRight);
        Assert.True(identical.RightCanReplaceLeft);
        Assert.True(superset.LeftCanReplaceRight);
        Assert.False(superset.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_CoverageSupersetShouldNotReplaceMissingLookupAlias()
    {
        var larger = Face(coverage: Range(0, 100));
        var smaller = DistinctContainer(Face(coverage: Range(0, 99), marker: "right"));
        smaller = smaller with { Identity = WithLookupAlias(smaller.Identity, "EXAMPLE ALIAS") };

        var result = _classifier.Classify(larger, smaller);

        Assert.Equal(FontRelationshipKind.CoverageSuperset, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_AdditionalVariationSelectorShouldBeCoverageSuperset()
    {
        var smaller = DistinctContainer(Face(marker: "right")) with
        {
            VariationSelectors = new HashSet<uint>()
        };
        var larger = SemanticVariant(Face(), FontSemanticGroup.Mapping, "extra-variation") with
        {
            VariationGlyphs = new Dictionary<ulong, ushort>
            {
                [((ulong)0xfe0f << 21) | 65] = 7
            }
        };

        var result = _classifier.Classify(larger, smaller);

        Assert.Equal(FontRelationshipKind.CoverageSuperset, result.Kind);
        Assert.True(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_AdditionalVariationMappingWithSameSelectorShouldBeCoverageSuperset()
    {
        var existingMapping = ((ulong)0xfe0f << 21) | 65;
        var addedMapping = ((ulong)0xfe0f << 21) | 66;
        var smaller = DistinctContainer(Face(marker: "right")) with
        {
            VariationGlyphs = new Dictionary<ulong, ushort>
            {
                [existingMapping] = 7
            }
        };
        var larger = SemanticVariant(Face(), FontSemanticGroup.Mapping, "extra-variation") with
        {
            VariationGlyphs = new Dictionary<ulong, ushort>
            {
                [existingMapping] = 7,
                [addedMapping] = 8
            }
        };

        var result = _classifier.Classify(larger, smaller);

        Assert.Equal(FontRelationshipKind.CoverageSuperset, result.Kind);
        Assert.True(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Fact]
    public void Classify_ShouldBoundAllocationsForManyDifferingGlyphs()
    {
        var left = Face(coverage: Range(0, 19_999));
        var right = GlyphVariant(Face(coverage: Range(0, 19_999), marker: "right"), 20_000);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var result = _classifier.Classify(left, right);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, result.Kind);
        Assert.Empty(result.DifferingCodePoints);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
        Assert.True(allocated < 16_384, $"Classification allocated {allocated:N0} bytes for a bounded difference decision.");
    }

    [Fact]
    public void Classify_ShouldSortSmallGlyphDifferencesRegardlessOfEvidenceOrder()
    {
        var left = Face(coverage: Range(0, 1_599));
        left = left with { CharacterFingerprints = left.CharacterFingerprints.Reverse().ToDictionary(pair => pair.Key, pair => pair.Value) };
        var right = GlyphVariant(Face(coverage: Range(0, 1_599), marker: "right"), 16);

        var result = _classifier.Classify(left, right);

        Assert.Equal(FontRelationshipKind.SmallGlyphDifference, result.Kind);
        Assert.Equal<uint>([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15], result.DifferingCodePoints);
    }

    [Fact]
    public void Classify_NewerReleaseWithSmallGlyphDifferenceShouldReplaceOlder()
    {
        var older = Release(Face(coverage: Range(0, 1_599)), 1.003m);
        var newer = Release(GlyphVariant(Face(coverage: Range(0, 1_599), marker: "right"), 1), 1.004m);

        var result = _classifier.Classify(older, newer);
        var swapped = _classifier.Classify(newer, older);

        Assert.Equal(FontRelationshipKind.SmallGlyphDifference, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.True(result.RightCanReplaceLeft);
        Assert.Equal(["glyphs.bounded-difference", "version.newer"], result.EvidenceKeys);
        Assert.Equal<uint>([0], result.DifferingCodePoints);
        Assert.True(swapped.LeftCanReplaceRight);
        Assert.False(swapped.RightCanReplaceLeft);
    }

    [Theory]
    [InlineData("same-version")]
    [InlineData("unreliable-version")]
    [InlineData("different-font-metrics")]
    [InlineData("no-font-metrics")]
    [InlineData("newer-lacks-a-name")]
    [InlineData("order-depends-on-reading")]
    public void Classify_SmallGlyphDifferenceShouldReplaceOnlyWithANewerMatchingRelease(string variant)
    {
        var older = Release(Face(coverage: Range(0, 1_599)), 1.003m);
        var newer = Release(GlyphVariant(Face(coverage: Range(0, 1_599), marker: "right"), 1), 1.004m);
        (older, newer) = variant switch
        {
            "same-version" => (older, Release(newer, 1.003m)),
            "unreliable-version" => (older, Release(newer, 1.004m, reliable: false)),
            "different-font-metrics" => (older, Release(newer, 1.004m, "other-font-metrics")),
            "order-depends-on-reading" => (Release(older, 1.9m), Release(newer, 1.10m)),
            "no-font-metrics" => (Release(older, 1.003m, string.Empty), Release(newer, 1.004m, string.Empty)),
            _ => (older with { Identity = WithLookupAlias(older.Identity, "EXAMPLE LEGACY") }, newer)
        };

        var result = _classifier.Classify(older, newer);

        Assert.Equal(FontRelationshipKind.SmallGlyphDifference, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
        Assert.Equal(["glyphs.bounded-difference"], result.EvidenceKeys);
    }

    [Theory]
    [InlineData(false, true, false)] // The newer release lost the glyph.
    [InlineData(true, false, true)] // It filled one in.
    [InlineData(true, true, true)] // It changed the width of a space.
    public void Classify_NewerReleaseShouldNotReplaceAGlyphItLeavesBlank(bool olderBlank, bool newerBlank, bool replaces)
    {
        var older = Release(Face(coverage: Range(0, 1_599)), 1.003m) with { BlankCharacters = Blank(olderBlank) };
        var newer = Release(GlyphVariant(Face(coverage: Range(0, 1_599), marker: "right"), 1), 1.004m) with { BlankCharacters = Blank(newerBlank) };

        var result = _classifier.Classify(older, newer);
        var swapped = _classifier.Classify(newer, older);

        Assert.Equal(FontRelationshipKind.SmallGlyphDifference, result.Kind);
        Assert.Equal((false, replaces), (result.LeftCanReplaceRight, result.RightCanReplaceLeft));
        Assert.Equal((replaces, false), (swapped.LeftCanReplaceRight, swapped.RightCanReplaceLeft));
        Assert.Equal(replaces, result.EvidenceKeys.Contains("version.newer"));

        // U+0020 draws the same nothing in both.
        static HashSet<uint> Blank(bool redrawn) => redrawn ? [0, 0x20] : [0x20];
    }

    [Fact]
    public void Classify_RedrawnGlyphsNoCharacterMapsToShouldNotPassAsASmallGlyphDifference()
    {
        // The evidence counts only encoded glyphs, so the others may hide any number of changes.
        var older = Release(Face(coverage: Range(0, 1_599)), 1.003m) with { UnencodedGlyphsFingerprint = Bytes("vertical-old") };
        var newer = Release(GlyphVariant(Face(coverage: Range(0, 1_599), marker: "right"), 1), 1.004m) with { UnencodedGlyphsFingerprint = Bytes("vertical-new") };

        var result = _classifier.Classify(older, newer);

        Assert.Equal(FontRelationshipKind.VersionConflict, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    [Theory]
    [InlineData(0u, (ushort)1, true)] // The sequence shows the redrawn glyph of its base character.
    [InlineData(0u, (ushort)2, false)] // The sequence shows a glyph of its own.
    [InlineData(50u, (ushort)51, false)] // The base character was not redrawn.
    public void Classify_VariationSequenceShouldCountItsRedrawnBaseGlyphOnce(uint baseCharacter, ushort sequenceGlyph, bool sameGlyph)
    {
        var sequence = ((ulong)0xfe0f << 21) | baseCharacter;
        var glyphs = new Dictionary<ulong, ushort> { [sequence] = sequenceGlyph };
        var left = Face(coverage: Range(0, 1_599)) with
        {
            VariationGlyphs = glyphs,
            VariationFingerprints = new Dictionary<ulong, ReadOnlyMemory<byte>> { [sequence] = Bytes("sequence-old") }
        };
        var right = GlyphVariant(Face(coverage: Range(0, 1_599), marker: "right"), 1) with
        {
            VariationGlyphs = glyphs,
            VariationFingerprints = new Dictionary<ulong, ReadOnlyMemory<byte>> { [sequence] = Bytes("sequence-new") }
        };

        var result = _classifier.Classify(left, right);

        if (sameGlyph)
        {
            Assert.Equal(FontRelationshipKind.SmallGlyphDifference, result.Kind);
            Assert.Equal<uint>([0], result.DifferingCodePoints);
        }
        else
        {
            Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, result.Kind);
        }
    }

    [Fact]
    public void Classify_ShouldVerifyGlyphsEvenWhenSemanticFingerprintsMatch()
    {
        // Equal semantic fingerprints are not trusted on their own: the verified cmap glyph IDs must match too.
        var left = Face();
        var right = GlyphVariant(Face(marker: "right"), 20) with
        {
            SemanticFingerprints = left.SemanticFingerprints,
            GlyphMap = GlyphMap(Range(0, 99), shift: 1)
        };

        var result = _classifier.Classify(left, right);

        Assert.Equal(FontRelationshipKind.SameIdentityContentConflict, result.Kind);
        Assert.False(result.LeftCanReplaceRight);
        Assert.False(result.RightCanReplaceLeft);
    }

    private static FontFaceEvidence Face(IReadOnlyList<UnicodeRange>? coverage = null, string marker = "left")
    {
        var actualCoverage = coverage ?? Range(0, 99);
        return new FontFaceEvidence
        {
            IsClassifiable = true,
            IsLoadVerified = true,
            IsFunctionallyVerified = true,
            IsDeepEvidenceComplete = true,
            PhysicalFileId = marker + ".ttf",
            FaceIndex = 0,
            FileHash = Bytes("same-file"),
            StrictFingerprint = Bytes("same-strict"),
            SemanticFingerprints = Semantics(),
            Identity = Identity(),
            Technology = "TrueType",
            UnitsPerEm = 1000,
            IsFixedPitch = false,
            UnicodeCoverage = actualCoverage,
            GlyphMap = GlyphMap(actualCoverage),
            VariationSelectors = new HashSet<uint> { 0xfe0f },
            CharacterFingerprints = Glyphs(actualCoverage)
        };
    }

    private static ReadOnlyMemory<byte> GlyphMap(IEnumerable<UnicodeRange> coverage, uint shift = 0)
    {
        var glyphs = new List<byte>();
        foreach (var range in coverage)
        {
            for (var value = range.Start; value <= range.End; value++)
            {
                var glyph = (ushort)(((value + shift) % 60_000) + 1);
                glyphs.Add((byte)(glyph >> 8));
                glyphs.Add((byte)glyph);
            }
        }

        return glyphs.ToArray();
    }

    private static FontIdentityEvidence Identity(
        string postScript = "EXAMPLE-REGULAR",
        string family = "EXAMPLE",
        string style = "REGULAR",
        IReadOnlySet<string>? allNames = null)
    {
        var names = allNames ?? new HashSet<string> { postScript, family, family + " " + style };
        return new FontIdentityEvidence(
            postScript,
            family,
            style,
            16,
            17,
            family + " " + style,
            "VENDOR:" + postScript,
            postScript,
            names,
            "TEST",
            400,
            5,
            0,
            new FontVersionEvidence(null, false, []))
        {
            FamilyNames = new HashSet<string> { family },
            FullNames = new HashSet<string> { family + " " + style },
            PostScriptNames = new HashSet<string> { postScript },
            LookupNames = new HashSet<string>(names),
            RuntimeStyle = family + "|" + style,
            HasLookupNames = true
        };
    }

    private static FontIdentityEvidence WithLookupAlias(FontIdentityEvidence identity, string alias)
        => identity with
        {
            AllNames = new HashSet<string>(identity.AllNames) { alias },
            LookupNames = new HashSet<string>(identity.LookupNames) { alias }
        };

    /// <summary>Resolves an identity with the lookup roles the analysis records for a published Face.</summary>
    private static FontIdentityEvidence LookupIdentity(int weight, int slant, params OpenTypeNameRecord[] names)
    {
        string[] lookup = [.. names.Where(name => name.NameId is 1 or 4 or 6 or 16).Select(name => name.Value).Distinct(StringComparer.Ordinal)];
        var family = names.First(name => name.NameId == 1).Value;
        var style = names.First(name => name.NameId == 2).Value;
        var identity = FontIdentityResolver.Resolve(new InspectedFontFace
        {
            FamilyName = family,
            StyleName = style,
            Technology = "TrueType",
            Weight = weight,
            Width = 5,
            Slant = slant,
            Names = lookup,
            NameRecords = names
        });
        return FontIdentityResolver.WithLookupNames(identity, new FontFaceRecord
        {
            FaceIndex = 0,
            StrictFingerprint = new byte[] { 1 },
            FamilyName = family,
            StyleName = style,
            Names = lookup,
            NameRecords = names,
            Weight = weight,
            Width = 5,
            IsItalic = slant != 0,
            Technology = "TrueType"
        });
    }

    private static OpenTypeNameRecord Name(ushort nameId, string value, ushort language = 0x0409)
        => new(3, 1, language, nameId, value);

    private static FontIdentityEvidence ResolvedIdentity(int weight, int slant, params (ushort Id, string Value)[] names)
    {
        return FontIdentityResolver.Resolve(new InspectedFontFace
        {
            FamilyName = "Unused",
            StyleName = "Unused",
            Technology = "TrueType",
            Weight = weight,
            Width = 5,
            Slant = slant,
            NameRecords = [.. names.Select(name => new OpenTypeNameRecord(3, 1, 0x0409, name.Id, name.Value))]
        });
    }

    private static FontFaceEvidence MetadataVariant(FontFaceEvidence face)
    {
        var identity = WithLookupAlias(face.Identity, "EXAMPLE ALIAS");
        return SemanticVariant(face with { Identity = identity, PhysicalFileId = "metadata.ttf" }, FontSemanticGroup.Metadata, "metadata-b");
    }

    private static FontFaceEvidence DistinctContainer(FontFaceEvidence face)
    {
        return face with
        {
            FileHash = Bytes("different-file"),
            StrictFingerprint = Bytes("different-strict")
        };
    }

    private static FontFaceEvidence SemanticVariant(
        FontFaceEvidence face,
        FontSemanticGroup group,
        string value,
        string? marker = null)
    {
        var semantics = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>(face.SemanticFingerprints)
        {
            [group] = Bytes(value)
        };
        return face with
        {
            PhysicalFileId = (marker ?? "semantic") + ".ttf",
            FileHash = Bytes("different-file-" + value),
            StrictFingerprint = Bytes("different-strict-" + value),
            SemanticFingerprints = semantics
        };
    }

    private static FontFaceEvidence GlyphVariant(FontFaceEvidence face, int differences)
    {
        var glyphs = new Dictionary<uint, ReadOnlyMemory<byte>>(face.CharacterFingerprints);
        for (uint codePoint = 0; codePoint < differences; codePoint++)
        {
            glyphs[codePoint] = Bytes("different-" + codePoint);
        }

        return SemanticVariant(face with { CharacterFingerprints = glyphs }, FontSemanticGroup.OutlinesAndMetrics, "outline-b");
    }

    private static FontFaceEvidence VersionedConflict(FontFaceEvidence face, decimal version, string marker = "version")
    {
        var changed = SemanticVariant(face, FontSemanticGroup.Layout, marker + "-layout-" + version, marker);
        changed = SemanticVariant(changed, FontSemanticGroup.Hinting, marker + "-hint-" + version, marker);
        return changed with
        {
            Identity = changed.Identity with
            {
                Version = new FontVersionEvidence(version, true, ["head.fontRevision", "name.5"])
            }
        };
    }

    private static FontFaceEvidence Release(FontFaceEvidence face, decimal version, string fontMetrics = "font-metrics", bool reliable = true)
        => face with
        {
            FontMetricsFingerprint = fontMetrics.Length == 0 ? ReadOnlyMemory<byte>.Empty : Bytes(fontMetrics),
            Identity = face.Identity with
            {
                Version = new FontVersionEvidence(version, reliable, ["head.fontRevision", "name.5", "name.3"])
            }
        };

    private static FontFaceEvidence ConflictingIdentity(FontFaceEvidence face, bool samePostScript, bool crossName = false)
    {
        var postScript = samePostScript ? "EXAMPLE-REGULAR" : "OTHER-REGULAR";
        HashSet<string> names = crossName
            ? [postScript, "EXAMPLE"]
            : [postScript, "OTHER"];
        return SemanticVariant(face with
        {
            Identity = Identity(postScript, "OTHER", "BOLD", names)
        }, FontSemanticGroup.OutlinesAndMetrics, "other-outline", "conflict");
    }

    private static Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>> Semantics()
    {
        return Enum.GetValues<FontSemanticGroup>()
            .Where(group => group != FontSemanticGroup.OtherFunctional)
            .ToDictionary(group => group, group => Bytes(group.ToString()));
    }

    private static Dictionary<uint, ReadOnlyMemory<byte>> Glyphs(IEnumerable<UnicodeRange> coverage)
    {
        var result = new Dictionary<uint, ReadOnlyMemory<byte>>();
        foreach (var range in coverage)
        {
            for (var value = range.Start; value <= range.End; value++)
            {
                result[value] = Bytes("glyph-" + value);
            }
        }

        return result;
    }

    private static IReadOnlyList<UnicodeRange> Range(uint start, uint end) => [new(start, end)];

    private static IReadOnlyList<UnicodeRange> VariantLeft() => [new(0, 99), new(1000, 1000)];

    private static IReadOnlyList<UnicodeRange> VariantRight(int intersection)
        => [new(0, (uint)intersection - 1), new(200, (uint)(299 - intersection))];

    private static ReadOnlyMemory<byte> Bytes(string value) => Encoding.UTF8.GetBytes(value);
}
