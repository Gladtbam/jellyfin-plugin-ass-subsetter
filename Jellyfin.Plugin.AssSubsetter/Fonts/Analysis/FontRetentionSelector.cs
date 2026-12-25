using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Selects retained physical files after hard constraints, fixed scoring, and deterministic optimization.</summary>
public sealed class FontRetentionSelector
{
    private static readonly Dictionary<FontQualitySignal, int> _contentWeights = new()
    {
        [FontQualitySignal.CommonGlyphContentCorrect] = 10,
        [FontQualitySignal.CoverageComplete] = 8,
        [FontQualitySignal.ValidCmap] = 5,
        [FontQualitySignal.LayoutComplete] = 5,
        [FontQualitySignal.VerticalMetricsComplete] = 3,
        [FontQualitySignal.VariationSelectorsComplete] = 3,
        [FontQualitySignal.ColorGlyphsComplete] = 3,
        [FontQualitySignal.VariationAxesComplete] = 3
    };

    private static readonly Dictionary<FontQualitySignal, int> _versionWeights = new()
    {
        [FontQualitySignal.ReliableVersion] = 10,
        [FontQualitySignal.ConsistentVersionSources] = 5
    };

    private static readonly Dictionary<FontQualitySignal, int> _technicalWeights = new()
    {
        [FontQualitySignal.ValidChecksums] = 4,
        [FontQualitySignal.ValidTables] = 5,
        [FontQualitySignal.StableNativeLoaders] = 4,
        [FontQualitySignal.CompatibleTechnology] = 2,
        [FontQualitySignal.EmbeddingRights] = 3,
        [FontQualitySignal.CoherentVendor] = 2
    };

    private static readonly Dictionary<FontQualitySignal, int> _nameWeights = new()
    {
        [FontQualitySignal.PostScriptName] = 2,
        [FontQualitySignal.TypographicNames] = 2,
        [FontQualitySignal.WwsNames] = 1,
        [FontQualitySignal.LegacyNames] = 1,
        [FontQualitySignal.FullName] = 1,
        [FontQualitySignal.UniqueId] = 1,
        [FontQualitySignal.AliasesComplete] = 2
    };

