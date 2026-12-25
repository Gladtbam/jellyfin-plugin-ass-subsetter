using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

internal sealed class InMemoryFontRepository : IFontRepository
{
    private readonly Lock _sync = new();
    private readonly Dictionary<long, Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot> _inputs = [];
    private readonly Dictionary<long, IReadOnlyList<FontFileRecord>> _generations = [];
    private readonly HashSet<long> _buildingGenerations = [];
    private readonly Dictionary<long, DateTimeOffset> _generationCreatedUtc = [];
    private readonly List<AnalysisBatch> _analysisBatches = [];
    private readonly List<OperationRequest> _operationRequests = [];
    private readonly List<MaintenanceBatch> _maintenanceBatches = [];
    private readonly List<PerformanceSample> _performanceSamples = [];
    private readonly Dictionary<(string PhysicalIdentity, long Size, DateTimeOffset ModifiedUtc, string Sha256), (string EvidenceKey, string Payload)> _deepEvidence = [];
    private long _nextGenerationId;
    private long _nextAnalysisBatchId;
    private long _nextOperationRequestId;
    private long _nextMaintenanceBatchId;
    private long? _publishedGenerationId;
    private FontRenameCandidateState? _renameCandidateState;
    private IReadOnlyList<FontRenameCandidate> _renameCandidates = [];

    public Action<int>? BeforePrune { get; set; }

    public Action? BeforeDatabaseOptimization { get; set; }

    public bool ThrowOnFullRenameReads { get; set; }

    public bool ThrowOnFullAnalysisReads { get; set; }

    public Task<FontRenameStatePage> LoadRenameStatePageAsync(string status, int page, int pageSize, FontRenameCandidateReadRequirements requirements, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FontRenameCandidateRules.ValidateStatusFilter(status);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, FontPageLimits.MaximumPageSize);
        lock (_sync)
        {
            var context = RenameContext(requirements);
            var outcomes = _maintenanceBatches.SelectMany(batch => batch.RenameItems.Select(item => item with { MaintenanceBatchId = batch.Id, OperationRequestId = batch.OperationRequestId })).ToList();
            var requests = _operationRequests.Where(request => request.Kind == FontOperationKind.NormalizeNames)
                .Select(request => (Request: request, Payload: FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson))).ToArray();
            var reservedIdentities = requests.Where(entry => entry.Request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running)
                .SelectMany(entry => entry.Payload.Items).Select(item => item.Evidence.PhysicalIdentity).Where(identity => !string.IsNullOrEmpty(identity)).ToHashSet(StringComparer.Ordinal);
            var recorded = outcomes.Select(item => (item.OperationRequestId, item.FileId)).ToHashSet();
            var reserved = requests.Where(entry => entry.Request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running)
                .SelectMany(entry => entry.Payload.Items).SelectMany(item => new[] { item.OldPath, item.NewPath }).ToHashSet(FontPathComparison.Comparer);
            foreach (var entry in requests)
            {
                outcomes.AddRange(entry.Payload.Items.Where(item => !recorded.Contains((entry.Request.Id, item.FileId))).Select(item => item with
                {
                    OperationRequestId = entry.Request.Id,
                    Status = entry.Request.Status == OperationRequestStatus.Failed ? RenameItemStatus.FailedIo
                        : entry.Request.Status is OperationRequestStatus.Cancelled or OperationRequestStatus.Complete ? RenameItemStatus.Skipped : RenameItemStatus.Pending,
                    Error = entry.Request.Error ?? (entry.Request.Status == OperationRequestStatus.Cancelled ? "request-cancelled" : null)
                }));
            }

            static string Key(RenameItemRecord item) => FontRenameStateIdentity.SourceKey(item.OldPath, item.NewPath, item.Evidence);
            var latest = outcomes.OrderByDescending(item => item.OperationRequestId).ThenByDescending(item => item.MaintenanceBatchId)
                .GroupBy(Key).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var rows = new List<FontRenameStateRow>();
            foreach (var item in status is "renamed" or "rolledback" ? outcomes : latest.Values.AsEnumerable())
            {
                if (FontRenameStateIdentity.Category(item.Status, item.Error) != status) continue;
                var key = Key(item);
                var rollback = item.Status == RenameItemStatus.Renamed && item.MaintenanceBatchId.HasValue
                    && !outcomes.Any(later => later.OperationRequestId > item.OperationRequestId && Key(later) == key
                        && later.Status is RenameItemStatus.RolledBack or RenameItemStatus.RollingBack);
                rows.Add(new("execution:" + item.OperationRequestId + ":" + item.MaintenanceBatchId + ":" + key, item.MaintenanceBatchId, item.OperationRequestId, item.Evidence.GenerationId, item.FileId, false, rollback, item));
            }

            if (context.IsCurrent && status is "pending" or "skipped")
            {
                foreach (var candidate in _renameCandidates)
                {
                    var item = candidate.ToRenameItem();
                    var key = Key(item);
                    if (FontRenameStateIdentity.Category(item.Status, item.Error) != status
                        || (latest.TryGetValue(key, out var saved) && (FontRenameStateIdentity.Category(saved.Status, saved.Error) == "pending" || FontRenameStateIdentity.Category(saved.Status, saved.Error) == status))
                        || reserved.Contains(item.OldPath) || reserved.Contains(item.NewPath) || reservedIdentities.Contains(item.Evidence.PhysicalIdentity)) continue;
                    rows.Add(new("current:" + context.State!.GenerationId + ":" + context.State.RuleFingerprint + ":" + key, null, null, item.Evidence.GenerationId, item.FileId, candidate.SkipReason is null, false, item));
                }
            }

