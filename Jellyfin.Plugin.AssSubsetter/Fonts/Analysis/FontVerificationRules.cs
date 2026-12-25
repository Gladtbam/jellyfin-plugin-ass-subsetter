using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Decides what the checks of a Face allow: loading it, comparing its glyphs, and the points it is retained by.</summary>
internal static class FontVerificationRules
{
    // The relaxed gate for the copy that stays when exact-content duplicates are merged: Skia and HarfBuzz must load
    // the Face and no verifier that ran may have failed. FreeType or libass reporting Unknown because they are not
    // installed, and a layout table the validator cannot parse, are accepted.
    internal static string? LoadError(IReadOnlyDictionary<string, FontVerificationStatus> verification)
    {
        string[] required = ["skia", "harfbuzz"];
        string[] checks = ["skia", "harfbuzz", "freetype", "libass", "layout", "vertical", "color", "axes"];
        var failures = required
            .Where(check => (verification.TryGetValue(check, out var status) ? status : FontVerificationStatus.Unknown) != FontVerificationStatus.Passed)
            .Concat(checks.Where(check => verification.TryGetValue(check, out var status) && status == FontVerificationStatus.Failed))
            .Distinct(StringComparer.Ordinal)
            .Select(check => check + "=" + (verification.TryGetValue(check, out var status) ? status : FontVerificationStatus.Unknown))
            .ToArray();
        return failures.Length == 0 ? null : "Load verification failed: " + string.Join(", ", failures) + ".";
    }

    internal static string? FunctionalError(IReadOnlyDictionary<string, FontVerificationStatus> verification)
    {
        string[] requiredNative = ["skia", "harfbuzz", "freetype", "libass"];
        string[] capabilities = ["layout", "vertical", "color", "axes"];
        var failures = new List<string>();
        foreach (var check in requiredNative.Concat(capabilities))
        {
            var status = verification.TryGetValue(check, out var value)
                ? value
                : FontVerificationStatus.Unknown;
            if (status != FontVerificationStatus.Passed
                && !(capabilities.Contains(check, StringComparer.Ordinal) && status == FontVerificationStatus.NotApplicable))
            {
                failures.Add($"{check}={status}");
            }
        }

        return failures.Count == 0 ? null : "Functional verification incomplete: " + string.Join(", ", failures) + ".";
    }

    internal static FontRetentionQualityEvidence Quality(
        InspectedFontFace inspected,
        FontIdentityEvidence identity,
        bool characterEvidenceComplete,
        Dictionary<string, FontVerificationStatus> verification)
    {
        var signals = new HashSet<FontQualitySignal>
        {
            FontQualitySignal.ValidTables,
            FontQualitySignal.CompatibleTechnology
        };
        Add(signals, FontQualitySignal.CommonGlyphContentCorrect, characterEvidenceComplete);
        Add(signals, FontQualitySignal.CoverageComplete, characterEvidenceComplete);
        Add(signals, FontQualitySignal.ValidCmap, inspected.ValidCmapCount > 0);
        Add(signals, FontQualitySignal.ValidChecksums, verification["checksums"] == FontVerificationStatus.Passed);
        Add(signals, FontQualitySignal.LayoutComplete, verification["layout"] == FontVerificationStatus.Passed);
        Add(signals, FontQualitySignal.ColorGlyphsComplete, verification["color"] == FontVerificationStatus.Passed);
        Add(signals, FontQualitySignal.VariationAxesComplete, verification["axes"] == FontVerificationStatus.Passed);
        Add(
            signals,
            FontQualitySignal.StableNativeLoaders,
            verification["skia"] == FontVerificationStatus.Passed
            && verification["harfbuzz"] == FontVerificationStatus.Passed
            && verification["freetype"] == FontVerificationStatus.Passed
            && verification["libass"] == FontVerificationStatus.Passed);
        Add(signals, FontQualitySignal.VerticalMetricsComplete, verification["vertical"] == FontVerificationStatus.Passed);
        Add(signals, FontQualitySignal.EmbeddingRights, verification["embeddingRights"] == FontVerificationStatus.Passed);
        Add(signals, FontQualitySignal.VariationSelectorsComplete, characterEvidenceComplete && inspected.IsMappingComplete && inspected.VariationMappings.Count > 0);
        Add(signals, FontQualitySignal.ReliableVersion, identity.Version.IsReliable);
        Add(signals, FontQualitySignal.ConsistentVersionSources, identity.Version.IsReliable && identity.Version.Sources.Count > 1);
        Add(signals, FontQualitySignal.CoherentVendor, identity.VendorId is not null);
        Add(signals, FontQualitySignal.PostScriptName, identity.PostScriptName is not null);
        Add(signals, FontQualitySignal.TypographicNames, identity.FamilyNameId == 16 && identity.SubfamilyNameId == 17);
        Add(signals, FontQualitySignal.WwsNames, identity.FamilyNameId == 21 && identity.SubfamilyNameId == 22);
        Add(signals, FontQualitySignal.LegacyNames, identity.FamilyNameId == 1 && identity.SubfamilyNameId == 2);
        Add(signals, FontQualitySignal.FullName, identity.FullName is not null);
        Add(signals, FontQualitySignal.UniqueId, identity.UniqueId is not null);
        Add(signals, FontQualitySignal.AliasesComplete, inspected.Names.Count > 0);
        return new FontRetentionQualityEvidence(signals, identity.Version.Value) { Verification = verification };
    }

    private static void Add(HashSet<FontQualitySignal> signals, FontQualitySignal signal, bool condition)
    {
        if (condition)
        {
            signals.Add(signal);
        }
    }
}
