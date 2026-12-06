using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontDatabaseRows;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontReportSnapshot;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

public sealed partial class SqliteFontRepository
{
    /// <summary>How many reports keep their metadata at once; reading another releases the least recently read.</summary>
    internal const int ReportMetadataCapacity = 3;

    /// <summary>The most Face scores kept for one report; a larger report reads each page's scores again.</summary>
    internal const int MaximumCachedReportScores = 50_000;

    /// <summary>How long the metadata of a report stays in memory after its last page was read.</summary>
    internal static readonly TimeSpan ReportMetadataIdleLifetime = TimeSpan.FromMinutes(2);

    // An analysis does not change while it exists: its relations, groups and score summary are written and deleted with it,
    // and its generation's files cannot be pruned before it. Paging through a report therefore reuses what the first page
    // read, until no page has been read for the idle lifetime. Most recently read first.
    private readonly List<ReportMetadata> _reportMetadata = [];

    async Task<TResult> IFontManagementReader.ReadReportAsync<TResult>(
        long? analysisBatchId, Func<FontReportSnapshot?, Task<TResult>> readPage, CancellationToken cancellationToken)
    {
        var context = await _database.OpenContextAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = context.ConfigureAwait(false);
        var transaction = await BeginReadSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);

        var batches = analysisBatchId is long id
            ? context.Set<AnalysisBatchRow>().Where(batch => batch.Id == id)
            : PublishedCompleteAnalysisBatches(context);
        var batch = await batches.Select(row => new ReportBatch(row.Id, row.GenerationId, row.StartedUtc, row.CompletedUtc))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (batch is null)
        {
            return await readPage(null).ConfigureAwait(false);
        }

        var readTimestamp = _database.TimeProvider.GetTimestamp();
        var metadata = FindReportMetadata(batch, readTimestamp);
        if (metadata is null)
        {
            metadata = KeepReportMetadata(await ReadReportMetadataAsync(context, batch, readTimestamp, cancellationToken).ConfigureAwait(false));
        }

