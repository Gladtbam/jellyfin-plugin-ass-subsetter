using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

/// <summary>Runs the inventory analysis and publication protocol without owning task authorization or mutual exclusion.</summary>
public sealed class FontAnalysisWorkflow
{
    private readonly IFontRepository _repository;
    private readonly ILogger _logger;
    private readonly Func<IProgress<double>?, bool, CancellationToken, Task<FontInventoryScanResult>> _refresh;
    private readonly Func<long, IProgress<double>?, CancellationToken, Task<AnalysisBatch>> _analyze;
    private readonly Func<AnalysisBatch, FontRenameCandidatePreparation?, CancellationToken, Task<AnalysisBatch>> _publish;
    private readonly Func<FontInventoryScanResult, IProgress<double>?, CancellationToken, Task> _validate;
    private readonly Func<AnalysisBatch, CancellationToken, Task<FontRenameCandidatePreparation>>? _prepare;
    private readonly Func<long, CancellationToken, Task>? _repairCandidates;
    private readonly Func<CancellationToken, Task<bool>>? _ensureRuntimeSnapshot;

    /// <summary>Initializes a new instance of the <see cref="FontAnalysisWorkflow"/> class.</summary>
    /// <param name="repository">The versioned font catalog.</param>
    /// <param name="fontLibrary">The inventory and publication owner.</param>
    /// <param name="analyzer">The duplicate analysis engine.</param>
    /// <param name="candidateService">The rename candidate lifecycle.</param>
    /// <param name="logger">The analysis stage logger.</param>
    public FontAnalysisWorkflow(IFontRepository repository, RuntimeFontLibrary fontLibrary, FontDuplicateAnalyzer analyzer, FontRenameCandidateService candidateService, ILogger<FontAnalysisWorkflow> logger)
        : this(
            repository,
            (fontLibrary ?? throw new ArgumentNullException(nameof(fontLibrary))).StageInventoryAsync,
            (analyzer ?? throw new ArgumentNullException(nameof(analyzer))).AnalyzeAsync,
            (batch, prepared, token) => fontLibrary.PublishAnalyzedGenerationAsync(batch, token, prepared),
            (scan, progress, token) => fontLibrary.ValidatePublicationInputsAsync(scan, token, progress),
            (candidateService ?? throw new ArgumentNullException(nameof(candidateService))).PrepareForPublicationAsync,
            repairCandidates: async (requestId, token) =>
            {
                var context = await repository.GetRenameCandidateContextAsync(candidateService.ReadRequirements(), token).ConfigureAwait(false);
                if (!context.IsCurrent && !(context.State?.Status is FontRenameCandidateGenerationStatus.Pending or FontRenameCandidateGenerationStatus.Running
                    && context.State.OperationRequestId > requestId))
                {
                    try
                    {
                        await candidateService.RebuildCurrentAsync(requestId, token).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        var latest = await repository.GetRenameCandidateContextAsync(candidateService.ReadRequirements(), token).ConfigureAwait(false);
                        if (latest.State?.OperationRequestId > requestId)
                        {
                            return;
                        }

                        throw;
                    }
                }
            },
            ensureRuntimeSnapshot: fontLibrary.EnsurePublishedSnapshotLoadedAsync,
            logger: logger)
    {
    }

