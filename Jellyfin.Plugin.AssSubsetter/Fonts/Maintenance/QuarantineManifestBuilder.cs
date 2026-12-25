using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Plans a quarantine batch from the analysis that authorizes it.</summary>
internal static class QuarantineManifestBuilder
{
    internal static QuarantineManifest Build(
        string batchDirectory,
        MaintenanceBatch batch,
        AnalysisBatch analysis,
        OperationRequest request,
        IReadOnlyList<long> selectedFileIds,
        Dictionary<long, FontFileRecord> files)
    {
        Dictionary<(long Left, long Right), FontRelationRecord> relations = analysis.Relations
            .ToDictionary(relation => (relation.LeftFaceId, relation.RightFaceId));
        QuarantineManifestItem[] items =
        [
            .. selectedFileIds.Distinct().Order().Select(fileId =>
            {
                if (!files.TryGetValue(fileId, out var file))
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} is not in the published inventory.");
                }

                if (file.DirectoryPolicy.HasFlag(FontDirectoryPolicy.Protected)
                    || file.LinkKind != FontLinkKind.None
                    || file.Health != FontFileHealth.Healthy)
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} is protected or unsafe.");
                }

                DuplicateGroupRecord[] groups =
                [
                    .. analysis.Groups
                        .Where(group => group.Members.Any(member => member.FileId == fileId
                            && member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate))
                ];
                if (groups.Length == 0)
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} is not a verified quarantine candidate.");
                }

                FontFileRecord[] retainedFiles =
                [
                    .. groups
                        .SelectMany(group => group.Members)
                        .Where(member => member.Decision == DuplicateGroupMemberDecision.Retained)
                        .Select(member => files[member.FileId])
                        .DistinctBy(replacement => replacement.Id)
                ];
                QuarantineFaceReplacementProof[] faceProofs = [.. file.Faces.Select(face => CreateFaceReplacementProof(face, retainedFiles, relations))];
                QuarantineReplacementEvidence[] replacements =
                [
                    .. faceProofs
                        .Select(proof => files[proof.ReplacementFileId])
                        .DistinctBy(replacement => replacement.Id)
                        .Select(replacement => new QuarantineReplacementEvidence(
                            replacement.Id,
                            replacement.Path,
                            replacement.Size,
                            replacement.Sha256))
                ];
                if (replacements.Length == 0)
                {
                    throw new InvalidOperationException($"Selected physical Font File {fileId} has no retained replacement.");
                }

                var itemDirectory = Path.Join(batchDirectory, "items");
                var stem = fileId.ToString("D20", CultureInfo.InvariantCulture);
                return new QuarantineManifestItem
                {
                    FileId = fileId,
                    SourcePath = file.Path,
                    SourcePhysicalIdentity = file.PhysicalIdentity,
                    StagingPath = Path.Join(itemDirectory, stem + ".stage"),
                    QuarantinePath = Path.Join(itemDirectory, stem + ".font"),
                    Size = file.Size,
                    ModifiedUtc = file.ModifiedUtc,
                    Sha256 = file.Sha256,
                    Replacements = replacements,
                    FaceReplacementProofs = faceProofs,
                    Status = QuarantineItemStatus.Pending
                };
            })
        ];
        return new QuarantineManifest
        {
            Version = 2,
            EvidenceVersion = analysis.EvidenceVersion,
            BatchId = batch.Id,
            OperationRequestId = batch.OperationRequestId,
            OperationIdempotencyKey = request.IdempotencyKey,
            OperationRequestJson = request.RequestJson,
            AnalysisBatchId = analysis.Id,
            CreatedUtc = batch.StartedUtc,
            Items = items
        };
    }

    private static QuarantineFaceReplacementProof CreateFaceReplacementProof(
        FontFaceRecord target,
        IReadOnlyList<FontFileRecord> retainedFiles,
        Dictionary<(long Left, long Right), FontRelationRecord> relations)
    {
        foreach (var retainedFile in retainedFiles)
        {
            foreach (var replacement in retainedFile.Faces)
            {
                if (!string.Equals(replacement.Technology, target.Technology, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!relations.TryGetValue((Math.Min(replacement.Id, target.Id), Math.Max(replacement.Id, target.Id)), out var relation)
                    || !FontReplacementRules.IsAutomatic(relation.RelationshipKind, relation.ReplacementDirection)
                    || !FontReplacementRules.Replaces(relation.ReplacementDirection, replacement.Id, target.Id))
                {
                    continue;
                }

                return new QuarantineFaceReplacementProof(
                    target.Id,
                    replacement.Id,
                    retainedFile.Id,
                    relation.RelationshipKind,
                    relation.ReplacementDirection,
                    target.Technology);
            }
        }

        throw new InvalidOperationException($"Face {target.Id} has no persisted direct retained replacement.");
    }
}
