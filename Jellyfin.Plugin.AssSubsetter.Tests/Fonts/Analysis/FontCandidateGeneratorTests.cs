using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class FontCandidateGeneratorTests
{
    [Fact]
    public void Generate_ShouldNeitherPairNorCountWorkForFacesThatShareNoBucket()
    {
        FontFaceEvidence[] duplicates =
        [
            Face(30_001, "CONTROLLED-DUPLICATE", "controlled-strict"),
            Face(30_002, "CONTROLLED-DUPLICATE", "controlled-strict")
        ];
        var unrelated = Enumerable.Range(1, 5).Select(index => Face(index, "UNRELATED-" + index, "strict-" + index));

        var alone = FontCandidateGenerator.Generate(duplicates);
        var result = FontCandidateGenerator.Generate([.. unrelated, .. duplicates]);

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(30_001, pair.LeftFaceId);
        Assert.Equal(30_002, pair.RightFaceId);
        Assert.Equal(alone.BucketPairCount, result.BucketPairCount);
    }

    [Fact]
    public void Generate_ShouldDeduplicateUnorderedPairsAcrossIndependentBuckets()
    {
        var left = Face(7, "EXAMPLE", "same-strict");
        var right = Face(3, "EXAMPLE", "same-strict");

        var result = FontCandidateGenerator.Generate([left, right]);

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(3, pair.LeftFaceId);
        Assert.Equal(7, pair.RightFaceId);
        Assert.True(result.BucketPairCount > result.DeepComparisonCount);
    }

    [Fact]
    public void Generate_ShouldPreservePairsFromPartiallyOverlappingBuckets()
    {
        FontFaceEvidence[] faces =
        [
            Face(4, "FOUR", "strict-four"),
            Face(3, "THREE", "shared-strict"),
            Face(2, "SHARED", "shared-strict"),
            Face(1, "SHARED", "strict-one")
        ];

        var result = FontCandidateGenerator.Generate(faces);

        Assert.Equal([new FontCandidatePair(1, 2), new FontCandidatePair(2, 3)], result.Pairs);
        Assert.True(result.BucketPairCount > result.DeepComparisonCount);
    }

    [Fact]
    public void Generate_ShouldPreserveBucketWorkCountForIdenticalMemberships()
    {
        var template = Face(1, "EXAMPLE", "shared-strict");
        FontFaceEvidence[] faces = [template with { FaceId = 7 }, template with { FaceId = 3 }, template];

        var result = FontCandidateGenerator.Generate(faces);

        Assert.Equal([new FontCandidatePair(1, 3), new FontCandidatePair(1, 7), new FontCandidatePair(3, 7)], result.Pairs);
        // Several buckets select the same three Faces; each still counts its work.
        Assert.True(result.BucketPairCount > result.DeepComparisonCount);
        Assert.Equal(result.Pairs, FontCandidateGenerator.Generate([.. faces.Reverse()]).Pairs);
    }

    private static FontFaceEvidence Face(long faceId, string identity, string strict)
    {
        var scalar = checked((uint)(0x1000 + faceId));
        return new FontFaceEvidence
        {
            FaceId = faceId,
            FileId = faceId,
            IsClassifiable = true,
            PhysicalFileId = "file-" + faceId,
            FaceIndex = 0,
            FileHash = Bytes("file-hash-" + faceId),
            StrictFingerprint = Bytes(strict),
            SemanticFingerprints = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>
            {
                [FontSemanticGroup.Mapping] = Bytes("mapping-" + identity)
            },
            Identity = new FontIdentityEvidence(
                identity,
                identity,
                "REGULAR",
                16,
                17,
                identity + " REGULAR",
                "VENDOR:" + identity,
                identity,
                new HashSet<string> { identity, identity + " REGULAR" },
                "TEST",
                400,
                5,
                0,
                new FontVersionEvidence(null, false, [])),
            Technology = "TrueType",
            UnitsPerEm = 1000,
            UnicodeCoverage = [new UnicodeRange(scalar, scalar)],
            CharacterFingerprints = new Dictionary<uint, ReadOnlyMemory<byte>>
            {
                [scalar] = Bytes("glyph-" + identity)
            }
        };
    }

    private static ReadOnlyMemory<byte> Bytes(string value) => Encoding.UTF8.GetBytes(value);
}