    /// <summary>Selects file-level retention and quarantine candidates without inferring replacement transitively.</summary>
    /// <param name="relations">Terminal direct Face relationships from one immutable analysis batch.</param>
    /// <param name="policySnapshot">The physical-file safety and quality snapshot for the same generation.</param>
    /// <returns>A deterministic file-level retention plan and its direct groups.</returns>
    public RetentionPlan Select(IReadOnlyList<FontRelationRecord> relations, DirectoryPolicySnapshot policySnapshot)
    {
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(policySnapshot);
        var files = ValidateSnapshot(policySnapshot);
        var fileIdsByFace = FileIdsByFace(files.Values);
        Dictionary<(long Left, long Right), FontRelationRecord> relationsByPair = relations
            .ToDictionary(relation => (relation.LeftFaceId, relation.RightFaceId));

        var automaticNeighbors = Neighbors(files.Keys, fileIdsByFace, relations.Where(IsAutomatic));
        var newest = NewestByComponent(files, automaticNeighbors);
        var scores = files.Values.ToDictionary(
            file => file.FileId,
            file => ScoreFile(file, newest[file.FileId].Version, newest[file.FileId].Modified));

        var potential = files.Values.ToDictionary(
            file => file.FileId,
            file => PotentialSavings(file, automaticNeighbors[file.FileId].Select(fileId => files[fileId]), scores, relationsByPair));
        FontRetentionFile[] ordered =
        [
            .. files.Values
                .OrderByDescending(file => Rank(scores[file.FileId], file.DirectoryPolicy))
                .ThenByDescending(file => potential[file.FileId].Bytes)
                .ThenByDescending(file => potential[file.FileId].Count)
                .ThenBy(file => file.NormalizedPath, StringComparer.Ordinal)
        ];

        var retained = files.Values.Where(file => !IsSafeToQuarantine(file)).Select(file => file.FileId).ToHashSet();
        var quarantined = new HashSet<long>();
        var handled = new HashSet<long>();
        var groups = new List<DuplicateGroupPlan>();
        var replacementReasons = new Dictionary<long, long>();
        foreach (var fileIds in Components(files.Keys, automaticNeighbors))
        {
            FontRetentionFile[] component = [.. fileIds.Select(fileId => files[fileId]).OrderBy(file => file.NormalizedPath, StringComparer.Ordinal)];
            if (!component.Any(file => file.Faces.Count > 1))
            {
                continue;
            }

            handled.UnionWith(component.Select(file => file.FileId));
            if (OptimizeComponent(component, scores, relationsByPair) is not var (retainedMask, faceReplacements))
            {
                retained.UnionWith(component.Select(file => file.FileId));
                continue;
            }

            retained.UnionWith(FileIds(component, retainedMask));
            for (var index = 0; index < component.Length; index++)
            {
                if ((retainedMask & (1 << index)) != 0)
                {
                    continue;
                }

                var target = component[index];
                var combination = FileIds(component, MinimalCover([.. faceReplacements[index].Select(replacements => replacements & retainedMask)], component.Length));
                quarantined.Add(target.FileId);
                replacementReasons[target.FileId] = combination[0];
                groups.Add(new DuplicateGroupPlan(
                    combination[0],
                    files[combination[0]].Faces[0].FaceId,
                    [target.FileId],
                    target.Size)
                {
                    RetainedFileIds = combination
                });
            }
        }

        foreach (var candidate in ordered)
        {
            if (handled.Contains(candidate.FileId) || quarantined.Contains(candidate.FileId))
            {
                continue;
            }

            retained.Add(candidate.FileId);
            FontRetentionFile[] removals =
            [
                .. automaticNeighbors[candidate.FileId]
                    .Select(fileId => files[fileId])
                    .Where(other => other.FileId != candidate.FileId
                                    && !handled.Contains(other.FileId)
                                    && !retained.Contains(other.FileId)
                                    && !quarantined.Contains(other.FileId)
                                    && Rank(scores[candidate.FileId], candidate.DirectoryPolicy).CompareTo(Rank(scores[other.FileId], other.DirectoryPolicy)) >= 0
                                    && IsSafeToQuarantine(other)
                                    && CanReplaceFile(candidate, other, relationsByPair))
                    .OrderByDescending(other => other.Size)
                    .ThenBy(other => other.NormalizedPath, StringComparer.Ordinal)
            ];
            if (removals.Length == 0)
            {
                continue;
            }

            foreach (var removal in removals)
            {
                quarantined.Add(removal.FileId);
                replacementReasons[removal.FileId] = candidate.FileId;
            }

            groups.Add(new DuplicateGroupPlan(
                candidate.FileId,
                candidate.Faces[0].FaceId,
                [.. removals.Select(file => file.FileId)],
                removals.Sum(file => file.Size)));
        }

        retained.UnionWith(files.Keys.Where(fileId => !quarantined.Contains(fileId)));

        if (retained.Overlaps(quarantined)
            || groups.Any(group => group.RetainedFileIds.Any(fileId => !retained.Contains(fileId) || quarantined.Contains(fileId))))
        {
            throw new InvalidOperationException("A quarantine candidate cannot also be a retained replacement.");
        }

        // Runtime lookup prefers the best file of every group of related files that stay.
        var position = ordered.Select((file, index) => (file.FileId, index)).ToDictionary(pair => pair.FileId, pair => pair.index);
        var runtimePreferred = Components(retained, Neighbors(retained, fileIdsByFace, relations))
            .Select(component => component.MinBy(fileId => position[fileId]))
            .ToHashSet();
        RetentionFileDecision[] retainedDecisions =
        [
            .. retained
                .Select(fileId => Decision(
                    files[fileId],
                    scores[fileId],
                    (HardConstraintReason(files[fileId]) ?? RetentionReason.Quality).Text,
                    runtimePreferred.Contains(fileId)))
                .OrderBy(decision => decision.FileId)
        ];
        RetentionFileDecision[] quarantineDecisions =
        [
            .. quarantined
                .Select(fileId => Decision(
                    files[fileId],
                    scores[fileId],
                    RetentionReason.DirectReplacement(replacementReasons[fileId]).Text,
                    false))
                .OrderBy(decision => decision.FileId)
        ];
        return new RetentionPlan(retainedDecisions, quarantineDecisions, groups);
    }

