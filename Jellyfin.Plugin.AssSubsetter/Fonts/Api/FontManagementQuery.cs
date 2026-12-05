using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontReportSnapshot;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Builds safe administrator read models exclusively from persisted font repository data.</summary>
public sealed class FontManagementQuery
{
    private static readonly string[] _technologies = ["TrueType", "OpenType", "OpenType CFF", "OpenType CFF2"];
    private readonly IFontManagementReader _repository;
    private readonly Func<FontDirectoryPolicyResolver>? _policy;

    // Report rows depend only on a report's metadata, so they are built once for each metadata the repository keeps and
    // released with it; a page then only filters and slices them.
    private readonly ConditionalWeakTable<object, ReportRows> _reportRows = new();

    /// <summary>Initializes a new instance of the <see cref="FontManagementQuery"/> class.</summary>
    /// <param name="repository">The durable font repository used by all API reads.</param>
    /// <param name="policy">Current configured analysis inputs.</param>
    public FontManagementQuery(IFontManagementReader repository, Func<FontDirectoryPolicyResolver>? policy = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _policy = policy;
    }

    private enum UnclassifiableFilter
    {
        All,
        Only,
        Exclude
    }

    /// <summary>Loads the persisted inventory and latest completed analysis overview.</summary>
    /// <param name="cancellationToken">A token that cancels the repository reads.</param>
    /// <returns>The administrator overview.</returns>
    public async Task<FontOverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var counts = await _repository.GetPublishedInventoryCountsAsync(cancellationToken).ConfigureAwait(false);
        var latest = await _repository.GetLatestCompleteAnalysisSummaryAsync(cancellationToken).ConfigureAwait(false);
        var health = await _repository.GetDatabaseHealthAsync(cancellationToken).ConfigureAwait(false);
        var samples = await _repository.LoadRecentPerformanceSamplesAsync(50, cancellationToken).ConfigureAwait(false);
        var latestState = latest is { } report
            ? await GetAnalysisStateAsync(ToDto(report.Summary), report.Summary.EvidenceVersion, cancellationToken).ConfigureAwait(false)
            : null;
        var currentAnalysis = latestState?.IsCurrent == true ? latest : null;
        return new FontOverviewDto(
            health.PublishedGenerationId,
            counts.FileCount,
            counts.FaceCount,
            latestState,
            currentAnalysis?.EligibleQuarantineCount ?? 0,
            currentAnalysis?.Summary.ReclaimableBytes ?? 0,
            ToDto(health),
            [.. samples.Select(ToDto)])
        {
            LastScan = ReadScanResult(await _repository.GetLatestCompletedAnalysisOperationAsync(cancellationToken).ConfigureAwait(false))
        };
    }

    /// <summary>Loads safe pageable immutable analysis reports.</summary>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>The bounded analysis-report page.</returns>
    public async Task<PagedResult<AnalysisBatchDto>> GetAnalysisBatchesAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        (var normalizedPage, var normalizedSize) = NormalizePage(page, pageSize);
        var offset = checked(((long)normalizedPage - 1) * normalizedSize);
        var result = await _repository.LoadAnalysisSummaryPageAsync(offset, normalizedSize, cancellationToken).ConfigureAwait(false);
        if (result.Items.Count == 0)
        {
            return new PagedResult<AnalysisBatchDto>([], normalizedPage, normalizedSize, result.TotalCount);
        }

        var published = await _repository.GetPublishedAnalysisStateAsync(_policy is not null, cancellationToken).ConfigureAwait(false);
        var configured = CaptureConfiguredAnalysisInput();
        AnalysisBatchDto[] items = [.. result.Items.Select(batch => ToAnalysisState(ToDto(batch), batch.EvidenceVersion, published, configured))];
        return new PagedResult<AnalysisBatchDto>(items, normalizedPage, normalizedSize, result.TotalCount);
    }

    /// <summary>Loads safe pageable direct duplicate groups from one persisted analysis report.</summary>
    /// <param name="query">The validated pageable group query.</param>
    /// <param name="cancellationToken">A token that cancels repository reads.</param>
    /// <returns>The bounded group page.</returns>
    /// <exception cref="ArgumentException">Thrown when a supplied filter or sort is not allowlisted.</exception>
    public async Task<PagedResult<FontGroupDto>> GetGroupsAsync(FontGroupQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        (var page, var pageSize) = NormalizePage(query.Page, query.PageSize);
        var decision = ParseDecision(query.Decision);
        var sort = NormalizeSort(query.Sort);
        var offset = ((long)page - 1) * pageSize;
        var result = await _repository.LoadDuplicateGroupPageAsync(
            query.AnalysisBatchId, offset, pageSize, decision, sort == "reclaimableBytes", cancellationToken).ConfigureAwait(false);
        return new PagedResult<FontGroupDto>([.. result.Items.Select(ToDto)], page, pageSize, result.TotalCount);
    }

    /// <summary>Loads pageable relationship and unclassifiable-state rows with safe allowlisted filters.</summary>
    /// <param name="query">The validated pageable report query.</param>
    /// <param name="cancellationToken">A token that cancels repository reads.</param>
    /// <returns>The bounded filtered report page.</returns>
    /// <exception cref="ArgumentException">Thrown when a supplied filter is not allowlisted.</exception>
    public async Task<PagedResult<FontReportItemDto>> GetReportsAsync(FontReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        (var page, var pageSize) = NormalizePage(query.Page, query.PageSize);
        if (query.AnalysisBatchId is <= 0)
        {
            throw new ArgumentException("The analysis batch filter must be a positive identifier.", nameof(query));
        }

        var filters = new ReportFilters(
            ParseNamedEnum<FontRelationshipKind>(query.Relationship, "relationship"),
            ParseUnclassifiable(query.Unclassifiable),
            ParseNamedEnum<FontReportAction>(query.Action, "action"),
            NormalizeDirectory(query.Directory),
            NormalizeTechnology(query.Technology));
        return await _repository.ReadReportAsync(
            query.AnalysisBatchId,
            batch => ReadReportPageAsync(batch, filters, page, pageSize, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PagedResult<FontReportItemDto>> ReadReportPageAsync(
        FontReportSnapshot? batch, ReportFilters filters, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (batch is null)
        {
            return new PagedResult<FontReportItemDto>([], page, pageSize, 0);
        }

        var report = batch.MetadataKey is { } key ? _reportRows.GetValue(key, _ => BuildReportRows(batch)) : BuildReportRows(batch);
        var faces = report.Faces;
        var membersByFace = report.MembersByFace;
        IEnumerable<ReportRow> filtered = report.Rows;
        if (filters.Relationship is { } relationship)
        {
            filtered = filtered.Where(row => row.Item.RelationshipKind == relationship || row.Item.Replacement?.RelationshipKinds.Contains(relationship) == true);
        }

        filtered = filters.Unclassifiable switch
        {
            UnclassifiableFilter.Only => filtered.Where(row => row.Item.IsUnclassifiable),
            UnclassifiableFilter.Exclude => filtered.Where(row => !row.Item.IsUnclassifiable),
            _ => filtered
        };
        if (filters.Directory is { } directory)
        {
            filtered = filtered.Where(row => row.Item.Directories.Any(candidate => FontPathComparison.Comparer.Equals(NormalizeDirectory(candidate), directory)));
        }

        if (filters.Technology is { } technology)
        {
            filtered = filtered.Where(row => row.Item.Technologies.Contains(technology, StringComparer.Ordinal));
        }

        if (filters.Action is { } action)
        {
            filtered = filtered.Where(row => row.Item.Action == action);
        }

        // The rows are already in report order, and filtering keeps it.
        var selected = Page(filtered as IReadOnlyList<ReportRow> ?? [.. filtered], page, pageSize);
        long[] relationIds = [.. selected.Items.Where(row => row.Relation.HasValue).Select(row => row.Relation!.Value.Id).Distinct()];
        long[] scoreFaceIds = [.. selected.Items.Where(row => row.Item.Replacement is null).SelectMany(row => row.Item.FaceIds).Distinct()];
        if (relationIds.Length == 0 && scoreFaceIds.Length == 0)
        {
            return new PagedResult<FontReportItemDto>([.. selected.Items.Select(row => row.Item)], page, pageSize, selected.TotalCount);
        }

        var pageEvidence = await batch.LoadEvidenceAsync(relationIds, scoreFaceIds, cancellationToken).ConfigureAwait(false);
        var pairFaces = new Dictionary<long, PairFace>(pageEvidence.Faces.Count);
        foreach (var face in pageEvidence.Faces)
        {
            if (faces.TryGetValue(face.Id, out var inventory))
            {
                pairFaces.Add(face.Id, new PairFace(inventory.File.Id, inventory.File.Path, inventory.File.Faces.Count, face));
            }
        }

        var relationsByPair = pageEvidence.Relations.ToDictionary(relation => (relation.Id, relation.LeftFaceId, relation.RightFaceId));
        var scoresByFace = pageEvidence.Scores.ToDictionary(score => score.FaceId);
        return new PagedResult<FontReportItemDto>(
            [.. selected.Items.Select(row => ReadReportEvidence(row, pairFaces, relationsByPair, scoresByFace, membersByFace))],
            page,
            pageSize,
            selected.TotalCount);
    }

    private static ReportRows BuildReportRows(FontReportSnapshot batch)
    {
        var faces = batch.Files
            .SelectMany(file => file.Faces.Select(face => (face.Id, Value: (File: file, Face: face))))
            .ToDictionary(pair => pair.Id, pair => pair.Value);
        var membersByFace = batch.Groups
            .SelectMany(group => group.Members)
            .ToLookup(member => member.FaceId);
        var rows = new List<ReportRow>(batch.Relations.Count + batch.Files.Count);
        var replacementReports = FontReportReplacementProjector.Project(batch);
        rows.AddRange(replacementReports.Rows.Select(item => new ReportRow(item)));
        foreach (var relation in batch.Relations.Where(relation => !replacementReports.CoveredRelations.Contains(relation)))
        {
            var evidence = new List<(FontReportFile File, FontReportFace Face)>(2);
            if (faces.TryGetValue(relation.LeftFaceId, out var left))
            {
                evidence.Add(left);
            }

            if (faces.TryGetValue(relation.RightFaceId, out var right))
            {
                evidence.Add(right);
            }

            var item = new FontReportItemDto(
                batch.BatchId,
                relation.Id,
                relation.RelationshipKind,
                relation.RelationshipKind == FontRelationshipKind.Unclassifiable,
                GetAction(relation.RelationshipKind, membersByFace[relation.LeftFaceId].Concat(membersByFace[relation.RightFaceId])),
                [.. evidence.Select(item => item.File.Id).Distinct().Order()],
                [.. evidence.Select(item => item.Face.Id).Distinct().Order()],
                [.. evidence.Select(item => item.File.Path).Distinct(FontPathComparison.Comparer).Order(FontPathComparison.Comparer)],
                [.. evidence.Select(item => Path.GetDirectoryName(item.File.Path) ?? string.Empty).Distinct(FontPathComparison.Comparer).Order(FontPathComparison.Comparer)],
                [.. evidence.Select(item => item.Face.Technology).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                null,
                null,
                [],
                []);
            rows.Add(new ReportRow(item, relation));
        }

        foreach (var file in batch.Files.Where(file => file.Health == FontFileHealth.Unclassifiable))
        {
            var item = new FontReportItemDto(
                batch.BatchId,
                null,
                null,
                true,
                FontReportAction.Retain,
                [file.Id],
                [.. file.Faces.Select(face => face.Id).Order()],
                [file.Path],
                [Path.GetDirectoryName(file.Path) ?? string.Empty],
                [.. file.Faces.Select(face => face.Technology).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                file.Error,
                null,
                [],
                []);
            rows.Add(new ReportRow(item, UnclassifiableFile: file));
        }

        ReportRow[] ordered =
        [
            .. rows
                .OrderBy(row => row.Item.IsUnclassifiable)
                .ThenBy(row => row.Item.Replacement is null)
                .ThenByDescending(row => row.Item.Replacement?.ReclaimableBytes ?? 0)
                .ThenBy(row => row.Item.Replacement?.GroupId ?? row.Item.RelationId ?? long.MaxValue)
                .ThenBy(row => row.Item.FileIds.Count == 0 ? 0 : row.Item.FileIds[0])
        ];
        return new ReportRows(faces, membersByFace, ordered);
    }

    /// <summary>Loads one safe structured duplicate-group detail from persisted data.</summary>
    /// <param name="analysisBatchId">The persisted owning analysis batch identifier.</param>
    /// <param name="groupId">The persisted group identifier.</param>
    /// <param name="cancellationToken">A token that cancels repository reads.</param>
    /// <returns>The group detail, or <see langword="null"/> when either identifier is absent.</returns>
    public async Task<FontGroupDetailDto?> GetGroupDetailAsync(long analysisBatchId, long groupId, CancellationToken cancellationToken)
    {
        if (await _repository.GetDuplicateGroupDetailAsync(analysisBatchId, groupId, cancellationToken).ConfigureAwait(false) is not { } detail)
        {
            return null;
        }

        var faceFiles = detail.Files
            .SelectMany(file => file.Faces.Select(face => (face.Id, Value: new PairFace(file.Id, file.Path, file.Faces.Count, face))))
            .ToDictionary(pair => pair.Id, pair => pair.Value);
        PairEvidenceDto[] pairs = [.. detail.Relations.Select(relation => ToPairEvidence(relation, faceFiles))];
        string[] constraints =
        [
            .. pairs.SelectMany(pair => pair.EvidenceKeys)
                .Distinct(StringComparer.Ordinal)
        ];
        RetentionReason[] skipReasons =
        [
            .. detail.Group.Members
                .Where(member => member.Decision != DuplicateGroupMemberDecision.QuarantineCandidate)
                .Select(member => member.Reason)
                .Where(reason => !string.IsNullOrWhiteSpace(reason))
                .Distinct(StringComparer.Ordinal)
                .Select(RetentionReason.FromText)
        ];
        var groupDto = ToDto(detail.Group);
        FontGroupMemberDto[] members =
        [
            .. groupDto.Members
                .Select(member => faceFiles.TryGetValue(member.FaceId, out var inventory)
                    ? member with { Face = ToFaceComparison(inventory.Path, inventory.Face) }
                    : member)
        ];
        return new FontGroupDetailDto(groupDto with { Members = members }, pairs, constraints, skipReasons);
    }

    /// <summary>Loads pageable durable maintenance batches.</summary>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <param name="kinds">The optional allowlisted persisted operation kinds to include.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>The bounded maintenance-batch page.</returns>
    public async Task<PagedResult<MaintenanceBatchDto>> GetMaintenanceBatchesAsync(int page, int pageSize, IReadOnlySet<FontOperationKind>? kinds, CancellationToken cancellationToken)
    {
        (var normalizedPage, var normalizedSize) = NormalizePage(page, pageSize);
        var offset = checked(((long)normalizedPage - 1) * normalizedSize);
        var result = await _repository.LoadMaintenanceBatchSummaryPageAsync(offset, normalizedSize, kinds, cancellationToken).ConfigureAwait(false);
        return new PagedResult<MaintenanceBatchDto>([.. result.Items.Select(ToDto)], normalizedPage, normalizedSize, result.TotalCount);
    }

    /// <summary>Loads the latest active quarantine state for each source path across batches.</summary>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <param name="status">The pending, quarantined, or failed status group.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>The bounded quarantine item page.</returns>
    public async Task<PagedResult<QuarantineItemDto>> GetQuarantineItemsPageAsync(int page, int pageSize, string status, CancellationToken cancellationToken)
    {
        HashSet<QuarantineItemStatus> statuses = status?.Trim().ToLowerInvariant() switch
        {
            "pending" => [QuarantineItemStatus.Pending, QuarantineItemStatus.Staged, QuarantineItemStatus.Promoted, QuarantineItemStatus.Cancelled],
            "quarantined" => [QuarantineItemStatus.Quarantined, QuarantineItemStatus.Restoring],
            "failed" => [QuarantineItemStatus.EvidenceDrift, QuarantineItemStatus.ReplacementMissing, QuarantineItemStatus.DestinationOccupied, QuarantineItemStatus.FailedVerification, QuarantineItemStatus.FailedIo],
            _ => throw new ArgumentException("The quarantine status must be pending, quarantined, or failed.", nameof(status))
        };
        (var normalizedPage, var normalizedSize) = NormalizePage(page, pageSize);
        var offset = checked(((long)normalizedPage - 1) * normalizedSize);
        var result = await _repository.LoadQuarantineItemPageAsync(offset, normalizedSize, statuses, cancellationToken).ConfigureAwait(false);
        return new PagedResult<QuarantineItemDto>([.. result.Items.Select(ToDto)], normalizedPage, normalizedSize, result.TotalCount);
    }

    /// <summary>Loads persisted quarantine items for one durable maintenance batch.</summary>
    /// <param name="batchId">The persisted maintenance batch identifier.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>The safe item list, or <see langword="null"/> when absent.</returns>
    public async Task<IReadOnlyList<QuarantineItemDto>?> GetQuarantineItemsAsync(long batchId, CancellationToken cancellationToken)
    {
        var batch = await _repository.GetMaintenanceBatchAsync(batchId, cancellationToken).ConfigureAwait(false);
        return batch is not { Kind: FontOperationKind.Quarantine }
            ? null
            : batch.Items.Select(item => ToDto(item with { MaintenanceBatchId = batch.Id })).ToArray();
    }

    /// <summary>Loads a safe operation request status by persisted identifier.</summary>
    /// <param name="requestId">The persisted operation request identifier.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>The safe status, or <see langword="null"/> when absent.</returns>
    public async Task<OperationRequestDto?> GetOperationAsync(long requestId, CancellationToken cancellationToken)
    {
        var request = await _repository.GetOperationRequestAsync(requestId, cancellationToken).ConfigureAwait(false);
        return request is null ? null : ToDto(request);
    }

    /// <summary>Loads safe database health diagnostics.</summary>
    /// <param name="cancellationToken">A token that cancels the diagnostic query.</param>
    /// <returns>The safe health snapshot.</returns>
    public async Task<DatabaseHealthDto> GetDatabaseHealthAsync(CancellationToken cancellationToken)
    {
        var health = await _repository.GetDatabaseHealthAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(health);
    }

    /// <summary>Loads bounded persisted performance samples.</summary>
    /// <param name="maximumCount">The requested maximum sample count.</param>
    /// <param name="cancellationToken">A token that cancels the repository read.</param>
    /// <returns>The bounded samples.</returns>
    public async Task<IReadOnlyList<PerformanceSampleDto>> GetPerformanceSamplesAsync(int maximumCount, CancellationToken cancellationToken)
    {
        var samples = await _repository.LoadRecentPerformanceSamplesAsync(Math.Clamp(maximumCount, 1, FontPageLimits.MaximumPageSize), cancellationToken).ConfigureAwait(false);
        return [.. samples.Select(ToDto)];
    }

    /// <summary>Explains why a saved analysis can or cannot authorize current work.</summary>
    /// <param name="batch">Saved report.</param>
    /// <param name="cancellationToken">Cancels current input reads.</param>
    /// <returns>The report with explicit stale reasons.</returns>
    public Task<AnalysisBatchDto> GetAnalysisStateAsync(AnalysisBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return GetAnalysisStateAsync(ToDto(batch), batch.EvidenceVersion, cancellationToken);
    }

    private async Task<AnalysisBatchDto> GetAnalysisStateAsync(AnalysisBatchDto batch, int evidenceVersion, CancellationToken cancellationToken)
    {
        var published = await _repository.GetPublishedAnalysisStateAsync(_policy is not null, cancellationToken).ConfigureAwait(false);
        return ToAnalysisState(batch, evidenceVersion, published, CaptureConfiguredAnalysisInput());
    }

    private FontAnalysisInputSnapshot? CaptureConfiguredAnalysisInput()
        => _policy is null ? null : FontInventoryInputComparer.Capture([], _policy(), PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey);

    private static AnalysisBatchDto ToAnalysisState(
        AnalysisBatchDto batch,
        int evidenceVersion,
        (long? GenerationId, long? LatestAnalysisId, FontAnalysisInputSnapshot? Input) published,
        FontAnalysisInputSnapshot? configured)
    {
        var reasons = new List<string>();
        if (batch.Status != AnalysisBatchStatus.Complete)
        {
            reasons.Add(batch.Status == AnalysisBatchStatus.Stale ? "files-changed" : "analysis-incomplete");
        }

        if (batch.GenerationId != published.GenerationId)
        {
            reasons.Add("generation-superseded");
        }

        if (published.LatestAnalysisId != batch.Id)
        {
            reasons.Add("analysis-superseded");
        }

        if (configured is not null)
        {
            if (published.Input?.PolicyFingerprint != configured.PolicyFingerprint)
            {
                reasons.Add("directory-policy-changed");
            }

            if (published.Input?.EvidenceFingerprint != configured.EvidenceFingerprint || evidenceVersion != FontDuplicateAnalyzer.CurrentEvidenceVersion)
            {
                reasons.Add("evidence-version-changed");
            }
        }

        return batch with { IsCurrent = reasons.Count == 0, StaleReasons = reasons };
    }

    internal static QuarantineItemDto ToDto(QuarantineItemRecord item) => new(item.Id, item.MaintenanceBatchId, item.FileId, item.Status, item.SourcePath, item.QuarantinePath, item.QuarantinedUtc, item.ExpiresUtc, item.RestoredUtc, item.Error);

    private static FontScanOutcomeDto? ReadScanResult(OperationRequest? request)
        {
        var result = request?.ResultJson is string json
            ? JsonSerializer.Deserialize<FontScanOutcome>(json, JsonSerializerOptions.Web)
            : null;
        return result is null ? null : new FontScanOutcomeDto(result.GenerationId, result.AnalysisBatchId, result.Changed, result.ChangeReasons);
    }

    internal static OperationRequestDto ToDto(OperationRequest request) => new(request.Id, request.Kind, request.Status, request.AnalysisBatchId, request.CreatedUtc, request.ClaimedUtc, request.CompletedUtc, request.Error) { ScanResult = ReadScanResult(request) };

    internal static AnalysisBatchDto ToDto(AnalysisBatch batch) => new(batch.Id, batch.GenerationId, batch.Status, batch.StartedUtc, batch.CompletedUtc, batch.CandidateCount, batch.ComparisonCount, batch.ReclaimableBytes, batch.Groups.Count);

    private static AnalysisBatchDto ToDto(AnalysisBatchSummary batch) => new(batch.Id, batch.GenerationId, batch.Status, batch.StartedUtc, batch.CompletedUtc, batch.CandidateCount, batch.ComparisonCount, batch.ReclaimableBytes, batch.GroupCount);

    internal static MaintenanceBatchDto ToDto(MaintenanceBatch batch) => new(batch.Id, batch.OperationRequestId, batch.Kind, batch.Status, batch.StartedUtc, batch.CompletedUtc, batch.Items.Count + batch.RenameItems.Count);

    private static MaintenanceBatchDto ToDto(MaintenanceBatchSummary batch) => new(batch.Id, batch.OperationRequestId, batch.Kind, batch.Status, batch.StartedUtc, batch.CompletedUtc, batch.ItemCount);

    internal static DatabaseHealthDto ToDto(FontDatabaseHealth health) => new(health.SchemaVersion, health.JournalMode, health.Size, health.PublishedGenerationId, health.CheckedUtc, health.RecoveredCorruptDatabasePath);

    internal static PerformanceSampleDto ToDto(PerformanceSample sample) => new(sample.GenerationId, sample.Phase, sample.Duration, sample.ItemCount, sample.ReusedCount, sample.RecordedUtc);

    private static FontGroupDto ToDto(DuplicateGroupSummary group) => new(group.Id, group.AnalysisBatchId, group.RetainedFaceId, group.ReclaimableBytes, [.. group.Members.Select(member => new FontGroupMemberDto(member.FileId, member.FaceId, member.Decision, member.RetentionScore, RetentionReason.FromText(member.Reason), ReadScore(member.ScoreJson)))]);

    private static FontReportItemDto ReadReportEvidence(
        ReportRow row,
        Dictionary<long, PairFace> faces,
        Dictionary<(long Id, long LeftFaceId, long RightFaceId), FontRelationRecord> relationsByPair,
        Dictionary<long, FontFaceAnalysisRecord> scoresByFace,
        ILookup<long, FontReportMember> membersByFace)
    {
        if (row.Relation is { } relation)
        {
            long[] pairFaces = [relation.LeftFaceId, relation.RightFaceId];
            return row.Item with
            {
                PairEvidence = ToPairEvidence(relationsByPair[(relation.Id, relation.LeftFaceId, relation.RightFaceId)], faces),
                Scores = ReadScores(pairFaces.Where(faces.ContainsKey)),
                RetainedRationale =
                [
                    .. membersByFace[relation.LeftFaceId].Concat(membersByFace[relation.RightFaceId])
                        .Select(member => member.Reason)
                        .Where(reason => !string.IsNullOrWhiteSpace(reason))
                        .Distinct(StringComparer.Ordinal)
                        .Select(RetentionReason.FromText)
                ]
            };
        }

        return row.UnclassifiableFile is { } file
            ? row.Item with { Scores = ReadScores(file.Faces.Select(face => face.Id)) }
            : row.Item;

        FontReportScoreDto[] ReadScores(IEnumerable<long> faceIds)
            => [.. faceIds.Where(scoresByFace.ContainsKey).Select(faceId => ToReportScore(scoresByFace[faceId]))];
    }

    private static (int Page, int PageSize) NormalizePage(int page, int pageSize) => (Math.Max(page, 1), Math.Clamp(pageSize, 1, FontPageLimits.MaximumPageSize));

    private static PagedResult<T> Page<T>(IReadOnlyList<T> items, int page, int pageSize)
    {
        var offset = checked(((long)page - 1) * pageSize);
        T[] selected = offset >= items.Count ? [] : [.. items.Skip((int)offset).Take(pageSize)];
        return new PagedResult<T>(selected, page, pageSize, items.Count);
    }

    private static DuplicateGroupMemberDecision? ParseDecision(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value switch
        {
            "retained" => DuplicateGroupMemberDecision.Retained,
            "quarantineCandidate" => DuplicateGroupMemberDecision.QuarantineCandidate,
            _ => throw new ArgumentException("The group decision filter is not supported.", nameof(value))
        };
    }

    private static string NormalizeSort(string? value) => string.IsNullOrWhiteSpace(value) || value == "id" ? "id" : value == "reclaimableBytes" ? value : throw new ArgumentException("The group sort field is not supported.", nameof(value));

    private static T? ParseNamedEnum<T>(string? value, string filterName)
        where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var name = Enum.GetNames<T>().FirstOrDefault(candidate => string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase));
        return name is not null && Enum.TryParse(name, out T parsed)
            ? parsed
            : throw new ArgumentException($"The {filterName} filter is not supported.", nameof(value));
    }

    private static UnclassifiableFilter ParseUnclassifiable(string? value)
    {
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, "all", StringComparison.OrdinalIgnoreCase)
            ? UnclassifiableFilter.All
            : string.Equals(value, "only", StringComparison.OrdinalIgnoreCase)
                ? UnclassifiableFilter.Only
                : string.Equals(value, "exclude", StringComparison.OrdinalIgnoreCase)
                    ? UnclassifiableFilter.Exclude
                    : throw new ArgumentException("The unclassifiable-state filter is not supported.", nameof(value));
    }

    private static string? NormalizeDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 4096 && trimmed.IndexOf('\0', StringComparison.Ordinal) < 0
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed))
            : throw new ArgumentException("The directory filter is not supported.", nameof(value));
    }

    private static string? NormalizeTechnology(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return _technologies
            .FirstOrDefault(candidate => string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("The technology filter is not supported.", nameof(value));
    }

    private static FontReportAction GetAction(FontRelationshipKind relationship, IEnumerable<FontReportMember> members)
    {
        if (relationship is FontRelationshipKind.IdenticalFileHash or
            FontRelationshipKind.StrictFaceDuplicate or
            FontRelationshipKind.RenderingAndLayoutEquivalent or
            FontRelationshipKind.MetadataOnlyDifference or
            FontRelationshipKind.CoverageSuperset
            && members.Any(member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate))
        {
            return FontReportAction.QuarantineCandidate;
        }

        return relationship switch
        {
            FontRelationshipKind.CoverageVariant or
            FontRelationshipKind.SmallGlyphDifference or
            FontRelationshipKind.LayoutOnlyDifference or
            FontRelationshipKind.HintingOnlyDifference => FontReportAction.ReportOnly,
            FontRelationshipKind.VersionConflict or
            FontRelationshipKind.SameIdentityContentConflict or
            FontRelationshipKind.PostScriptNameConflict or
            FontRelationshipKind.CrossNameConflict => FontReportAction.Conflict,
            _ => FontReportAction.Retain
        };
    }

    private static PairEvidenceDto ToPairEvidence(FontRelationRecord relation, Dictionary<long, PairFace> faceFiles)
    {
        var collectionImpact = CollectionImpact(relation, faceFiles);
        string[] fallbackTypes = [relation.RelationshipKind.ToString()];
        PairEvidenceDto Build(
            string[] keys,
            uint[] differing,
            bool leftCanReplace,
            bool rightCanReplace,
            string[] differenceTypes,
            string? leftDiagnostic = null,
            string? rightDiagnostic = null)
        {
            faceFiles.TryGetValue(relation.LeftFaceId, out var left);
            faceFiles.TryGetValue(relation.RightFaceId, out var right);
            string[] sharedNames = left.Face is null || right.Face is null
                ? []
                : [
                    .. left.Face.Names.Intersect(right.Face.Names, StringComparer.OrdinalIgnoreCase)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .Take(12)
                  ];
            return new PairEvidenceDto(
                relation.LeftFaceId,
                relation.RightFaceId,
                relation.RelationshipKind,
                relation.ReplacementDirection,
                relation.EvidenceVersion,
                keys,
                differing,
                leftCanReplace,
                rightCanReplace,
                collectionImpact,
                differenceTypes.Length == 0 ? fallbackTypes : differenceTypes)
            {
                LeftFace = left.Face is null ? null : ToFaceComparison(left.Path, left.Face),
                RightFace = right.Face is null ? null : ToFaceComparison(right.Path, right.Face),
                SharedNames = sharedNames,
                LeftDiagnostic = leftDiagnostic,
                RightDiagnostic = rightDiagnostic
            };
        }

        try
        {
            using var document = JsonDocument.Parse(relation.EvidenceJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Build([], [], false, false, []);
            }

            var keys = ReadStringArray(root, "evidenceKeys");
            var differenceTypes = ReadStringArray(root, "differenceTypes");
            uint[] differing = root.TryGetProperty("differingCodePoints", out var points) && points.ValueKind == JsonValueKind.Array
                ? [.. points.EnumerateArray().Where(point => point.TryGetUInt32(out _)).Select(point => point.GetUInt32())]
                : [];
            var leftCanReplace = root.TryGetProperty("leftCanReplaceRight", out var leftValue) && leftValue.ValueKind == JsonValueKind.True;
            var rightCanReplace = root.TryGetProperty("rightCanReplaceLeft", out var rightValue) && rightValue.ValueKind == JsonValueKind.True;
            return Build(keys, differing, leftCanReplace, rightCanReplace, differenceTypes, ReadString(root, "leftDiagnostic"), ReadString(root, "rightDiagnostic"));
        }
        catch (JsonException)
        {
            return Build([], [], false, false, []);
        }
    }

    private static FontFaceComparisonDto ToFaceComparison(string path, FontFaceRecord face)
        => new(
            face.Id,
            path,
            face.FamilyName,
            face.StyleName,
            face.Weight,
            face.Width,
            face.IsItalic,
            face.NameRecords.FirstOrDefault(name => name.NameId == 6)?.Value,
            face.Version,
            Convert.ToHexString(face.StrictFingerprint.Span));

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static CollectionFaceImpactDto[] CollectionImpact(FontRelationRecord relation, Dictionary<long, PairFace> faceFiles)
    {
        long[] pairFaces = [relation.LeftFaceId, relation.RightFaceId];
        return
        [
            .. pairFaces
                .Where(faceFiles.ContainsKey)
                .Select(faceId => faceFiles[faceId])
                .Where(face => face.FileFaceCount > 1)
                .DistinctBy(face => face.FileId)
                .Select(face => new CollectionFaceImpactDto(
                    face.FileId,
                    face.FileFaceCount,
                    face.FileFaceCount - pairFaces.Distinct().Count(faceId => faceFiles.TryGetValue(faceId, out var pairFace) && pairFace.FileId == face.FileId)))
        ];
    }

    private static FontReportScoreDto ToReportScore(FontFaceAnalysisRecord score)
    {
        IReadOnlyDictionary<string, FontVerificationStatus> verification;
        try
        {
            verification = JsonSerializer.Deserialize<Dictionary<string, FontVerificationStatus>>(score.VerificationJson)
                ?? new Dictionary<string, FontVerificationStatus>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            verification = new Dictionary<string, FontVerificationStatus>(StringComparer.Ordinal);
        }

        return new FontReportScoreDto(score.FaceId, score.RetentionScore, ReadScore(score.ScoreJson), verification);
    }

    private static RetentionScoreBreakdownDto ReadScore(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return new RetentionScoreBreakdownDto(ReadInt(root, "content"), ReadInt(root, "version"), ReadInt(root, "technical"), ReadInt(root, "names"), ReadInt(root, "modified"));
        }
        catch (JsonException)
        {
            return new RetentionScoreBreakdownDto(0, 0, 0, 0, 0);
        }
    }

    private static string[] ReadStringArray(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(element => element.ValueKind == JsonValueKind.String).Select(element => element.GetString()!)] : [];

    private static int ReadInt(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : 0;

    private readonly record struct ReportFilters(FontRelationshipKind? Relationship, UnclassifiableFilter Unclassifiable, FontReportAction? Action, string? Directory, string? Technology);

    private readonly record struct ReportRow(FontReportItemDto Item, FontReportRelation? Relation = null, FontReportFile? UnclassifiableFile = null);

    private readonly record struct PairFace(long FileId, string Path, int FileFaceCount, FontFaceRecord Face);

    private sealed record ReportRows(
        Dictionary<long, (FontReportFile File, FontReportFace Face)> Faces,
        ILookup<long, FontReportMember> MembersByFace,
        ReportRow[] Rows);
}
