using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Orchestrates bounded direct comparison, retention selection, immutable persistence, and report pruning.</summary>
public sealed class FontDuplicateAnalyzer
{
    // Version 4 compares names role by role and accepts exact copies that only load; analyses from older versions can no
    // longer authorize quarantine. Manifests written under older versions stay readable, see
    // QuarantineManifest.OldestSupportedEvidenceVersion.
    internal const int CurrentEvidenceVersion = 4;
    private const int MaxDeepFilesPerBatch = 64;
    private const int FilesPerComponentBlock = MaxDeepFilesPerBatch / 2;
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IFontAnalysisEvidenceSource _evidenceSource;
    private readonly FontRelationshipClassifier _classifier;
    private readonly FontRetentionSelector _retentionSelector;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="FontDuplicateAnalyzer"/> class.</summary>
    /// <param name="evidenceSource">The generation-scoped deep evidence source.</param>
    /// <param name="classifier">The strict first-match pair classifier.</param>
    /// <param name="retentionSelector">The physical-file retention selector.</param>
    /// <param name="timeProvider">The UTC clock used for report timestamps and pruning.</param>
    public FontDuplicateAnalyzer(
        IFontAnalysisEvidenceSource evidenceSource,
        FontRelationshipClassifier classifier,
        FontRetentionSelector retentionSelector,
        TimeProvider timeProvider)
    {
        _evidenceSource = evidenceSource ?? throw new ArgumentNullException(nameof(evidenceSource));
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _retentionSelector = retentionSelector ?? throw new ArgumentNullException(nameof(retentionSelector));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Analyzes one inventory generation and reports deep comparison progress.</summary>
    /// <param name="generationId">The published inventory generation identifier.</param>
    /// <param name="progress">Receives percentage completion from zero through one hundred.</param>
    /// <param name="cancellationToken">A token that cancels before immutable persistence.</param>
    /// <returns>The complete unpersisted analysis batch.</returns>
    public async Task<AnalysisBatch> AnalyzeAsync(long generationId, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationId);
        try
        {
            return await AnalyzeCoreAsync(generationId, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The source keeps the generation's inventory while deep loads read from it. It lives as long as Jellyfin
            // does, so without this the whole inventory would stay in memory until the next analysis.
            _evidenceSource.Release(generationId);
        }
    }

    private async Task<AnalysisBatch> AnalyzeCoreAsync(long generationId, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(0);
        var startedUtc = _timeProvider.GetUtcNow();
        var snapshot = await _evidenceSource.LoadAsync(generationId, cancellationToken).ConfigureAwait(false);
        var faces = snapshot.Faces.ToDictionary(face => face.FaceId);
        var candidates = FontCandidateGenerator.Generate(snapshot.Faces);
        progress?.Report(5);
        var policy = snapshot.Policy;
        var relations = new FontRelationRecord[candidates.Pairs.Count];

        // With a deep source the snapshot holds only scanned records; a Face is inspected once a deep load proves it.
        var deepSource = _evidenceSource as IFontDeepAnalysisEvidenceSource;
        HashSet<long>? inspectedFaces = deepSource is null ? null : [];
        if (deepSource is not null && candidates.Pairs.Count > 0)
        {
            var files = policy.Files.ToDictionary(file => file.FileId);
            var completedPairs = 0;
            foreach ((var fileIds, var pairIndexes) in BuildCandidateBatches(candidates.Pairs, faces))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Verified glyph IDs decide every relationship that can authorize a replacement. Rendered glyph
                // fingerprints are loaded afterwards, only for the pairs whose report-only relationship needs them.
                var deep = await deepSource.LoadFilesAsync(
                    generationId,
                    fileIds,
                    new HashSet<long>(),
                    cancellationToken).ConfigureAwait(false);
                Apply(deep);
                var fingerprintPairs = new List<int>();
                var glyphFaceIds = new HashSet<long>();
                foreach (var index in pairIndexes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var pair = candidates.Pairs[index];
                    var result = _classifier.Classify(faces[pair.LeftFaceId], faces[pair.RightFaceId]);
                    relations[index] = ToRelation(pair, result, faces[pair.LeftFaceId], faces[pair.RightFaceId]);
                    if (result.Kind == FontRelationshipKind.Unclassifiable
                        && result.EvidenceKeys.Contains("glyphs.incomplete", StringComparer.Ordinal)
                        && (faces[pair.LeftFaceId].IsMappingOnlyEvidence || faces[pair.RightFaceId].IsMappingOnlyEvidence))
                    {
                        fingerprintPairs.Add(index);
                        glyphFaceIds.Add(pair.LeftFaceId);
                        glyphFaceIds.Add(pair.RightFaceId);
                    }
                }

                if (fingerprintPairs.Count > 0)
                {
                    long[] fingerprintFiles =
                    [
                        .. fingerprintPairs
                            .SelectMany(index => new[] { faces[candidates.Pairs[index].LeftFaceId].FileId, faces[candidates.Pairs[index].RightFaceId].FileId })
                            .Distinct()
                            .Order()
                    ];
                    Apply(await deepSource.LoadFilesAsync(generationId, fingerprintFiles, glyphFaceIds, cancellationToken).ConfigureAwait(false));
                    foreach (var index in fingerprintPairs)
                    {
                        var pair = candidates.Pairs[index];
                        var result = _classifier.Classify(faces[pair.LeftFaceId], faces[pair.RightFaceId]);
                        relations[index] = ToRelation(pair, result, faces[pair.LeftFaceId], faces[pair.RightFaceId]);
                    }
                }

                // Retain only the small fields needed for final scores; glyph evidence belongs to this group.
                foreach (var fileId in fileIds)
                {
                    foreach (var face in files[fileId].Faces)
                    {
                        faces[face.FaceId] = faces[face.FaceId] with
                        {
                            CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>(),
                            VariationFingerprints = new Dictionary<ulong, ReadOnlyMemory<byte>>(),
                            GlyphMap = ReadOnlyMemory<byte>.Empty,
                            VariationGlyphs = new Dictionary<ulong, ushort>(),
                            UnicodeCoverage = [],
                            VariationSelectors = new HashSet<uint>()
                        };
                    }
                }

                completedPairs += pairIndexes.Length;
                progress?.Report(5 + (completedPairs * 85.0 / candidates.Pairs.Count));
            }

            policy = new DirectoryPolicySnapshot([.. files.Values.OrderBy(file => file.FileId)]);

            void Apply(FontDeepAnalysisEvidence deep)
            {
                foreach (var face in deep.Faces)
                {
                    if (face.IsClassifiable)
                    {
                        inspectedFaces!.Add(face.FaceId);
                    }

                    faces[face.FaceId] = face with
                    {
                        ScannedRuntimePreferred = faces[face.FaceId].ScannedRuntimePreferred,
                        ScannedRetentionScore = faces[face.FaceId].ScannedRetentionScore
                    };
                }

                foreach (var file in deep.Files)
                {
                    files[file.FileId] = file;
                }
            }
        }
        else
        {
            for (var index = 0; index < candidates.Pairs.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pair = candidates.Pairs[index];
                var result = _classifier.Classify(faces[pair.LeftFaceId], faces[pair.RightFaceId]);
                relations[index] = ToRelation(pair, result, faces[pair.LeftFaceId], faces[pair.RightFaceId]);
                progress?.Report(5 + ((index + 1) * 85d / candidates.Pairs.Count));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(90);
        var retention = _retentionSelector.Select(relations, policy);
        var groups = BuildGroups(retention, policy);
        progress?.Report(95);
        var faceScores = BuildFaceScores(faces, policy, relations, inspectedFaces);
        var classCounts = relations
            .GroupBy(relation => relation.RelationshipKind.ToString())
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var completedUtc = _timeProvider.GetUtcNow();
        var summaryJson = JsonSerializer.Serialize(
            new
            {
                evidenceVersion = CurrentEvidenceVersion,
                candidateCount = candidates.BucketPairCount,
                comparisonCount = candidates.DeepComparisonCount,
                classCounts,
                retainedFiles = retention.RetainedFiles,
                quarantineCandidates = retention.QuarantineFiles,
                groups = retention.Groups,
                faceScores,
                reclaimableBytes = retention.ReclaimableBytes
            },
            _jsonOptions);
        var batch = new AnalysisBatch
        {
            GenerationId = generationId,
            Status = AnalysisBatchStatus.Complete,
            EvidenceVersion = CurrentEvidenceVersion,
            StartedUtc = startedUtc,
            CompletedUtc = completedUtc,
            CandidateCount = candidates.BucketPairCount,
            ComparisonCount = candidates.DeepComparisonCount,
            ReclaimableBytes = retention.ReclaimableBytes,
            SummaryJson = summaryJson,
            Relations = relations,
            Groups = groups,
            FaceScores = faceScores
        };
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(100);
        return batch;
    }

    private static (long[] FileIds, int[] PairIndexes)[] BuildCandidateBatches(
        IReadOnlyList<FontCandidatePair> pairs,
        Dictionary<long, FontFaceEvidence> faces)
    {
        var parents = new Dictionary<long, long>();
        long Find(long fileId)
        {
            if (!parents.TryGetValue(fileId, out var parent))
            {
                parents.Add(fileId, fileId);
                return fileId;
            }

            if (parent != fileId)
            {
                parents[fileId] = Find(parent);
            }

            return parents[fileId];
        }

        foreach (var pair in pairs)
        {
            var left = Find(faces[pair.LeftFaceId].FileId);
            var right = Find(faces[pair.RightFaceId].FileId);
            if (left != right)
            {
                parents[Math.Max(left, right)] = Math.Min(left, right);
            }
        }

        var groupedIndexes = new Dictionary<long, List<int>>();
        for (var index = 0; index < pairs.Count; index++)
        {
            var root = Find(faces[pairs[index].LeftFaceId].FileId);
            if (!groupedIndexes.TryGetValue(root, out var indexes))
            {
                indexes = [];
                groupedIndexes.Add(root, indexes);
            }

            indexes.Add(index);
        }

        (long[] FileIds, int[] PairIndexes)[] components =
        [
            .. groupedIndexes.Values
                .OrderBy(indexes => indexes[0])
                .Select(indexes => (
                    indexes.SelectMany(index => new[] { faces[pairs[index].LeftFaceId].FileId, faces[pairs[index].RightFaceId].FileId })
                        .Distinct()
                        .Order()
                        .ToArray(),
                    indexes.ToArray()))
        ];
        var batches = new List<(long[] FileIds, int[] PairIndexes)>();
        var batchFiles = new List<long>();
        var batchPairs = new List<int>();
        foreach ((var fileIds, var pairIndexes) in components)
        {
            if (fileIds.Length > MaxDeepFilesPerBatch)
            {
                // A component too large for one load is cut into blocks of files; each pair is classified in the
                // load holding the two blocks of its files. Pairs only compare their own two Faces, so the
                // relationships are the same as with the whole component in memory.
                var blockOf = new Dictionary<long, int>();
                for (var position = 0; position < fileIds.Length; position++)
                {
                    blockOf[fileIds[position]] = position / FilesPerComponentBlock;
                }

                foreach (var blockPair in pairIndexes
                    .GroupBy(index =>
                    {
                        var leftBlock = blockOf[faces[pairs[index].LeftFaceId].FileId];
                        var rightBlock = blockOf[faces[pairs[index].RightFaceId].FileId];
                        return (Math.Min(leftBlock, rightBlock), Math.Max(leftBlock, rightBlock));
                    })
                    .OrderBy(group => group.Key))
                {
                    long[] blockFiles =
                    [
                        .. fileIds.Where(fileId => blockOf[fileId] == blockPair.Key.Item1 || blockOf[fileId] == blockPair.Key.Item2)
                    ];
                    batches.Add((blockFiles, [.. blockPair]));
                }

                continue;
            }

            if (batchFiles.Count > 0 && batchFiles.Count + fileIds.Length > MaxDeepFilesPerBatch)
            {
                batches.Add(([.. batchFiles.Order()], [.. batchPairs]));
                batchFiles.Clear();
                batchPairs.Clear();
            }

            batchFiles.AddRange(fileIds);
            batchPairs.AddRange(pairIndexes);
        }

        if (batchFiles.Count > 0)
        {
            batches.Add(([.. batchFiles.Order()], [.. batchPairs]));
        }

        return [.. batches];
    }

    private static FontRelationRecord ToRelation(FontCandidatePair pair, FontRelationshipResult result, FontFaceEvidence left, FontFaceEvidence right)
    {
        var direction = (result.LeftCanReplaceRight, result.RightCanReplaceLeft) switch
        {
            (true, true) => FontReplacementDirection.Both,
            (true, false) => FontReplacementDirection.LeftReplacesRight,
            (false, true) => FontReplacementDirection.RightReplacesLeft,
            _ => FontReplacementDirection.None
        };
        var evidenceJson = JsonSerializer.Serialize(
            new
            {
                result.EvidenceKeys,
                result.DifferingCodePoints,
                result.LeftCanReplaceRight,
                result.RightCanReplaceLeft,
                leftDiagnostic = result.Kind == FontRelationshipKind.Unclassifiable ? left.ClassificationError : null,
                rightDiagnostic = result.Kind == FontRelationshipKind.Unclassifiable ? right.ClassificationError : null,
                differenceTypes = result.Kind is FontRelationshipKind.SmallGlyphDifference
                    or FontRelationshipKind.VersionConflict
                    or FontRelationshipKind.SameIdentityContentConflict
                    or FontRelationshipKind.PostScriptNameConflict
                    or FontRelationshipKind.CrossNameConflict
                        ? Enum.GetValues<FontSemanticGroup>()
                            .Where(group => !SameSemanticGroup(left, right, group))
                            .Select(group => group.ToString())
                            .ToArray()
                        : []
            },
            _jsonOptions);
        return new FontRelationRecord
        {
            LeftFaceId = pair.LeftFaceId,
            RightFaceId = pair.RightFaceId,
            RelationshipKind = result.Kind,
            ReplacementDirection = direction,
            EvidenceVersion = CurrentEvidenceVersion,
            EvidenceJson = evidenceJson
        };
    }

    private static bool SameSemanticGroup(FontFaceEvidence left, FontFaceEvidence right, FontSemanticGroup group)
    {
        var leftHas = left.SemanticFingerprints.TryGetValue(group, out var leftHash);
        var rightHas = right.SemanticFingerprints.TryGetValue(group, out var rightHash);
        return leftHas == rightHas && (!leftHas || leftHash.Span.SequenceEqual(rightHash.Span));
    }

    private static FontFaceAnalysisRecord[] BuildFaceScores(
        IReadOnlyDictionary<long, FontFaceEvidence> faces,
        DirectoryPolicySnapshot policy,
        IReadOnlyList<FontRelationRecord> relations,
        IReadOnlySet<long>? inspectedFaces)
    {
        var scores = FontRetentionSelector.ScoreFaces(policy, relations);
        var retentionFaces = policy.Files
            .SelectMany(file => file.Faces.Select(face => (Face: face, file.DirectoryPolicy)))
            .ToDictionary(pair => pair.Face.FaceId);

        // A Face this analysis never inspected (no candidate pair, or its file changed) keeps what the scan recorded.
        // Inspected Faces are scored from their verified quality, and only those that load compete for preference.
        bool Inspected(FontFaceEvidence face)
            => face.IsClassifiable && (inspectedFaces is null || inspectedFaces.Contains(face.FaceId));
        bool Eligible(FontFaceEvidence face) => Inspected(face) && (face.IsLoadVerified || face.IsFunctionallyVerified);
        var best = faces.Values.Where(Eligible).GroupBy(RuntimeIdentity, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Max(face => FontRetentionSelector.Rank(scores[face.FaceId], retentionFaces[face.FaceId].DirectoryPolicy)),
                StringComparer.Ordinal);
        var unscored = JsonSerializer.Serialize(new RetentionScore(0, 0, 0, 0, 0, new Dictionary<string, int>()), _jsonOptions);
        return
        [
            .. policy.Files.SelectMany(file => file.Faces.Select(face =>
            {
                var evidence = faces[face.FaceId];
                var inspected = Inspected(evidence);
                return new FontFaceAnalysisRecord
                {
                    FaceId = face.FaceId,
                    FileId = file.FileId,
                    RetentionScore = inspected ? scores[face.FaceId].Total : evidence.ScannedRetentionScore,
                    IsRuntimePreferred = inspected
                        ? Eligible(evidence) && FontRetentionSelector.Rank(scores[face.FaceId], file.DirectoryPolicy) == best[RuntimeIdentity(evidence)]
                        : evidence.ScannedRuntimePreferred,
                    ScoreJson = inspected ? JsonSerializer.Serialize(scores[face.FaceId], _jsonOptions) : unscored,
                    VerificationJson = JsonSerializer.Serialize(face.Quality.Verification, _jsonOptions)
                };
            })).OrderBy(face => face.FaceId)
        ];
    }

    private static string RuntimeIdentity(FontFaceEvidence face)
        => (face.Identity.PrimaryIdentity ?? face.Identity.FamilyName) + "\u001f" + face.Identity.SubfamilyName;

    private static DuplicateGroupRecord[] BuildGroups(RetentionPlan plan, DirectoryPolicySnapshot snapshot)
    {
        var files = snapshot.Files.ToDictionary(file => file.FileId);
        var decisions = plan.RetainedFiles
            .Concat(plan.QuarantineFiles)
            .ToDictionary(decision => decision.FileId);
        return
        [
            .. plan.Groups.Select(group =>
            {
                var members = new List<DuplicateGroupMemberRecord>();
                foreach (var retained in group.RetainedFileIds.Select(fileId => files[fileId]))
                {
                    var retainedDecision = decisions[retained.FileId];
                    members.AddRange(
                        retained.Faces.Select(face => Member(
                            face.FaceId,
                            retained,
                            retainedDecision,
                            DuplicateGroupMemberDecision.Retained)));
                }

                foreach (var quarantineFileId in group.QuarantineFileIds)
                {
                    var quarantine = files[quarantineFileId];
                    var quarantineDecision = decisions[quarantineFileId];
                    members.AddRange(
                        quarantine.Faces.Select(face => Member(
                            face.FaceId,
                            quarantine,
                            quarantineDecision,
                            DuplicateGroupMemberDecision.QuarantineCandidate)));
                }

                return new DuplicateGroupRecord { RetainedFaceId = group.RetainedFaceId, ReclaimableBytes = group.ReclaimableBytes, EvidenceJson = JsonSerializer.Serialize(group, _jsonOptions), Members = members };
            })
        ];
    }

    private static DuplicateGroupMemberRecord Member(
        long faceId,
        FontRetentionFile file,
        RetentionFileDecision decision,
        DuplicateGroupMemberDecision memberDecision)
    {
        return new DuplicateGroupMemberRecord
        {
            FaceId = faceId,
            FileId = file.FileId,
            Decision = memberDecision,
            RetentionScore = decision.Score.Total,
            ScoreJson = JsonSerializer.Serialize(decision.Score, _jsonOptions),
            Reason = decision.Reason
        };
    }
}
