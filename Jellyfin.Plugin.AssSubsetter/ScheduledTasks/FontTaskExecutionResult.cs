using System;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

/// <summary>Summarizes one scheduled font-maintenance invocation without emitting a detailed report to the Jellyfin log.</summary>
/// <param name="BatchId">The persisted analysis or maintenance batch identifier when one was produced.</param>
/// <param name="Outcome">How the invocation ended.</param>
/// <param name="OperationRequestId">The persisted operation-request identifier when work was claimed.</param>
public sealed record FontTaskExecutionResult(long? BatchId, FontTaskOutcome Outcome, long? OperationRequestId = null)
{
    /// <summary>Gets a value indicating whether claimed work stopped before it completed, which fails or cancels the scheduled task.</summary>
    public bool IsIncomplete => Outcome is FontTaskOutcome.Running or FontTaskOutcome.Failed or FontTaskOutcome.Cancelled or FontTaskOutcome.Stale;

    internal static FontTaskOutcome FromBatch(AnalysisBatchStatus status) => status switch
    {
        AnalysisBatchStatus.Running => FontTaskOutcome.Running,
        AnalysisBatchStatus.Complete => FontTaskOutcome.Complete,
        AnalysisBatchStatus.Stale => FontTaskOutcome.Stale,
        AnalysisBatchStatus.Failed => FontTaskOutcome.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown analysis batch status.")
    };

    internal static FontTaskOutcome FromBatch(MaintenanceBatchStatus status) => status switch
    {
        MaintenanceBatchStatus.Running => FontTaskOutcome.Running,
        MaintenanceBatchStatus.Complete => FontTaskOutcome.Complete,
        MaintenanceBatchStatus.Partial => FontTaskOutcome.Partial,
        MaintenanceBatchStatus.Failed => FontTaskOutcome.Failed,
        MaintenanceBatchStatus.Cancelled => FontTaskOutcome.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown maintenance batch status.")
    };
}