    private static bool IsAutomatic(FontRelationRecord relation) => FontReplacementRules.IsAutomatic(relation.RelationshipKind, relation.ReplacementDirection);

    private static Dictionary<long, long> FileIdsByFace(IEnumerable<FontRetentionFile> files)
        => files.SelectMany(file => file.Faces.Select(face => (face.FaceId, file.FileId))).ToDictionary(pair => pair.FaceId, pair => pair.FileId);

    // The given files that a relationship connects directly, by file.
    private static Dictionary<long, HashSet<long>> Neighbors(
        IEnumerable<long> fileIds,
        Dictionary<long, long> fileIdsByFace,
        IEnumerable<FontRelationRecord> relations)
    {
        var neighbors = fileIds.ToDictionary(fileId => fileId, _ => new HashSet<long>());
        foreach (var relation in relations)
        {
            if (fileIdsByFace.TryGetValue(relation.LeftFaceId, out var left)
                && fileIdsByFace.TryGetValue(relation.RightFaceId, out var right)
                && left != right
                && neighbors.TryGetValue(left, out var ofLeft)
                && neighbors.TryGetValue(right, out var ofRight))
            {
                ofLeft.Add(right);
                ofRight.Add(left);
            }
        }

        return neighbors;
    }

    // The groups of files connected through any number of neighbors, in the order of their lowest file identifier.
    private static List<List<long>> Components(IEnumerable<long> fileIds, Dictionary<long, HashSet<long>> neighbors)
    {
        var visited = new HashSet<long>();
        var components = new List<List<long>>();
        foreach (var start in fileIds.Order().Where(visited.Add))
        {
            List<long> component = [start];
            for (var index = 0; index < component.Count; index++)
            {
                component.AddRange(neighbors[component[index]].Where(visited.Add));
            }

            components.Add(component);
        }

        return components;
    }

