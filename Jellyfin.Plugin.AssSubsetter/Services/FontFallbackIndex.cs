using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
/// Chooses, within one published snapshot, the Faces a SUP draws the characters with that no requested font covers.
/// </summary>
/// <remarks>
/// A client that renders ASS itself falls back to its system fonts; a SUP is rendered here, so the library stands in
/// for them. The choice is a pure function of the snapshot and the characters, so the cache identity and the
/// conversion, which both ask, always agree while the snapshot is current.
/// </remarks>
internal sealed class FontFallbackIndex
{
    /// <summary>The most fallback Faces one subtitle embeds.</summary>
    /// <remarks>
    /// libass holds at most ten Faces per font (ASS_FONT_MAX_FACES), and the fallback Faces it reaches for share them
    /// with the requested family's own Faces, so a few have to leave room for the family's supplements.
    /// </remarks>
    internal const int MaximumFaces = 4;

    // Plans repeat for every cache lookup of the same subtitle, and greedy coverage over a large library is the
    // expensive part, so they are kept for the life of the snapshot. Like RuntimeFontIndex's loose candidates they
    // are computed without the maintenance predicate, which can change while the snapshot is current.
    private const int MaximumMemoizedPlans = 4096;

    // A Windows symbol cmap is recorded as covering 0x20-0xFF too (see FontFaceInspector), so a dingbat font would
    // otherwise look like a complete Latin font. Ordinary text fonts map almost nothing in this private-use block.
    private const uint SymbolBlockStart = 0xF020;
    private const uint SymbolBlockEnd = 0xF0FF;
    private const int SymbolBlockThreshold = 32;

    private static readonly string[] _outlineTechnologies = ["TrueType", "OpenType CFF", "OpenType CFF2"];

    private readonly Candidate[][] _tiers;
    private readonly ConcurrentDictionary<string, FontFallbackPlan> _plans = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="FontFallbackIndex"/> class from a complete snapshot.</summary>
    /// <param name="faces">The published runtime Faces.</param>
    internal FontFallbackIndex(IEnumerable<RuntimeFontFace> faces)
    {
        Candidate[] candidates = [.. faces.Where(IsUsable).Select(face => new Candidate(face, CoverageSize(face.UnicodeCoverage)))];

        // A plain upright text face first, then any upright face, then the rest. Within a tier the preferred copy
        // of a font wins, then the weight and width nearest regular, then the broadest coverage, which favours the
        // pan-Unicode families operating systems fall back to over decorative ones; path and index make it total.
        _tiers =
        [
            .. Enumerable.Range(0, 3).Select(tier => candidates
                .Where(candidate => Tier(candidate.Face) == tier)
                .OrderByDescending(candidate => candidate.Face.IsRuntimePreferred)
                .ThenBy(candidate => Math.Abs(candidate.Face.Weight - 400))
                .ThenBy(candidate => Math.Abs(candidate.Face.Width - 5))
                .ThenByDescending(candidate => candidate.Size)
                .ThenByDescending(candidate => candidate.Face.RetentionScore)
                .ThenBy(candidate => candidate.Face.Path, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.Face.FaceIndex)
                .ToArray())
        ];
    }

    /// <summary>Gets an index without candidates.</summary>
    internal static FontFallbackIndex Empty { get; } = new([]);

    /// <summary>
    /// Finds the characters a subtitle's embedded subsets cannot draw: every character of a request no Face matched,
    /// and every character a selected Face lacks, which the runtime index leaves with the primary when no Face of
    /// the family has it.
    /// </summary>
    /// <param name="requests">Each request's characters with the selection drawn for it.</param>
    /// <returns>The characters in ascending order, without duplicates.</returns>
    internal static uint[] UncoveredCharacters(IEnumerable<(IEnumerable<uint> Characters, FontSelection? Selection)> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var result = new SortedSet<uint>();
        foreach (var (characters, selection) in requests)
        {
            if (selection is null)
            {
                result.UnionWith(characters);
                continue;
            }

            // A Face without recorded coverage is assumed complete, as the runtime index assumes.
            foreach (var part in selection.Parts.Where(part => part.Face.UnicodeCoverage.Count > 0))
            {
                result.UnionWith(part.Characters.Where(character => !Covers(part.Face.UnicodeCoverage, character)));
            }
        }

        return [.. result];
    }

    /// <summary>Determines whether recorded coverage includes a character.</summary>
    /// <param name="ranges">Sorted, disjoint coverage ranges.</param>
    /// <param name="character">The character.</param>
    /// <returns><see langword="true"/> when the character is covered.</returns>
    internal static bool Covers(IReadOnlyList<UnicodeRange> ranges, uint character)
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