        var kept = metadata;
        return await readPage(new FontReportSnapshot(
            batch.Id,
            metadata.Relations,
            metadata.Groups,
            metadata.Files,
            (relationIds, scoreFaceIds, token) => ReadReportEvidenceAsync(context, kept, relationIds, scoreFaceIds, token))
        {
            MetadataKey = metadata
        }).ConfigureAwait(false);
    }

    private ReportMetadata? FindReportMetadata(ReportBatch batch, long readTimestamp)
    {
        lock (_reportMetadata)
        {
            var index = _reportMetadata.FindIndex(candidate => candidate.Batch == batch);
            if (index < 0)
            {
                return null;
            }

            var metadata = _reportMetadata[index];
            _reportMetadata.RemoveAt(index);
            _reportMetadata.Insert(0, metadata);
            metadata.MarkRead(readTimestamp);
            return metadata;
        }
    }

    // Keeps newly read metadata, unless a concurrent read of the same report kept its own first.
    private ReportMetadata KeepReportMetadata(ReportMetadata metadata)
    {
        lock (_reportMetadata)
        {
            if (_reportMetadata.Find(candidate => candidate.Batch == metadata.Batch) is { } existing)
            {
                existing.MarkRead(metadata.LastRead);
                return existing;
            }

            _reportMetadata.Insert(0, metadata);
            if (_reportMetadata.Count > ReportMetadataCapacity)
            {
                _reportMetadata.RemoveAt(_reportMetadata.Count - 1);
            }
        }

        _ = ReleaseWhenIdleAsync(metadata);
        return metadata;
    }

    private static async Task<ReportMetadata> ReadReportMetadataAsync(
        FontDbContext context, ReportBatch batch, long readTimestamp, CancellationToken cancellationToken)
    {
        var relations = context.Set<FontRelationRow>().Where(row => row.AnalysisBatchId == batch.Id);
        var relationMetadata = await relations.OrderBy(row => row.LeftFaceId).ThenBy(row => row.RightFaceId)
            .Select(row => new FontReportRelation(
                row.Id, row.LeftFaceId, row.RightFaceId, (FontRelationshipKind)row.RelationshipKind, (FontReplacementDirection)row.ReplacementDirection))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var groups = context.Set<DuplicateGroupRow>().Where(row => row.AnalysisBatchId == batch.Id);
        var groupMetadata = await groups.OrderBy(row => row.Id).Select(row => new { row.Id, row.ReclaimableBytes })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var members = context.Set<GroupMemberRow>().Where(row => groups.Select(group => group.Id).Contains(row.DuplicateGroupId));
        var memberMetadata = await members.OrderBy(row => row.Id)
            .Select(row => new
            {
                row.DuplicateGroupId,
                Member = new FontReportMember(row.FaceId, row.FileId, (DuplicateGroupMemberDecision)row.Decision, row.Reason)
            }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var membersByGroup = memberMetadata.ToLookup(row => row.DuplicateGroupId, row => row.Member);

        var faces = context.Set<FontFaceRow>();
        var relatedFaceIds = relations.Select(row => row.LeftFaceId).Union(relations.Select(row => row.RightFaceId));
        var relatedFileIds = faces.Where(face => relatedFaceIds.Contains(face.Id)).Select(face => face.FileId)
            .Union(members.Select(member => member.FileId));
        var files = context.Set<FontFileRow>().Where(file => file.GenerationId == batch.GenerationId
            && (file.Health == (int)FontFileHealth.Unclassifiable || relatedFileIds.Contains(file.Id)));
        var inventory = await ReadReportFilesAsync(files, faces, cancellationToken).ConfigureAwait(false);
        return new ReportMetadata(
            batch,
            relationMetadata,
            [.. groupMetadata.Select(group => new FontReportGroup(group.Id, group.ReclaimableBytes, [.. membersByGroup[group.Id]]))],
            inventory,
            readTimestamp);
    }

    // Lets the metadata go once it has gone unread for the idle lifetime, if it is still kept at all.
    private async Task ReleaseWhenIdleAsync(ReportMetadata metadata)
    {
        var clock = _database.TimeProvider;
        TimeSpan idle;
        while ((idle = clock.GetElapsedTime(metadata.LastRead)) < ReportMetadataIdleLifetime)
        {
            await Task.Delay(ReportMetadataIdleLifetime - idle, clock).ConfigureAwait(false);
        }

        lock (_reportMetadata)
        {
            _reportMetadata.Remove(metadata);
        }
    }

    private static async Task<FontReportFile[]> ReadReportFilesAsync(
        IQueryable<FontFileRow> files, IQueryable<FontFaceRow> faces, CancellationToken cancellationToken)
    {
        // Include every sibling Face for whole-file replacement checks, even if it has no relation or group membership.
        var query = from file in files
                    join face in faces on file.Id equals face.FileId into fileFaces
                    from face in fileFaces.DefaultIfEmpty()
                    orderby file.NormalizedPath, face.FaceIndex
                    select new
                    {
                        file.Id,
                        file.Path,
                        file.Health,
                        Error = file.Health == (int)FontFileHealth.Unclassifiable ? file.Error : null,
                        FaceId = (long?)face.Id,
                        face.Technology
                    };
        var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return
        [
            .. rows.GroupBy(row => (row.Id, row.Path, row.Health, row.Error)).Select(file => new FontReportFile(
                file.Key.Id,
                file.Key.Path,
                (FontFileHealth)file.Key.Health,
                file.Key.Error,
                [.. file.Where(row => row.FaceId.HasValue).Select(row => new FontReportFace(row.FaceId!.Value, row.Technology))]))
        ];
    }

    private static async Task<FontReportEvidence> ReadReportEvidenceAsync(
        FontDbContext context, ReportMetadata report, long[] relationIds, long[] scoreFaceIds, CancellationToken cancellationToken)
    {
        var batchId = report.Batch.Id;
        var generationId = report.Batch.GenerationId;
        FontRelationRecord[] relations = [];
        FontFaceRecord[] faces = [];
        if (relationIds.Length > 0)
        {
            var relationRows = await context.Set<FontRelationRow>()
                .Where(row => row.AnalysisBatchId == batchId && relationIds.Contains(row.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            relations = [.. relationRows.Select(ToRelation)];
            long[] pairFaceIds = [.. relations.Select(row => row.LeftFaceId).Concat(relations.Select(row => row.RightFaceId)).Distinct()];
            var faceQuery = from face in context.Set<FontFaceRow>()
                            join file in context.Set<FontFileRow>() on face.FileId equals file.Id
                            where pairFaceIds.Contains(face.Id) && file.GenerationId == generationId
                            select face;
            var faceRows = await faceQuery.ToListAsync(cancellationToken).ConfigureAwait(false);
            var metadata = await LoadFaceMetadataAsync(context, faceQuery.Select(face => face.Id), false, cancellationToken).ConfigureAwait(false);
            faces =
            [
                .. faceRows.Select(face => new FontFaceRecord
                {
                    Id = face.Id, FaceIndex = face.FaceIndex, StrictFingerprint = face.StrictFingerprint,
                    FamilyName = face.FamilyName, StyleName = face.StyleName, Weight = face.Weight, Width = face.Width,
                    Slant = face.Slant, IsItalic = face.IsItalic, IsFixedPitch = face.IsFixedPitch, Technology = face.Technology,
                    UnitsPerEm = face.UnitsPerEm, Version = face.Version, RetentionScore = face.RetentionScore,
                    IsRuntimePreferred = face.IsRuntimePreferred,
                    Names = [.. metadata.Names[face.Id].Select(name => name.Name)],
                    NameRecords = metadata.Evidence.GetValueOrDefault(face.Id) ?? []
                })
            ];
        }

        var scores = scoreFaceIds.Length == 0
            ? []
            : await ReadCachedReportScoresAsync(context, report, scoreFaceIds, cancellationToken).ConfigureAwait(false);
        return new FontReportEvidence(relations, faces, scores);
    }

    // Parses the report's score summary once and keeps it with the report's metadata, so later pages, filters and
    // refreshes of the same report do not make SQLite walk the whole summary document again.
    private static async Task<FontFaceAnalysisRecord[]> ReadCachedReportScoresAsync(
        FontDbContext context, ReportMetadata metadata, long[] faceIds, CancellationToken cancellationToken)
    {
        var scores = await metadata.GetScoresAsync(
            async token =>
            {
                var rows = await context.Database.SqlQuery<string>($"""
                    SELECT score.value AS Value
                    FROM analysis_batch AS batch
                    CROSS JOIN json_each(batch.summary_json, '$.faceScores') AS score
                    WHERE batch.id = {metadata.Batch.Id} AND score.type = 'object'
                    LIMIT {MaximumCachedReportScores + 1}
                    """).ToListAsync(token).ConfigureAwait(false);
                if (rows.Count > MaximumCachedReportScores)
                {
                    return null;
                }

                var parsed = new Dictionary<long, FontFaceAnalysisRecord>(rows.Count);
                foreach (var row in rows)
                {
                    var score = JsonSerializer.Deserialize<FontFaceAnalysisRecord>(row, JsonSerializerOptions.Web)!;
                    parsed[score.FaceId] = score;
                }

                return parsed;
            },
            cancellationToken).ConfigureAwait(false);
        return scores is null
            ? await ReadReportScoresAsync(context, metadata.Batch.Id, faceIds, cancellationToken).ConfigureAwait(false)
            : [.. faceIds.Distinct().Where(scores.ContainsKey).Select(faceId => scores[faceId])];
    }

    private static async Task<FontFaceAnalysisRecord[]> ReadReportScoresAsync(
        FontDbContext context, long batchId, long[] faceIds, CancellationToken cancellationToken)
    {
        // Match the case-insensitive score properties and numeric strings accepted by the persisted summary reader.
        // Keep the summary document in SQLite and return only the requested score objects.
        var faceIdsJson = JsonSerializer.Serialize(faceIds);
        var rows = await context.Database.SqlQuery<string>($"""
            SELECT score.value AS Value
            FROM analysis_batch AS batch
            CROSS JOIN json_each(batch.summary_json, '$.faceScores') AS score
            WHERE batch.id = {batchId} AND CAST((
                SELECT property.atom
                FROM json_each(score.value) AS property
                WHERE lower(property.key) = 'faceid'
                ORDER BY property.id DESC
                LIMIT 1
            ) AS INTEGER) IN (SELECT value FROM json_each({faceIdsJson}))
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(row => JsonSerializer.Deserialize<FontFaceAnalysisRecord>(row, JsonSerializerOptions.Web)!)];
    }

    // The timestamps tell a batch apart from one that reuses its identifiers in a catalog recreated after corruption.
    private sealed record ReportBatch(long Id, long GenerationId, string StartedUtc, string? CompletedUtc);

    private sealed class ReportMetadata(
        ReportBatch batch,
        IReadOnlyList<FontReportRelation> relations,
        IReadOnlyList<FontReportGroup> groups,
        IReadOnlyList<FontReportFile> files,
        long readTimestamp)
    {
        private readonly Lock _scoreLock = new();
        private long _lastRead = readTimestamp;
        private Task<Dictionary<long, FontFaceAnalysisRecord>?>? _scores;

        public ReportBatch Batch { get; } = batch;

        public IReadOnlyList<FontReportRelation> Relations { get; } = relations;

        public IReadOnlyList<FontReportGroup> Groups { get; } = groups;

        public IReadOnlyList<FontReportFile> Files { get; } = files;

        public long LastRead => Volatile.Read(ref _lastRead);

        public void MarkRead(long timestamp) => Volatile.Write(ref _lastRead, timestamp);

        // Reads the scores once and shares the read; null when the report has too many to keep. A read that was canceled
        // or failed is started again by the next reader, so one canceled page cannot break the report for others.
        public async Task<Dictionary<long, FontFaceAnalysisRecord>?> GetScoresAsync(
            Func<CancellationToken, Task<Dictionary<long, FontFaceAnalysisRecord>?>> read, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task<Dictionary<long, FontFaceAnalysisRecord>?> scores;
                var own = false;
                lock (_scoreLock)
                {
                    if (_scores is null || _scores.IsCanceled || _scores.IsFaulted)
                    {
                        _scores = read(cancellationToken);
                        own = true;
                    }

                    scores = _scores;
                }

                try
                {
                    // A reader waits for its own read to end, since that read uses the reader's database context.
                    return own
                        ? await scores.ConfigureAwait(false)
                        : await scores.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!own && !cancellationToken.IsCancellationRequested)
                {
                    // The reader that started the shared read was canceled; read again.
                }
            }
        }
    }
}