    // Chooses the files of a component to keep, as a mask over it, and the best-ranked files that can stand in for each Face.
    private static (int Retained, int[][] FaceReplacements)? OptimizeComponent(
        FontRetentionFile[] component,
        Dictionary<long, RetentionScore> scores,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        // Exhaustively optimize small direct-proof components; a larger graph stays report-only.
        if (component.Length > 18 || component.Sum(file => file.Faces.Count) > 128)
        {
            return null;
        }

        var mandatory = 0;
        var faceReplacements = new int[component.Length][];
        for (var targetIndex = 0; targetIndex < component.Length; targetIndex++)
        {
            var target = component[targetIndex];
            if (!IsSafeToQuarantine(target) || target.Faces.Count > 63)
            {
                mandatory |= 1 << targetIndex;
            }

            faceReplacements[targetIndex] = new int[target.Faces.Count];
            for (var faceIndex = 0; faceIndex < target.Faces.Count; faceIndex++)
            {
                var targetFace = target.Faces[faceIndex];
                var targetRank = Rank(scores[target.FileId], target.DirectoryPolicy);
                int[] eligible =
                [
                    .. Enumerable.Range(0, component.Length)
                        .Where(candidateIndex => candidateIndex != targetIndex
                                                 && component[candidateIndex].LinkKind == FontLinkKind.None
                                                 && Rank(scores[component[candidateIndex].FileId], component[candidateIndex].DirectoryPolicy).CompareTo(targetRank) >= 0
                                                 && component[candidateIndex].Faces.Any(candidateFace =>
                                                     string.Equals(candidateFace.Technology, targetFace.Technology, StringComparison.Ordinal)
                                                     && CanReplaceFace(candidateFace.FaceId, targetFace.FaceId, relations)))
                ];
                if (eligible.Length == 0)
                {
                    mandatory |= 1 << targetIndex;
                    continue;
                }

                var bestRank = eligible.Max(index => Rank(scores[component[index].FileId], component[index].DirectoryPolicy));
                foreach (var candidateIndex in eligible.Where(index => Rank(scores[component[index].FileId], component[index].DirectoryPolicy) == bestRank))
                {
                    faceReplacements[targetIndex][faceIndex] |= 1 << candidateIndex;
                }
            }
        }

        var bestRetained = (1 << component.Length) - 1;
        long bestReclaimed = -1;
        var bestCount = int.MaxValue;
        for (var retainedMask = 0; retainedMask < 1 << component.Length; retainedMask++)
        {
            if ((retainedMask & mandatory) != mandatory)
            {
                continue;
            }

            long reclaimed = 0;
            var valid = true;
            for (var targetIndex = 0; targetIndex < component.Length; targetIndex++)
            {
                if ((retainedMask & (1 << targetIndex)) != 0)
                {
                    continue;
                }

                foreach (var candidateMask in faceReplacements[targetIndex])
                {
                    if ((candidateMask & retainedMask) == 0)
                    {
                        valid = false;
                        break;
                    }
                }

                if (!valid)
                {
                    break;
                }

                reclaimed += component[targetIndex].Size;
            }

            if (!valid)
            {
                continue;
            }

            var count = BitOperations.PopCount((uint)retainedMask);
            if (reclaimed > bestReclaimed
                || (reclaimed == bestReclaimed && (count < bestCount
                    || (count == bestCount && PreferEarlierPaths(retainedMask, bestRetained, component.Length)))))
            {
                bestRetained = retainedMask;
                bestReclaimed = reclaimed;
                bestCount = count;
            }
        }

        return (bestRetained, faceReplacements);
    }

    // The fewest files that stand in for every Face, given the files that can for each one. Files earlier by path win ties.
    private static int MinimalCover(int[] faceReplacements, int fileCount)
    {
        var usable = faceReplacements.Aggregate(0, (all, replacements) => all | replacements);
        var best = usable;
        for (var subset = usable; subset != 0; subset = (subset - 1) & usable)
        {
            var difference = BitOperations.PopCount((uint)subset) - BitOperations.PopCount((uint)best);
            if ((difference < 0 || (difference == 0 && PreferEarlierPaths(subset, best, fileCount)))
                && Array.TrueForAll(faceReplacements, replacements => (replacements & subset) != 0))
            {
                best = subset;
            }
        }

        return best;
    }

    private static long[] FileIds(FontRetentionFile[] component, int mask)
        => [.. component.Where((_, index) => (mask & (1 << index)) != 0).Select(file => file.FileId)];

    private static bool PreferEarlierPaths(int candidate, int current, int fileCount)
    {
        for (var index = 0; index < fileCount; index++)
        {
            var bit = 1 << index;
            if ((candidate & bit) != (current & bit))
            {
                return (candidate & bit) != 0;
            }
        }

        return false;
    }

    private static Dictionary<long, FontRetentionFile> ValidateSnapshot(DirectoryPolicySnapshot snapshot)
    {
        var files = new Dictionary<long, FontRetentionFile>();
        var faceIds = new HashSet<long>();
        foreach (var file in snapshot.Files)
        {
            if (file.FileId <= 0 || !files.TryAdd(file.FileId, file) || file.Faces.Count == 0)
            {
                throw new ArgumentException("Retention files must have unique positive identifiers and at least one Face.", nameof(snapshot));
            }

            if (file.Faces.Any(face => face.FaceId <= 0 || !faceIds.Add(face.FaceId)))
            {
                throw new ArgumentException("Retention Faces must have unique positive identifiers.", nameof(snapshot));
            }
        }

        return files;
    }