    /// <summary>Chooses the fallback Faces for characters no embedded subset covers.</summary>
    /// <param name="characters">The characters, in ascending order without duplicates.</param>
    /// <param name="canSelect">The memory-only maintenance predicate that excludes invalidated Faces.</param>
    /// <returns>The plan; empty when nothing is needed or nothing covers the characters.</returns>
    internal FontFallbackPlan Plan(uint[] characters, Func<RuntimeFontFace, bool>? canSelect)
    {
        ArgumentNullException.ThrowIfNull(characters);
        if (characters.Length == 0)
        {
            return FontFallbackPlan.None;
        }

        var key = Convert.ToBase64String(SHA256.HashData(MemoryMarshal.AsBytes(characters.AsSpan())));
        if (!_plans.TryGetValue(key, out var plan))
        {
            plan = Compute(characters, null);
            if (_plans.Count < MaximumMemoizedPlans)
            {
                _plans.TryAdd(key, plan);
            }
        }

        // Each greedy step takes the best Face of a candidate set, so over the selectable subset it takes the same
        // Face whenever that Face is selectable: the plan stands unless maintenance excluded one of its Faces.
        return canSelect is null || plan.Parts.All(part => canSelect(part.Face)) ? plan : Compute(characters, canSelect);
    }

    private FontFallbackPlan Compute(uint[] characters, Func<RuntimeFontFace, bool>? canSelect)
    {
        var remaining = characters;
        var parts = new List<FontSelectionPart>();
        foreach (var tier in _tiers)
        {
            // Characters only leave the remaining set, so a Face that covers none of them never will.
            IReadOnlyList<Candidate> pool = tier;
            while (remaining.Length > 0 && parts.Count < MaximumFaces)
            {
                Candidate? best = null;
                var bestCount = 0;
                var live = new List<Candidate>();
                foreach (var candidate in pool)
                {
                    if (canSelect is not null && !canSelect(candidate.Face))
                    {
                        continue;
                    }

                    var count = CountCovered(candidate.Face.UnicodeCoverage, remaining);
                    if (count == 0)
                    {
                        continue;
                    }

                    live.Add(candidate);
                    // Strictly more, so the most preferred of equally covering Faces wins.
                    if (count > bestCount)
                    {
                        best = candidate;
                        bestCount = count;
                    }
                }

                if (best is null)
                {
                    break;
                }

                var coverage = best.Face.UnicodeCoverage;
                parts.Add(new FontSelectionPart(best.Face, [.. remaining.Where(character => Covers(coverage, character))]));
                remaining = [.. remaining.Where(character => !Covers(coverage, character))];
                live.Remove(best);
                pool = live;
            }
        }

        return new FontFallbackPlan(parts, remaining);
    }

    // Walks the shorter list and binary-searches the longer: a CJK Face has hundreds of ranges against a few
    // missing characters, while a missing font's whole text meets Latin Faces of a few ranges.
    private static int CountCovered(IReadOnlyList<UnicodeRange> ranges, uint[] characters)
    {
        var count = 0;
        if (characters.Length <= ranges.Count)
        {
            foreach (var character in characters)
            {
                count += Covers(ranges, character) ? 1 : 0;
            }

            return count;
        }

        foreach (var range in ranges)
        {
            count += LowerBound(characters, range.End + 1UL) - LowerBound(characters, range.Start);
        }

        return count;
    }

    private static int LowerBound(uint[] characters, ulong value)
    {
        var low = 0;
        var high = characters.Length;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (characters[middle] < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static long CoverageSize(IReadOnlyList<UnicodeRange> ranges)
        => ranges.Sum(range => (long)range.End - range.Start + 1);

    private static bool IsUsable(RuntimeFontFace face)
    {
        // Without recorded coverage nothing says what a Face draws, and libass draws outlines only, so a bitmap or
        // colour-only Face would embed bytes and still leave the text blank.
        if (face.UnicodeCoverage.Count == 0 || !_outlineTechnologies.Contains(face.Technology, StringComparer.Ordinal))
        {
            return false;
        }

        // A tricky font draws only through the hinting programs FreeType recognises it by; a fallback subset, renamed
        // to a random family, would lose both.
        if (FreeTypeTrickyFonts.Match(face) is not null)
        {
            return false;
        }

        var symbols = 0L;
        foreach (var range in face.UnicodeCoverage)
        {
            if (range.End >= SymbolBlockStart && range.Start <= SymbolBlockEnd)
            {
                symbols += (long)Math.Min(range.End, SymbolBlockEnd) - Math.Max(range.Start, SymbolBlockStart) + 1;
            }
        }

        return symbols < SymbolBlockThreshold;
    }

    private static int Tier(RuntimeFontFace face)
    {
        var upright = !face.IsItalic && face.Slant == 0;
        if (upright && !face.IsFixedPitch && face.Weight is >= 350 and <= 500 && face.Width is >= 4 and <= 6)
        {
            return 0;
        }

        return upright ? 1 : 2;
    }

    private sealed record Candidate(RuntimeFontFace Face, long Size);
}
