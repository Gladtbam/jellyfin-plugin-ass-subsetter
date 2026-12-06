using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontDatabaseRows;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <content>Reads one duplicate group's projection for the management API.</content>
public sealed partial class SqliteFontRepository
{
    /// <summary>Loads one group's displayed members, their files, and their pair relations.</summary>
    /// <param name="analysisBatchId">The owning report identifier.</param>
    /// <param name="groupId">The persisted group identifier.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The group detail, or null if the group does not belong to the report.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="analysisBatchId"/> is zero or negative.</exception>
    public async Task<(DuplicateGroupSummary Group, IReadOnlyList<FontFileRecord> Files, IReadOnlyList<FontRelationRecord> Relations)?> GetDuplicateGroupDetailAsync(
        long analysisBatchId, long groupId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(analysisBatchId);
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        var header = await (
            from duplicateGroup in context.Set<DuplicateGroupRow>()
            join batch in context.Set<AnalysisBatchRow>() on duplicateGroup.AnalysisBatchId equals batch.Id
            where batch.Id == analysisBatchId && duplicateGroup.Id == groupId
            select new { batch.GenerationId, duplicateGroup.RetainedFaceId, duplicateGroup.ReclaimableBytes })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return null;
        }

        var groupMembers = context.Set<GroupMemberRow>().Where(row => row.DuplicateGroupId == groupId);
        var members = await groupMembers.OrderBy(row => row.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var summary = new DuplicateGroupSummary(analysisBatchId, groupId, header.RetainedFaceId, header.ReclaimableBytes, [.. members.Select(ToGroupMember)]);
        if (members.Count == 0)
        {
            return (summary, [], []);
        }

        var relations = await context.Set<FontRelationRow>()
            .Where(row => row.AnalysisBatchId == analysisBatchId
                && groupMembers.Select(member => member.FaceId).Contains(row.LeftFaceId)
                && groupMembers.Any(member => member.FaceId == row.RightFaceId))
            .OrderBy(row => row.LeftFaceId).ThenBy(row => row.RightFaceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // Read all Faces in each member's physical file to preserve collection impact calculations.
        var fileIds = from member in groupMembers
                      join face in context.Set<FontFaceRow>() on member.FaceId equals face.Id
                      select face.FileId;
        var files = await ReadInventoryAsync(
            context,
            context.Set<FontFileRow>().Where(file => file.GenerationId == header.GenerationId && fileIds.Contains(file.Id)),
            false,
            cancellationToken).ConfigureAwait(false);
        return (summary, files, [.. relations.Select(ToRelation)]);
    }
}
