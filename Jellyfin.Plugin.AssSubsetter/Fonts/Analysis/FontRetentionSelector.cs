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

    private static readonly HashSet<FontRelationshipKind> _automaticKinds =
    [
        FontRelationshipKind.IdenticalFileHash,
        FontRelationshipKind.StrictFaceDuplicate,
        FontRelationshipKind.RenderingAndLayoutEquivalent,
        FontRelationshipKind.MetadataOnlyDifference,
        FontRelationshipKind.CoverageSuperset
    ];

    /// <summary>Selects file-level retention and quarantine candidates without inferring replacement transitively.</summary>
    /// <param name="relations">Terminal direct Face relationships from one immutable analysis batch.</param>
    /// <param name="policySnapshot">The physical-file safety and quality snapshot for the same generation.</param>
    /// <returns>A deterministic file-level retention plan and its direct groups.</returns>
    public RetentionPlan Select(IReadOnlyList<FontRelationRecord> relations, DirectoryPolicySnapshot policySnapshot)
    {
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(policySnapshot);
        var files = ValidateSnapshot(policySnapshot);
        var filesByFace = files.Values
            .SelectMany(file => file.Faces.Select(face => new KeyValuePair<long, FontRetentionFile>(face.FaceId, file)))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        Dictionary<(long Left, long Right), FontRelationRecord> relationsByPair = relations
            .ToDictionary(relation => (relation.LeftFaceId, relation.RightFaceId));

        var newest = NewestByComponent(files.Values, filesByFace, relations);
        var scores = files.Values.ToDictionary(
            file => file.FileId,
            file => ScoreFile(file, newest[file.FileId].Version, newest[file.FileId].Modified));
        var automaticNeighbors = BuildAutomaticNeighbors(files, filesByFace, relations);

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
        foreach (var component in BuildAutomaticComponents(files, automaticNeighbors))
        {
            if (!component.Any(file => file.Faces.Count > 1))
            {
                continue;
            }

            handled.UnionWith(component.Select(file => file.FileId));
            var componentRetained = OptimizeComponent(component, scores, relationsByPair);
            if (componentRetained is null)
            {
                retained.UnionWith(component.Select(file => file.FileId));
                continue;
            }

            HashSet<long> componentRetainedSet = [.. componentRetained];
            HashSet<long> componentQuarantined = [.. component.Select(file => file.FileId).Where(fileId => !componentRetainedSet.Contains(fileId))];
            retained.UnionWith(componentRetainedSet);
            quarantined.UnionWith(componentQuarantined);
            foreach (var target in component.Where(file => componentQuarantined.Contains(file.FileId)))
            {
                var combination = FindCombination(target, component, scores, relationsByPair, componentRetainedSet, componentQuarantined)
                    ?? throw new InvalidOperationException("An optimized removal lost its direct retained Face proof.");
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

        foreach (var fileId in files.Keys)
        {
            if (!quarantined.Contains(fileId))
            {
                retained.Add(fileId);
            }
        }

        if (retained.Overlaps(quarantined)
            || groups.Any(group => group.RetainedFileIds.Any(fileId => !retained.Contains(fileId) || quarantined.Contains(fileId))))
        {
            throw new InvalidOperationException("A quarantine candidate cannot also be a retained replacement.");
        }

        var runtimePreferred = SelectRuntimePreferred(retained, files, filesByFace, relations, scores, potential);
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

    private static Dictionary<long, HashSet<long>> BuildAutomaticNeighbors(
        Dictionary<long, FontRetentionFile> files,
        Dictionary<long, FontRetentionFile> filesByFace,
        IReadOnlyList<FontRelationRecord> relations)
    {
        var neighbors = files.Keys.ToDictionary(fileId => fileId, _ => new HashSet<long>());
        foreach (var relation in relations)
        {
            if (!_automaticKinds.Contains(relation.RelationshipKind)
                || !filesByFace.TryGetValue(relation.LeftFaceId, out var left)
                || !filesByFace.TryGetValue(relation.RightFaceId, out var right)
                || left.FileId == right.FileId)
            {
                continue;
            }

            neighbors[left.FileId].Add(right.FileId);
            neighbors[right.FileId].Add(left.FileId);
        }

        return neighbors;
    }

    private static List<FontRetentionFile[]> BuildAutomaticComponents(
        Dictionary<long, FontRetentionFile> files,
        Dictionary<long, HashSet<long>> neighbors)
    {
        var visited = new HashSet<long>();
        var components = new List<FontRetentionFile[]>();
        foreach (var start in files.Keys.Order())
        {
            if (!visited.Add(start))
            {
                continue;
            }

            var component = new List<FontRetentionFile>();
            var pending = new Queue<long>();
            pending.Enqueue(start);
            while (pending.Count > 0)
            {
                var fileId = pending.Dequeue();
                component.Add(files[fileId]);
                foreach (var neighbor in neighbors[fileId])
                {
                    if (visited.Add(neighbor))
                    {
                        pending.Enqueue(neighbor);
                    }
                }
            }

            components.Add([.. component.OrderBy(file => file.NormalizedPath, StringComparer.Ordinal)]);
        }

        return components;
    }

    private static long[]? OptimizeComponent(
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

        return
        [
            .. Enumerable.Range(0, component.Length)
                .Where(index => (bestRetained & (1 << index)) != 0)
                .Select(index => component[index].FileId)
        ];
    }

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

    private static long[]? FindCombination(
        FontRetentionFile target,
        IReadOnlyList<FontRetentionFile> files,
        Dictionary<long, RetentionScore> scores,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations,
        HashSet<long> retained,
        HashSet<long> quarantined)
    {
        // Exact search is intentionally bounded. Oversized proof graphs remain report-only.
        if (target.Faces.Count > 63)
        {
            return null;
        }

        var candidates = new Dictionary<long, ulong>();
        for (var faceIndex = 0; faceIndex < target.Faces.Count; faceIndex++)
        {
            var targetFace = target.Faces[faceIndex];
            var targetRank = Rank(scores[target.FileId], target.DirectoryPolicy);
            FontRetentionFile[] eligible =
            [
                .. files.Where(file => file.FileId != target.FileId
                                       && !quarantined.Contains(file.FileId)
                                       && Rank(scores[file.FileId], file.DirectoryPolicy).CompareTo(targetRank) >= 0
                                       && file.Faces.Any(face => string.Equals(face.Technology, targetFace.Technology, StringComparison.Ordinal)
                                                                 && CanReplaceFace(face.FaceId, targetFace.FaceId, relations)))
            ];
            if (eligible.Length == 0)
            {
                return null;
            }

            var bestRank = eligible.Max(file => Rank(scores[file.FileId], file.DirectoryPolicy));
            foreach (var file in eligible.Where(file => Rank(scores[file.FileId], file.DirectoryPolicy) == bestRank))
            {
                candidates[file.FileId] = candidates.GetValueOrDefault(file.FileId) | (1UL << faceIndex);
            }
        }

        if (candidates.Count > 32)
        {
            return null;
        }

        var filesById = files.ToDictionary(file => file.FileId);
        (long FileId, long Size, string Path, ulong Coverage)[] options =
        [
            .. candidates
                .Select(pair => (FileId: pair.Key, Size: retained.Contains(pair.Key) ? 0 : filesById[pair.Key].Size, Path: filesById[pair.Key].NormalizedPath, Coverage: pair.Value))
                .OrderBy(option => option.Path, StringComparer.Ordinal)
        ];
        // Stable sorting keeps path order for equal costs. Each candidate bit uses this sorted position.
        int[] optionOrder = [.. Enumerable.Range(0, options.Length).OrderBy(index => options[index].Size)];
        var optionsByFace = new (ulong FaceMask, uint CandidateMask)[target.Faces.Count];
        for (var faceIndex = 0; faceIndex < optionsByFace.Length; faceIndex++)
        {
            var faceMask = 1UL << faceIndex;
            uint candidateMask = 0;
            for (var rank = 0; rank < optionOrder.Length; rank++)
            {
                if ((options[optionOrder[rank]].Coverage & faceMask) != 0)
                {
                    candidateMask |= 1U << rank;
                }
            }

            optionsByFace[faceIndex] = (faceMask, candidateMask);
        }

        Array.Sort(optionsByFace, static (left, right) =>
        {
            var comparison = BitOperations.PopCount(left.CandidateMask).CompareTo(BitOperations.PopCount(right.CandidateMask));
            return comparison == 0 ? left.FaceMask.CompareTo(right.FaceMask) : comparison;
        });

        var allFaces = (1UL << target.Faces.Count) - 1;
        var bestBytes = target.Size;
        int[]? best = null;
        var selected = new List<int>();
        var visited = 0;
        var exhausted = false;

        void Search(ulong covered, long bytes)
        {
            if (++visited > 1_000_000)
            {
                exhausted = true;
                return;
            }

            if (covered == allFaces)
            {
                int[] current = [.. selected.Order()];
                if (bytes < bestBytes
                    || (bytes == bestBytes && (best is null || current.Length < best.Length
                        || (current.Length == best.Length && ComparePaths(current, best) < 0))))
                {
                    bestBytes = bytes;
                    best = current;
                }

                return;
            }

            var face = 0;
            while ((covered & optionsByFace[face].FaceMask) != 0)
            {
                face++;
            }

            var remainingCandidates = optionsByFace[face].CandidateMask;
            while (remainingCandidates != 0)
            {
                var index = optionOrder[BitOperations.TrailingZeroCount(remainingCandidates)];
                remainingCandidates &= remainingCandidates - 1;
                if (options[index].Size > bestBytes - bytes)
                {
                    continue;
                }

                selected.Add(index);
                Search(covered | options[index].Coverage, bytes + options[index].Size);
                selected.RemoveAt(selected.Count - 1);
                if (exhausted)
                {
                    return;
                }
            }
        }

        int ComparePaths(IReadOnlyList<int> left, IReadOnlyList<int> right)
        {
            for (var index = 0; index < left.Count; index++)
            {
                var comparison = StringComparer.Ordinal.Compare(options[left[index]].Path, options[right[index]].Path);
                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return 0;
        }

        Search(0, 0);
        return exhausted || best is null ? null : [.. best.Select(index => options[index].FileId)];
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
        var filesByFace = files.Values
            .SelectMany(file => file.Faces.Select(face => new KeyValuePair<long, FontRetentionFile>(face.FaceId, file)))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var newest = NewestByComponent(files.Values, filesByFace, relations);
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
    /// The newest version and modification time within each duplicate group: the files connected by automatic
    /// relationships, as <see cref="BuildAutomaticComponents"/> groups them. A file's bonuses then depend only on the
    /// copies it competes with, not on unrelated fonts elsewhere in the library, so they are the same from run to run
    /// while the group is unchanged.
    /// </summary>
    private static Dictionary<long, (decimal? Version, DateTimeOffset Modified)> NewestByComponent(
        IEnumerable<FontRetentionFile> files,
        Dictionary<long, FontRetentionFile> filesByFace,
        IReadOnlyList<FontRelationRecord> relations)
    {
        var parents = new Dictionary<long, long>();
        long Find(long fileId)
        {
            var root = fileId;
            while (parents.TryGetValue(root, out var parent) && parent != root)
            {
                root = parent;
            }

            while (fileId != root)
            {
                var next = parents[fileId];
                parents[fileId] = root;
                fileId = next;
            }

            return root;
        }

        FontRetentionFile[] all = [.. files];
        foreach (var file in all)
        {
            parents[file.FileId] = file.FileId;
        }

        foreach (var relation in relations)
        {
            if (_automaticKinds.Contains(relation.RelationshipKind)
                && filesByFace.TryGetValue(relation.LeftFaceId, out var left)
                && filesByFace.TryGetValue(relation.RightFaceId, out var right))
            {
                var leftRoot = Find(left.FileId);
                var rightRoot = Find(right.FileId);
                if (leftRoot != rightRoot)
                {
                    parents[Math.Max(leftRoot, rightRoot)] = Math.Min(leftRoot, rightRoot);
                }
            }
        }

        var newest = new Dictionary<long, (decimal? Version, DateTimeOffset Modified)>();
        foreach (var component in all.GroupBy(file => Find(file.FileId)))
        {
            var version = component.SelectMany(file => file.Faces).Select(face => face.Quality.Version).Where(value => value.HasValue).Max();
            var modified = component.Max(file => file.ModifiedUtc);
            foreach (var file in component)
            {
                newest[file.FileId] = (version, modified);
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
        foreach (var weight in weights)
        {
            if (signals.Contains(weight.Key))
            {
                total += weight.Value;
                reasons[category + '.' + weight.Key] = weight.Value;
            }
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
            && !file.IsInUseWithoutLease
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

        if (file.Health != FontFileHealth.Healthy || file.Faces.Any(face => !face.IsClassifiable))
        {
            return RetentionReason.IncompleteEvidence;
        }

        return file.IsInUseWithoutLease ? RetentionReason.NoMaintenanceLease : null;
    }

    private static bool CanReplaceFile(
        FontRetentionFile candidate,
        FontRetentionFile target,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        return target.Faces.All(targetFace => candidate.Faces.Any(candidateFace =>
            string.Equals(candidateFace.Technology, targetFace.Technology, StringComparison.Ordinal)
            && CanReplaceFace(candidateFace.FaceId, targetFace.FaceId, relations)));
    }

    private static bool CanReplaceFace(
        long candidateFaceId,
        long targetFaceId,
        IReadOnlyDictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        var left = Math.Min(candidateFaceId, targetFaceId);
        var right = Math.Max(candidateFaceId, targetFaceId);
        if (!relations.TryGetValue((left, right), out var relation)
            || !_automaticKinds.Contains(relation.RelationshipKind))
        {
            return false;
        }

        return relation.ReplacementDirection == FontReplacementDirection.Both
            || (candidateFaceId == left && relation.ReplacementDirection == FontReplacementDirection.LeftReplacesRight)
            || (candidateFaceId == right && relation.ReplacementDirection == FontReplacementDirection.RightReplacesLeft);
    }

    private static HashSet<long> SelectRuntimePreferred(
        HashSet<long> retained,
        Dictionary<long, FontRetentionFile> files,
        Dictionary<long, FontRetentionFile> filesByFace,
        IReadOnlyList<FontRelationRecord> relations,
        Dictionary<long, RetentionScore> scores,
        Dictionary<long, (long Bytes, int Count)> potential)
    {
        var adjacency = retained.ToDictionary(fileId => fileId, _ => new HashSet<long>());
        foreach (var relation in relations)
        {
            if (!filesByFace.TryGetValue(relation.LeftFaceId, out var left)
                || !filesByFace.TryGetValue(relation.RightFaceId, out var right)
                || left.FileId == right.FileId
                || !retained.Contains(left.FileId)
                || !retained.Contains(right.FileId))
            {
                continue;
            }

            adjacency[left.FileId].Add(right.FileId);
            adjacency[right.FileId].Add(left.FileId);
        }

        var preferred = new HashSet<long>();
        var visited = new HashSet<long>();
        foreach (var start in retained.Order())
        {
            if (!visited.Add(start))
            {
                continue;
            }

            var component = new List<long>();
            var queue = new Queue<long>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                component.Add(current);
                foreach (var neighbor in adjacency[current])
                {
                    if (visited.Add(neighbor))
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            var selected = component
                .OrderByDescending(fileId => Rank(scores[fileId], files[fileId].DirectoryPolicy))
                .ThenByDescending(fileId => potential[fileId].Bytes)
                .ThenByDescending(fileId => potential[fileId].Count)
                .ThenBy(fileId => files[fileId].NormalizedPath, StringComparer.Ordinal)
                .First();
            preferred.Add(selected);
        }

        return preferred;
    }

    private static RetentionFileDecision Decision(
        FontRetentionFile file,
        RetentionScore score,
        string reason,
        bool runtimePreferred)
        => new(file.FileId, file.Name, file.Path, score, reason, runtimePreferred);
}