    /// <summary>Ranks a retention candidate: font quality first, then a preferred directory, then modification-time recency.</summary>
    /// <param name="score">The candidate's retention score.</param>
    /// <param name="policy">The candidate's directory policy.</param>
    /// <returns>A key that orders better candidates higher.</returns>
    internal static (int Quality, bool Preferred, int Modified) Rank(RetentionScore score, FontDirectoryPolicy policy)
        => (score.Total - score.Modified, policy.HasFlag(FontDirectoryPolicy.Preferred), score.Modified);

    private static RetentionScore ScoreFile(FontRetentionFile file, decimal? newestVersion, DateTimeOffset newestModified)
    {
        RetentionScore[] faceScores = [.. file.Faces.Select(face => ScoreFace(face, newestVersion))];
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var score in faceScores)
        {
            foreach (var reason in score.Subreasons)
            {
                reasons[reason.Key] = reasons.GetValueOrDefault(reason.Key) + reason.Value;
            }
        }

        foreach (var key in reasons.Keys.ToArray())
        {
            reasons[key] /= faceScores.Length;
        }

        var modified = file.ModifiedUtc == newestModified ? 5 : 0;
        if (modified > 0)
        {
            reasons["Modified.Newest"] = modified;
        }

        return new RetentionScore(
            faceScores.Sum(score => score.Content) / faceScores.Length,
            faceScores.Sum(score => score.Version) / faceScores.Length,
            faceScores.Sum(score => score.Technical) / faceScores.Length,
            faceScores.Sum(score => score.Names) / faceScores.Length,
            modified,
            reasons);
    }

    /// <summary>Scores every Face; the newest-version and newest-file bonuses compare only related files.</summary>
    /// <param name="snapshot">The physical-file quality snapshot.</param>
    /// <param name="relations">The analysis batch's relationships, which define the related files.</param>
    /// <returns>The score of each Face.</returns>
    internal static IReadOnlyDictionary<long, RetentionScore> ScoreFaces(DirectoryPolicySnapshot snapshot, IReadOnlyList<FontRelationRecord> relations)
    {
        var files = ValidateSnapshot(snapshot);
        var fileIdsByFace = FileIdsByFace(files.Values);
        var newest = NewestByComponent(files, Neighbors(files.Keys, fileIdsByFace, relations.Where(IsAutomatic)));
        var scores = new Dictionary<long, RetentionScore>();
        foreach (var file in snapshot.Files)
        {
            foreach (var face in file.Faces)
            {
                var score = ScoreFace(face, newest[file.FileId].Version);
                var reasons = new Dictionary<string, int>(score.Subreasons, StringComparer.Ordinal);
                var modified = file.ModifiedUtc == newest[file.FileId].Modified ? 5 : 0;
                if (modified > 0)
                {
                    reasons["Modified.Newest"] = modified;
                }

                scores.Add(face.FaceId, score with { Modified = modified, Subreasons = reasons });
            }
        }

        return scores;
    }

    /// <summary>
    /// The newest version and modification time within each duplicate group, the files connected by automatic
    /// relationships. A file's bonuses then depend only on the copies it competes with, not on unrelated fonts elsewhere
    /// in the library, so they are the same from run to run while the group is unchanged.
    /// </summary>
    private static Dictionary<long, (decimal? Version, DateTimeOffset Modified)> NewestByComponent(
        Dictionary<long, FontRetentionFile> files,
        Dictionary<long, HashSet<long>> automaticNeighbors)
    {
        var newest = new Dictionary<long, (decimal? Version, DateTimeOffset Modified)>();
        foreach (var component in Components(files.Keys, automaticNeighbors))
        {
            var version = component.SelectMany(fileId => files[fileId].Faces).Max(face => face.Quality.Version);
            var modified = component.Max(fileId => files[fileId].ModifiedUtc);
            foreach (var fileId in component)
            {
                newest[fileId] = (version, modified);
            }
        }

        return newest;
    }

    private static RetentionScore ScoreFace(FontRetentionFace face, decimal? newestVersion)
    {
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var content = AddSignals(face.Quality.Signals, _contentWeights, "Content", reasons);
        var version = AddSignals(face.Quality.Signals, _versionWeights, "Version", reasons);
        if (face.Quality.Version.HasValue && face.Quality.Version == newestVersion)
        {
            version += 10;
            reasons["Version.Newest"] = 10;
        }

        var technical = AddSignals(face.Quality.Signals, _technicalWeights, "Technical", reasons);
        var names = AddSignals(face.Quality.Signals, _nameWeights, "Names", reasons);
        return new RetentionScore(content, version, technical, names, 0, reasons);
    }

    private static int AddSignals(
        IReadOnlySet<FontQualitySignal> signals,
        Dictionary<FontQualitySignal, int> weights,
        string category,
        Dictionary<string, int> reasons)
    {
        var total = 0;
        foreach (var weight in weights.Where(weight => signals.Contains(weight.Key)))
        {
            total += weight.Value;
            reasons[category + '.' + weight.Key] = weight.Value;
        }

        return total;
    }

    private static (long Bytes, int Count) PotentialSavings(
        FontRetentionFile candidate,
        IEnumerable<FontRetentionFile> files,
        Dictionary<long, RetentionScore> scores,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        FontRetentionFile[] removable =
        [
            .. files.Where(other => other.FileId != candidate.FileId
                                    && Rank(scores[candidate.FileId], candidate.DirectoryPolicy).CompareTo(Rank(scores[other.FileId], other.DirectoryPolicy)) >= 0
                                    && IsSafeToQuarantine(other)
                                    && CanReplaceFile(candidate, other, relations))
        ];
        return (removable.Sum(file => file.Size), removable.Length);
    }

    private static bool IsSafeToQuarantine(FontRetentionFile file)
    {
        return !file.DirectoryPolicy.HasFlag(FontDirectoryPolicy.Protected)
            && file.LinkKind == FontLinkKind.None
            && file.Health == FontFileHealth.Healthy
            && file.Faces.All(face => face.IsClassifiable);
    }

    private static RetentionReason? HardConstraintReason(FontRetentionFile file)
    {
        if (file.DirectoryPolicy.HasFlag(FontDirectoryPolicy.Protected))
        {
            return RetentionReason.ProtectedDirectory;
        }

        if (file.LinkKind != FontLinkKind.None)
        {
            return RetentionReason.LinkedPath;
        }

        return file.Health != FontFileHealth.Healthy || file.Faces.Any(face => !face.IsClassifiable) ? RetentionReason.IncompleteEvidence : null;
    }

    private static bool CanReplaceFile(
        FontRetentionFile candidate,
        FontRetentionFile target,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        // A link holds no font of its own: the file it points to can be the very one it would replace, or another that
        // this plan removes.
        return candidate.LinkKind == FontLinkKind.None
            && target.Faces.All(targetFace => candidate.Faces.Any(candidateFace =>
                string.Equals(candidateFace.Technology, targetFace.Technology, StringComparison.Ordinal)
                && CanReplaceFace(candidateFace.FaceId, targetFace.FaceId, relations)));
    }

    private static bool CanReplaceFace(
        long candidateFaceId,
        long targetFaceId,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        return relations.TryGetValue((Math.Min(candidateFaceId, targetFaceId), Math.Max(candidateFaceId, targetFaceId)), out var relation)
            && IsAutomatic(relation)
            && FontReplacementRules.Replaces(relation.ReplacementDirection, candidateFaceId, targetFaceId);
    }

    private static RetentionFileDecision Decision(
        FontRetentionFile file,
        RetentionScore score,
        string reason,
        bool runtimePreferred)
        => new(file.FileId, file.Name, file.Path, score, reason, runtimePreferred);
}
