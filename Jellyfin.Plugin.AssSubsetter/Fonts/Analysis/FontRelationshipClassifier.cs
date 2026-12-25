using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Classifies a Face pair with the approved strict first-match relationship chain.</summary>
public sealed class FontRelationshipClassifier
{
    private const int MaxSmallGlyphDifferences = 16;

    // Per-Face derived data, computed once per evidence instance however many pairs it takes part in.
    private static readonly ConditionalWeakTable<FontFaceEvidence, GlyphIndex> _glyphIndexes = [];

    private static readonly FontSemanticGroup[] _functionalGroups =
    [
        FontSemanticGroup.Mapping,
        FontSemanticGroup.OutlinesAndMetrics,
        FontSemanticGroup.Layout,
        FontSemanticGroup.Hinting,
        FontSemanticGroup.ColorAndBitmap,
        FontSemanticGroup.Variation,
        FontSemanticGroup.OtherFunctional
    ];

    /// <summary>Returns the first relationship proven by complete pair evidence.</summary>
    /// <param name="left">Evidence for the left candidate.</param>
    /// <param name="right">Evidence for the right candidate.</param>
    /// <returns>The relationship, evidence keys, and safe direct replacement directions.</returns>
    public FontRelationshipResult Classify(FontFaceEvidence left, FontFaceEvidence right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (!left.IsClassifiable || !right.IsClassifiable)
        {
            return Result(FontRelationshipKind.Unclassifiable, false, false, "classification.incomplete");
        }

        // Two paths of one physical file, or two Faces inside one file, can never stand in for each other: removing
        // the file removes both.
        var samePhysicalFile = string.Equals(left.PhysicalFileId, right.PhysicalFileId, StringComparison.Ordinal);
        if (ExactMatch(left, right) is { } exact)
        {
            return ExactResult(exact, left, right, samePhysicalFile);
        }

        if (!left.IsFunctionallyVerified || !right.IsFunctionallyVerified)
        {
            return Result(FontRelationshipKind.Unclassifiable, false, false, "verification.incomplete");
        }

        var result = ClassifyVerified(left, right);
        return samePhysicalFile && (result.LeftCanReplaceRight || result.RightCanReplaceLeft)
            ? result with { LeftCanReplaceRight = false, RightCanReplaceLeft = false, EvidenceKeys = [.. result.EvidenceKeys, "file.same-physical"] }
            : result;
    }

    private static FontRelationshipResult ExactResult(
        FontRelationshipKind kind,
        FontFaceEvidence left,
        FontFaceEvidence right,
        bool samePhysicalFile)
    {
        // Exact content renders identically, so only the copy that stays has to load. Directory policy, protected
        // and linked files and whole-file replacement are still enforced by retention and quarantine.
        var leftReplaces = !samePhysicalFile && left.IsLoadVerified;
        var rightReplaces = !samePhysicalFile && right.IsLoadVerified;
        List<string> keys = kind == FontRelationshipKind.IdenticalFileHash
            ? ["container.sha256", "face.index"]
            : ["face.strict-fingerprint"];
        if (samePhysicalFile)
        {
            keys.Add("file.same-physical");
        }
        else if (!left.IsLoadVerified || !right.IsLoadVerified)
        {
            keys.Add("verification.load-incomplete");
        }

        return Result(kind, leftReplaces, rightReplaces, [.. keys]);
    }

