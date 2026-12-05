using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontReportSnapshot;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Projects persisted whole-file plans into report cards without hiding unrelated pair findings.</summary>
internal static class FontReportReplacementProjector
{
    internal static (IReadOnlyList<FontReportItemDto> Rows, IReadOnlySet<FontReportRelation> CoveredRelations) Project(FontReportSnapshot batch)
    {
        Dictionary<long, FontReportFile> files = batch.Files.ToDictionary(file => file.Id);
        var plans = new Dictionary<long, (FontReportGroup Group, FontReportFileDto[] Files)>();
        foreach (FontReportGroup group in batch.Groups)
        {
            if (group.Members.Any(member => !files.ContainsKey(member.FileId)))
            {
                continue;
            }

            FontReportFileDto[] summaries =
            [
                .. group.Members.GroupBy(member => member.FileId)
                    .Select(members =>
                    {
                        FontReportFile file = files[members.Key];
                        HashSet<long> candidates =
                        [
                            .. members
                                .Where(member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate)
                                .Select(member => member.FaceId)
                        ];
                        bool wholeFile = file.Faces.Count > 0 && file.Faces.All(face => candidates.Contains(face.Id));
                        return new FontReportFileDto(
                            file.Id,
                            file.Path,
                            file.Faces.Count,
                            wholeFile ? DuplicateGroupMemberDecision.QuarantineCandidate : DuplicateGroupMemberDecision.Retained,
                            [.. members.Select(member => member.Reason).Where(reason => !string.IsNullOrWhiteSpace(reason)).Distinct().Select(RetentionReason.FromText)]);
                    })
                    .OrderBy(file => file.Decision).ThenBy(file => file.FileId)
            ];
            if (summaries.Any(file => file.Decision == DuplicateGroupMemberDecision.QuarantineCandidate)
                && summaries.Any(file => file.Decision == DuplicateGroupMemberDecision.Retained))
            {
                plans.Add(group.Id, (group, summaries));
            }
        }

        ILookup<long, long> groupsByFace = plans.Values
            .SelectMany(plan => plan.Group.Members.Select(member => (member.FaceId, GroupId: plan.Group.Id)))
            .ToLookup(item => item.FaceId, item => item.GroupId);
        var relationsByGroup = plans.Keys.ToDictionary(id => id, _ => new List<FontReportRelation>());
        var covered = new HashSet<FontReportRelation>();
        foreach (FontReportRelation relation in batch.Relations)
        {
            if (relation.ReplacementDirection == FontReplacementDirection.None || !IsReplacement(relation.RelationshipKind))
            {
                continue;
            }

            foreach (long groupId in groupsByFace[relation.LeftFaceId].Intersect(groupsByFace[relation.RightFaceId]))
            {
                relationsByGroup[groupId].Add(relation);
                covered.Add(relation);
            }
        }

        var rows = new List<FontReportItemDto>(plans.Count);
        foreach (var plan in plans.Values)
        {
            FontRelationshipKind[] kinds =
            [
                .. relationsByGroup[plan.Group.Id]
                    .Select(relation => relation.RelationshipKind).Distinct().Order()
            ];
            FontReportFile[] related = [.. plan.Files.Select(file => files[file.FileId])];
            rows.Add(new FontReportItemDto(
                batch.BatchId,
                null,
                kinds.Length > 0 ? kinds[0] : null,
                false,
                FontReportAction.QuarantineCandidate,
                [.. plan.Files.Select(file => file.FileId)],
                [.. related.SelectMany(file => file.Faces).Select(face => face.Id).Order()],
                [.. plan.Files.Select(file => file.Path)],
                [.. related.Select(file => Path.GetDirectoryName(file.Path) ?? string.Empty).Distinct(FontPathComparison.Comparer)],
                [.. related.SelectMany(file => file.Faces).Select(face => face.Technology).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()],
                null,
                null,
                [],
                [])
            {
                Replacement = new FontReportReplacementDto(plan.Group.Id, plan.Group.ReclaimableBytes, kinds, plan.Files)
            });
        }

        return (rows, covered);
    }

    private static bool IsReplacement(FontRelationshipKind kind) => kind is
        FontRelationshipKind.IdenticalFileHash or FontRelationshipKind.StrictFaceDuplicate or
        FontRelationshipKind.RenderingAndLayoutEquivalent or FontRelationshipKind.MetadataOnlyDifference or
        FontRelationshipKind.CoverageSuperset;
}
