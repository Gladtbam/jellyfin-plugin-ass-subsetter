using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Immutable, repository-independent lookup snapshot used by subtitle processing.
/// </summary>
/// <remarks>
/// A variable Face is looked up the way fontconfig lists it to libass on a desktop: its default instance and each named
/// instance that differs from it are separate fonts of one family, and an instance's full and PostScript names find
/// that instance alone. HarfBuzz pins the embedded subset to the chosen instance, because libass draws only the
/// default instance of an embedded font. A Face that can be pinned but names no other instance is ranked by the
/// weight its wght axis reaches and pinned at the requested weight. A wght axis off the OpenType weight scale, such as
/// Skia's, is never moved by a weight: such a Face draws its default instance unless a request names an instance. A
/// CFF2 Face cannot be pinned, so it stays one font at its default instance, which its instance names then find.
/// </remarks>
public sealed class RuntimeFontIndex
{
    private const int MaximumLooseCandidates = 256;

    // Loose lookups repeat for every subtitle that names the same unknown font, so their bounded candidate lists are
    // kept for the life of the snapshot. They are taken before the maintenance predicate, which can change while the
    // snapshot is current.
    private const int MaximumMemoizedLooseLookups = 4096;
    private static readonly uint _weightTag = OpenTypeTag.FromString("wght");
    private readonly RuntimeFontFace[] _faces;
    private readonly ImmutableDictionary<string, ImmutableArray<Candidate>> _familyExact;
    private readonly ImmutableDictionary<string, ImmutableArray<Candidate>> _exact;
    private readonly ImmutableDictionary<string, ImmutableArray<Candidate>> _tokens;
    private readonly ConcurrentDictionary<string, Candidate[]> _looseCandidates = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="RuntimeFontIndex"/> class from a complete snapshot.</summary>
    /// <param name="faces">The published runtime Faces to index.</param>
    public RuntimeFontIndex(IEnumerable<RuntimeFontFace> faces)
    {
        _faces = [.. faces];
        Candidate[] candidates = [.. _faces.SelectMany(Expand)];
        _familyExact = BuildLookup(candidates, candidate => candidate.IsFamilyMember ? EnumerateFamilyAliases(candidate.Face).Select(Normalize) : []);
        _exact = BuildLookup(candidates, candidate => candidate.Aliases);
        _tokens = BuildLookup(candidates, candidate => candidate.Aliases.SelectMany(alias => alias.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>Gets an empty runtime font index.</summary>
    public static RuntimeFontIndex Empty { get; } = new([]);

    /// <summary>Finds the best published Face without accessing persistent storage.</summary>
    /// <param name="descriptor">The requested ASS family and style attributes.</param>
    /// <param name="canSelect">An optional memory-only maintenance predicate that excludes invalidated candidates.</param>
    /// <param name="requiredCharacters">Characters used by the current subtitle style, when known.</param>
    /// <returns>The best Face, or <see langword="null"/> when no bounded candidate exists.</returns>
    public RuntimeFontFace? Find(
        FontDescriptor descriptor,
        Func<RuntimeFontFace, bool>? canSelect = null,
        IReadOnlyCollection<uint>? requiredCharacters = null)
        => Resolve(descriptor, canSelect, requiredCharacters)?.Primary;

    /// <summary>
    /// Chooses the Face that best matches the requested style, and the Faces of the same family that supply the
    /// characters it lacks, the way libass picks a glyph's Face within a family. A Face of a variable font carries
    /// the instance it stands for in <see cref="RuntimeFontFace.Instance"/>.
    /// </summary>
    /// <param name="descriptor">The requested ASS family and style attributes.</param>
    /// <param name="canSelect">An optional memory-only maintenance predicate that excludes invalidated candidates.</param>
    /// <param name="requiredCharacters">Characters used by the current subtitle style, when known.</param>
    /// <returns>The selection, or <see langword="null"/> when no bounded candidate exists.</returns>
    public FontSelection? Resolve(
        FontDescriptor descriptor,
        Func<RuntimeFontFace, bool>? canSelect = null,
        IReadOnlyCollection<uint>? requiredCharacters = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var normalized = Normalize(descriptor.FontName);
        uint[] characters = requiredCharacters is null ? [] : [.. requiredCharacters.Distinct().Order()];
        if (_familyExact.TryGetValue(normalized, out var family)
            && Select(family, descriptor, canSelect, characters, sameFamilyOnly: false) is { } familySelection)
        {
            return familySelection;
        }

        if (_exact.TryGetValue(normalized, out var exact)
            && Select(exact, descriptor, canSelect, characters, sameFamilyOnly: false) is { } exactSelection)
        {
            return exactSelection;
        }

        var loose = FindLooseCandidates(normalized);
        return loose.Length == 0 ? null : Select(loose, descriptor, canSelect, characters, sameFamilyOnly: true);
    }

    /// <summary>Whether an instance sits at every axis default, where fontconfig lists only the Face itself.</summary>
    /// <param name="instance">The instance.</param>
    /// <param name="axes">The Face's axes in fvar order.</param>
    /// <returns>Whether the instance is the default instance.</returns>
    internal static bool IsDefaultInstance(FontNamedInstance instance, IReadOnlyList<FontVariationAxis> axes)
    {
        if (instance.Coordinates.Count != axes.Count)
        {
            return false;
        }

        for (var axis = 0; axis < axes.Count; axis++)
        {
            if (instance.Coordinates[axis].Tag != axes[axis].Tag || instance.Coordinates[axis].Value != axes[axis].DefaultValue)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The lookup entries of one published Face: the Face itself, and for a variable Face that can be pinned, each
    /// named instance that differs from its default instance.
    /// </summary>
    private static IEnumerable<Candidate> Expand(RuntimeFontFace face)
    {
        var axes = face.VariationAxes;

        // A static Face, or one inspected before axes were recorded, is pinned as it always was.
        if (axes.Count == 0)
        {
            yield return new Candidate(face, Aliases(EnumerateAliases(face)));
            yield break;
        }

        FontNamedInstance[] named = [.. face.NamedInstances.Where(instance => !IsDefaultInstance(instance, axes))];

        // An instance at the default draws what the Face does, so its names find the Face.
        var defaultNames = face.NamedInstances.Where(instance => IsDefaultInstance(instance, axes)).SelectMany(InstanceNames);
        if (face.Technology == FontFaceInspector.Cff2Technology)
        {
            yield return new Candidate(face, Aliases(EnumerateAliases(face).Concat(face.NamedInstances.SelectMany(InstanceNames))));
            yield break;
        }

        // A wght axis on its own scale, such as Skia's 0.48 to 3.2, cannot take a requested weight, and the weights of
        // its instances are not comparable with weight classes, so neither a weight nor a family request moves it off
        // its default; only a request that names an instance draws that instance.
        var weightAxis = axes.FirstOrDefault(axis => axis.Tag == _weightTag);
        var weightScale = weightAxis is null || FontVariationAxis.IsOpenTypeWeightRange(weightAxis.MinimumValue, weightAxis.MaximumValue);
        if (named.Length == 0)
        {
            yield return new Candidate(face, Aliases(EnumerateAliases(face).Concat(defaultNames))) { WeightAxis = weightScale ? weightAxis : null };
            yield break;
        }

        var defaultInstance = new FontNamedInstance
        {
            Index = FontNamedInstance.DefaultIndex,
            SubfamilyName = face.StyleName,
            FullName = face.FamilyName + " " + face.StyleName,
            Coordinates = [.. axes.Select(axis => new FontAxisLocation(axis.Tag, axis.DefaultValue))],
            Weight = face.Weight,
            Width = face.Width,
            IsItalic = face.IsItalic
        };
        yield return new Candidate(face with { Instance = defaultInstance }, Aliases(EnumerateAliases(face).Concat(defaultNames)));
        foreach (var instance in named)
        {
            var instanceFace = face with
            {
                StyleName = instance.SubfamilyName,
                Names = [.. InstanceNames(instance)],
                Weight = instance.Weight,
                Width = instance.Width,
                Slant = instance.IsItalic ? 1 : 0,
                IsItalic = instance.IsItalic,
                Instance = instance
            };
            yield return weightScale
                ? new Candidate(instanceFace, Aliases(EnumerateAliases(instanceFace)))
                : new Candidate(instanceFace, Aliases(InstanceNames(instance))) { IsFamilyMember = false };
        }
    }

    private static IEnumerable<string> InstanceNames(FontNamedInstance instance)
    {
        yield return instance.FullName;
        if (instance.PostScriptName is { } postScriptName)
        {
            yield return postScriptName;
        }
    }

    private static string[] Aliases(IEnumerable<string> names)
        => [.. names.Select(Normalize).Where(alias => alias.Length > 0).Distinct(StringComparer.Ordinal)];

    private Candidate[] FindLooseCandidates(string normalized)
    {
        if (_looseCandidates.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Candidate[] candidates =
        [
            .. tokens
                .Where(_tokens.ContainsKey)
                .SelectMany(token => _tokens[token])
                .Distinct()
                .Where(candidate => candidate.Aliases.Any(alias =>
                    alias.Contains(normalized, StringComparison.Ordinal) || normalized.Contains(alias, StringComparison.Ordinal)))
                .OrderBy(candidate => candidate.Aliases.Min(alias => Math.Abs(alias.Length - normalized.Length)))
                .ThenBy(candidate => candidate.Face.Path, StringComparer.Ordinal)
                .Take(MaximumLooseCandidates)
        ];
        if (_looseCandidates.Count < MaximumMemoizedLooseLookups)
        {
            _looseCandidates.TryAdd(normalized, candidates);
        }

        return candidates;
    }

    private static FontSelection? Select(
        IReadOnlyList<Candidate> candidates,
        FontDescriptor descriptor,
        Func<RuntimeFontFace, bool>? canSelect,
        uint[] characters,
        bool sameFamilyOnly)
    {
        var requestedWeight = descriptor.RequestedWeight ?? (descriptor.IsBoldRequest ? 700 : 400);

        // Exact aliases commonly resolve to a single published face.  Avoid allocating
        // and sorting a one-element sequence on the subtitle hot path.
        if (candidates.Count == 1)
        {
            var only = candidates[0];
            return canSelect is null || canSelect(only.Face) ? new FontSelection([new FontSelectionPart(only.At(requestedWeight), characters)]) : null;
        }

        Candidate[] ordered =
        [
            .. candidates
                .Where(candidate => canSelect is null || canSelect(candidate.Face))
                .OrderBy(candidate => candidate.StyleKey(descriptor, requestedWeight))
                // The preferred flag already ranks copies of one font by quality, preferred directory, then recency,
                // so it comes before the raw score, which includes the modification-time bonus.
                .ThenByDescending(candidate => candidate.Face.IsRuntimePreferred)
                .ThenByDescending(candidate => candidate.Face.RetentionScore)
                .ThenBy(candidate => candidate.Face.Path, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.Face.FaceIndex)
        ];
        if (ordered.Length == 0)
        {
            return null;
        }

        // Style decides first, as it does in libass; coverage only breaks ties between Faces of the same style, such
        // as two versions of one font.
        var primary = ordered[0];
        if (characters.Length > 0)
        {
            var style = primary.StyleKey(descriptor, requestedWeight);
            primary = ordered
                .TakeWhile(candidate => candidate.StyleKey(descriptor, requestedWeight) == style)
                .MinBy(candidate => candidate.Face.UnicodeCoverage.Count == 0 ? 0 : characters.Count(character => !Covers(candidate.Face.UnicodeCoverage, character)))!;
        }

        return new FontSelection(Supplement(primary, ordered, characters, sameFamilyOnly, requestedWeight));
    }

    /// <summary>
    /// Gives each character the primary lacks to the first Face in style order that has it. libass falls back the
    /// same way among the Faces of one family, so embedding these Faces under the primary's new family name draws
    /// what a local install of the family would.
    /// </summary>
    private static List<FontSelectionPart> Supplement(Candidate primary, Candidate[] ordered, uint[] characters, bool sameFamilyOnly, int requestedWeight)
    {
        // A Face without recorded coverage is assumed complete, so it never needs or provides supplements.
        if (primary.Face.UnicodeCoverage.Count == 0 || characters.Length == 0)
        {
            return [new FontSelectionPart(primary.At(requestedWeight), characters)];
        }

        // A loose match gathers unrelated families that merely share a word, which must not fill each other in.
        var family = sameFamilyOnly ? primary.Family : null;
        var assigned = new Dictionary<Candidate, List<uint>>();
        var primaryCharacters = new List<uint>(characters.Length);
        foreach (var character in characters)
        {
            var supplier = Covers(primary.Face.UnicodeCoverage, character)
                ? null
                : ordered.FirstOrDefault(candidate => !ReferenceEquals(candidate, primary)
                    && candidate.Face.UnicodeCoverage.Count > 0
                    && (family is null || candidate.Family == family)
                    && Covers(candidate.Face.UnicodeCoverage, character));
            if (supplier is null)
            {
                // Characters no Face covers stay with the primary, where HarfBuzz simply finds no glyph.
                primaryCharacters.Add(character);
                continue;
            }

            if (!assigned.TryGetValue(supplier, out var supplied))
            {
                supplied = [];
                assigned.Add(supplier, supplied);
            }

            supplied.Add(character);
        }

        List<FontSelectionPart> parts = [new FontSelectionPart(primary.At(requestedWeight), primaryCharacters)];
        parts.AddRange(ordered.Where(assigned.ContainsKey).Select(candidate => new FontSelectionPart(candidate.At(requestedWeight), assigned[candidate])));
        return parts;
    }

    private static bool Covers(IReadOnlyList<UnicodeRange> ranges, uint character)
    {
        var low = 0;
        var high = ranges.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var range = ranges[middle];
            if (character < range.Start)
            {
                high = middle - 1;
            }
            else if (character > range.End)
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableDictionary<string, ImmutableArray<Candidate>> BuildLookup(
        IReadOnlyList<Candidate> candidates,
        Func<Candidate, IEnumerable<string>> keySelector)
    {
        return candidates
            .SelectMany(candidate => keySelector(candidate).Where(key => key.Length > 0).Distinct(StringComparer.Ordinal).Select(key => (Key: key, Candidate: candidate)))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToImmutableDictionary(group => group.Key, group => group.Select(item => item.Candidate).ToImmutableArray(), StringComparer.Ordinal);
    }

    private static IEnumerable<string> EnumerateAliases(RuntimeFontFace face)
    {
        yield return face.FamilyName;
        foreach (var name in face.Names)
        {
            yield return name;
        }

        foreach (var record in face.NameRecords.Where(record => record.NameId is 21))
        {
            yield return record.Value;
        }
    }

    private static IEnumerable<string> EnumerateFamilyAliases(RuntimeFontFace face)
    {
        yield return face.FamilyName;
        foreach (var record in face.NameRecords.Where(record => record.NameId is 1 or 16 or 21))
        {
            yield return record.Value;
        }
    }

    private static string Normalize(string value)
    {
        var normalizedValue = value.IsNormalized(NormalizationForm.FormKC)
            ? value
            : value.Normalize(NormalizationForm.FormKC);
        var result = new StringBuilder(normalizedValue.Length);
        var pendingSpace = false;
        foreach (var character in normalizedValue)
        {
            if (char.IsWhiteSpace(character) || character is '_' or '-')
            {
                pendingSpace = result.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }

            result.Append(char.ToUpperInvariant(character));
        }

        return result.ToString();
    }

    /// <summary>One lookup entry with the normalized names and style it is matched and ranked by.</summary>
    private sealed class Candidate(RuntimeFontFace face, string[] aliases)
    {
        // A weight-variable Face pinned at the requested weight is reused for every request of that weight.
        private ConcurrentDictionary<int, RuntimeFontFace>? _pinned;

        public RuntimeFontFace Face { get; } = face;

        public string[] Aliases { get; } = aliases;

        public string Family { get; } = Normalize(face.FamilyName);

        public string Style { get; } = Normalize(face.StyleName);

        /// <summary>Gets a value indicating whether a request for the family finds this entry, not only one that names it.</summary>
        public bool IsFamilyMember { get; init; } = true;

        /// <summary>Gets the wght axis of a Face that names no instance besides its default, so it is pinned at the requested weight.</summary>
        public FontVariationAxis? WeightAxis { get; init; }

        public (int Italic, int Weight, int Width, int Name) StyleKey(FontDescriptor descriptor, int requestedWeight)
            => (Face.IsItalic == descriptor.IsItalic ? 0 : 1, WeightDistance(requestedWeight), Math.Abs(Face.Width - 5), StylePenalty(descriptor, requestedWeight));

        /// <summary>The Face as it draws the request: one with a wght range is pinned at the weight nearest the request.</summary>
        public RuntimeFontFace At(int requestedWeight)
        {
            if (WeightAxis is not { } axis)
            {
                return Face;
            }

            var weight = (int)Math.Round(Math.Clamp(requestedWeight, axis.MinimumValue, axis.MaximumValue), MidpointRounding.AwayFromZero);
            return LazyInitializer.EnsureInitialized(ref _pinned, static () => new ConcurrentDictionary<int, RuntimeFontFace>()).GetOrAdd(weight, PinWeight, Face);
        }

        private static RuntimeFontFace PinWeight(int weight, RuntimeFontFace face) => face with
        {
            Weight = weight,
            Instance = new FontNamedInstance
            {
                Index = FontNamedInstance.WeightIndex,
                SubfamilyName = face.StyleName,
                FullName = face.FamilyName + " " + face.StyleName,
                Coordinates = [.. face.VariationAxes.Select(axis => new FontAxisLocation(axis.Tag, axis.Tag == _weightTag ? weight : axis.DefaultValue))],
                Weight = weight,
                Width = face.Width,
                IsItalic = face.IsItalic
            }
        };

        // A weight range ranks by the nearest weight it can reach rather than by its default.
        private int WeightDistance(int requestedWeight)
        {
            if (WeightAxis is not { } axis)
            {
                return Math.Abs(Face.Weight - requestedWeight);
            }

            return requestedWeight < axis.MinimumValue
                ? (int)Math.Ceiling(axis.MinimumValue - requestedWeight)
                : requestedWeight > axis.MaximumValue ? (int)Math.Ceiling(requestedWeight - axis.MaximumValue) : 0;
        }

        private int StylePenalty(FontDescriptor descriptor, int requestedWeight)
        {
            var expected = requestedWeight >= 600
                ? (descriptor.IsItalic ? "BOLD ITALIC" : "BOLD")
                : (descriptor.IsItalic ? "ITALIC" : "REGULAR");
            if (Style == expected)
            {
                return 0;
            }

            return descriptor.IsItalic && Style.Contains("ITALIC", StringComparison.Ordinal) ? 1 : 2;
        }
    }
}