    private static FontRelationshipResult ClassifyVerified(FontFaceEvidence left, FontFaceEvidence right)
    {
        // Every relationship before the name conflicts needs equal structural fields; check them before any glyphs.
        if (!StructuralFieldsEqual(left, right))
        {
            return NameRelationship(left, right);
        }

        if (!GlyphMapComplete(left) || !GlyphMapComplete(right))
        {
            return Result(FontRelationshipKind.Unclassifiable, false, false, "glyphs.incomplete");
        }

        if (RenderingAndLayoutEquivalent(left, right))
        {
            (var leftReplaces, var rightReplaces) = ReplacementDirections(left, right);
            return Result(FontRelationshipKind.RenderingAndLayoutEquivalent, leftReplaces, rightReplaces, "semantics.all");
        }

        if (MetadataOnlyDifference(left, right))
        {
            (var leftReplaces, var rightReplaces) = ReplacementDirections(left, right);
            return Result(FontRelationshipKind.MetadataOnlyDifference, leftReplaces, rightReplaces, "semantics.metadata");
        }

        var superset = CoverageSuperset(left, right);
        if (superset is not null)
        {
            return superset;
        }

        if (!SameIdentity(left, right))
        {
            return NameRelationship(left, right);
        }

        // The report-only relationships below compare rendered glyphs; Faces load those fingerprints only when a
        // pair can reach one of them.
        if (ReportComparesRenderedGlyphs(left, right)
            && (!DeepCharacterEvidenceComplete(left) || !DeepCharacterEvidenceComplete(right)))
        {
            return Result(FontRelationshipKind.Unclassifiable, false, false, "glyphs.incomplete");
        }

        if (CoverageVariant(left, right))
        {
            return Result(FontRelationshipKind.CoverageVariant, false, false, "coverage.intersection");
        }

        var differingGlyphs = DifferingGlyphs(left, right);
        if (SmallGlyphDifference(left, right, differingGlyphs))
        {
            // A newer release of the same font that redraws a few glyphs, and keeps the mapping, layout, hinting and
            // font-wide metrics of the older one, replaces it: the redrawn glyphs are the vendor's corrections. One that
            // draws nothing where the older one draws a glyph would lose that character, so both releases stay.
            (var leftReplaces, var rightReplaces) = NewerReleaseDirections(left, right);
            leftReplaces &= !BlanksAnyOf(differingGlyphs, left, right);
            rightReplaces &= !BlanksAnyOf(differingGlyphs, right, left);
            return new FontRelationshipResult(
                FontRelationshipKind.SmallGlyphDifference,
                leftReplaces,
                rightReplaces,
                leftReplaces || rightReplaces ? ["glyphs.bounded-difference", "version.newer"] : ["glyphs.bounded-difference"],
                differingGlyphs);
        }

        if (OnlySemanticGroupDiffers(left, right, FontSemanticGroup.Layout))
        {
            return Result(FontRelationshipKind.LayoutOnlyDifference, false, false, "semantics.layout");
        }

        if (OnlySemanticGroupDiffers(left, right, FontSemanticGroup.Hinting))
        {
            return Result(FontRelationshipKind.HintingOnlyDifference, false, false, "semantics.hinting");
        }

        if (CompareVersions(left, right) is { } order && order != 0)
        {
            return Result(FontRelationshipKind.VersionConflict, false, false, "identity.same", "version.orderable");
        }

        return Result(FontRelationshipKind.SameIdentityContentConflict, false, false, "identity.same", "semantics.conflict");
    }

    /// <summary>
    /// Whether a same-identity pair could be a coverage variant, a small glyph difference, or a layout-only or
    /// hinting-only difference. Each needs every semantic group but one to match.
    /// </summary>
    private static bool ReportComparesRenderedGlyphs(FontFaceEvidence left, FontFaceEvidence right)
        => SemanticGroupsEqual(left, right, _functionalGroups.Where(group => group != FontSemanticGroup.Mapping))
            || SemanticGroupsEqual(left, right, _functionalGroups.Where(group => group != FontSemanticGroup.OutlinesAndMetrics))
            || SemanticGroupsEqual(left, right, Enum.GetValues<FontSemanticGroup>().Where(group => group != FontSemanticGroup.Layout))
            || SemanticGroupsEqual(left, right, Enum.GetValues<FontSemanticGroup>().Where(group => group != FontSemanticGroup.Hinting));

    private static FontRelationshipResult NameRelationship(FontFaceEvidence left, FontFaceEvidence right)
    {
        if (SameValue(left.Identity.PostScriptName, right.Identity.PostScriptName))
        {
            return Result(FontRelationshipKind.PostScriptNameConflict, false, false, "name.postscript");
        }

        if (HasConflictingNameReference(left.Identity, right.Identity))
        {
            return Result(FontRelationshipKind.CrossNameConflict, false, false, "name.cross-reference");
        }

        return Result(FontRelationshipKind.Independent, false, false, "identity.independent");
    }