            var ordered = rows.OrderBy(row => row.Item.OldPath, StringComparer.Ordinal).ThenBy(row => row.Key, StringComparer.Ordinal).ToArray();
            return Task.FromResult(new FontRenameStatePage(context, [.. ordered.Skip((int)Math.Min(((long)page - 1) * pageSize, int.MaxValue)).Take(pageSize)], ordered.LongLength));
        }
    }

    public Task<FontRenameCandidateReadContext> GetRenameCandidateContextAsync(FontRenameCandidateReadRequirements requirements, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(RenameContext(requirements));
        }
    }

    public IReadOnlyList<long>? LastRenameSelection { get; private set; }

    public Task<FontRenameCandidateSelection> LoadRenameCandidatesAsync(IReadOnlyList<long>? fileIds, FontRenameCandidateReadRequirements requirements, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var context = RenameContext(requirements);
            if (ThrowOnFullRenameReads && fileIds is null) throw new InvalidOperationException("GET must not load all candidates");
            LastRenameSelection = fileIds;
            var selected = fileIds?.ToHashSet();
            return Task.FromResult(new FontRenameCandidateSelection(context,
                context.IsCurrent ? _renameCandidates.Where(item => selected is null || selected.Contains(item.File.Id)).OrderBy(item => item.File.Id).ToArray() : []));
        }
    }

    public Task SetRenameCandidateStateAsync(FontRenameCandidateState state, FontRenameCandidateReadRequirements requirements, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            FontRenameCandidateRules.ValidateWrite(RenameContext(requirements), state, requirements);
            if (_renameCandidateState?.OperationRequestId is long currentRequest && state.OperationRequestId != currentRequest
                && (state.Status != FontRenameCandidateGenerationStatus.Pending || (state.OperationRequestId is null || state.OperationRequestId < currentRequest)))
            {
                throw new InvalidOperationException("A newer rename candidate request has replaced this calculation.");
            }

            _renameCandidateState = state;
            return Task.CompletedTask;
        }
    }

    public Task SaveRenameCandidatesAsync(FontRenameCandidatePreparation preparation, FontRenameCandidateReadRequirements requirements, long? expectedRequestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            FontRenameCandidateRules.ValidateWrite(RenameContext(requirements), preparation.State, requirements);
            if (_renameCandidateState?.OperationRequestId != expectedRequestId || preparation.State.OperationRequestId != expectedRequestId)
            {
                throw new InvalidOperationException("A newer rename candidate request has replaced this calculation.");
            }

            if (preparation.Items.Any(item => item.File.GenerationId != preparation.State.GenerationId))
            {
                throw new InvalidOperationException("Rename candidate evidence belongs to a different generation.");
            }

            var copied = preparation.Items.ToArray();
            if (copied.Select(item => item.File.Id).Distinct().Count() != copied.Length)
            {
                throw new InvalidOperationException("Duplicate candidate source.");
            }

            _renameCandidateState = preparation.State;
            _renameCandidates = copied;
            return Task.CompletedTask;
        }
    }

    private FontRenameCandidateReadContext RenameContext(FontRenameCandidateReadRequirements requirements)
    {
        var batch = _analysisBatches.Where(item => item.GenerationId == _publishedGenerationId && item.Status == AnalysisBatchStatus.Complete)
            .OrderByDescending(item => item.CompletedUtc).ThenByDescending(item => item.Id).FirstOrDefault();
        FontPublishedAnalysisContext? publication = batch is null ? null : new(batch.GenerationId, batch.Id, batch.EvidenceVersion, _inputs[batch.GenerationId]);
        return FontRenameCandidateRules.Evaluate(publication, _renameCandidateState, requirements);
    }

    public int InitializeCallCount { get; private set; }

    public int RuntimeSnapshotLoadCallCount { get; private set; }

    public int InventoryLoadCallCount { get; private set; }

    public Func<CancellationToken, Task>? InitializationDelay { get; set; }

    /// <summary>Gets or sets a failure raised when a scan reads the published inventory.</summary>
    public Exception? ReuseReadFailure { get; set; }

    public Exception? SummaryReadFailure { get; set; }

    /// <summary>Gets or sets a controlled delay after runtime Faces are captured, preserving the selected generation during a delayed read.</summary>
    public Func<CancellationToken, Task>? RuntimeSnapshotReadDelay { get; set; }

    public Action<OperationRequest>? BeforeOperationRequestCreate { get; set; }

    public Task<IReadOnlyList<OperationRequest>> LoadActiveRenameRequestsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<OperationRequest>>([.. _operationRequests.Where(request => request.Kind == FontOperationKind.NormalizeNames && request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running)]);
        }
    }

    public Task<OperationRequest?> GetLatestAttemptAsync(string baseKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_operationRequests
                .Where(request => request.IdempotencyKey == baseKey || request.IdempotencyKey.StartsWith(OperationAttemptKey.Prefix(baseKey), StringComparison.Ordinal))
                .MaxBy(request => request.Id));
        }
    }

    public IReadOnlyList<FontFileRecord> PublishedFiles
    {
        get
        {
            lock (_sync)
            {
                return _publishedGenerationId is long generationId ? _generations[generationId] : [];
            }
        }
    }

    public IReadOnlyList<OperationRequest> OperationRequests
    {
        get
        {
            lock (_sync)
            {
                return [.. _operationRequests];
            }
        }
    }

    public IReadOnlyList<MaintenanceBatch> MaintenanceBatches
    {
        get
        {
            lock (_sync)
            {
                return [.. _maintenanceBatches];
            }
        }
    }

    /// <summary>Makes the next initialization replace the catalog, which drops the queued requests.</summary>
    public bool CatalogIsDamaged { get; set; }

    public IReadOnlyList<PerformanceSample> PerformanceSamples
    {
        get
        {
            lock (_sync)
            {
                return [.. _performanceSamples];
            }
        }
    }

    public Task<OperationRequest?> GetLatestCompletedAnalysisOperationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_operationRequests.Where(request => request.Kind is FontOperationKind.Analyze or FontOperationKind.RebuildDerivedData && request.Status == OperationRequestStatus.Complete && request.ResultJson != null).OrderByDescending(request => request.CompletedUtc).ThenByDescending(request => request.Id).FirstOrDefault());
        }
    }

    public async Task<bool> InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InitializeCallCount++;
        await (InitializationDelay?.Invoke(cancellationToken) ?? Task.CompletedTask);
        if (!CatalogIsDamaged)
        {
            return false;
        }

        lock (_sync)
        {
            CatalogIsDamaged = false;
            _operationRequests.Clear();
            return true;
        }
    }

    public Task<long> BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot input, IReadOnlyList<string> changeReasons, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var generationId = ++_nextGenerationId;
            _inputs[generationId] = input;
            _buildingGenerations.Add(generationId);
            _generationCreatedUtc.Add(generationId, DateTimeOffset.UtcNow);
            _generations.Add(generationId, []);
            return Task.FromResult(generationId);
        }
    }

    public Task WriteInventoryAsync(long generationId, IReadOnlyList<FontFileRecord> files, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!_buildingGenerations.Contains(generationId))
            {
                throw new InvalidOperationException("Inventory can only be written to a building generation.");
            }

            if (files.Select(file => file.NormalizedPath).Distinct(StringComparer.Ordinal).Count() != files.Count)
            {
                throw new InvalidOperationException("A generation cannot contain duplicate normalized paths.");
            }

            _generations[generationId] = [.. files];
            return Task.CompletedTask;
        }
    }

    public Task<int> PruneObsoleteGenerationsAsync(int publishedGenerationRetentionCount, DateTimeOffset abandonedBeforeUtc, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(publishedGenerationRetentionCount);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            HashSet<long> retainedPublished = publishedGenerationRetentionCount == 0
                ? [.. _generations.Keys.Where(id => !_buildingGenerations.Contains(id))]
                : [.. _generations.Keys.Where(id => !_buildingGenerations.Contains(id)).OrderByDescending(id => id).Take(publishedGenerationRetentionCount)];
            long[] obsolete =
            [
                .. _generations.Keys
                    .Where(id => id != _publishedGenerationId
                                 && ((!_buildingGenerations.Contains(id) && !retainedPublished.Contains(id)) || (_buildingGenerations.Contains(id) && _generationCreatedUtc[id] < abandonedBeforeUtc))
                                 && !_analysisBatches.Any(batch => batch.GenerationId == id))
            ];
            foreach (var id in obsolete)
            {
                _generations.Remove(id);
                _buildingGenerations.Remove(id);
                _generationCreatedUtc.Remove(id);
            }

            var held = _generations.Values.SelectMany(files => files).Select(ContentKey).ToHashSet();
            foreach (var content in _deepEvidence.Keys.Where(content => !held.Contains(content)).ToArray())
            {
                _deepEvidence.Remove(content);
            }

            progress?.Report(100);
            return Task.FromResult(obsolete.Length);
        }
    }

    public Task<IReadOnlyList<RuntimeFontFace>> LoadPublishedRuntimeFacesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeSnapshotLoadCallCount++;
        lock (_sync)
        {
            if (_publishedGenerationId is not long generationId)
            {
                return Task.FromResult<IReadOnlyList<RuntimeFontFace>>([]);
            }

            return LoadRuntimeFacesCore(generationId, cancellationToken);
        }
    }

    public Task<IReadOnlyList<RuntimeFontFace>> LoadRuntimeFacesAsync(long generationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return LoadRuntimeFacesCore(generationId, cancellationToken);
        }
    }

    private Task<IReadOnlyList<RuntimeFontFace>> LoadRuntimeFacesCore(long generationId, CancellationToken cancellationToken)
    {
            RuntimeFontFace[] faces =
            [
                .. _generations[generationId]
                    .SelectMany(file => file.Faces.Select(face => new RuntimeFontFace(
                        face.Id,
                        file.Path,
                        face.FaceIndex,
                        face.FamilyName,
                        face.StyleName,
                        face.Names,
                        face.Weight,
                        face.Width,
                        face.Slant,
                        face.IsItalic,
                        face.IsFixedPitch,
                        face.Technology,
                        face.RetentionScore,
                        face.IsRuntimePreferred) { NameRecords = face.NameRecords, UnicodeCoverage = face.UnicodeCoverage, VariationAxes = face.VariationAxes, NamedInstances = face.NamedInstances }))
            ];
            return RuntimeSnapshotReadDelay is { } delay
                ? CompleteRuntimeSnapshotReadAsync(faces, delay, cancellationToken)
                : Task.FromResult<IReadOnlyList<RuntimeFontFace>>(faces);
    }

    private static async Task<IReadOnlyList<RuntimeFontFace>> CompleteRuntimeSnapshotReadAsync(
        IReadOnlyList<RuntimeFontFace> faces,
        Func<CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        await delay(cancellationToken);
        return faces;
    }

    public Task<IReadOnlyList<FontFileRecord>> LoadPublishedInventoryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<FontFileRecord> metadata =
        [
            .. PublishedFiles
                .Select(file => file with { Faces = [.. file.Faces.Select(face => face with { UnicodeCoverage = [] })] })
        ];
        return Task.FromResult(metadata);
    }

    public Task<long?> GetPublishedInventoryGenerationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_publishedGenerationId is long generationId && _generations[generationId].Count > 0 ? _publishedGenerationId : null);
        }
    }

    public Task<(long FileCount, long FaceCount)> GetPublishedInventoryCountsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = PublishedFiles;
        return Task.FromResult(((long)files.Count, files.Sum(file => (long)file.Faces.Count)));
    }

    public Task<IReadOnlyList<(string Path, string PhysicalIdentity, long GenerationId)>> LoadPublishedFileEvidenceByPathAsync(
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        var requestedPaths = paths.ToHashSet(FontPathComparison.Comparer);
        IReadOnlyList<(string Path, string PhysicalIdentity, long GenerationId)> files =
            [.. PublishedFiles.Where(file => requestedPaths.Contains(file.Path)).Select(file => (file.Path, file.PhysicalIdentity, file.GenerationId))];
        return Task.FromResult(files);
    }

    public Task<IReadOnlyList<FontFileRecord>> LoadPublishedInventoryForReuseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ReuseReadFailure is { } failure ? Task.FromException<IReadOnlyList<FontFileRecord>>(failure) : Task.FromResult(PublishedFiles);
    }

    public Task<IReadOnlyList<FontFileRecord>> LoadInventoryAsync(long generationId, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            InventoryLoadCallCount++;
            return Task.FromResult(_generations.TryGetValue(generationId, out var files) ? files : []);
        }
    }

    private static (string PhysicalIdentity, long Size, DateTimeOffset ModifiedUtc, string Sha256) ContentKey(FontFileRecord file)
        => (file.PhysicalIdentity, file.Size, file.ModifiedUtc, Convert.ToHexString(file.Sha256.Span));

    public Task<IReadOnlyDictionary<long, string>> LoadReusableDeepEvidenceAsync(IReadOnlyList<FontFileRecord> files, string evidenceKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyDictionary<long, string>>(files
                .Where(file => _deepEvidence.TryGetValue(ContentKey(file), out var cached) && cached.EvidenceKey == evidenceKey)
                .ToDictionary(file => file.Id, file => _deepEvidence[ContentKey(file)].Payload));
        }
    }

    public Task SaveDeepEvidenceAsync(long fileId, string evidenceKey, string payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            // Test inventories may reuse a record in several generations; the newest one is the current file.
            if (_generations.OrderByDescending(generation => generation.Key).SelectMany(generation => generation.Value).FirstOrDefault(file => file.Id == fileId) is { } file)
            {
                _deepEvidence[ContentKey(file)] = (evidenceKey, payload);
            }

            return Task.CompletedTask;
        }
    }

    public Task<AnalysisBatch?> GetLatestCompleteAnalysisAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ThrowOnFullAnalysisReads) throw new InvalidOperationException("Full analysis report loaded during reuse.");
        lock (_sync)
        {
            return Task.FromResult(FindLatestCompleteAnalysis());
        }
    }

    async Task<TResult> IFontManagementReader.ReadReportAsync<TResult>(
        long? analysisBatchId, Func<FontReportSnapshot?, Task<TResult>> readPage, CancellationToken cancellationToken)
    {
        var batch = analysisBatchId is long id
            ? await GetAnalysisBatchAsync(id, cancellationToken)
            : await GetLatestCompleteAnalysisAsync(cancellationToken);
        if (batch is null)
        {
            return await readPage(null);
        }

        var files = await LoadInventoryAsync(batch.GenerationId, cancellationToken);
        return await readPage(new FontReportSnapshot(
            batch.Id,
            [.. batch.Relations.Select(row => new FontReportSnapshot.FontReportRelation(row.Id, row.LeftFaceId, row.RightFaceId, row.RelationshipKind, row.ReplacementDirection))],
            [
                .. batch.Groups.Select(group => new FontReportSnapshot.FontReportGroup(
                    group.Id,
                    group.ReclaimableBytes,
                    [.. group.Members.Select(member => new FontReportSnapshot.FontReportMember(member.FaceId, member.FileId, member.Decision, member.Reason))]))
            ],
            [
                .. files.Select(file => new FontReportSnapshot.FontReportFile(
                    file.Id,
                    file.Path,
                    file.Health,
                    file.Error,
                    [.. file.Faces.Select(face => new FontReportSnapshot.FontReportFace(face.Id, face.Technology))]))
            ],
            (relationIds, scoreFaceIds, _) =>
            {
                var relations = batch.Relations.Where(relation => relationIds.Contains(relation.Id)).ToArray();
                HashSet<long> pairFaceIds = [.. relations.SelectMany(relation => new[] { relation.LeftFaceId, relation.RightFaceId })];
                return Task.FromResult(new FontReportSnapshot.FontReportEvidence(
                    relations,
                    [.. files.SelectMany(file => file.Faces).Where(face => pairFaceIds.Contains(face.Id))],
                    [.. batch.FaceScores.Where(score => scoreFaceIds.Contains(score.FaceId))]));
            }));
    }

    public async Task<(AnalysisBatchSummary Summary, long EligibleQuarantineCount)?> GetLatestCompleteAnalysisSummaryAsync(CancellationToken cancellationToken)
    {
        AnalysisBatch? latest;
        lock (_sync)
        {
            latest = FindLatestCompleteAnalysis();
        }

        if (latest is null)
        {
            return null;
        }

        long[] candidates = [.. latest.Groups.SelectMany(group => group.Members)
            .Where(member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate)
            .Select(member => member.FileId).Distinct()];
        var busy = await LoadActiveQuarantineFileIdsAsync(candidates, cancellationToken);
        return (Summarize(latest), candidates.Length - busy.Count);
    }

    public Task<(long? GenerationId, long? LatestAnalysisId, FontAnalysisInputSnapshot? Input)> GetPublishedAnalysisStateAsync(
        bool includeInput, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var input = includeInput && _publishedGenerationId is long generationId ? _inputs[generationId] : null;
            return Task.FromResult((_publishedGenerationId, FindLatestCompleteAnalysis()?.Id, input));
        }
    }

    public Task<(long? GenerationId, long? BatchId, int? EvidenceVersion, FontAnalysisInputSnapshot? Input)> GetPublishedAnalysisForReuseAsync(
        bool validateFaceScores, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var input = _publishedGenerationId is long generationId ? _inputs[generationId] : null;
            var batch = FindLatestCompleteAnalysis();
            return Task.FromResult((_publishedGenerationId, batch?.Id, batch?.EvidenceVersion, input));
        }
    }

    private AnalysisBatch? FindLatestCompleteAnalysis() => _analysisBatches
        .Where(batch => batch.Status == AnalysisBatchStatus.Complete && batch.GenerationId == _publishedGenerationId)
        .OrderByDescending(batch => batch.CompletedUtc)
        .ThenByDescending(batch => batch.Id)
        .FirstOrDefault();

    public Task<AnalysisBatch?> GetAnalysisBatchAsync(long batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ThrowOnFullAnalysisReads) throw new InvalidOperationException("Full analysis report loaded during reuse.");
        lock (_sync)
        {
            return Task.FromResult(_analysisBatches.FirstOrDefault(batch => batch.Id == batchId));
        }
    }

    public async Task<(DuplicateGroupSummary Group, IReadOnlyList<FontFileRecord> Files, IReadOnlyList<FontRelationRecord> Relations)?> GetDuplicateGroupDetailAsync(
        long analysisBatchId, long groupId, CancellationToken cancellationToken)
    {
        var batch = await GetAnalysisBatchAsync(analysisBatchId, cancellationToken);
        var group = batch?.Groups.FirstOrDefault(candidate => candidate.Id == groupId);
        if (batch is null || group is null)
        {
            return null;
        }

        var files = await LoadInventoryAsync(batch.GenerationId, cancellationToken);
        var faces = group.Members.Select(member => member.FaceId).ToHashSet();
        return (
            SummarizeGroup(batch.Id, group),
            [.. files.Where(file => file.Faces.Any(face => faces.Contains(face.Id)))],
            [.. batch.Relations.Where(relation => faces.Contains(relation.LeftFaceId) && faces.Contains(relation.RightFaceId))]);
    }

    private static DuplicateGroupSummary SummarizeGroup(long batchId, DuplicateGroupRecord group)
        => new(batchId, group.Id, group.RetainedFaceId, group.ReclaimableBytes, group.Members);

    public Task<FontRepositoryPage<AnalysisBatchSummary>> LoadAnalysisSummaryPageAsync(long offset, int pageSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, FontPageLimits.MaximumPageSize);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            AnalysisBatchSummary[] ordered =
            [
                .. _analysisBatches
                    .Where(batch => !_buildingGenerations.Contains(batch.GenerationId))
                    .OrderByDescending(batch => batch.CompletedUtc ?? batch.StartedUtc)
                    .ThenByDescending(batch => batch.Id)
                    .Select(Summarize)
            ];
            return Task.FromResult(new FontRepositoryPage<AnalysisBatchSummary>(offset >= ordered.Length ? [] : [.. ordered.Skip((int)offset).Take(pageSize)], ordered.Length));
        }
    }

    private static AnalysisBatchSummary Summarize(AnalysisBatch batch)
        => new(batch.Id, batch.GenerationId, batch.Status, batch.EvidenceVersion, batch.StartedUtc, batch.CompletedUtc,
            batch.CandidateCount, batch.ComparisonCount, batch.ReclaimableBytes, batch.Groups.Count);

    public Task<AnalysisBatch> PublishAnalysisAsync(AnalysisBatch batch, CancellationToken cancellationToken, FontRenameCandidatePreparation? preparedCandidates = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (batch.Id != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(batch), "A new analysis batch must not have a persisted identifier.");
            }

            if (!_buildingGenerations.Contains(batch.GenerationId) || batch.Status != AnalysisBatchStatus.Complete)
            {
                throw new InvalidOperationException("Only a completed analysis of a building generation can be published.");
            }

            if (preparedCandidates is not null)
            {
                FontRenameCandidateRules.ValidatePreparation(batch, preparedCandidates);
                _ = preparedCandidates.Items.ToDictionary(item => item.File.Id);
            }

            var persisted = batch with { Id = ++_nextAnalysisBatchId };
            _renameCandidateState = preparedCandidates is null ? null : preparedCandidates.State with { AnalysisBatchId = persisted.Id };
            _renameCandidates = preparedCandidates?.Items.ToArray() ?? [];
            if (_generations.TryGetValue(batch.GenerationId, out var inventory))
            {
                var scores = batch.FaceScores.ToDictionary(face => face.FaceId);
                _generations[batch.GenerationId] =
                [
                    .. inventory.Select(file => file with
                    {
                        Faces =
                        [
                            .. file.Faces.Select(face => scores.TryGetValue(face.Id, out var score)
                                ? face with { RetentionScore = score.RetentionScore, IsRuntimePreferred = score.IsRuntimePreferred }
                                : face)
                        ]
                    })
                ];
            }

            _analysisBatches.Add(persisted);
            _buildingGenerations.Remove(batch.GenerationId);
            _publishedGenerationId = batch.GenerationId;
            return Task.FromResult(persisted);
        }
    }

    public Task MarkAnalysisStaleAsync(long generationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            for (var index = 0; index < _analysisBatches.Count; index++)
            {
                var batch = _analysisBatches[index];
                if (batch.GenerationId == generationId && batch.Status == AnalysisBatchStatus.Complete)
                {
                    _analysisBatches[index] = batch with { Status = AnalysisBatchStatus.Stale };
                }
            }

            return Task.CompletedTask;
        }
    }

    public Task<(long ReclaimedBytes, string? DeferredReason)> OptimizeDatabaseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeforeDatabaseOptimization?.Invoke();
        return Task.FromResult<(long ReclaimedBytes, string? DeferredReason)>((0, null));
    }

    public Task<int> PruneAnalysisBatchesAsync(int retentionCount, CancellationToken cancellationToken)
    {
        BeforePrune?.Invoke(retentionCount);
        ArgumentOutOfRangeException.ThrowIfNegative(retentionCount);
        cancellationToken.ThrowIfCancellationRequested();
        if (retentionCount == 0)
        {
            return Task.FromResult(0);
        }

        lock (_sync)
        {
            HashSet<long> newest =
            [
                .. _analysisBatches
                    .Where(batch => batch.Status is AnalysisBatchStatus.Complete or AnalysisBatchStatus.Stale or AnalysisBatchStatus.Failed)
                    .OrderByDescending(batch => batch.CompletedUtc ?? batch.StartedUtc)
                    .ThenByDescending(batch => batch.Id)
                    .Take(retentionCount)
                    .Select(batch => batch.Id)
            ];
            var currentValid = _analysisBatches
                .Where(batch => batch.GenerationId == _publishedGenerationId && batch.Status == AnalysisBatchStatus.Complete)
                .OrderByDescending(batch => batch.CompletedUtc)
                .ThenByDescending(batch => batch.Id)
                .Select(batch => (long?)batch.Id)
                .FirstOrDefault();
            HashSet<long> active =
            [
                .. _operationRequests
                    .Where(request => request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running)
                    .Where(request => request.AnalysisBatchId.HasValue)
                    .Select(request => request.AnalysisBatchId!.Value)
            ];
            HashSet<long> toRemove =
            [
                .. _analysisBatches
                    .Where(batch => batch.Status is AnalysisBatchStatus.Complete or AnalysisBatchStatus.Stale or AnalysisBatchStatus.Failed)
                    .Where(batch => !newest.Contains(batch.Id) && batch.Id != currentValid && !active.Contains(batch.Id))
                    .Select(batch => batch.Id)
            ];
            for (var index = 0; index < _operationRequests.Count; index++)
            {
                var request = _operationRequests[index];
                if (request.AnalysisBatchId is long batchId && toRemove.Contains(batchId))
                {
                    _operationRequests[index] = request with { AnalysisBatchId = null };
                }
            }

            var removed = _analysisBatches.RemoveAll(batch => toRemove.Contains(batch.Id));
            return Task.FromResult(removed);
        }
    }

    public Task RecoverRenameCandidateRefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            for (var i = 0; i < _operationRequests.Count; i++)
            {
                var request = _operationRequests[i];
                if (request.Kind == FontOperationKind.RefreshRenameCandidates && request.Status == OperationRequestStatus.Running)
                {
                    _operationRequests[i] = request with { Status = OperationRequestStatus.Pending, ClaimedUtc = null };
                    if (_renameCandidateState?.OperationRequestId == request.Id && _renameCandidateState.Status == FontRenameCandidateGenerationStatus.Running)
                        _renameCandidateState = _renameCandidateState with { Status = FontRenameCandidateGenerationStatus.Pending };
                }
                else if (request.Kind == FontOperationKind.Analyze && request.Status == OperationRequestStatus.Running
                    && _renameCandidateState?.OperationRequestId == request.Id
                    && _renameCandidateState.Status is FontRenameCandidateGenerationStatus.Pending or FontRenameCandidateGenerationStatus.Running)
                {
                    const string Error = "The analysis task was interrupted during rename candidate generation.";
                    _operationRequests[i] = request with { Status = OperationRequestStatus.Failed, CompletedUtc = DateTimeOffset.UtcNow, Error = Error };
                    _renameCandidateState = _renameCandidateState with { Status = FontRenameCandidateGenerationStatus.Stale, Error = Error };
                }
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>Accepts a rename candidate refresh against the current state of the in-memory catalog.</summary>
    /// <param name="request">The proposed immutable refresh request.</param>
    /// <param name="rules">The naming rules for the calculation.</param>
    /// <param name="requirements">The expected publication and naming inputs.</param>
    /// <param name="onlyIfNeeded">Whether to skip requests that do not require a new calculation.</param>
    /// <param name="cancellationToken">Cancels request acceptance.</param>
    /// <returns>The accepted request, or <see langword="null"/> when a new calculation is unnecessary.</returns>
    public Task<OperationRequest?> CreateRenameCandidateRefreshAsync(OperationRequest request, FontNamingRules rules, FontRenameCandidateReadRequirements requirements, bool onlyIfNeeded, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var existing = _operationRequests.FirstOrDefault(item => item.IdempotencyKey == request.IdempotencyKey);
            if (existing is not null)
            {
                if (existing.Kind != FontOperationKind.RefreshRenameCandidates) throw new InvalidOperationException("The idempotency key belongs to another operation.");
                return Task.FromResult<OperationRequest?>(existing);
            }

            var context = RenameContext(requirements);
            var proposed = FontRenameCandidateRules.ParseRefresh(request.RequestJson);
            if (!FontRenameCandidateRules.MatchesPublication(context, proposed, requirements) || proposed.RuleFingerprint != rules.GetFingerprint())
            {
                if (onlyIfNeeded) return Task.FromResult<OperationRequest?>(null);
                throw new InvalidOperationException("The source analysis changed.");
            }

            var same = context.State is not null && context.State.Status != FontRenameCandidateGenerationStatus.Stale;
            if (onlyIfNeeded && same)
            {
                var owner = _operationRequests.FirstOrDefault(item => item.Id == context.State!.OperationRequestId);
                if (context.State!.Status is FontRenameCandidateGenerationStatus.Pending or FontRenameCandidateGenerationStatus.Running
                    && owner?.Status is OperationRequestStatus.Complete or OperationRequestStatus.Failed or OperationRequestStatus.Cancelled)
                {
                    _renameCandidateState = context.State with { Status = FontRenameCandidateGenerationStatus.Failed, Error = owner.Error ?? "The candidate calculation ended without a committed result." };
                }

                return Task.FromResult<OperationRequest?>(null);
            }
            long? root = same && context.State!.OperationRequestId is long active && _operationRequests.Any(item => item.Id == active && item.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running) ? active : null;
            var persisted = request with { Id = ++_nextOperationRequestId, RequestJson = System.Text.Json.JsonSerializer.Serialize(proposed with { CalculationRequestId = root }, System.Text.Json.JsonSerializerOptions.Web) };
            _operationRequests.Add(persisted);
            if (root is null)
            {
                _renameCandidateState = new(proposed.GenerationId, proposed.AnalysisBatchId, rules, rules.GetFingerprint(), proposed.CalculatorVersion, FontRenameCandidateGenerationStatus.Pending, context.State?.GeneratedUtc, persisted.Id, null);
            }

            return Task.FromResult<OperationRequest?>(persisted);
        }
    }

    public Task<IReadOnlyList<OperationRequest>> ClaimRenameCandidateRefreshGroupAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var pending = _operationRequests.Where(item => item.Kind == FontOperationKind.RefreshRenameCandidates && item.Status == OperationRequestStatus.Pending).OrderBy(item => item.Id).ToArray();
            if (pending.Length == 0) return Task.FromResult<IReadOnlyList<OperationRequest>>([]);
            var root = FontRenameCandidateRules.ParseRefresh(pending[0].RequestJson).CalculationRequestId ?? pending[0].Id;
            var group = pending.Where(item => (FontRenameCandidateRules.ParseRefresh(item.RequestJson).CalculationRequestId ?? item.Id) == root)
                .Select(item => item with { Status = OperationRequestStatus.Running, ClaimedUtc = DateTimeOffset.UtcNow }).ToArray();
            foreach (var request in group) _operationRequests[_operationRequests.FindIndex(item => item.Id == request.Id)] = request;
            return Task.FromResult<IReadOnlyList<OperationRequest>>(group);
        }
    }

    public Task<OperationRequest> CreateOperationRequestAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var existing = _operationRequests.FirstOrDefault(candidate => candidate.IdempotencyKey == request.IdempotencyKey);
            if (existing is not null)
            {
                return Task.FromResult(existing);
            }

            BeforeOperationRequestCreate?.Invoke(request);
            var persisted = request with { Id = ++_nextOperationRequestId };
            _operationRequests.Add(persisted);
            return Task.FromResult(persisted);
        }
    }

    public Task<OperationRequest?> ClaimNextOperationAsync(FontOperationKind kind, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var index = _operationRequests.FindIndex(request => request.Kind == kind && request.Status == OperationRequestStatus.Pending);
            if (index < 0)
            {
                return Task.FromResult<OperationRequest?>(null);
            }

            var claimed = _operationRequests[index] with
            {
                Status = OperationRequestStatus.Running,
                ClaimedUtc = DateTimeOffset.UtcNow
            };
            _operationRequests[index] = claimed;
            return Task.FromResult<OperationRequest?>(claimed);
        }
    }

    public Task UpdateOperationAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var index = _operationRequests.FindIndex(candidate => candidate.Id == request.Id);
            if (index < 0)
            {
                throw new InvalidOperationException("The operation request does not exist.");
            }

            _operationRequests[index] = request;
            return Task.CompletedTask;
        }
    }

    public Task<int> FailInterruptedOperationsAsync(string error, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var closed = 0;
            for (var i = 0; i < _operationRequests.Count; i++)
            {
                var request = _operationRequests[i];
                if (request.Status != OperationRequestStatus.Running
                    || request.Kind == FontOperationKind.RefreshRenameCandidates
                    || (request.Kind == FontOperationKind.Analyze && _renameCandidateState?.OperationRequestId == request.Id
                        && _renameCandidateState.Status is FontRenameCandidateGenerationStatus.Pending or FontRenameCandidateGenerationStatus.Running))
                {
                    continue;
                }

                var batchIndex = _maintenanceBatches.FindIndex(batch => batch.OperationRequestId == request.Id);
                var batchStatus = batchIndex < 0 ? (MaintenanceBatchStatus?)null : _maintenanceBatches[batchIndex].Status;
                var (status, requestError) = SqliteFontRepository.InterruptedOutcome(batchStatus, error);
                _operationRequests[i] = request with { Status = status, CompletedUtc = DateTimeOffset.UtcNow, Error = requestError };
                if (batchStatus == MaintenanceBatchStatus.Running)
                {
                    _maintenanceBatches[batchIndex] = _maintenanceBatches[batchIndex] with { Status = MaintenanceBatchStatus.Failed, CompletedUtc = DateTimeOffset.UtcNow };
                }

                closed++;
            }

            return Task.FromResult(closed);
        }
    }

    public Task<IReadOnlyList<FontOperationKind>> LoadPendingOperationKindsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<FontOperationKind>>([.. _operationRequests.Where(request => request.Status == OperationRequestStatus.Pending).Select(request => request.Kind).Distinct().Order()]);
        }
    }

    public Task<OperationRequest?> GetOperationRequestAsync(long requestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_operationRequests.FirstOrDefault(request => request.Id == requestId));
        }
    }

    public Task<OperationRequest?> GetOperationRequestByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_operationRequests.FirstOrDefault(request => request.IdempotencyKey == idempotencyKey.Trim()));
        }
    }

    public Task<MaintenanceBatch> SaveMaintenanceBatchAsync(MaintenanceBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var persisted = batch with { Id = ++_nextMaintenanceBatchId };
            _maintenanceBatches.Add(persisted);
            return Task.FromResult(persisted);
        }
    }

    public Task UpdateMaintenanceBatchAsync(MaintenanceBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var index = _maintenanceBatches.FindIndex(candidate => candidate.Id == batch.Id);
            if (index < 0)
            {
                throw new InvalidOperationException("The maintenance batch does not exist.");
            }

            var existing = _maintenanceBatches[index];
            _maintenanceBatches[index] = batch with
            {
                Items = [.. existing.Items.Concat(batch.Items).GroupBy(item => item.FileId).Select(group => group.Last())],
                RenameItems = [.. existing.RenameItems.Concat(batch.RenameItems).GroupBy(item => item.FileId).Select(group => group.Last())]
            };
            return Task.CompletedTask;
        }
    }

    public Task ImportMaintenanceBatchAsync(
        MaintenanceBatch batch,
        long analysisBatchId,
        string idempotencyKey,
        string requestJson,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(analysisBatchId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var existing = _maintenanceBatches.FirstOrDefault(candidate => candidate.Id == batch.Id);
            if (existing is null)
            {
                _maintenanceBatches.Add(batch);
                _nextMaintenanceBatchId = Math.Max(_nextMaintenanceBatchId, batch.Id);
            }
            else if (existing.OperationRequestId != batch.OperationRequestId
                || existing.Kind != batch.Kind
                || existing.StartedUtc != batch.StartedUtc)
            {
                throw new InvalidOperationException("The imported maintenance batch conflicts with an existing identity.");
            }
            else
            {
                var index = _maintenanceBatches.IndexOf(existing);
                _maintenanceBatches[index] = batch;
            }

            return Task.CompletedTask;
        }
    }

    public Task<MaintenanceBatch?> GetMaintenanceBatchAsync(long batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_maintenanceBatches.FirstOrDefault(batch => batch.Id == batchId));
        }
    }

    public Task<MaintenanceBatch?> GetMaintenanceBatchByOperationRequestAsync(
        long operationRequestId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_maintenanceBatches.FirstOrDefault(batch => batch.OperationRequestId == operationRequestId));
        }
    }

    public Task<FontRepositoryPage<QuarantineItemRecord>> LoadQuarantineItemPageAsync(long offset, int pageSize, IReadOnlySet<QuarantineItemStatus> statuses, bool includeStopped, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, FontPageLimits.MaximumPageSize);
        ArgumentNullException.ThrowIfNull(statuses);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            QuarantineItemRecord[] items =
            [
                .. _maintenanceBatches
                    .Where(batch => batch.Kind == FontOperationKind.Quarantine)
                    .SelectMany(batch => batch.Items.Select(item => (Item: item with { MaintenanceBatchId = batch.Id }, Active: IsRequestActive(batch))))
                    .GroupBy(entry => entry.Item.SourcePath, StringComparer.Ordinal)
                    .SelectMany(group => group.OrderByDescending(entry => entry.Item.Id).ThenByDescending(entry => entry.Item.MaintenanceBatchId)
                        .Where((entry, rank) => rank == 0 || IsActiveQuarantineItem(entry.Item, entry.Active)))
                    .Where(entry => IsInFlight(entry.Item) && !entry.Active ? includeStopped : statuses.Contains(entry.Item.Status))
                    .Select(entry => entry.Item)
                    .OrderByDescending(item => item.Id)
                    .ThenByDescending(item => item.MaintenanceBatchId)
            ];
            IReadOnlyList<QuarantineItemRecord> page = offset >= items.Length
                ? []
                : items.Skip((int)offset).Take(pageSize).ToArray();
            return Task.FromResult(new FontRepositoryPage<QuarantineItemRecord>(page, items.Length));
        }
    }

    public Task<FontDatabaseHealth> GetDatabaseHealthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new FontDatabaseHealth
        {
            DatabasePath = ":memory:",
            SchemaVersion = SqliteSchema.CurrentVersion,
            JournalMode = "memory",
            PublishedGenerationId = _publishedGenerationId,
            CheckedUtc = DateTimeOffset.UtcNow
        });
    }

    public Task SavePerformanceSampleAsync(PerformanceSample sample, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _performanceSamples.Add(sample);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<PerformanceSample>> LoadRecentPerformanceSamplesAsync(int maximumCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            IReadOnlyList<PerformanceSample> result =
            [
                .. _performanceSamples
                    .Select((sample, index) => (Sample: sample, Index: index))
                    .OrderByDescending(entry => entry.Sample.RecordedUtc)
                    .ThenByDescending(entry => entry.Index)
                    .Take(maximumCount)
                    .Select(entry => entry.Sample)
            ];
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<long>> LoadActiveQuarantineFileIdsAsync(IReadOnlyCollection<long> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            HashSet<long> busy =
            [
                .. _maintenanceBatches.Where(batch => batch.Kind == FontOperationKind.Quarantine)
                    .SelectMany(batch => batch.Items.Where(item => IsActiveQuarantineItem(item, IsRequestActive(batch)))).Select(item => item.FileId),
                .. _operationRequests
                    .Where(request => request.Kind == FontOperationKind.Quarantine
                        && request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running)
                    .SelectMany(request => ReadSelectedFileIds(request.RequestJson))
            ];
            return Task.FromResult<IReadOnlyList<long>>([.. fileIds.Where(busy.Contains).Distinct().Order()]);
        }
    }

    public Task<AnalysisBatchSummary?> GetAnalysisSummaryAsync(long analysisBatchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (SummaryReadFailure is { } failure) return Task.FromException<AnalysisBatchSummary?>(failure);
            var batch = _analysisBatches.FirstOrDefault(candidate => candidate.Id == analysisBatchId);
            return Task.FromResult(batch is null ? null : Summarize(batch));
        }
    }

    public Task<IReadOnlyList<long>> LoadQuarantineCandidateFileIdsAsync(long analysisBatchId, IReadOnlyCollection<long>? fileIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var batch = _analysisBatches.FirstOrDefault(candidate => candidate.Id == analysisBatchId);
            IReadOnlyList<long> candidates = batch is null
                ? []
                : [.. batch.Groups.SelectMany(group => group.Members)
                    .Where(member => member.Decision == DuplicateGroupMemberDecision.QuarantineCandidate
                        && (fileIds is null || fileIds.Contains(member.FileId)))
                    .Select(member => member.FileId).Distinct().Order()];
            return Task.FromResult(candidates);
        }
    }

    public Task<IReadOnlyList<OperationRequest>> LoadActiveOperationRequestsAsync(IReadOnlySet<FontOperationKind>? kinds, int maximumCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumCount, FontPageLimits.MaximumPageSize);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<OperationRequest>>(
            [
                .. _operationRequests
                    .Where(request => request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running
                        && (kinds is null || kinds.Contains(request.Kind)))
                    .OrderByDescending(request => request.Id)
                    .Take(maximumCount)
                    .Select(request => request with { RequestJson = string.Empty })
            ]);
        }
    }

    // The same rule as the SQLite repository: an item still in progress counts only while its request is pending or running.
    private static bool IsActiveQuarantineItem(QuarantineItemRecord item, bool requestActive)
        => item.Status is QuarantineItemStatus.Quarantined or QuarantineItemStatus.Restoring
            || (IsInFlight(item) && requestActive)
            || (item.QuarantinedUtc is not null && item.Status is not (QuarantineItemStatus.Restored or QuarantineItemStatus.Purged));

    private static bool IsInFlight(QuarantineItemRecord item)
        => item.Status is QuarantineItemStatus.Pending or QuarantineItemStatus.Staged or QuarantineItemStatus.Promoted or QuarantineItemStatus.Cancelled;

    // Caller holds _sync. A batch whose request row is missing falls back to its own status.
    private bool IsRequestActive(MaintenanceBatch batch)
    {
        var request = _operationRequests.FirstOrDefault(candidate => candidate.Id == batch.OperationRequestId);
        return request is null
            ? batch.Status == MaintenanceBatchStatus.Running
            : request.Status is OperationRequestStatus.Pending or OperationRequestStatus.Running;
    }

    private static IEnumerable<long> ReadSelectedFileIds(string requestJson)
    {
        try
        {
            using var document = JsonDocument.Parse(requestJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("selectedFileIds", out var ids)
                && ids.ValueKind == JsonValueKind.Array
                    ? [.. ids.EnumerateArray().Where(id => id.TryGetInt64(out _)).Select(id => id.GetInt64())]
                    : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
