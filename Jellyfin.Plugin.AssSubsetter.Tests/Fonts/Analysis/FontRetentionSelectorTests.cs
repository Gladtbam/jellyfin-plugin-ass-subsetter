using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class FontRetentionSelectorTests
{
    private readonly FontRetentionSelector _selector = new();

    [Theory]
    [InlineData(false, false, 300)]
    [InlineData(true, false, 200)]
    [InlineData(false, true, 100)]
    public void Select_ShouldOptimizeDirectRetainedFileCombinationsAfterQuality(bool betterCollection, bool missingProof, long reclaimed)
    {
        var snapshot = Snapshot(
            File(1, "AB.ttc", 300, Face(1), Face(2)),
            File(2, "A.ttf", 100, Face(3, completeSignals: !betterCollection)),
            File(3, "B.ttf", 100, Face(4, completeSignals: !betterCollection)));
        FontRelationRecord[] relations = missingProof ? [BothDirections(1, 3)] : [BothDirections(1, 3), BothDirections(2, 4)];

        var plan = _selector.Select(relations, snapshot);

        Assert.Equal(reclaimed, plan.ReclaimableBytes);
        if (!betterCollection && !missingProof)
        {
            Assert.Equal([2L, 3L], [.. plan.RetainedFiles.Select(file => file.FileId).Order()]);
            Assert.Equal(1L, Assert.Single(plan.QuarantineFiles).FileId);
        }
        else
        {
            Assert.Contains(plan.RetainedFiles, file => file.FileId == 1);
        }
    }

    [Fact]
    public void Select_ShouldNotInferAReplacesCThroughB()
    {
        var snapshot = Snapshot(
            File(1, "A.ttf", 100, Face(1)),
            File(2, "B.ttf", 100, Face(2)),
            File(3, "C.ttf", 100, Face(3)));
        FontRelationRecord[] relations =
        [
            Replaces(1, 2),
            Replaces(2, 3)
        ];

        var plan = _selector.Select(relations, snapshot);

        Assert.Contains(plan.QuarantineFiles, file => file.FileId == 2);
        Assert.Contains(plan.RetainedFiles, file => file.FileId == 3);
    }

    [Fact]
    public void Select_ShouldKeepCollectionContainingUniqueFace()
    {
        var snapshot = Snapshot(
            File(1, "mixed.ttc", 500, Face(1), Face(2)),
            File(2, "duplicate.ttf", 100, Face(3)));

        var plan = _selector.Select([Replaces(3, 1)], snapshot);

        Assert.Contains(plan.RetainedFiles, file => file.Name == "mixed.ttc");
        Assert.DoesNotContain(plan.QuarantineFiles, file => file.Name == "mixed.ttc");
    }

    [Fact]
    public void Select_ShouldNeverQuarantineProtectedFileOrDiscardHigherQualityCustomCopy()
    {
        var snapshot = Snapshot(
            File(1, "system.ttf", 100, Face(1, completeSignals: false), FontDirectoryPolicy.Protected),
            File(2, "custom.ttf", 100, Face(2, completeSignals: true), FontDirectoryPolicy.Custom));

        var plan = _selector.Select([BothDirections(1, 2)], snapshot);

        Assert.Contains(plan.RetainedFiles, file => file.FileId == 1);
        var custom = Assert.Single(plan.RetainedFiles, file => file.FileId == 2);
        Assert.True(custom.IsRuntimePreferred);
        Assert.Empty(plan.QuarantineFiles);
    }

    [Fact]
    public void Select_ShouldAllowProtectedHigherQualityFileToRetainCustomReplacement()
    {
        var snapshot = Snapshot(
            File(1, "system.ttf", 100, Face(1, completeSignals: true), FontDirectoryPolicy.Protected),
            File(2, "custom.ttf", 100, Face(2, completeSignals: false), FontDirectoryPolicy.Custom));

        var plan = _selector.Select([BothDirections(1, 2)], snapshot);

        Assert.Contains(plan.QuarantineFiles, file => file.FileId == 2);
        Assert.Contains(plan.RetainedFiles, file => file.FileId == 1);
    }

    [Fact]
    public void Select_ShouldRequireCompatibleTechnologyAndAutomaticActionBoundary()
    {
        var technologySnapshot = Snapshot(
            File(1, "truetype.ttf", 100, Face(1, technology: "TrueType")),
            File(2, "cff.otf", 100, Face(2, technology: "OpenType CFF")));
        var reportOnlySnapshot = Snapshot(
            File(1, "variant-a.ttf", 100, Face(1)),
            File(2, "variant-b.ttf", 100, Face(2)));

        var technologyPlan = _selector.Select([BothDirections(1, 2)], technologySnapshot);
        var reportOnlyPlan = _selector.Select(
            [BothDirections(1, 2) with { RelationshipKind = FontRelationshipKind.CoverageVariant }],
            reportOnlySnapshot);

        Assert.Empty(technologyPlan.QuarantineFiles);
        Assert.Empty(reportOnlyPlan.QuarantineFiles);
    }

    [Fact]
    public void Select_ShouldRequirePersistedMetadataAliasDirection()
    {
        var snapshot = Snapshot(
            File(1, "alias-a.ttf", 100, Face(1)),
            File(2, "alias-b.ttf", 100, Face(2)));
        var metadataWithoutDirection = BothDirections(1, 2) with
        {
            RelationshipKind = FontRelationshipKind.MetadataOnlyDifference,
            ReplacementDirection = FontReplacementDirection.None
        };

        var plan = _selector.Select([metadataWithoutDirection], snapshot);

        Assert.Empty(plan.QuarantineFiles);
    }

    [Fact]
    public void Select_ShouldKeepLinkedUnhealthyAndUnclassifiableFiles()
    {
        var linked = File(2, "linked.ttf", 100, Face(2)) with
        {
            LinkKind = FontLinkKind.SymbolicOrReparsePoint
        };
        var unhealthy = File(3, "unhealthy.ttf", 100, Face(3)) with
        {
            Health = FontFileHealth.Unclassifiable
        };
        var unclassifiable = File(5, "unclassifiable.ttf", 100, Face(5) with
        {
            IsClassifiable = false
        });
        var snapshot = Snapshot(
            File(1, "retained.ttf", 100, Face(1)),
            linked,
            unhealthy,
            unclassifiable);

        var plan = _selector.Select(
            [BothDirections(1, 2), BothDirections(1, 3), BothDirections(1, 5)],
            snapshot);

        Assert.All([2L, 3L, 5L], fileId =>
        {
            Assert.Contains(plan.RetainedFiles, file => file.FileId == fileId);
            Assert.DoesNotContain(plan.QuarantineFiles, file => file.FileId == fileId);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Collections are planned as a whole component.
    public void Select_ShouldNotLetALinkStandInForAFile(bool collections)
    {
        // The links rank highest and point to the two files, so keeping only them would leave nothing behind them.
        var preferred = FontDirectoryPolicy.Preferred;
        FontRetentionFace[] Faces(long fileId) => collections ? [Face(fileId), Face(fileId + 10)] : [Face(fileId)];
        var snapshot = Snapshot(
            File(1, "a.ttc", 100, Faces(1), FontDirectoryPolicy.None),
            File(2, "b.ttc", 100, Faces(2), FontDirectoryPolicy.None),
            File(3, "link-a.ttc", 100, Faces(3), preferred) with { LinkKind = FontLinkKind.SymbolicOrReparsePoint },
            File(4, "link-b.ttc", 100, Faces(4), preferred) with { LinkKind = FontLinkKind.SymbolicOrReparsePoint });
        FontRelationRecord[] relations =
        [
            .. from left in Enumerable.Range(1, 4)
               from right in Enumerable.Range(left + 1, 4 - left)
               from offset in collections ? new[] { 0, 10 } : [0]
               select BothDirections(left + offset, right + offset)
        ];

        var plan = _selector.Select(relations, snapshot);

        Assert.Equal([2L], plan.QuarantineFiles.Select(file => file.FileId));
        Assert.Equal([1L], Assert.Single(plan.Groups).RetainedFileIds);
    }

    [Fact]
    public void Select_ShouldAwardTheNewestModificationBonusOnlyToTheNewestFile()
    {
        // The configuration page tells users the newest file of a duplicate group receives 5 points and the others 0.
        var plan = _selector.Select([BothDirections(1, 2)], Snapshot(
            File(1, "older.ttf", 100, Face(1)),
            File(2, "newest.ttf", 100, Face(2)) with { ModifiedUtc = DateTimeOffset.UnixEpoch.AddDays(1) }));

        var scores = plan.RetainedFiles.Concat(plan.QuarantineFiles).ToDictionary(file => file.FileId, file => file.Score);
        var older = scores[1];
        var newest = scores[2];
        Assert.Equal(0, older.Modified);
        Assert.Equal(5, newest.Modified);
        Assert.Equal(older.Total + 5, newest.Total);
        Assert.NotEmpty(newest.Subreasons);
    }

    [Fact]
    public void Select_ShouldAwardTheNewestBonusesWithinEachDuplicateGroupOnly()
    {
        // v1.0 (modified later) and v2.0 can replace each other, so v2.0's newest-version bonus keeps it. A newer,
        // unrelated v7.0 font elsewhere in the library must not take that bonus away.
        var v1 = File(1, "v1.ttf", 100, Versioned(1, 1m)) with { ModifiedUtc = DateTimeOffset.UnixEpoch.AddDays(1) };
        var v2 = File(2, "v2.ttf", 100, Versioned(2, 2m));
        var unrelated = File(3, "unrelated.ttf", 100, Versioned(3, 7m));
        FontRelationRecord[] relations = [BothDirections(1, 2), Relation(2, 3, FontReplacementDirection.None) with { RelationshipKind = FontRelationshipKind.Independent }];

        var alone = _selector.Select(relations[..1], Snapshot(v1, v2));
        var withUnrelated = _selector.Select(relations, Snapshot(v1, v2, unrelated));

        Assert.Equal(1, Assert.Single(alone.QuarantineFiles).FileId);
        Assert.Equal(1, Assert.Single(withUnrelated.QuarantineFiles).FileId);
        Assert.Equal(
            Assert.Single(alone.RetainedFiles).Score.Total,
            Assert.Single(withUnrelated.RetainedFiles, file => file.FileId == 2).Score.Total);
        var faceScores = FontRetentionSelector.ScoreFaces(Snapshot(v1, v2, unrelated), relations);
        Assert.Equal(10, faceScores[2].Subreasons["Version.Newest"]);
        Assert.False(faceScores[1].Subreasons.ContainsKey("Version.Newest"));
        Assert.Equal(5, faceScores[1].Subreasons["Modified.Newest"]);
    }

    [Fact]
    public void Select_ShouldPreferPreferredDirectoryOverNewerIdenticalCopy()
    {
        var snapshot = Snapshot(
            File(1, "newer.ttf", 100, Face(1)) with { ModifiedUtc = DateTimeOffset.UnixEpoch.AddDays(1) },
            File(2, "preferred.ttf", 100, Face(2), FontDirectoryPolicy.Preferred));

        var plan = _selector.Select([BothDirections(1, 2)], snapshot);

        var kept = Assert.Single(plan.RetainedFiles);
        Assert.Equal(2, kept.FileId);
        Assert.True(kept.IsRuntimePreferred);
        Assert.Equal(1, Assert.Single(plan.QuarantineFiles).FileId);
    }

    [Fact]
    public void Select_ShouldPreferPreferredCollectionOverNewerIdenticalCollection()
    {
        var snapshot = Snapshot(
            File(1, "newer.ttc", 200, [Face(1), Face(2)], FontDirectoryPolicy.None) with { ModifiedUtc = DateTimeOffset.UnixEpoch.AddDays(1) },
            File(2, "preferred.ttc", 200, [Face(3), Face(4)], FontDirectoryPolicy.Preferred));

        var plan = _selector.Select([BothDirections(1, 3), BothDirections(2, 4)], snapshot);

        Assert.Equal(2, Assert.Single(plan.RetainedFiles).FileId);
        Assert.Equal(1, Assert.Single(plan.QuarantineFiles).FileId);
    }

    [Fact]
    public void Select_ShouldKeepHigherQualityCopyOverPreferredDirectory()
    {
        var snapshot = Snapshot(
            File(1, "complete.ttf", 100, Face(1)),
            File(2, "preferred.ttf", 100, Face(2, completeSignals: false), FontDirectoryPolicy.Preferred) with { ModifiedUtc = DateTimeOffset.UnixEpoch.AddDays(1) });

        var plan = _selector.Select([BothDirections(1, 2)], snapshot);

        Assert.Equal(1, Assert.Single(plan.RetainedFiles).FileId);
        Assert.Equal(2, Assert.Single(plan.QuarantineFiles).FileId);
    }

    [Fact]
    public void Select_ShouldChooseQualityBeforeReclaimableBytes()
    {
        var snapshot = Snapshot(
            File(1, "quality.ttf", 1_000, Face(1, completeSignals: true)),
            File(2, "large-low-quality.ttf", 10_000, Face(2, completeSignals: false)));

        var plan = _selector.Select([BothDirections(1, 2)], snapshot);

        Assert.Contains(plan.RetainedFiles, file => file.FileId == 1);
        Assert.Contains(plan.QuarantineFiles, file => file.FileId == 2);
    }

    [Fact]
    public void Select_ShouldChooseReclaimableBytesThenNormalizedPathForEqualQuality()
    {
        var bytesPlan = _selector.Select(
            [BothDirections(1, 2)],
            Snapshot(File(1, "small.ttf", 100, Face(1)), File(2, "large.ttf", 1_000, Face(2))));
        var pathPlan = _selector.Select(
            [BothDirections(1, 2)],
            Snapshot(File(1, "zeta.ttf", 100, Face(1)), File(2, "alpha.ttf", 100, Face(2))));

        Assert.Contains(bytesPlan.RetainedFiles, file => file.FileId == 1);
        Assert.Contains(pathPlan.RetainedFiles, file => file.Name == "alpha.ttf");
    }

    [Fact]
    public void Select_ShouldChooseFileCountAfterEqualReclaimableBytes()
    {
        var snapshot = Snapshot(
            File(1, "count-two.ttf", 1_000, Face(1)),
            File(2, "count-one.ttf", 1_000, Face(2)),
            File(3, "small-a.ttf", 50, Face(3)),
            File(4, "small-b.ttf", 50, Face(4)),
            File(5, "large.ttf", 100, Face(5)));

        var plan = _selector.Select(
            [Replaces(1, 3), Replaces(1, 4), Replaces(2, 5)],
            snapshot);

        Assert.Equal(1, Assert.Single(plan.Groups, group => group.QuarantineFileIds.Count == 2).RetainedFileId);
        Assert.Equal(1, plan.Groups[0].RetainedFileId);
    }

    [Fact]
    public void Select_ShouldNeverQuarantineAFileUsedByAnEarlierCombination()
    {
        var snapshot = Snapshot(
            File(1, "a-collection.ttc", 600, [Face(1), Face(2)], FontDirectoryPolicy.None),
            File(2, "b-collection.ttc", 300, [Face(3), Face(4)], FontDirectoryPolicy.None),
            File(3, "c.ttf", 100, Face(5)),
            File(4, "d.ttf", 50, Face(6)));
        FontRelationRecord[] relations =
        [
            Replaces(3, 1), Replaces(5, 2),
            Replaces(6, 3), Replaces(6, 4)
        ];

        var plan = _selector.Select(relations, snapshot);

        HashSet<long> retained = [.. plan.RetainedFiles.Select(file => file.FileId)];
        HashSet<long> quarantined = [.. plan.QuarantineFiles.Select(file => file.FileId)];
        Assert.Empty(retained.Intersect(quarantined));
        Assert.All(plan.Groups, group => Assert.All(group.RetainedFileIds, fileId => Assert.Contains(fileId, retained)));
        Assert.Contains(2L, retained);
    }

    [Fact]
    public void Select_ShouldFindMinimumRetainedBytesInsteadOfGreedyCoverage()
    {
        var snapshot = Snapshot(
            File(1, "target.ttc", 1_000, [Face(1), Face(2), Face(3), Face(4), Face(5), Face(6)], FontDirectoryPolicy.None),
            File(2, "four.ttf", 400, Face(7)),
            File(3, "first-three.ttf", 310, Face(8)),
            File(4, "last-three.ttf", 310, Face(9)));
        FontRelationRecord[] relations =
        [
            Replaces(7, 1), Replaces(7, 2), Replaces(7, 3), Replaces(7, 4),
            Replaces(8, 1), Replaces(8, 2), Replaces(8, 3),
            Replaces(9, 4), Replaces(9, 5), Replaces(9, 6)
        ];

        var plan = _selector.Select(relations, snapshot);

        var group = Assert.Single(plan.Groups, item => item.QuarantineFileIds.Contains(1));
        Assert.Equal([3L, 4L], [.. group.RetainedFileIds.Order()]);
    }

    [Fact]
    public void Select_ShouldTreatMandatoryRetainedFilesAsZeroIncrementalCost()
    {
        var snapshot = Snapshot(
            File(1, "target.ttc", 150, [Face(1, completeSignals: false), Face(2, completeSignals: false)], FontDirectoryPolicy.None),
            File(2, "system-a.ttf", 100, Face(3), FontDirectoryPolicy.Protected),
            File(3, "system-b.ttf", 100, Face(4), FontDirectoryPolicy.Protected));

        var plan = _selector.Select([Replaces(3, 1), Replaces(4, 2)], snapshot);

        Assert.Equal(150, plan.ReclaimableBytes);
        Assert.Contains(plan.QuarantineFiles, file => file.FileId == 1);
        Assert.All([2L, 3L], fileId => Assert.Contains(plan.RetainedFiles, file => file.FileId == fileId));
    }

    [Fact]
    public void Select_ShouldChooseEarliestPathsWhenDirectProofCombinationsTie()
    {
        var snapshot = Snapshot(
            File(1, "target.ttc", 150, Face(1), Face(2)),
            File(2, "z-first.ttf", 40, Face(3), FontDirectoryPolicy.Protected),
            File(3, "c-second.ttf", 50, Face(4), FontDirectoryPolicy.Protected),
            File(4, "b-first.ttf", 100, Face(5), FontDirectoryPolicy.Protected),
            File(5, "a-second.ttf", 120, Face(6), FontDirectoryPolicy.Protected));

        var plan = _selector.Select(
            [Replaces(3, 1), Replaces(4, 2), Replaces(5, 1), Replaces(6, 2)],
            snapshot);

        Assert.Equal(1, Assert.Single(plan.QuarantineFiles).FileId);
        Assert.Equal([5L, 4L], Assert.Single(plan.Groups).RetainedFileIds);
        Assert.Equal(4, plan.RetainedFiles.Count);
        Assert.Equal(150, plan.ReclaimableBytes);
    }

    [Fact]
    public void Select_ShouldReconsiderLocalCombinationWhenOneFileDirectlyReplacesBothTargetsAndParts()
    {
        var snapshot = Snapshot(
            File(1, "a-target.ttc", 300, [Face(1), Face(2)], FontDirectoryPolicy.None),
            File(2, "b-target.ttc", 300, [Face(3), Face(4)], FontDirectoryPolicy.None),
            File(3, "part-a.ttf", 100, Face(5)),
            File(4, "part-b.ttf", 100, Face(6)),
            File(5, "complete.ttf", 210, Face(7)));
        FontRelationRecord[] relations =
        [
            Replaces(5, 1), Replaces(6, 2),
            Replaces(7, 1), Replaces(7, 2), Replaces(7, 3), Replaces(7, 4),
            Replaces(7, 5), Replaces(7, 6)
        ];

        var plan = _selector.Select(relations, snapshot);

        Assert.Equal([5L], [.. plan.RetainedFiles.Select(file => file.FileId).Order()]);
        Assert.Equal([1L, 2L, 3L, 4L], [.. plan.QuarantineFiles.Select(file => file.FileId).Order()]);
    }

    [Fact]
    public void Select_ShouldRetainUnrelatedFilesWithoutCreatingReplacementGroups()
    {
        var plan = _selector.Select([], Snapshot(
            File(1, "first.ttf", 100, Face(1)),
            File(2, "collection.ttc", 200, Face(2), Face(3)),
            File(3, "third.ttf", 100, Face(4))));

        Assert.Equal([1L, 2L, 3L], [.. plan.RetainedFiles.Select(file => file.FileId).Order()]);
        Assert.Empty(plan.QuarantineFiles);
        Assert.Empty(plan.Groups);
    }

    [Fact]
    public void Select_ShouldKeepOversizedCollectionComponentReportOnly()
    {
        var target = File(1, "target.ttc", 300, [Face(1), Face(2)], FontDirectoryPolicy.None);
        FontRetentionFile[] copies =
        [
            .. Enumerable.Range(2, 18)
                .Select(index => File(index, "copy-" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + ".ttf", 100, Face(index + 1)))
        ];
        FontRelationRecord[] relations =
        [
            .. copies.Select(file => Replaces(file.Faces[0].FaceId, 1)),
            Replaces(copies[0].Faces[0].FaceId, 2)
        ];

        var plan = _selector.Select(relations, Snapshot([target, .. copies]));

        Assert.Equal(19, plan.RetainedFiles.Count);
        Assert.Empty(plan.QuarantineFiles);
    }

    [Fact]
    public void Select_ShouldRetainEarliestEquivalentCollectionAtExactSearchLimit()
    {
        FontRetentionFile[] files =
        [
            .. Enumerable.Range(1, 18)
                .Select(index => File(index, $"copy-{index:D2}.ttc", 100, Face((index * 2) - 1), Face(index * 2)))
        ];
        var relations = new List<FontRelationRecord>();
        for (var left = 0; left < files.Length; left++)
        {
            for (var right = left + 1; right < files.Length; right++)
            {
                relations.Add(BothDirections(files[left].Faces[0].FaceId, files[right].Faces[0].FaceId));
                relations.Add(BothDirections(files[left].Faces[1].FaceId, files[right].Faces[1].FaceId));
            }
        }

        var snapshot = Snapshot(files);
        var plan = _selector.Select(relations, snapshot);

        Assert.Equal(1, Assert.Single(plan.RetainedFiles).FileId);
        Assert.Equal(17, plan.QuarantineFiles.Count);
        Assert.Equal(1_700, plan.ReclaimableBytes);
    }

    private static DirectoryPolicySnapshot Snapshot(params FontRetentionFile[] files) => new(files);

    private static FontRetentionFile File(
        long fileId,
        string path,
        long size,
        FontRetentionFace face,
        FontDirectoryPolicy policy = FontDirectoryPolicy.None)
        => File(fileId, path, size, [face], policy);

    private static FontRetentionFile File(
        long fileId,
        string path,
        long size,
        FontRetentionFace first,
        FontRetentionFace second)
        => File(fileId, path, size, [first, second], FontDirectoryPolicy.None);

    private static FontRetentionFile File(
        long fileId,
        string path,
        long size,
        IReadOnlyList<FontRetentionFace> faces,
        FontDirectoryPolicy policy)
    {
        return new FontRetentionFile
        {
            FileId = fileId,
            Path = path,
            NormalizedPath = path.ToUpperInvariant(),
            Size = size,
            ModifiedUtc = DateTimeOffset.UnixEpoch,
            DirectoryPolicy = policy,
            LinkKind = FontLinkKind.None,
            Health = FontFileHealth.Healthy,
            Faces = faces
        };
    }

    private static FontRetentionFace Face(
        long faceId,
        bool completeSignals = true,
        string technology = "TrueType")
    {
        HashSet<FontQualitySignal> signals = completeSignals
            ? [.. Enum.GetValues<FontQualitySignal>()]
            : [];
        return new FontRetentionFace(
            faceId,
            technology,
            true,
            new FontRetentionQualityEvidence(signals, completeSignals ? 2m : null));
    }

    private static FontRetentionFace Versioned(long faceId, decimal version)
        => Face(faceId) with { Quality = new FontRetentionQualityEvidence(Enum.GetValues<FontQualitySignal>().ToHashSet(), version) };

    private static FontRelationRecord Replaces(long retainedFaceId, long replacedFaceId)
    {
        var left = Math.Min(retainedFaceId, replacedFaceId);
        var right = Math.Max(retainedFaceId, replacedFaceId);
        var direction = retainedFaceId == left
            ? FontReplacementDirection.LeftReplacesRight
            : FontReplacementDirection.RightReplacesLeft;
        return Relation(left, right, direction);
    }

    private static FontRelationRecord BothDirections(long leftFaceId, long rightFaceId)
        => Relation(leftFaceId, rightFaceId, FontReplacementDirection.Both);

    private static FontRelationRecord Relation(long leftFaceId, long rightFaceId, FontReplacementDirection direction)
    {
        return new FontRelationRecord
        {
            LeftFaceId = Math.Min(leftFaceId, rightFaceId),
            RightFaceId = Math.Max(leftFaceId, rightFaceId),
            RelationshipKind = FontRelationshipKind.StrictFaceDuplicate,
            ReplacementDirection = direction,
            EvidenceVersion = 1,
            EvidenceJson = "{}"
        };
    }
}