    /// <summary>Matches the file hashes or strict Face fingerprints.</summary>
    /// <param name="left">The first Face.</param>
    /// <param name="right">The second Face.</param>
    /// <returns>The matching relationship, if any.</returns>
    internal static FontRelationshipKind? ExactMatch(FontFaceEvidence left, FontFaceEvidence right)
    {
        if (!string.Equals(left.PhysicalFileId, right.PhysicalFileId, StringComparison.Ordinal)
            && left.FaceIndex == right.FaceIndex
            && left.FileHash.Length > 0
            && Equal(left.FileHash, right.FileHash))
        {
            return FontRelationshipKind.IdenticalFileHash;
        }

        return left.StrictFingerprint.Length > 0 && Equal(left.StrictFingerprint, right.StrictFingerprint)
            ? FontRelationshipKind.StrictFaceDuplicate
            : null;
    }

    // With every outline, metric, hinting and variation group equal, equal glyph IDs render equal glyphs, so these
    // two compare the verified cmap glyph IDs rather than rendered fingerprints.
    private static bool RenderingAndLayoutEquivalent(FontFaceEvidence left, FontFaceEvidence right)
    {
        return SemanticGroupsEqual(left, right, Enum.GetValues<FontSemanticGroup>())
            && GlyphMapsEqual(left, right)
            && VariationGlyphsEqual(left, right);
    }

    private static bool MetadataOnlyDifference(FontFaceEvidence left, FontFaceEvidence right)
    {
        return !SemanticGroupEqual(left, right, FontSemanticGroup.Metadata)
            && SemanticGroupsEqual(left, right, _functionalGroups)
            && GlyphMapsEqual(left, right)
            && VariationGlyphsEqual(left, right);
    }

    private static FontRelationshipResult? CoverageSuperset(FontFaceEvidence left, FontFaceEvidence right)
    {
        if (!SameIdentity(left, right)
            || !SemanticGroupsEqual(left, right, _functionalGroups.Where(group => group != FontSemanticGroup.Mapping)))
        {
            return null;
        }

        // Layout lookups and kerning are keyed by glyph ID, so a shared character must map to the very same glyph,
        // not merely to a glyph that looks the same.
        (var common, var commonGlyphsEqual) = CompareGlyphMaps(Glyphs(left), Glyphs(right));
        if (!commonGlyphsEqual)
        {
            return null;
        }

        var leftCount = Glyphs(left).Count;
        var rightCount = Glyphs(right).Count;
        var leftContains = common == rightCount
            && left.VariationSelectors.IsSupersetOf(right.VariationSelectors)
            && VariationGlyphsContain(left, right)
            && (leftCount > rightCount
                || left.VariationSelectors.Count > right.VariationSelectors.Count
                || left.VariationGlyphs.Count > right.VariationGlyphs.Count);
        var rightContains = common == leftCount
            && right.VariationSelectors.IsSupersetOf(left.VariationSelectors)
            && VariationGlyphsContain(right, left)
            && (rightCount > leftCount
                || right.VariationSelectors.Count > left.VariationSelectors.Count
                || right.VariationGlyphs.Count > left.VariationGlyphs.Count);
        if (!leftContains && !rightContains)
        {
            return null;
        }

        (var leftNames, var rightNames) = ReplacementDirections(left, right);
        return Result(FontRelationshipKind.CoverageSuperset, leftContains && leftNames, rightContains && rightNames, "coverage.superset", "glyphs.common-equal");
    }

    private static bool CoverageVariant(FontFaceEvidence left, FontFaceEvidence right)
    {
        if (!SameIdentity(left, right)
            || !SemanticGroupsEqual(left, right, _functionalGroups.Where(group => group != FontSemanticGroup.Mapping))
            || !CommonCharactersEqual(left, right))
        {
            return false;
        }

        var leftContains = right.CharacterFingerprints.Keys.All(left.CharacterFingerprints.ContainsKey);
        var rightContains = left.CharacterFingerprints.Keys.All(right.CharacterFingerprints.ContainsKey);
        if (leftContains || rightContains)
        {
            return false;
        }

        var smallerEvidence = left.CharacterFingerprints.Count <= right.CharacterFingerprints.Count
            ? left.CharacterFingerprints
            : right.CharacterFingerprints;
        var largerEvidence = ReferenceEquals(smallerEvidence, left.CharacterFingerprints)
            ? right.CharacterFingerprints
            : left.CharacterFingerprints;
        var smaller = smallerEvidence.Count;
        var intersection = smallerEvidence.Keys.Count(largerEvidence.ContainsKey);
        return smaller > 0 && intersection * 100L >= smaller * 95L;
    }

