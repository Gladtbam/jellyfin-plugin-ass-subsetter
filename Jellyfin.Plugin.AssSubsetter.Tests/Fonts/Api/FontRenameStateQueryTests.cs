using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Api;

public sealed class FontRenameStateQueryTests : IDisposable
{
    private static readonly System.Text.Json.JsonSerializerOptions _webJsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);
    private readonly string _root = Path.Join(Path.GetTempPath(), "rename-state-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryFontRepository _repository = new();
    private readonly FontNamingRules _rules = new("{family}", "", false);
    private FontRenameCandidateService _candidates = null!;
    private FontRenameStateQuery _query = null!;

    [Fact]
    public async Task SkippedPageExposesSavedInspectionError()
    {
        await PrepareAsync();
        var saved = await _repository.LoadRenameCandidatesAsync(null, _candidates.ReadRequirements(), CancellationToken.None);
        const string Error = "Only legacy cmap encoding records are present; no Unicode mapping can be proven.";
        var file = saved.Items[0].File with { Health = FontFileHealth.Unclassifiable, Error = Error };
        await _repository.SaveRenameCandidatesAsync(new(saved.Context.State!, [saved.Items[0] with { File = file, SkipReason = "unclassifiable-or-link" }]), _candidates.ReadRequirements(), null, CancellationToken.None);
        _repository.ThrowOnFullRenameReads = true;
        var row = Assert.Single((await _query.GetPageAsync("skipped", 1, 50, CancellationToken.None)).Items);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(row.Item, _webJsonOptions);
        Assert.Equal(Error, json.GetProperty("inspectionError").GetString());
        Assert.Equal("unclassifiable-or-link", row.Item.Error);
        Assert.False(row.CanExecute);
    }

    [Fact]
    public async Task RuleDriftDuringReadKeepsCompatibleAnalysisRefreshable()
    {
        await PrepareAsync();
        var reads = 0;
        var candidates = new FontRenameCandidateService(_repository, new FontRenamePlanner(new PhysicalFontRenameDirectoryOperations()),
            () => ++reads == 1 ? _rules : _rules with { FileNameTemplate = "{family}-changed" },
            Policy, TimeProvider.System, new PhysicalQuarantineFileSystem(), new PhysicalFontRenameDirectoryOperations(), new FontMaintenanceCoordinator());
        var page = await new FontRenameStateQuery(_repository, candidates).GetPageAsync("pending", 1, 50, CancellationToken.None);
        Assert.Null(page.Current);
        Assert.Equal("stale", page.CandidateState!.Status);
        Assert.True(page.CanRefreshCandidates);
        Assert.All(page.Items, row => Assert.False(row.CanExecute));
    }

    [Fact]
    public async Task RefreshAvailabilityRequiresCompatibleCurrentAnalysis()
    {
        await PrepareAsync();
        Assert.True((await _query.GetPageAsync("pending", 1, 50, CancellationToken.None)).CanRefreshCandidates);
        var missing = new FontRenameStateQuery(new InMemoryFontRepository(), _candidates);
        Assert.False((await missing.GetPageAsync("pending", 1, 50, CancellationToken.None)).CanRefreshCandidates);
        var generation = await _repository.BeginGenerationAsync(Input(), [], CancellationToken.None);
        await _repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, EvidenceVersion = 0, SummaryJson = "{}" }, CancellationToken.None);
        Assert.False((await _query.GetPageAsync("pending", 1, 50, CancellationToken.None)).CanRefreshCandidates);
    }

    // The double throws if the query loads every candidate or every recorded outcome instead of one page.
    [Fact]
    public async Task PageReadsNeverLoadAllCandidatesOrOutcomes()
    {
        await PrepareAsync(3);
        _repository.ThrowOnFullRenameReads = true;
        var page = await _query.GetPageAsync("pending", 2, 1, CancellationToken.None);
        Assert.Equal(3, page.TotalCount);
        Assert.Single(page.Items);
    }

    [Fact]
    public async Task CurrentReadsHaveExactCountsAndBoundedPages()
    {
        await PrepareAsync(251);
        var first = await _query.GetPageAsync("pending", -3, 999, CancellationToken.None);
        var second = await _query.GetPageAsync("pending", 2, 200, CancellationToken.None);
        Assert.Equal(251, first.TotalCount);
        Assert.Equal(200, first.Items.Count);
        Assert.Equal(51, second.Items.Count);
        Assert.Equal(1, first.Page);
        Assert.Equal(200, first.PageSize);
        Assert.Empty(first.Items.Select(row => row.Key).Intersect(second.Items.Select(row => row.Key)));
        Assert.All(first.Items, row => Assert.True(row.CanExecute));
        Assert.Single((await _query.GetPageAsync("pending", 1, 0, CancellationToken.None)).Items);
        await Assert.ThrowsAsync<ArgumentException>(() => _query.GetPageAsync("unknown", 1, 50, CancellationToken.None));
    }

    // Only execution is withheld while the candidate context is stale; rollback of past renames stays available.
    [Fact]
    public async Task BlockedContextStillOffersHistoryRollback()
    {
        await PrepareAsync();
        var current = await _candidates.GetCurrentAsync(CancellationToken.None);
        var request = await _candidates.CreateRequestAsync(current.GenerationId, current.AnalysisBatchId, current.RuleFingerprint, [1], "history", CancellationToken.None);
        var item = FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson).Items.Single();
        var batch = await _repository.SaveMaintenanceBatchAsync(new MaintenanceBatch { Kind = FontOperationKind.NormalizeNames, OperationRequestId = request.Id, Status = MaintenanceBatchStatus.Complete, SummaryJson = "{}", RenameItems = [item with { Status = RenameItemStatus.Renamed }] }, CancellationToken.None);
        await _repository.UpdateOperationAsync(request with { Status = OperationRequestStatus.Complete }, CancellationToken.None);
        await _repository.MarkAnalysisStaleAsync(current.GenerationId, CancellationToken.None);
        var page = await _query.GetPageAsync("renamed", 1, 50, CancellationToken.None);
        Assert.Null(page.Current);
        Assert.NotNull(page.BlockReason);
        Assert.True(Assert.Single(page.Items).CanRollback);
        Assert.Equal(batch.Id, page.Items[0].MaintenanceBatchId);
    }

    [Fact]
    public async Task RenamedRowOfARetainedReplacementCannotBeRolledBackAndSaysWhy()
    {
        var token = TestContext.Current.CancellationToken;
        var manifests = new InMemoryQuarantineManifestStore();
        await PrepareAsync(2, manifests);
        var current = await _candidates.GetCurrentAsync(token);
        var request = await _candidates.CreateRequestAsync(current.GenerationId, current.AnalysisBatchId, current.RuleFingerprint, [1, 2], "history", token);
        RenameItemRecord[] renamed = [.. FontOperationRequestPayloadCodec.ParseRenameExecution(request.RequestJson).Items.Select(item => item with { Status = RenameItemStatus.Renamed })];
        await _repository.SaveMaintenanceBatchAsync(new MaintenanceBatch { Kind = FontOperationKind.NormalizeNames, OperationRequestId = request.Id, Status = MaintenanceBatchStatus.Complete, SummaryJson = "{}", RenameItems = renamed }, token);
        await _repository.UpdateOperationAsync(request with { Status = OperationRequestStatus.Complete }, token);
        await manifests.SaveAsync(QuarantinedDuplicateOf(renamed[0].NewPath), token);

        var page = await _query.GetPageAsync("renamed", 1, 50, token);

        var retained = Assert.Single(page.Items, row => row.Item.NewPath == renamed[0].NewPath);
        Assert.False(retained.CanRollback);
        Assert.Equal("retained-replacement", retained.Item.Error);
        Assert.True(Assert.Single(page.Items, row => row.Item.NewPath == renamed[1].NewPath).CanRollback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRowOfARetainedReplacementIsNotExecutableAndSaysWhy(bool anotherManifestDamaged)
    {
        var token = TestContext.Current.CancellationToken;
        var manifests = new InMemoryQuarantineManifestStore();
        await PrepareAsync(2, anotherManifestDamaged ? new FontRenameCandidateServiceTests.UnreadableManifestStore(manifests) : manifests);
        var retainedPath = Path.Join(_root, "old-1.ttf");
        await manifests.SaveAsync(QuarantinedDuplicateOf(retainedPath), token);

        var page = await _query.GetPageAsync("pending", 1, 50, token);

        var retained = Assert.Single(page.Items, row => row.FileId == 1);
        var other = Assert.Single(page.Items, row => row.FileId == 2);
        Assert.False(retained.CanExecute);
        Assert.Equal("retained-replacement", retained.Item.Error);
        Assert.True(other.CanExecute);
        Assert.Null(other.Item.Error);
    }

    private FontDirectoryPolicyResolver Policy() => new(_root, null, null, false);
    private FontAnalysisInputSnapshot Input() => FontInventoryInputComparer.Capture([], Policy(), PhysicalFontAnalysisEvidenceSource.AnalysisCompatibilityKey);
    private async Task<AnalysisBatch> PublishAsync(long generation)
    {
        var analysis = await _repository.PublishAnalysisAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion, SummaryJson = "{}" }, CancellationToken.None);
        var prepared = await _candidates.PrepareForPublicationAsync(analysis with { Id = 0 }, CancellationToken.None);
        await _repository.SaveRenameCandidatesAsync(prepared with { State = prepared.State with { AnalysisBatchId = analysis.Id } }, _candidates.ReadRequirements(), null, CancellationToken.None);
        return analysis;
    }
    private QuarantineManifest QuarantinedDuplicateOf(string replacementPath)
        => new()
        {
            Version = 2,
            EvidenceVersion = FontDuplicateAnalyzer.CurrentEvidenceVersion,
            BatchId = 100,
            AnalysisBatchId = 200,
            OperationIdempotencyKey = "previous-quarantine",
            OperationRequestJson = "{}",
            Items = [new QuarantineManifestItem
            {
                SourcePath = Path.Join(_root, "duplicate.ttf"),
                SourcePhysicalIdentity = "duplicate",
                StagingPath = Path.Join(_root, "quarantine", "staging"),
                QuarantinePath = Path.Join(_root, "quarantine", "duplicate.ttf"),
                Sha256 = new byte[32],
                Replacements = [new QuarantineReplacementEvidence(101, replacementPath, 4, new byte[32])],
                FaceReplacementProofs = [],
                Status = QuarantineItemStatus.Quarantined
            }]
        };

    private async Task PrepareAsync(int count = 1, IQuarantineManifestStore? quarantineManifests = null)
    {
        Directory.CreateDirectory(_root);
        var generation = await _repository.BeginGenerationAsync(Input(), [], CancellationToken.None);
        var files = new List<FontFileRecord>();
        for (var i = 1; i <= count; i++)
        {
            var path = Path.Join(_root, "old-" + i + ".ttf");
            var bytes = BitConverter.GetBytes(i);
            await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
            files.Add(FontNamingTestData.File(path, FontNamingTestData.Face(names: [(1, "Example" + i)])) with { Id = i, GenerationId = generation, PhysicalIdentity = new PlatformPhysicalFileIdentityProvider().GetIdentity(path), Size = bytes.Length, ModifiedUtc = File.GetLastWriteTimeUtc(path), Sha256 = SHA256.HashData(bytes) });
        }
        await _repository.WriteInventoryAsync(generation, files, CancellationToken.None);
        _candidates = new(_repository, new FontRenamePlanner(new PhysicalFontRenameDirectoryOperations()), () => _rules, Policy, TimeProvider.System, new PhysicalQuarantineFileSystem(), new PhysicalFontRenameDirectoryOperations(), new FontMaintenanceCoordinator(), quarantineManifests);
        await PublishAsync(generation);
        _query = new(_repository, _candidates);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
