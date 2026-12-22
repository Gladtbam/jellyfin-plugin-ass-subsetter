using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Resolves deterministic identity and version evidence from an inspected Face.</summary>
public static class FontIdentityResolver
{
    private static readonly (ushort Family, ushort Subfamily)[] _familyPairs = [(16, 17), (21, 22), (1, 2)];
    private static readonly ushort[] _familyNameIds = [1, 16, 21];
    private static readonly ushort[] _subfamilyNameIds = [2, 17, 22];
    private static readonly ushort[] _identityNameIds = [1, 2, 3, 4, 6, 16, 17, 21, 22];

    /// <summary>Normalizes and orders identity evidence without using filesystem metadata.</summary>
    /// <param name="face">The inspected Face whose decoded records are evaluated.</param>
    /// <returns>Normalized identity and version evidence.</returns>
    public static FontIdentityEvidence Resolve(InspectedFontFace face)
    {
        ArgumentNullException.ThrowIfNull(face);
        var names = face.NameRecords
            .GroupBy(record => record.NameId)
            .ToDictionary(group => group.Key, group => NormalizeValue(OpenTypeNameSelector.SelectPreferred(group) ?? string.Empty));

        var postScriptName = GetName(names, 6);
        (var familyId, var subfamilyId, var family, var subfamily) = SelectFamilyPair(names);
        var fullName = GetName(names, 4);
        var uniqueId = GetName(names, 3);
        var primaryIdentity = postScriptName ?? (family is null ? null : family + "\u001f" + subfamily) ?? fullName ?? uniqueId;
        var allNames = new HashSet<string>(names.Where(name => _identityNameIds.Contains(name.Key)).Select(name => name.Value), StringComparer.Ordinal);

        foreach (var value in face.Names.Select(NormalizeValue).Where(value => value.Length > 0))
        {
            allNames.Add(value);
        }

        var identity = new FontIdentityEvidence(
            postScriptName,
            family,
            subfamily,
            familyId,
            subfamilyId,
            fullName,
            uniqueId,
            primaryIdentity,
            allNames,
            NormalizeOptional(face.VendorId),
            face.Weight,
            face.Width,
            face.Slant,
            ResolveVersion(face, names))
        {
            MapsThroughLegacyCmap = face.MapsThroughLegacyCmap
        };
        return WithNameRoles(identity, face.NameRecords);
    }

    internal static FontIdentityEvidence WithNameRoles(FontIdentityEvidence identity, IReadOnlyList<OpenTypeNameRecord> records)
    {
        return identity with
        {
            FamilyNames = NameValues(records, _familyNameIds),
            SubfamilyNames = NameValues(records, _subfamilyNameIds)
        };
    }

    /// <summary>
    /// Records every name a runtime lookup can find the published Face by, split into the roles runtime lookup uses,
    /// plus the style it ranks by and FreeType's case-sensitive tricky-font match. The values come from the published
    /// Face record because that is what <see cref="RuntimeFontIndex"/> indexes.
    /// </summary>
    /// <param name="identity">The resolved identity.</param>
    /// <param name="face">The published Face record.</param>
    /// <returns>The identity with lookup-name roles.</returns>
    internal static FontIdentityEvidence WithLookupNames(FontIdentityEvidence identity, FontFaceRecord face)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(face);
        var records = face.NameRecords;
        var family = NormalizeValue(face.FamilyName);

        // RuntimeFontIndex: a family request matches the selected family and every Name ID 1, 16 and 21 record; an
        // exact request also matches the inspector's Names (IDs 1, 4, 6 and 16) and every Name ID 21 record.
        var familyNames = NameValues(records, _familyNameIds);
        AddNormalized(familyNames, face.FamilyName);
        var lookupNames = NameValues(records, [21]);
        AddNormalized(lookupNames, face.FamilyName);
        foreach (var name in face.Names)
        {
            AddNormalized(lookupNames, name);
        }

        var instances = new HashSet<string>(StringComparer.Ordinal);
        foreach (var instance in face.NamedInstances)
        {
            var coordinates = string.Join(
                ',',
                instance.Coordinates.Select(location => location.Tag.ToString("X8", CultureInfo.InvariantCulture) + '=' + location.Value.ToString("R", CultureInfo.InvariantCulture)));
            instances.Add(string.Join(
                '\u001f',
                coordinates,
                NormalizeValue(instance.SubfamilyName),
                NormalizeValue(instance.FullName),
                instance.PostScriptName is null ? string.Empty : NormalizeValue(instance.PostScriptName),
                instance.Weight.ToString(CultureInfo.InvariantCulture),
                instance.Width.ToString(CultureInfo.InvariantCulture),
                instance.IsItalic ? "italic" : "upright"));
        }

