using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.Naming;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Api;

/// <summary>Verifies the elevated font-operation HTTP boundary persists safe requests before scheduling work.</summary>
public sealed class FontManagementControllerTests
{
    [Theory]
    [InlineData(nameof(FontManagementController.ValidateNamingRules), true)]
    [InlineData(nameof(FontManagementController.GetOverviewAsync), false)]
    public async Task CatalogRecoveryFailure_ShouldOnlyBlockActionsThatUseTheDatabase(string methodName, bool runs)
    {
        var readiness = new FontCatalogReadiness();
        readiness.Complete(false);
        var descriptor = new ControllerActionDescriptor { MethodInfo = typeof(FontManagementController).GetMethod(methodName)! };
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor);
        var controller = CreateController(new InMemoryFontRepository(), Mock.Of<IFontOperationRequestDispatcher>());
        var context = new ActionExecutingContext(action, [], new Dictionary<string, object?>(), controller);
        var filter = new FontCatalogReadinessFilter(readiness, Mock.Of<IHostApplicationLifetime>());
        var actionRan = false;

        await filter.OnActionExecutionAsync(context, () =>
        {
            actionRan = true;
            return Task.FromResult(new ActionExecutedContext(action, [], controller));
        });

        Assert.Equal(runs, actionRan);
        if (!runs)
        {
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<StatusCodeResult>(context.Result).StatusCode);
        }
    }

    [Fact]
    public async Task RefreshCandidatesPersistsBeforeSignalAndRetriesKeepOriginalIdentity()
    {
        var repository = new InMemoryFontRepository();
        var analysisId = await SeedCurrentAnalysisAsync(repository, []);
        var rules = new FontNamingRules("{family}", "", false);
        var queue = new FontRenameCandidateRefreshQueue(repository, () => rules, () => new(rules.GetFingerprint(), "", "", 1, 1), TimeProvider.System);
        var dispatcher = new Mock<IFontOperationRequestDispatcher>();
        dispatcher.Setup(item => item.Signal()).Callback(() => Assert.Single(repository.OperationRequests));
        var controller = CreateController(repository, dispatcher.Object, queue: queue);
        var first = GetAccepted(await controller.QueueRefreshRenameCandidatesAsync(new("refresh"), CancellationToken.None));
        rules = rules with { FileNameTemplate = "{family}-new" };
        var retry = GetAccepted(await controller.QueueRefreshRenameCandidatesAsync(new("refresh"), CancellationToken.None));
        Assert.Equal(first.Id, retry.Id);
        Assert.Equal(analysisId, Assert.Single(repository.OperationRequests).AnalysisBatchId);
        Assert.Equal(FontOperationKind.RefreshRenameCandidates, Assert.Single(repository.OperationRequests).Kind);
        dispatcher.Verify(item => item.Signal(), Times.Exactly(2));
    }

    [Theory]
    [InlineData(FontOperationKind.Analyze)]
    [InlineData(FontOperationKind.RebuildDerivedData)]
    [InlineData(FontOperationKind.Purge)]
    public async Task TaskRequestsWakeDurableSchedulingOnlyAfterPersistence(FontOperationKind kind)
    {
        var repository = new InMemoryFontRepository();
        var dispatcher = new Mock<IFontOperationRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(item => item.Signal()).Callback(() =>
        {
            var persisted = Assert.Single(repository.OperationRequests);
            Assert.Equal(kind, persisted.Kind);
            Assert.Equal(OperationRequestStatus.Pending, persisted.Status);
        });
        var controller = CreateController(repository, dispatcher.Object);
        var request = new QueueTaskRequest("task-request");
        var response = kind switch
        {
            FontOperationKind.Analyze => await controller.QueueAnalyzeAsync(request, CancellationToken.None),
            FontOperationKind.RebuildDerivedData => await controller.QueueRebuildDerivedDataAsync(request, CancellationToken.None),
            _ => await controller.QueuePurgeAsync(request, CancellationToken.None)
        };
        Assert.Equal(Assert.Single(repository.OperationRequests).Id, GetAccepted(response).Id);
        dispatcher.Verify(item => item.Signal(), Times.Once);
    }

    [Fact]
    public void Controller_ShouldRequireElevationForEveryAction()
    {
        var controller = typeof(FontManagementController);

        Assert.Contains(controller.GetCustomAttributes<AuthorizeAttribute>(), attribute => attribute.Policy == "RequiresElevation");
        Assert.All(
            controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly),
            method => Assert.True(method.GetCustomAttributes<HttpMethodAttribute>().Any()));
    }

    [Fact]
    public async Task GetReportsAsync_ShouldReturnBadRequestForNonAllowlistedFilters()
    {
        var repository = new InMemoryFontRepository();
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());

        var result = await controller.GetReportsAsync(
            relationship: "drop-table",
            cancellationToken: CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task QueueSelectedQuarantineAsync_ShouldKeepAnEmptySelectionEmptyAndNotQueue()
    {
        var repository = new InMemoryFontRepository();
        var manager = new Mock<IFontOperationRequestDispatcher>(MockBehavior.Strict);
        var controller = CreateController(repository, manager.Object);

        var result = await controller.QueueSelectedQuarantineAsync(
            new QueueSelectedQuarantineRequest(42, [], "empty-selection"),
            CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Empty(repository.OperationRequests);
        Assert.NotNull(conflict.Value);
    }

    [Fact]
    public async Task QueueSelectedQuarantineAsync_ShouldPersistBeforeQueueingAndReturnTheStoredRequestForRetries()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3, 9]);
        Mock<IFontOperationRequestDispatcher> manager = new(MockBehavior.Strict);
        manager.Setup(taskManager => taskManager.Signal())
            .Callback(() => Assert.Single(repository.OperationRequests));
        var controller = CreateController(repository, manager.Object);
        var request = new QueueSelectedQuarantineRequest(batchId, [9, 3], "selected-duplicates");

        var first = await controller.QueueSelectedQuarantineAsync(request, CancellationToken.None);
        var second = await controller.QueueSelectedQuarantineAsync(request, CancellationToken.None);

        Assert.Equal(GetAccepted(first).Id, GetAccepted(second).Id);
        var persisted = Assert.Single(repository.OperationRequests);
        using var payload = JsonDocument.Parse(persisted.RequestJson);
        Assert.Equal([3L, 9L], payload.RootElement.GetProperty("selectedFileIds").EnumerateArray().Select(value => value.GetInt64()));
        manager.Verify(taskManager => taskManager.Signal(), Times.Exactly(2));
    }

    [Fact]
    public async Task QueueAllVerifiedQuarantineAsync_ShouldRequireAnExplicitConfirmation()
    {
        var repository = new InMemoryFontRepository();
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());

        var result = await controller.QueueAllVerifiedQuarantineAsync(
            new QueueAllVerifiedQuarantineRequest(42, false, "all-verified"),
            CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Empty(repository.OperationRequests);
    }

    [Fact]
    public async Task QueueSelectedQuarantineAsync_ShouldReturnThePersistedRequestWhenItsAnalysisBecomesStale()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3]);
        Mock<IFontOperationRequestDispatcher> manager = new(MockBehavior.Strict);
        manager.Setup(taskManager => taskManager.Signal());
        var controller = CreateController(repository, manager.Object);
        var request = new QueueSelectedQuarantineRequest(batchId, [3], "retry-after-stale");

        var first = await controller.QueueSelectedQuarantineAsync(request, CancellationToken.None);
        await repository.MarkAnalysisStaleAsync(1, CancellationToken.None);
        var retry = await controller.QueueSelectedQuarantineAsync(request, CancellationToken.None);

        Assert.Equal(GetAccepted(first).Id, GetAccepted(retry).Id);
        Assert.Single(repository.OperationRequests);
        manager.Verify(taskManager => taskManager.Signal(), Times.Exactly(2));
    }

    [Fact]
    public async Task QueueAllVerifiedQuarantineAsync_ShouldReturnThePersistedRequestWhenItsAnalysisBecomesStale()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3]);
        Mock<IFontOperationRequestDispatcher> manager = new(MockBehavior.Strict);
        manager.Setup(taskManager => taskManager.Signal());
        var controller = CreateController(repository, manager.Object);
        var request = new QueueAllVerifiedQuarantineRequest(batchId, true, "all-verified-after-stale");

        var first = await controller.QueueAllVerifiedQuarantineAsync(request, CancellationToken.None);
        await repository.MarkAnalysisStaleAsync(1, CancellationToken.None);
        var retry = await controller.QueueAllVerifiedQuarantineAsync(request, CancellationToken.None);

        Assert.Equal(GetAccepted(first).Id, GetAccepted(retry).Id);
        Assert.Single(repository.OperationRequests);
        manager.Verify(taskManager => taskManager.Signal(), Times.Exactly(2));
    }

    [Theory]
    [InlineData("superseded")]
    [InlineData("stale")]
    [InlineData("emptied")]
    public async Task QueueQuarantine_ShouldRejectAnAnalysisThatNoLongerDescribesThePublishedInventory(string change)
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3], inventoryFileIds: change == "emptied" ? [] : null);
        if (change == "superseded")
        {
            await SeedCurrentAnalysisAsync(repository, [4]);
        }
        else if (change == "stale")
        {
            var batch = await repository.GetAnalysisBatchAsync(batchId, CancellationToken.None);
            await repository.MarkAnalysisStaleAsync(batch!.GenerationId, CancellationToken.None);
        }

        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());

        var selected = await controller.QueueSelectedQuarantineAsync(new QueueSelectedQuarantineRequest(batchId, [3], "selected-" + change), CancellationToken.None);
        var allVerified = await controller.QueueAllVerifiedQuarantineAsync(new QueueAllVerifiedQuarantineRequest(batchId, true, "all-verified-" + change), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(selected.Result);
        Assert.IsType<ConflictObjectResult>(allVerified.Result);
        Assert.Empty(repository.OperationRequests);
    }

    [Fact]
    public async Task QueueRestoreAsync_ShouldReturnThePersistedRequestWhenItsSourceBatchNoLongerValidates()
    {
        var repository = new InMemoryFontRepository();
        var batch = await SeedQuarantineBatchAsync(repository, 9);
        Mock<IFontOperationRequestDispatcher> manager = new(MockBehavior.Strict);
        var dispatcher = new Mock<IFontRestoreRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(item => item.Signal());
        var controller = CreateController(repository, manager.Object, dispatcher.Object);
        var request = new QueueMaintenanceSelectionRequest(batch.Id, [9], "restore-after-change");

        var first = await controller.QueueRestoreAsync(request, CancellationToken.None);
        await repository.UpdateMaintenanceBatchAsync(batch with { Kind = FontOperationKind.NormalizeNames }, CancellationToken.None);
        var retry = await controller.QueueRestoreAsync(request, CancellationToken.None);

        Assert.Equal(GetAccepted(first).Id, GetAccepted(retry).Id);
        Assert.Single(repository.OperationRequests, operation => operation.Kind == FontOperationKind.Restore);
        dispatcher.Verify(item => item.Signal(), Times.Exactly(2));
    }

    // FontNamingTemplateTests covers which templates are valid; the action only passes their errors through
    // beside the canonical default, format version and field catalog, and saves nothing.
    [Fact]
    public void ValidationReturnsTemplateErrorsWithCanonicalCatalogWithoutMutation()
    {
        var repository = new InMemoryFontRepository();
        var manager = new Mock<IFontOperationRequestDispatcher>(MockBehavior.Strict);
        var controller = CreateController(repository, manager.Object);
        var result = controller.ValidateNamingRules(new FontNamingRules("{unknown}", "", false, 1));
        Assert.NotEmpty(result.Errors);
        Assert.Equal(FontNamingRules.DefaultFileNameTemplate, result.DefaultFileNameTemplate);
        Assert.Equal(FontNamingRules.CurrentFormatVersion, result.FormatVersion);
        Assert.Equal(FontNamingFieldCatalog.Fields, result.Fields);
        Assert.Empty(repository.OperationRequests);
    }

    [Fact]
    public async Task DirectoryResultsReturnPersistedWarningsAndRejectOtherBatchKinds()
    {
        var repository = new InMemoryFontRepository();
        var records = new[] { new RenameDirectoryRecord("/fonts/old", "/fonts", RenameDirectoryAction.RemoveEmpty, RenameDirectoryStatus.Warning, false, "permission denied") };
        var batch = await repository.SaveMaintenanceBatchAsync(new MaintenanceBatch { Kind = FontOperationKind.NormalizeNames, SummaryJson = JsonSerializer.Serialize(new { Directories = records }) }, CancellationToken.None);
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());
        var result = Assert.IsType<OkObjectResult>((await controller.GetRenameDirectoriesAsync(batch.Id, CancellationToken.None)).Result);
        var item = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<RenameDirectoryDto>>(result.Value));
        Assert.Equal("/fonts/old", item.Path);
        Assert.Equal("RemoveEmpty", item.Action);
        Assert.Equal("Warning", item.Status);
        Assert.Equal("permission denied", item.Error);
        var other = await repository.SaveMaintenanceBatchAsync(new MaintenanceBatch { Kind = FontOperationKind.Quarantine, SummaryJson = "{}" }, CancellationToken.None);
        Assert.IsType<NotFoundResult>((await controller.GetRenameDirectoriesAsync(other.Id, CancellationToken.None)).Result);
    }

    [Fact]
    public async Task QueueSelectedQuarantineAsync_ShouldRejectFilesThatAreAlreadyQuarantinedOrQueued()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3, 5, 7, 9]);
        await SeedQuarantineBatchAsync(repository, 3, QuarantineItemStatus.Quarantined, DateTimeOffset.UnixEpoch);
        await SeedQuarantineBatchAsync(repository, 5, QuarantineItemStatus.Restored, DateTimeOffset.UnixEpoch);
        // A failed restore keeps its quarantine copy.
        await SeedQuarantineBatchAsync(repository, 7, QuarantineItemStatus.DestinationOccupied, DateTimeOffset.UnixEpoch);
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());
        Task<ActionResult<OperationRequestDto>> QueueAsync(long fileId, string key)
            => controller.QueueSelectedQuarantineAsync(new QueueSelectedQuarantineRequest(batchId, [fileId], key), CancellationToken.None);

        var quarantined = await QueueAsync(3, "again-3");
        var failedRestore = await QueueAsync(7, "again-7");
        var restored = GetAccepted(await QueueAsync(5, "again-5"));
        var first = GetAccepted(await QueueAsync(9, "first-9"));
        var doubleClick = await QueueAsync(9, "second-9");
        var retry = GetAccepted(await QueueAsync(9, "first-9"));

        Assert.Equal([3L], AssertActiveConflict(quarantined));
        Assert.Equal([7L], AssertActiveConflict(failedRestore));
        Assert.Equal([9L], AssertActiveConflict(doubleClick));
        Assert.Equal(first.Id, retry.Id);
        Assert.Equal([restored.Id, first.Id], repository.OperationRequests.Where(request => request.AnalysisBatchId == batchId).Select(request => request.Id));
    }

    [Fact]
    public async Task QueueAllVerifiedQuarantineAsync_ShouldSkipActiveFilesRejectWhenNoneRemainAndKeepRetries()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3, 9]);
        await SeedQuarantineBatchAsync(repository, 3, QuarantineItemStatus.Quarantined, DateTimeOffset.UnixEpoch);
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());
        Task<ActionResult<OperationRequestDto>> QueueAsync(string key)
            => controller.QueueAllVerifiedQuarantineAsync(new QueueAllVerifiedQuarantineRequest(batchId, true, key), CancellationToken.None);

        var first = GetAccepted(await QueueAsync("all-first"));
        var second = await QueueAsync("all-second");
        var retry = GetAccepted(await QueueAsync("all-first"));

        var persisted = Assert.Single(repository.OperationRequests, request => request.Id == first.Id);
        using var payload = JsonDocument.Parse(persisted.RequestJson);
        Assert.Equal([9L], payload.RootElement.GetProperty("selectedFileIds").EnumerateArray().Select(value => value.GetInt64()));
        Assert.Equal([3L, 9L], AssertActiveConflict(second));
        Assert.Equal(first.Id, retry.Id);
        Assert.Equal(0, (await new FontManagementQuery(repository).GetOverviewAsync(CancellationToken.None)).EligibleQuarantineCount);
    }

    [Fact]
    public async Task QueueQuarantine_ShouldReadOnlyCandidateFilesInsteadOfTheWholeAnalysis()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3, 9]);
        repository.ThrowOnFullAnalysisReads = true;
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());

        GetAccepted(await controller.QueueSelectedQuarantineAsync(new QueueSelectedQuarantineRequest(batchId, [3], "targeted-selected"), CancellationToken.None));
        GetAccepted(await controller.QueueAllVerifiedQuarantineAsync(new QueueAllVerifiedQuarantineRequest(batchId, true, "targeted-all"), CancellationToken.None));
        var unknown = await controller.QueueSelectedQuarantineAsync(new QueueSelectedQuarantineRequest(batchId, [4], "targeted-unknown"), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(unknown.Result);
        Assert.Equal(2, repository.OperationRequests.Count);
    }

    [Fact]
    public async Task IdentifierRoutes_ShouldAnswerNotFoundOrBadRequestForNonPositiveIdentifiersWithoutReadingTheDatabase()
    {
        // A strict reader fails the test if any of these requests reach the database, which rejects such identifiers.
        var reader = new Mock<IFontManagementReader>(MockBehavior.Strict);
        var controller = CreateController(new InMemoryFontRepository(), Mock.Of<IFontOperationRequestDispatcher>(), reader: reader.Object);

        var export = await controller.ExportAsync(0, CancellationToken.None);
        var negativeExport = await controller.ExportAsync(-4, CancellationToken.None);
        var group = await controller.GetGroupDetailAsync(0, 3, CancellationToken.None);
        var groupId = await controller.GetGroupDetailAsync(3, 0, CancellationToken.None);
        var operation = await controller.GetOperationAsync(0, CancellationToken.None);

        Assert.Equal("invalid-analysis-batch", ReadCode(Assert.IsType<BadRequestObjectResult>(export).Value));
        Assert.IsType<BadRequestObjectResult>(negativeExport);
        Assert.IsType<NotFoundResult>(group.Result);
        Assert.IsType<NotFoundResult>(groupId.Result);
        Assert.IsType<NotFoundResult>(operation.Result);
    }

    [Fact]
    public async Task ExportAsync_ShouldStreamTheReportAsAJsonAttachment()
    {
        var repository = new InMemoryFontRepository();
        var batchId = await SeedCurrentAnalysisAsync(repository, [3]);
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());
        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;

        var result = await controller.ExportAsync(batchId, CancellationToken.None);
        Assert.IsNotType<FileContentResult>(result);
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));

        var batch = await repository.GetAnalysisBatchAsync(batchId, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(batch), System.Text.Encoding.UTF8.GetString(body.ToArray()));
        Assert.Equal("application/json", http.Response.ContentType);
        Assert.StartsWith("attachment", http.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
        Assert.Contains($"font-analysis-{batchId}.json", http.Response.Headers.ContentDisposition.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueueAnalyzeAsync_ShouldJoinAWaitingAnalysisAndQueueOneFollowUpBehindARunningOne()
    {
        var repository = new InMemoryFontRepository();
        var dispatcher = new Mock<IFontOperationRequestDispatcher>();
        var controller = CreateController(repository, dispatcher.Object);
        Task<ActionResult<OperationRequestDto>> AnalyzeAsync(string key) => controller.QueueAnalyzeAsync(new QueueTaskRequest(key), CancellationToken.None);

        var first = GetAccepted(await AnalyzeAsync("analyze-first"));
        var second = GetAccepted(await AnalyzeAsync("analyze-second"));
        var claimed = await repository.ClaimNextOperationAsync(FontOperationKind.Analyze, CancellationToken.None);
        var whileRunning = GetAccepted(await AnalyzeAsync("analyze-third"));
        var againWhileRunning = GetAccepted(await AnalyzeAsync("analyze-fourth"));
        await repository.UpdateOperationAsync(claimed! with { Status = OperationRequestStatus.Complete, CompletedUtc = DateTimeOffset.UtcNow }, CancellationToken.None);
        var afterwards = GetAccepted(await AnalyzeAsync("analyze-fifth"));
        var purge = GetAccepted(await controller.QueuePurgeAsync(new QueueTaskRequest("purge-first"), CancellationToken.None));
        var otherPurge = GetAccepted(await controller.QueuePurgeAsync(new QueueTaskRequest("purge-second"), CancellationToken.None));

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Id, whileRunning.Id);
        Assert.Equal(OperationRequestStatus.Pending, whileRunning.Status);
        Assert.Equal(whileRunning.Id, againWhileRunning.Id);
        Assert.Equal(whileRunning.Id, afterwards.Id);
        Assert.NotEqual(purge.Id, otherPurge.Id);
        Assert.Equal(2, repository.OperationRequests.Count(request => request.Kind == FontOperationKind.Analyze));
        dispatcher.Verify(item => item.Signal(), Times.Exactly(7));
    }

    [Fact]
    public async Task GetActiveOperationsAsync_ShouldListPendingAndRunningOperationsNewestFirst()
    {
        var repository = new InMemoryFontRepository();
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());
        var running = GetAccepted(await controller.QueuePurgeAsync(new QueueTaskRequest("active-running"), CancellationToken.None));
        await repository.ClaimNextOperationAsync(FontOperationKind.Purge, CancellationToken.None);
        var done = GetAccepted(await controller.QueueRebuildDerivedDataAsync(new QueueTaskRequest("active-done"), CancellationToken.None));
        await repository.UpdateOperationAsync(repository.OperationRequests.Single(request => request.Id == done.Id) with { Status = OperationRequestStatus.Complete }, CancellationToken.None);
        var pending = GetAccepted(await controller.QueueAnalyzeAsync(new QueueTaskRequest("active-pending"), CancellationToken.None));
        for (var index = 0; index < FontManagementController.MaximumActiveOperations; index++)
        {
            await repository.CreateOperationRequestAsync(new OperationRequest { Kind = FontOperationKind.Purge, Status = OperationRequestStatus.Complete, IdempotencyKey = "old-" + index, RequestJson = "{}", CreatedUtc = DateTimeOffset.UnixEpoch }, CancellationToken.None);
        }

        var active = await controller.GetActiveOperationsAsync(CancellationToken.None);

        Assert.Equal([pending.Id, running.Id], active.Select(operation => operation.Id));
        Assert.Equal([OperationRequestStatus.Pending, OperationRequestStatus.Running], active.Select(operation => operation.Status));
    }

    [Fact]
    public void Constructor_ShouldRejectAMissingCandidateRefreshQueue()
    {
        var repository = new InMemoryFontRepository();
        var controller = CreateController(repository, Mock.Of<IFontOperationRequestDispatcher>());
        var candidates = new FontRenameCandidateService(repository, new FontRenamePlanner(new PhysicalFontRenameDirectoryOperations()), () => new(FontNamingRules.DefaultFileNameTemplate, "", false), () => new FontDirectoryPolicyResolver(Path.GetTempPath(), null, null, false), TimeProvider.System, new PhysicalQuarantineFileSystem(), new PhysicalFontRenameDirectoryOperations(), new FontMaintenanceCoordinator());

        Assert.NotNull(controller);
        Assert.Equal("candidateRefreshQueue", Assert.Throws<ArgumentNullException>(() => new FontManagementController(
            new FontManagementQuery(repository), new FontOperationRequestStore(repository, TimeProvider.System), repository,
            Mock.Of<IFontOperationRequestDispatcher>(), Mock.Of<IFontRestoreRequestDispatcher>(), candidates, null!)).ParamName);
    }

    private static long[] AssertActiveConflict(ActionResult<OperationRequestDto> result)
    {
        var value = Assert.IsType<ConflictObjectResult>(result.Result).Value;
        Assert.Equal("quarantine-already-active", ReadCode(value));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return [.. json.RootElement.GetProperty("fileIds").EnumerateArray().Select(id => id.GetInt64())];
    }

    private static string? ReadCode(object? value)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return json.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static FontManagementController CreateController(InMemoryFontRepository repository, IFontOperationRequestDispatcher taskManager, IFontRestoreRequestDispatcher? restoreDispatcher = null, Func<FontNamingRules>? rules = null, FontRenameCandidateRefreshQueue? queue = null, IFontManagementReader? reader = null)
    {
        var requestStore = new FontOperationRequestStore(repository, TimeProvider.System);
        var candidates = new FontRenameCandidateService(repository, new FontRenamePlanner(new PhysicalFontRenameDirectoryOperations()), () => rules?.Invoke() ?? new(FontNamingRules.DefaultFileNameTemplate, "", false), () => new FontDirectoryPolicyResolver(Path.GetTempPath(), null, null, false), TimeProvider.System, new PhysicalQuarantineFileSystem(), new PhysicalFontRenameDirectoryOperations(), new FontMaintenanceCoordinator());
        var refreshQueue = queue ?? new FontRenameCandidateRefreshQueue(repository, () => rules?.Invoke() ?? new(FontNamingRules.DefaultFileNameTemplate, "", false), candidates.ReadRequirements, TimeProvider.System);
        return new FontManagementController(new FontManagementQuery(reader ?? repository), requestStore, reader ?? repository, taskManager, restoreDispatcher ?? Mock.Of<IFontRestoreRequestDispatcher>(), candidates, refreshQueue);
    }

    private static OperationRequestDto GetAccepted(ActionResult<OperationRequestDto> result)
    {
        var accepted = Assert.IsType<AcceptedResult>(result.Result);
        return Assert.IsType<OperationRequestDto>(accepted.Value);
    }

    private static async Task<long> SeedCurrentAnalysisAsync(InMemoryFontRepository repository, IReadOnlyList<long> candidateFileIds, IReadOnlyList<long>? inventoryFileIds = null)
    {
        var generationId = await repository.BeginGenerationAsync(Jellyfin.Plugin.AssSubsetter.Fonts.Inventory.FontAnalysisInputSnapshot.Empty, [], CancellationToken.None);
        FontFileRecord[] files =
        [
            .. (inventoryFileIds ?? candidateFileIds).Select(fileId => new FontFileRecord
            {
                Id = fileId,
                GenerationId = generationId,
                Path = $"font-{fileId}.ttf",
                NormalizedPath = $"FONT-{fileId}.TTF",
                PhysicalIdentity = $"physical-{fileId}",
                Sha256 = new byte[] { 1 },
                Health = FontFileHealth.Healthy,
                Faces =
                [
                    new FontFaceRecord
                    {
                        Id = fileId * 10,
                        FaceIndex = 0,
                        StrictFingerprint = new byte[] { 2 },
                        FamilyName = "Example",
                        StyleName = "Regular",
                        Names = ["Example"],
                        Technology = "TrueType"
                    }
                ]
            })
        ];
        await repository.WriteInventoryAsync(generationId, files, CancellationToken.None);

        var batch = await repository.PublishAnalysisAsync(new AnalysisBatch
        {
            GenerationId = generationId,
            Status = AnalysisBatchStatus.Complete,
            EvidenceVersion = 1,
            StartedUtc = DateTimeOffset.UtcNow,
            CompletedUtc = DateTimeOffset.UtcNow,
            SummaryJson = "{}",
            Groups =
            [
                new DuplicateGroupRecord
                {
                    RetainedFaceId = 1,
                    EvidenceJson = "{}",
                    Members =
                    [
                        .. candidateFileIds.Select(fileId => new DuplicateGroupMemberRecord
                        {
                            FaceId = fileId * 10,
                            FileId = fileId,
                            Decision = DuplicateGroupMemberDecision.QuarantineCandidate,
                            ScoreJson = "{}",
                            Reason = "candidate"
                        })
                    ]
                }
            ]
        }, CancellationToken.None);
        return batch.Id;
    }

    private static async Task<MaintenanceBatch> SeedQuarantineBatchAsync(InMemoryFontRepository repository, long fileId, QuarantineItemStatus status = QuarantineItemStatus.Pending, DateTimeOffset? quarantinedUtc = null)
    {
        var operation = await repository.CreateOperationRequestAsync(new OperationRequest
        {
            Kind = FontOperationKind.Quarantine,
            Status = OperationRequestStatus.Complete,
            IdempotencyKey = "quarantine-source-" + fileId,
            RequestJson = "{}",
            CreatedUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);
        return await repository.SaveMaintenanceBatchAsync(new MaintenanceBatch
        {
            OperationRequestId = operation.Id,
            Kind = FontOperationKind.Quarantine,
            Status = MaintenanceBatchStatus.Complete,
            StartedUtc = DateTimeOffset.UtcNow,
            SummaryJson = "{}",
            Items =
            [
                new QuarantineItemRecord
                {
                    FileId = fileId,
                    SourcePath = "source.ttf",
                    StagingPath = "staging.ttf",
                    QuarantinePath = "quarantine.ttf",
                    Sha256 = new byte[] { 1 },
                    Status = status,
                    QuarantinedUtc = quarantinedUtc
                }
            ]
        }, CancellationToken.None);
    }
}