    private static bool SmallGlyphDifference(
        FontFaceEvidence left,
        FontFaceEvidence right,
        uint[] differingGlyphs)
    {
        var comparable = left.CharacterFingerprints.Count;
        return differingGlyphs.Length is > 0 and <= MaxSmallGlyphDifferences
            && comparable > 0
            && differingGlyphs.Length * 100L <= comparable
            && SameIdentity(left, right)
            && SemanticGroupsEqual(left, right, _functionalGroups.Where(group => group != FontSemanticGroup.OutlinesAndMetrics))
            && CoverageEqual(left, right)
            && SelectorsEqualExceptChangedGlyphs(left, right, differingGlyphs)

            // Only encoded glyphs can be counted and reported, so the others must not differ at all.
            && Equal(left.UnencodedGlyphsFingerprint, right.UnencodedGlyphsFingerprint);
    }

    /// <summary>
    /// Like <see cref="SelectorsEqual"/>, except that a variation sequence may render differently when it shows the very
    /// glyph of its base character and that character is one of the differing glyphs: it is the same redrawn glyph,
    /// already counted once. 鮻 and 鮻 with VS17 in A P-OTF KizaKinryou Std 1.003 and 1.004 are one such glyph.
    /// </summary>
    private static bool SelectorsEqualExceptChangedGlyphs(FontFaceEvidence left, FontFaceEvidence right, uint[] differingGlyphs)
    {
        if (!left.VariationSelectors.SetEquals(right.VariationSelectors)
            || left.VariationFingerprints.Count != right.VariationFingerprints.Count)
        {
            return false;
        }

        foreach (var (sequence, fingerprint) in right.VariationFingerprints)
        {
            if (!left.VariationFingerprints.TryGetValue(sequence, out var other)
                || (!Equal(fingerprint, other) && !ShowsDifferingBaseGlyph(left, right, sequence, differingGlyphs)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ShowsDifferingBaseGlyph(FontFaceEvidence left, FontFaceEvidence right, ulong sequence, uint[] differingGlyphs)
    {
        // Variation keys hold the selector above bit 21 and the base scalar below it.
        var baseCharacter = (uint)(sequence & 0x1FFFFF);
        return Array.BinarySearch(differingGlyphs, baseCharacter) >= 0
            && ShowsBaseGlyph(left, sequence, baseCharacter)
            && ShowsBaseGlyph(right, sequence, baseCharacter);
    }

    private static bool ShowsBaseGlyph(FontFaceEvidence face, ulong sequence, uint baseCharacter)
        => face.VariationGlyphs.TryGetValue(sequence, out var glyph)
            && Glyphs(face).TryGetGlyph(baseCharacter, out var baseGlyph)
            && glyph == baseGlyph;

    /// <summary>
    /// Compares two reliable declared versions; <see langword="null"/> when either is missing or unreliable, or when
    /// their order depends on how the minor version is read: 1.10 follows 1.9 as a number of releases and precedes it as a
    /// decimal, and vendors number both ways.
    /// </summary>
    private static int? CompareVersions(FontFaceEvidence left, FontFaceEvidence right)
    {
        if (left.Identity.Version is not { IsReliable: true, Value: { } leftVersion }
            || right.Identity.Version is not { IsReliable: true, Value: { } rightVersion })
        {
            return null;
        }

        var order = leftVersion.CompareTo(rightVersion);
        return order == ReleaseNumber(leftVersion).CompareTo(ReleaseNumber(rightVersion)) ? order : null;
    }

    private static (decimal Major, decimal Minor) ReleaseNumber(decimal version)
    {
        // A decimal keeps the digits it was declared with, so 1.10 has the minor version 10 and 1.1 has 1.
        var major = decimal.Truncate(version);
        var minor = version - major;
        for (var digit = 0; digit < version.Scale; digit++)
        {
            minor *= 10;
        }

        return (major, minor);
    }

    /// <summary>
    /// Lets the newer of two releases with a small glyph difference replace the older one, when both declare reliable,
    /// different versions, their font-wide metrics are equal and the newer one answers every name the older one does.
    /// </summary>
    private static (bool LeftReplacesRight, bool RightReplacesLeft) NewerReleaseDirections(FontFaceEvidence left, FontFaceEvidence right)
    {
        var order = CompareVersions(left, right);
        if (order is null or 0
            || left.FontMetricsFingerprint.IsEmpty
            || !Equal(left.FontMetricsFingerprint, right.FontMetricsFingerprint))
        {
            return (false, false);
        }

        (var leftNames, var rightNames) = ReplacementDirections(left, right);
        return (order > 0 && leftNames, order < 0 && rightNames);
    }

    private static bool BlanksAnyOf(uint[] characters, FontFaceEvidence kept, FontFaceEvidence removed)
        => characters.Any(character => kept.BlankCharacters.Contains(character) && !removed.BlankCharacters.Contains(character));

    private static bool OnlySemanticGroupDiffers(FontFaceEvidence left, FontFaceEvidence right, FontSemanticGroup differingGroup)
    {
        return SameIdentity(left, right)
            && !SemanticGroupEqual(left, right, differingGroup)
            && SemanticGroupsEqual(left, right, Enum.GetValues<FontSemanticGroup>().Where(group => group != differingGroup))
            && CoverageEqual(left, right)
            && SelectorsEqual(left, right)
            && CharacterEvidenceEqual(left, right);
    }

    private static bool SameIdentity(FontFaceEvidence left, FontFaceEvidence right)
    {
        var first = left.Identity;
        var second = right.Identity;
        if (!StructuralFieldsEqual(left, right) || ConflictingOptional(first.VendorId, second.VendorId))
        {
            return false;
        }

        if (first.FamilyName is not null && second.FamilyName is not null)
        {
            return SameValue(first.FamilyName, second.FamilyName)
                && SameValue(first.SubfamilyName, second.SubfamilyName);
        }

        if (first.FullName is not null && second.FullName is not null)
        {
            return SameValue(first.FullName, second.FullName);
        }

        return first.PostScriptName is not null
            && second.PostScriptName is not null
            && SameValue(first.PostScriptName, second.PostScriptName);
    }

    private static bool StructuralFieldsEqual(FontFaceEvidence left, FontFaceEvidence right)
    {
        return string.Equals(left.Technology, right.Technology, StringComparison.Ordinal)
            && left.UnitsPerEm == right.UnitsPerEm
            && left.IsFixedPitch == right.IsFixedPitch
            && left.Identity.Weight == right.Identity.Weight
            && left.Identity.Width == right.Identity.Width
            && left.Identity.Slant == right.Identity.Slant;
    }

    private static (bool LeftReplacesRight, bool RightReplacesLeft) ReplacementDirections(
        FontFaceEvidence left,
        FontFaceEvidence right)
    {
        // Role by role, every name runtime lookup finds the removed Face by must find the kept Face.
        var leftReplaces = FontIdentityResolver.CoversLookupNames(left.Identity, right.Identity);
        var rightReplaces = FontIdentityResolver.CoversLookupNames(right.Identity, left.Identity);
        return (leftReplaces, rightReplaces);
    }

    private static uint[] DifferingGlyphs(FontFaceEvidence left, FontFaceEvidence right)
    {
        if (!CoverageEqual(left, right))
        {
            return [];
        }

        // Only small differences are reported. One extra match proves the limit was exceeded;
        // later rules inspect the original evidence rather than this bounded list.
        uint[] result =
        [
            .. left.CharacterFingerprints
                .Where(pair => !right.CharacterFingerprints.TryGetValue(pair.Key, out var value)
                    || !Equal(pair.Value, value))
                .Select(pair => pair.Key)
                .Take(MaxSmallGlyphDifferences + 1)
        ];
        if (result.Length > MaxSmallGlyphDifferences)
        {
            return [];
        }

        Array.Sort(result);
        return result;
    }

    private static bool CommonCharactersEqual(FontFaceEvidence left, FontFaceEvidence right)
    {
        var smallerEvidence = left.CharacterFingerprints.Count <= right.CharacterFingerprints.Count
            ? left.CharacterFingerprints
            : right.CharacterFingerprints;
        var largerEvidence = ReferenceEquals(smallerEvidence, left.CharacterFingerprints)
            ? right.CharacterFingerprints
            : left.CharacterFingerprints;
        return smallerEvidence.All(pair => !largerEvidence.TryGetValue(pair.Key, out var value)
            || Equal(pair.Value, value));
    }

    private static bool CharacterEvidenceEqual(FontFaceEvidence left, FontFaceEvidence right)
    {
        return left.CharacterFingerprints.Count == right.CharacterFingerprints.Count
            && left.CharacterFingerprints.All(pair => right.CharacterFingerprints.TryGetValue(pair.Key, out var value)
                && Equal(pair.Value, value));
    }

    private static bool DeepCharacterEvidenceComplete(FontFaceEvidence face)
        => face.IsDeepEvidenceComplete && Glyphs(face).FingerprintsComplete(face);

    private static bool GlyphMapComplete(FontFaceEvidence face) => Glyphs(face).IsComplete;

    private static GlyphIndex Glyphs(FontFaceEvidence face) => _glyphIndexes.GetValue(face, static evidence => new GlyphIndex(evidence));

    private static bool GlyphMapsEqual(FontFaceEvidence left, FontFaceEvidence right)
    {
        var first = Glyphs(left);
        var second = Glyphs(right);
        return first.Count == second.Count && CompareGlyphMaps(first, second) is (var common, true) && common == first.Count;
    }

    /// <summary>Counts the shared characters and checks that each maps to the same glyph ID in both Faces.</summary>
    private static (int Common, bool Equal) CompareGlyphMaps(GlyphIndex left, GlyphIndex right)
    {
        var common = 0;
        var leftRange = 0;
        var rightRange = 0;
        while (leftRange < left.Starts.Length && rightRange < right.Starts.Length)
        {
            var start = Math.Max(left.Starts[leftRange], right.Starts[rightRange]);
            var end = Math.Min(left.Ends[leftRange], right.Ends[rightRange]);
            if (start <= end)
            {
                var length = checked((int)(end - start + 1));
                var leftGlyphs = left.Map.Slice(checked((int)(left.Offsets[leftRange] + (start - left.Starts[leftRange])) * 2), length * 2);
                var rightGlyphs = right.Map.Slice(checked((int)(right.Offsets[rightRange] + (start - right.Starts[rightRange])) * 2), length * 2);
                if (!leftGlyphs.Span.SequenceEqual(rightGlyphs.Span))
                {
                    return (common, false);
                }

                common += length;
            }

            if (left.Ends[leftRange] <= right.Ends[rightRange])
            {
                leftRange++;
            }
            else
            {
                rightRange++;
            }
        }

        return (common, true);
    }

    private static bool VariationGlyphsEqual(FontFaceEvidence left, FontFaceEvidence right)
        => left.VariationSelectors.SetEquals(right.VariationSelectors)
            && left.VariationGlyphs.Count == right.VariationGlyphs.Count
            && VariationGlyphsContain(left, right);

    private static bool VariationGlyphsContain(FontFaceEvidence replacement, FontFaceEvidence removed)
        => removed.VariationGlyphs.All(pair => replacement.VariationGlyphs.TryGetValue(pair.Key, out var glyph) && glyph == pair.Value);

    private static bool CoverageEqual(FontFaceEvidence left, FontFaceEvidence right)
        => left.CharacterFingerprints.Count == right.CharacterFingerprints.Count
            && left.CharacterFingerprints.Keys.All(right.CharacterFingerprints.ContainsKey);

    private static bool SelectorsEqual(FontFaceEvidence left, FontFaceEvidence right)
        => left.VariationSelectors.SetEquals(right.VariationSelectors)
            && left.VariationFingerprints.Count == right.VariationFingerprints.Count
            && right.VariationFingerprints.All(pair => left.VariationFingerprints.TryGetValue(pair.Key, out var value)
                && Equal(pair.Value, value));

    private static bool SemanticGroupsEqual(
        FontFaceEvidence left,
        FontFaceEvidence right,
        IEnumerable<FontSemanticGroup> groups)
        => groups.All(group => SemanticGroupEqual(left, right, group));

    internal static bool SemanticGroupEqual(FontFaceEvidence left, FontFaceEvidence right, FontSemanticGroup group)
    {
        var hasLeft = left.SemanticFingerprints.TryGetValue(group, out var leftValue);
        var hasRight = right.SemanticFingerprints.TryGetValue(group, out var rightValue);
        return hasLeft == hasRight && (!hasLeft || Equal(leftValue, rightValue));
    }

    private static bool ConflictingOptional(string? left, string? right)
        => left is not null && right is not null && !string.Equals(left, right, StringComparison.Ordinal);

    private static bool HasConflictingNameReference(FontIdentityEvidence left, FontIdentityEvidence right)
    {
        return RuntimeLookupNames(left).Intersect(RuntimeLookupNames(right), StringComparer.Ordinal).Any(name =>
            name.Length > 0
            && !((SameValue(name, left.FamilyName) || left.FamilyNames.Contains(name))
                && (SameValue(name, right.FamilyName) || right.FamilyNames.Contains(name)))
            && !((SameValue(name, left.SubfamilyName) || left.SubfamilyNames.Contains(name))
                && (SameValue(name, right.SubfamilyName) || right.SubfamilyNames.Contains(name))));
    }

    /// <summary>
    /// The names runtime lookup finds a Face by. Only those can send a request to the wrong Face: Name ID 3, the unique
    /// identifier, is not one, and AlpsExtBold.otf carries the Bold Italic's by mistake. An identity without lookup
    /// roles falls back to every identity name.
    /// </summary>
    private static IReadOnlySet<string> RuntimeLookupNames(FontIdentityEvidence identity)
        => identity.HasLookupNames ? identity.LookupNames : identity.AllNames;

    private static bool SameValue(string? left, string? right)
        => left is not null && right is not null && string.Equals(left, right, StringComparison.Ordinal);

    private static bool Equal(ReadOnlyMemory<byte> left, ReadOnlyMemory<byte> right)
        => left.Span.SequenceEqual(right.Span);

    private static FontRelationshipResult Result(
        FontRelationshipKind kind,
        bool leftCanReplaceRight,
        bool rightCanReplaceLeft,
        params string[] evidenceKeys)
        => new(kind, leftCanReplaceRight, rightCanReplaceLeft, evidenceKeys, []);

    /// <summary>A Face's coverage ranges with the position of each range in its glyph map.</summary>
    private sealed class GlyphIndex
    {
        private bool? _fingerprintsComplete;

        public GlyphIndex(FontFaceEvidence face)
        {
            var ranges = face.UnicodeCoverage;
            Starts = new uint[ranges.Count];
            Ends = new uint[ranges.Count];
            Offsets = new long[ranges.Count];
            Map = face.GlyphMap;
            long count = 0;
            var valid = true;
            for (var index = 0; index < ranges.Count; index++)
            {
                var range = ranges[index];
                if (range.Start > range.End || range.End > 0x10FFFF || (index > 0 && range.Start <= Ends[index - 1]))
                {
                    valid = false;
                }

                Starts[index] = range.Start;
                Ends[index] = range.End;
                Offsets[index] = count;
                count += (long)range.End - range.Start + 1;
            }

            Count = valid && count <= int.MaxValue / 2 ? (int)count : -1;
            IsComplete = Count >= 0 && Map.Length == Count * 2L;
        }

        public uint[] Starts { get; }

        public uint[] Ends { get; }

        public long[] Offsets { get; }

        public ReadOnlyMemory<byte> Map { get; }

        public int Count { get; }

        public bool IsComplete { get; }

        /// <summary>Finds the glyph a character maps to.</summary>
        public bool TryGetGlyph(uint codePoint, out ushort glyph)
        {
            glyph = 0;
            if (!IsComplete)
            {
                return false;
            }

            var index = Array.BinarySearch(Starts, codePoint);
            if (index < 0)
            {
                index = ~index - 1;
            }

            if (index < 0 || codePoint > Ends[index])
            {
                return false;
            }

            glyph = BinaryPrimitives.ReadUInt16BigEndian(Map.Span.Slice(checked((int)((Offsets[index] + (codePoint - Starts[index])) * 2)), 2));
            return true;
        }

        public bool FingerprintsComplete(FontFaceEvidence face)
        {
            return _fingerprintsComplete ??= Count >= 0
                && face.CharacterFingerprints.Count == Count
                && Enumerable.Range(0, Starts.Length).All(index => EveryScalar(Starts[index], Ends[index], face.CharacterFingerprints.ContainsKey));
        }

        private static bool EveryScalar(uint start, uint end, Func<uint, bool> predicate)
        {
            for (var codePoint = start; codePoint <= end; codePoint++)
            {
                if (!predicate(codePoint))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