        // An embedded subset of a Face drawn through a legacy cmap borrows a tricky name, so FreeType runs its hinting
        // programs as GDI does, unless the Face's own family already carries one.
        var tricky = FreeTypeTrickyFonts.Match(face.FamilyName)
            ?? records.Where(record => record.NameId is 1 or 16).Select(record => FreeTypeTrickyFonts.Match(record.Value)).FirstOrDefault(name => name is not null)
            ?? (identity.MapsThroughLegacyCmap ? FreeTypeTrickyFonts.BorrowedName : null);
        return WithNameRoles(identity, records) with
        {
            FamilyNames = familyNames,
            FullNames = NameValues(records, [4]),
            PostScriptNames = NameValues(records, [6]),
            LookupNames = lookupNames,
            InstanceNames = instances,
            RuntimeStyle = string.Join(
                '\u001f',
                family,
                NormalizeValue(face.StyleName),
                face.Weight.ToString(CultureInfo.InvariantCulture),
                face.Width.ToString(CultureInfo.InvariantCulture),
                face.IsItalic ? "italic" : "upright"),
            TrickyFamily = tricky,
            HasLookupNames = true
        };
    }

    /// <summary>
    /// Whether every name, role by role, that runtime lookup can find <paramref name="removed"/> by also finds
    /// <paramref name="kept"/>, with the same family, style and FreeType tricky-font treatment.
    /// </summary>
    /// <param name="kept">The Face that would remain.</param>
    /// <param name="removed">The Face that would be removed.</param>
    /// <returns>Whether the kept Face answers every lookup the removed Face answers.</returns>
    internal static bool CoversLookupNames(FontIdentityEvidence kept, FontIdentityEvidence removed)
    {
        ArgumentNullException.ThrowIfNull(kept);
        ArgumentNullException.ThrowIfNull(removed);
        return kept.HasLookupNames
            && removed.HasLookupNames
            && string.Equals(kept.RuntimeStyle, removed.RuntimeStyle, StringComparison.Ordinal)
            && string.Equals(kept.TrickyFamily, removed.TrickyFamily, StringComparison.Ordinal)
            && kept.FamilyNames.IsSupersetOf(removed.FamilyNames)
            && ExactNames(kept).IsSupersetOf(ExactNames(removed))
            && kept.LookupNames.IsSupersetOf(removed.LookupNames)
            && kept.InstanceNames.IsSupersetOf(removed.InstanceNames);
    }

    /// <summary>
    /// The full and PostScript names. libass and <see cref="RuntimeFontIndex"/> match both in one exact-name step, so a
    /// name a release moves between the two, as A P-OTF KizaKinryou Std 1.004 moved PKizaKinryouStd-Medium from its
    /// full name to its PostScript name alone, still finds the same Face.
    /// </summary>
    private static HashSet<string> ExactNames(FontIdentityEvidence identity)
    {
        var names = new HashSet<string>(identity.FullNames, StringComparer.Ordinal);
        names.UnionWith(identity.PostScriptNames);
        return names;
    }

    private static void AddNormalized(HashSet<string> names, string? value)
    {
        if (value is not null && NormalizeValue(value) is { Length: > 0 } normalized)
        {
            names.Add(normalized);
        }
    }

    private static HashSet<string> NameValues(IReadOnlyList<OpenTypeNameRecord> records, ushort[] ids)
    {
        return records
            .Where(record => ids.Contains(record.NameId))
            .Select(record => NormalizeValue(record.Value))
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static FontVersionEvidence ResolveVersion(InspectedFontFace face, IReadOnlyDictionary<ushort, string> names)
    {
        var sources = new List<string>();
        var values = new List<decimal>();

        // Name ID 5 comes first because its digits tell 1.10 from 1.1, which head.fontRevision stores alike. One that is
        // there but holds no version number, such as 1.10.0, leaves the order of releases unknown.
        var hasReadableName = AddVersion(GetName(names, 5), "name.5", sources, values);
        AddVersion(face.HeadRevision, "head.fontRevision", sources, values);
        AddVersion(GetName(names, 3), "name.3", sources, values);
        if (!string.IsNullOrWhiteSpace(face.VendorId))
        {
            sources.Add("vendor");
        }

        var hasPrimarySource = sources.Contains("head.fontRevision", StringComparer.Ordinal)
            || sources.Contains("name.5", StringComparer.Ordinal);
        var reliable = hasPrimarySource && hasReadableName && values.Count > 0 && values.All(value => value == values[0]);
        return new FontVersionEvidence(reliable ? values[0] : null, reliable, sources);
    }

    // Returns false when the declaration is there but holds no version number.
    private static bool AddVersion(string? declaration, string source, List<string> sources, List<decimal> values)
    {
        if (string.IsNullOrWhiteSpace(declaration))
        {
            return true;
        }

        sources.Add(source);
        if (!TryParseVersion(declaration, out var value))
        {
            return false;
        }

        values.Add(value);
        return true;
    }

    private static bool TryParseVersion(string declaration, out decimal version)
    {
        var start = -1;
        var end = -1;
        for (var index = 0; index < declaration.Length; index++)
        {
            var character = declaration[index];
            if (char.IsAsciiDigit(character))
            {
                start = start < 0 ? index : start;
                end = index + 1;
                continue;
            }

            if (character == '.' && start >= 0 && end == index)
            {
                end = index + 1;
                continue;
            }

            if (start >= 0)
            {
                break;
            }
        }

        var candidate = start >= 0 && end > start
            ? declaration[start..end].TrimEnd('.')
            : string.Empty;
        return decimal.TryParse(candidate, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out version);
    }

    private static (ushort FamilyId, ushort SubfamilyId, string? Family, string? Subfamily) SelectFamilyPair(
        Dictionary<ushort, string> names)
    {
        foreach ((var familyId, var subfamilyId) in _familyPairs)
        {
            if (names.TryGetValue(familyId, out var family) && names.TryGetValue(subfamilyId, out var subfamily))
            {
                return (familyId, subfamilyId, family, subfamily);
            }
        }

        return (0, 0, null, null);
    }

    private static string? GetName(IReadOnlyDictionary<ushort, string> names, ushort nameId)
        => names.TryGetValue(nameId, out var value) && value.Length > 0 ? value : null;

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : NormalizeValue(value);

    internal static string NormalizeValue(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        var result = new StringBuilder(normalized.Length);
        var pendingSpace = false;
        foreach (var character in normalized)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = result.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }

            result.Append(character);
        }

        return result.ToString();
    }
}