    internal FontAnalysisWorkflow(
        IFontRepository repository,
        Func<IProgress<double>?, bool, CancellationToken, Task<FontInventoryScanResult>> refresh,
        Func<long, IProgress<double>?, CancellationToken, Task<AnalysisBatch>> analyze,
        Func<AnalysisBatch, FontRenameCandidatePreparation?, CancellationToken, Task<AnalysisBatch>> publish,
        Func<FontInventoryScanResult, IProgress<double>?, CancellationToken, Task>? validate = null,
        Func<AnalysisBatch, CancellationToken, Task<FontRenameCandidatePreparation>>? prepare = null,
        Func<long, CancellationToken, Task>? repairCandidates = null,
        ILogger? logger = null,
        Func<CancellationToken, Task<bool>>? ensureRuntimeSnapshot = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _analyze = analyze ?? throw new ArgumentNullException(nameof(analyze));
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
        _validate = validate ?? ((_, _, _) => Task.CompletedTask);
        _prepare = prepare;
        _repairCandidates = repairCandidates;
        _ensureRuntimeSnapshot = ensureRuntimeSnapshot;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Analyzes or reuses inventory while the caller holds the maintenance execution slot.</summary>
    /// <param name="operationRequestId">The request identity used for candidate ordering and logging.</param>
    /// <param name="forceRebuild">Whether to rebuild derived evidence.</param>
    /// <param name="progress">Receives analysis stage progress.</param>
    /// <param name="cancellationToken">Cancels work before publication.</param>
    /// <param name="stageEntered">Receives the name of each stage before it runs.</param>
    /// <returns>The analyzed or reused batch and scan.</returns>
    internal async Task<(long BatchId, AnalysisBatchStatus Status, FontInventoryScanResult Scan)> RunAsync(
        long operationRequestId, bool forceRebuild, IProgress<double> progress, CancellationToken cancellationToken, Action<string>? stageEntered = null)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var stopwatch = Stopwatch.StartNew();
        void LogStage(string stage)
        {
            // Recorded before the stage runs, so a crash inside it names the stage.
            stageEntered?.Invoke(stage);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Font analysis stage. RequestId: {RequestId}; Stage: {Stage}; ElapsedMs: {ElapsedMs}.", operationRequestId, stage, stopwatch.ElapsedMilliseconds);
            }
        }

        LogStage("inventory-scan");
        var scan = await _refresh(new ScaledProgress(progress, 0, 60), forceRebuild, cancellationToken).ConfigureAwait(false);
        var generationId = scan.GenerationId;
        if (!scan.HasChanges)
        {
            LogStage("validate-reused-inputs");
            await _validate(scan, new ScaledProgress(progress, 60, 95), cancellationToken).ConfigureAwait(false);
            var current = await _repository.GetPublishedAnalysisForReuseAsync(validateFaceScores: false, cancellationToken).ConfigureAwait(false);
            if (current.BatchId is not long reusedBatchId)
            {
                throw new InvalidOperationException("The reused analysis is no longer available.");
            }

            if (current.GenerationId != generationId || current.EvidenceVersion != FontDuplicateAnalyzer.CurrentEvidenceVersion
                || current.Input != scan.Input || (scan.ReusedAnalysisBatchId is long scannedBatchId && scannedBatchId != reusedBatchId))
            {
                throw new InvalidOperationException("The publication changed before its analysis could be reused.");
            }

            if (_ensureRuntimeSnapshot is not null && await _ensureRuntimeSnapshot(cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("[AssSubsetter] Loaded the published fonts for subtitles, which startup had not. GenerationId: {GenerationId}.", generationId);
            }

            if (_repairCandidates is not null)
            {
                LogStage("repair-rename-candidates");
                await _repairCandidates(operationRequestId, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Analysis reused. RequestId: {RequestId}; GenerationId: {GenerationId}; BatchId: {BatchId}; ElapsedMs: {ElapsedMs}.", operationRequestId, generationId, reusedBatchId, stopwatch.ElapsedMilliseconds);
            }

            return (reusedBatchId, AnalysisBatchStatus.Complete, scan);
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(60);
        LogStage("duplicate-analysis");
        var batch = await _analyze(generationId, new ScaledProgress(progress, 60, 85), cancellationToken).ConfigureAwait(false);
        if (batch.Status == AnalysisBatchStatus.Complete)
        {
            progress.Report(85);
            LogStage("prepare-rename-candidates");
            var prepared = _prepare is null ? null : await _prepare(batch, cancellationToken).ConfigureAwait(false);
            progress.Report(90);
            LogStage("validate-publication-inputs");
            await _validate(scan, new ScaledProgress(progress, 90, 97), cancellationToken).ConfigureAwait(false);
            progress.Report(97);
            LogStage("publish-analysis");
            batch = await _publish(batch, prepared, cancellationToken).ConfigureAwait(false);
            progress.Report(99);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Analysis published. RequestId: {RequestId}; GenerationId: {GenerationId}; BatchId: {BatchId}; ChangeReasons: {ChangeReasons}; Relations: {RelationCount}; RenameCandidates: {CandidateCount}; ElapsedMs: {ElapsedMs}.", operationRequestId, generationId, batch.Id, string.Join(",", scan.ChangeReasons), batch.Relations.Count, prepared?.Items.Count ?? 0, stopwatch.ElapsedMilliseconds);
            }
        }

        return (batch.Id, batch.Status, scan);
    }
}
