using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class OpenTypeLayoutValidatorTests
{
    private const int Glyphs = 20;

    public static TheoryData<string, int, ushort[]> ValidSubstitutions => new()
    {
        { "multiple", 2, [1, 14, 1, 8, 2, 3, 4, 1, 1, 1] },
        { "alternate", 3, [1, 14, 1, 8, 2, 5, 6, 1, 1, 1] },
        { "ligature", 4, [1, 18, 1, 8, 1, 4, 7, 2, 2, 1, 1, 1] },
        { "context glyphs", 5, [1, 22, 1, 8, 1, 4, 2, 1, 2, 0, 0, 1, 1, 1] },
        { "context classes", 5, [2, 24, 30, 1, 10, 1, 4, 2, 1, 1, 0, 0, 1, 1, 1, 1, 1, 2, 1, 1] },
        { "context coverages", 5, [3, 2, 1, 14, 20, 0, 0, 1, 1, 1, 1, 1, 2] },
        { "chained glyphs", 6, [1, 30, 1, 8, 1, 4, 1, 3, 2, 2, 1, 4, 1, 1, 0, 1, 1, 1] },
        { "chained classes", 6, [2, 32, 0, 38, 0, 1, 14, 1, 4, 0, 2, 1, 0, 1, 0, 0, 1, 1, 1, 2, 1, 1, 2, 1] },
        { "chained coverages", 6, [3, 1, 24, 1, 18, 0, 1, 0, 0, 1, 1, 1, 1, 1, 2] },
        { "extension", 7, [1, 4, 0, 8, 1, 18, 1, 8, 1, 4, 7, 2, 2, 1, 1, 1] },
        { "reverse chained", 8, [1, 14, 1, 20, 0, 1, 9, 1, 1, 1, 1, 1, 2] },
    };

    public static TheoryData<string, int, ushort[]> BrokenSubstitutions => new()
    {
        { "multiple glyph outside font", 2, [1, 14, 1, 8, 2, 3, 40, 1, 1, 1] },
        { "sequence offset outside table", 2, [1, 14, 1, 900, 2, 3, 4, 1, 1, 1] },
        { "ligature component outside font", 4, [1, 18, 1, 8, 1, 4, 7, 2, 30, 1, 1, 1] },
        { "context lookup index outside list", 5, [1, 22, 1, 8, 1, 4, 2, 1, 2, 0, 9, 1, 1, 1] },
        { "context sequence index outside input", 5, [3, 2, 1, 14, 20, 2, 0, 1, 1, 1, 1, 1, 2] },
        { "unsorted class ranges", 5, [2, 24, 30, 1, 10, 1, 4, 2, 1, 1, 0, 0, 1, 1, 1, 2, 2, 4, 6, 1, 1, 3, 1] },
        { "chained null backtrack coverage", 6, [3, 1, 0, 1, 18, 0, 1, 0, 0, 1, 1, 1, 1, 1, 2] },
        { "chained empty input", 6, [3, 1, 24, 0, 1, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2] },
        { "extension of an extension", 7, [1, 7, 0, 8, 1, 18, 1, 8, 1, 4, 7, 2, 2, 1, 1, 1] },
        { "reverse substitute outside font", 8, [1, 14, 1, 20, 0, 1, 99, 1, 1, 1, 1, 1, 2] },
        { "descending coverage", 4, [1, 18, 1, 8, 1, 4, 7, 2, 2, 1, 2, 3, 1] },
    };

    public static TheoryData<string, int, ushort[]> ValidPositionings => new()
    {
        { "single with device", 1, [1, 18, 0x11, 5, 10, 12, 13, 1, 0x1234, 1, 1, 1] },
        { "pair glyphs", 2, [1, 22, 4, 0, 1, 12, 2, 3, 0xFFEC, 5, 0xFFF6, 1, 1, 1] },
        { "pair classes", 2, [2, 24, 4, 0, 30, 38, 2, 2, 0, 0, 0, 0xFFF0, 1, 1, 1, 1, 1, 1, 1, 2, 1, 3, 4, 1] },
        { "cursive", 3, [1, 16, 1, 10, 0, 1, 100, 200, 1, 1, 1] },
        { "mark to base", 4, [1, 34, 40, 1, 12, 24, 1, 0, 6, 1, 10, 20, 1, 4, 1, 30, 40, 1, 1, 2, 1, 1, 1] },
        { "mark to ligature", 5, [1, 38, 44, 1, 12, 24, 1, 0, 6, 1, 10, 20, 1, 4, 1, 4, 1, 30, 40, 1, 1, 2, 1, 1, 1] },
        { "mark to mark", 6, [1, 34, 40, 1, 12, 24, 1, 0, 6, 1, 10, 20, 1, 4, 1, 30, 40, 1, 1, 2, 1, 1, 1] },
        { "chained context", 8, [3, 1, 24, 1, 18, 0, 1, 0, 0, 1, 1, 1, 1, 1, 2] },
        { "extension", 9, [1, 2, 0, 8, 1, 22, 4, 0, 1, 12, 2, 3, 0xFFEC, 5, 0xFFF6, 1, 1, 1] },
    };

    public static TheoryData<string, int, ushort[]> BrokenPositionings => new()
    {
        { "device outside table", 1, [1, 18, 0x11, 5, 10, 12, 200, 1, 0x1234, 1, 1, 1] },
        { "unsorted pair set", 2, [1, 22, 4, 0, 1, 12, 2, 5, 0xFFEC, 3, 0xFFF6, 1, 1, 1] },
        { "class matrix outside table", 2, [2, 24, 4, 0, 30, 38, 2, 200, 0, 0, 0, 0xFFF0, 1, 1, 1, 1, 1, 1, 1, 2, 1, 3, 4, 1] },
        { "unknown anchor format", 3, [1, 16, 1, 10, 0, 7, 100, 200, 1, 1, 1] },
        { "mark class outside class count", 4, [1, 34, 40, 1, 12, 24, 1, 1, 6, 1, 10, 20, 1, 4, 1, 30, 40, 1, 1, 2, 1, 1, 1] },
        { "null mark anchor", 6, [1, 34, 40, 1, 12, 24, 1, 0, 0, 1, 10, 20, 1, 4, 1, 30, 40, 1, 1, 2, 1, 1, 1] },
        { "ligature anchor outside table", 5, [1, 38, 44, 1, 12, 24, 1, 0, 6, 1, 10, 20, 1, 4, 1, 900, 1, 30, 40, 1, 1, 2, 1, 1, 1] },
    };

    [Theory]
    [MemberData(nameof(ValidSubstitutions))]
    public void ValidateLookupTable_ShouldCreditEverySubstitutionLookupType(string name, int type, ushort[] subtable)
    {
        var table = LayoutTable(Lookup(type, subtable));

        var status = OpenTypeLayoutValidator.ValidateLookupTable(table, true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out var lookups, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(status == FontVerificationStatus.Passed, name);
        Assert.Equal(1, lookups);
    }

    [Theory]
    [MemberData(nameof(BrokenSubstitutions))]
    public void ValidateLookupTable_ShouldRejectDamagedSubstitutionLookups(string name, int type, ushort[] subtable)
    {
        var table = LayoutTable(Lookup(type, subtable));

        var status = OpenTypeLayoutValidator.ValidateLookupTable(table, true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(status == FontVerificationStatus.Failed, name);
    }

    [Theory]
    [MemberData(nameof(ValidPositionings))]
    public void ValidateLookupTable_ShouldCreditEveryPositioningLookupType(string name, int type, ushort[] subtable)
    {
        var table = LayoutTable(Lookup(type, subtable));

        var status = OpenTypeLayoutValidator.ValidateLookupTable(table, false, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(status == FontVerificationStatus.Passed, name);
    }

    [Theory]
    [MemberData(nameof(BrokenPositionings))]
    public void ValidateLookupTable_ShouldRejectDamagedPositioningLookups(string name, int type, ushort[] subtable)
    {
        var table = LayoutTable(Lookup(type, subtable));

        var status = OpenTypeLayoutValidator.ValidateLookupTable(table, false, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(status == FontVerificationStatus.Failed, name);
    }

    [Fact]
    public void ValidateLookupTable_ShouldResolveMarkFilteringSetsThroughGlyphDefinitions()
    {
        var definitions = Bytes(1, 2, 14, 0, 0, 0, 26, 1, 1, 3, 1, 3, 1, 1, 1, 0, 8, 1, 1, 2);
        ushort[] ligature = [1, 18, 1, 8, 1, 4, 7, 2, 2, 1, 1, 1];

        var definitionStatus = OpenTypeLayoutValidator.ValidateGlyphDefinitions(definitions, Glyphs, out var summary, cancellationToken: TestContext.Current.CancellationToken);
        var inside = OpenTypeLayoutValidator.ValidateLookupTable(LayoutTable(Lookup(4, ligature, markFilteringSet: 0)), true, Glyphs, summary, out _, cancellationToken: TestContext.Current.CancellationToken);
        var outside = OpenTypeLayoutValidator.ValidateLookupTable(LayoutTable(Lookup(4, ligature, markFilteringSet: 1)), true, Glyphs, summary, out _, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(FontVerificationStatus.Passed, definitionStatus);
        Assert.Equal(1, summary.MarkGlyphSetCount);
        Assert.True(summary.HasGlyphClasses);
        Assert.Equal(FontVerificationStatus.Passed, inside);
        Assert.Equal(FontVerificationStatus.Failed, outside);
    }

    [Fact]
    public void ValidateGlyphDefinitions_ShouldRejectAMarkGlyphSetOutsideTheTable()
    {
        var definitions = Bytes(1, 2, 14, 0, 0, 0, 26, 1, 1, 3, 1, 3, 1, 1, 1, 0, 200, 1, 1, 2);

        Assert.Equal(FontVerificationStatus.Failed, OpenTypeLayoutValidator.ValidateGlyphDefinitions(definitions, Glyphs, out _, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("one-glyph overlap, shared glyph counted once", 2, 5, FontVerificationStatus.Passed)]
    [InlineData("one-glyph overlap, shared glyph counted twice", 3, 6, FontVerificationStatus.Passed)]
    [InlineData("one-glyph overlap, index skips ahead", 4, 7, FontVerificationStatus.Failed)]
    public void ValidateLookupTable_ShouldAcceptCoverageRangesThatShareOneGlyph(string name, int secondStartIndex, int substitutes, FontVerificationStatus expected)
    {
        // Several shipping fonts start a coverage range on the glyph the range before it ends on; HarfBuzz finds the
        // glyph either way. The pre-fix validator demanded each range start after the previous one and failed them.
        var status = OpenTypeLayoutValidator.ValidateLookupTable(
            LayoutTable(Lookup(1, SingleSubstitution(substitutes, [1, 3, 0], [3, 5, (ushort)secondStartIndex]))), true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(status == expected, $"{name}: {status}");
    }

    [Fact]
    public void ValidateLookupTable_ShouldLeaveDeeplyOverlappingCoverageRangesUnknownAndUnsortedOnesFailed()
    {
        var overlapping = LayoutTable(Lookup(1, SingleSubstitution(6, [1, 4, 0], [3, 5, 4])));
        var unsorted = LayoutTable(Lookup(1, SingleSubstitution(5, [3, 5, 0], [1, 2, 3])));

        Assert.Equal(FontVerificationStatus.Unknown, OpenTypeLayoutValidator.ValidateLookupTable(overlapping, true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Failed, OpenTypeLayoutValidator.ValidateLookupTable(unsorted, true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ValidateGlyphDefinitions_ShouldAcceptClassRangesThatShareOneGlyphAndLeaveDeeperOverlapsUnknown()
    {
        // Mukta, Modak, Lava Kannada and Lava Telugu, shipped with macOS, have GlyphClassDef ranges like the first.
        static byte[] Definitions(ushort secondStart) => Bytes(1, 0, 12, 0, 0, 0, 2, 2, 1, 3, 1, secondStart, 5, 1);

        Assert.Equal(FontVerificationStatus.Passed, OpenTypeLayoutValidator.ValidateGlyphDefinitions(Definitions(3), Glyphs, out _, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Unknown, OpenTypeLayoutValidator.ValidateGlyphDefinitions(Definitions(2), Glyphs, out _, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Failed, OpenTypeLayoutValidator.ValidateGlyphDefinitions(Definitions(0), Glyphs, out _, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ValidateLookupTable_ShouldWalkSharedScriptAndLanguageTablesOnce()
    {
        // 3000 script records name one Script whose 3000 language records name one LangSys of 3000 feature indices.
        // Walked per reference that is 27 billion reads; the pre-fix validator never finished it.
        var table = FannedOutScriptList(3000);

        var status = OpenTypeLayoutValidator.ValidateLookupTable(table, true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(FontVerificationStatus.Passed, status);
    }

    [Fact]
    public void ValidateLookupTable_ShouldGiveUpAsUnknownWhenATableAsksForFarMoreWorkThanItsSize()
    {
        // Each single substitution has its own delta, so every one rechecks the whole shared coverage.
        const int Covered = 20000;

        var few = OpenTypeLayoutValidator.ValidateLookupTable(SharedCoverageTable(2, Covered), true, Covered + 400, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellationToken: TestContext.Current.CancellationToken);
        var many = OpenTypeLayoutValidator.ValidateLookupTable(SharedCoverageTable(200, Covered), true, Covered + 400, OpenTypeGlyphDefinitionSummary.Absent, out var lookups, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(FontVerificationStatus.Passed, few);
        Assert.Equal(FontVerificationStatus.Unknown, many);
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void Validation_ShouldStopWhenCancelled()
    {
        var gsub = LayoutTable(Lookup(4, [1, 18, 1, 8, 1, 4, 3, 2, 2, 1, 1, 1]));
        var data = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = gsub);
        var face = OpenTypeFontReader.Read(data).Faces[0];
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => OpenTypeLayoutValidator.ValidateLookupTable(gsub, true, Glyphs, OpenTypeGlyphDefinitionSummary.Absent, out _, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => OpenTypeFeatureVerifier.VerifyLayout(face, data, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => FontQualityVerifier.Verify(data, face, FontFaceInspector.Inspect(face), true, cancellationToken: cancellation.Token));
    }

    [Fact]
    public void ValidateKerning_ShouldCheckBoundsAcceptPairsOutOfOrderAndLeaveStateMachinesUnknown()
    {
        var sorted = Bytes(0, 1, 0, 26, 1, 2, 12, 1, 0, 1, 2, 0xFFCE, 1, 3, 0xFFD8);
        var unsorted = Bytes(0, 1, 0, 26, 1, 2, 12, 1, 0, 1, 3, 0xFFCE, 1, 2, 0xFFD8);
        var truncated = Bytes(0, 1, 0, 26, 1, 9, 12, 1, 0, 1, 2, 0xFFCE, 1, 3, 0xFFD8);
        var appleStateMachine = Bytes(1, 0, 0, 1, 0, 12, 0x0001, 0, 0, 0);

        Assert.Equal(FontVerificationStatus.Passed, OpenTypeLayoutValidator.ValidateKerning(sorted, Glyphs, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Passed, OpenTypeLayoutValidator.ValidateKerning(unsorted, Glyphs, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Failed, OpenTypeLayoutValidator.ValidateKerning(truncated, Glyphs, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Unknown, OpenTypeLayoutValidator.ValidateKerning(appleStateMachine, Glyphs, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ValidateJustification_ShouldBoundModificationListsByTheLookupLists()
    {
        static byte[] Justification(ushort lookupIndex) => Bytes(1, 0, 1, 0x6C61, 0x746E, 12, 0, 6, 0, 1, 4, 0, 0, 20, 0, 0, 0, 0, 0, 0, 0, 1, lookupIndex);

        var inside = OpenTypeLayoutValidator.ValidateJustification(Justification(0), Glyphs, 0, 1, OpenTypeGlyphDefinitionSummary.Absent, cancellationToken: TestContext.Current.CancellationToken);
        var outside = OpenTypeLayoutValidator.ValidateJustification(Justification(5), Glyphs, 0, 1, OpenTypeGlyphDefinitionSummary.Absent, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(FontVerificationStatus.Passed, inside);
        Assert.Equal(FontVerificationStatus.Failed, outside);
    }

    [Fact]
    public void VerifyLayout_ShouldCreditAValidLigatureLookupThatHarfBuzzLoads()
    {
        // The pre-fix verifier only parsed single substitutions and returned Unknown for every other lookup type.
        var data = GeneratedAnalysisFont.Create(modify: tables => tables["GSUB"] = LayoutTable(Lookup(4, [1, 18, 1, 8, 1, 4, 3, 2, 2, 1, 1, 1])));
        var face = OpenTypeFontReader.Read(data).Faces[0];

        Assert.Equal(FontVerificationStatus.Passed, OpenTypeFeatureVerifier.VerifyLayout(face, data, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(FontVerificationStatus.Passed, OpenTypeFeatureVerifier.VerifyLayout(face, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void VerifyLayout_ShouldWithholdCreditForUnparsedLayoutTables()
    {
        var data = GeneratedAnalysisFont.Create(modify: tables => tables["MATH"] = Bytes(1, 0, 0, 0, 0));

        Assert.Equal(FontVerificationStatus.Unknown, OpenTypeFeatureVerifier.VerifyLayout(OpenTypeFontReader.Read(data).Faces[0], data, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void VerifyLayout_ShouldCreditShippingSystemFonts()
    {
        string[] candidates =
        [
            @"C:\Windows\Fonts\arial.ttf",
            @"C:\Windows\Fonts\msyh.ttc",
            "/System/Library/Fonts/Supplemental/Arial.ttf",
            "/System/Library/Fonts/Supplemental/Verdana.ttf",

            // Not DejaVuSans.ttf: it also holds a MATH table, which is not parsed and so leaves its layout unknown.
            "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        ];
        var present = candidates.Where(File.Exists).ToArray();
        if (present.Length == 0)
        {
            Assert.Skip("No known system font with GSUB or GPOS lookups is installed.");
        }

        foreach (var path in present)
        {
            var data = File.ReadAllBytes(path);
            var face = OpenTypeFontReader.Read(data).Faces[0];
            Assert.True(face.Tables.ContainsKey(OpenTypeTag.FromString("GPOS")) || face.Tables.ContainsKey(OpenTypeTag.FromString("GSUB")), path);
            Assert.Equal((path, FontVerificationStatus.Passed), (path, OpenTypeFeatureVerifier.VerifyLayout(face, data, cancellationToken: TestContext.Current.CancellationToken)));
        }
    }

    private static ushort[] Lookup(int type, ushort[] subtable, int? markFilteringSet = null)
    {
        ushort[] header = markFilteringSet is { } set
            ? [(ushort)type, 0x0010, 1, 10, (ushort)set]
            : [(ushort)type, 0, 1, 8];
        return [.. header, .. subtable];
    }

    private static byte[] LayoutTable(params ushort[][] lookups)
    {
        var words = new List<ushort> { 1, 0, 10, 12, 14, 0, 0, (ushort)lookups.Length };
        var offset = 2 + (lookups.Length * 2);
        foreach (var lookup in lookups)
        {
            words.Add((ushort)offset);
            offset += lookup.Length * 2;
        }

        foreach (var lookup in lookups)
        {
            words.AddRange(lookup);
        }

        return Bytes([.. words]);
    }

    private static ushort[] SingleSubstitution(int substitutes, params ushort[][] ranges)
    {
        // Format 2 with a format 2 coverage of the given (start, end, start index) ranges.
        List<ushort> words = [2, (ushort)(6 + (substitutes * 2)), (ushort)substitutes, .. Enumerable.Repeat((ushort)9, substitutes), 2, (ushort)ranges.Length];
        foreach (var range in ranges)
        {
            words.AddRange(range);
        }

        return [.. words];
    }

    private static byte[] FannedOutScriptList(int fanOut)
    {
        // No lookups; one 'liga' feature without lookups; the ScriptList starts at byte 24.
        List<ushort> words = [1, 0, 24, 12, 10, 0, 1, 0x6C69, 0x6761, 8, 0, 0, (ushort)fanOut];
        for (var index = 0; index < fanOut; index++)
        {
            words.AddRange([0x6C61, 0x746E, (ushort)(2 + (fanOut * 6))]);
        }

        words.AddRange([0, (ushort)fanOut]);
        for (var index = 0; index < fanOut; index++)
        {
            words.AddRange([0x454E, 0x4720, (ushort)(4 + (fanOut * 6))]);
        }

        words.AddRange([0, 0xFFFF, (ushort)fanOut]);
        words.AddRange(Enumerable.Repeat((ushort)0, fanOut));
        return Bytes([.. words]);
    }

    private static byte[] SharedCoverageTable(int subtables, int covered)
    {
        // One single substitution lookup; subtable i adds i + 1 to every glyph of one format 1 coverage after them all.
        var firstSubtable = 6 + (subtables * 2);
        var coverage = firstSubtable + (subtables * 6);
        List<ushort> words = [1, 0, (ushort)subtables];
        for (var index = 0; index < subtables; index++)
        {
            words.Add((ushort)(firstSubtable + (index * 6)));
        }

        for (var index = 0; index < subtables; index++)
        {
            words.AddRange([1, (ushort)(coverage - firstSubtable - (index * 6)), (ushort)(index + 1)]);
        }

        words.AddRange([1, (ushort)covered]);
        for (var glyph = 0; glyph < covered; glyph++)
        {
            words.Add((ushort)glyph);
        }

        return LayoutTable([.. words]);
    }

    private static byte[] Bytes(params ushort[] words)
    {
        var bytes = new byte[words.Length * 2];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(index * 2, 2), words[index]);
        }

        return bytes;
    }
}
