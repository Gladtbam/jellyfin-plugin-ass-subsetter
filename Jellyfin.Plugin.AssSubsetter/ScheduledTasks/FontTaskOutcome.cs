namespace Jellyfin.Plugin.AssSubsetter.ScheduledTasks;

/// <summary>How one font-maintenance invocation ended.</summary>
public enum FontTaskOutcome
{
    /// <summary>The batch was interrupted and remains resumable.</summary>
    Running,

    /// <summary>The claimed work completed.</summary>
    Complete,

    /// <summary>The maintenance batch completed with skipped or failed items.</summary>
    Partial,

    /// <summary>The claimed work failed.</summary>
    Failed,

    /// <summary>The maintenance batch was cancelled.</summary>
    Cancelled,

    /// <summary>The analysis batch no longer matches the published inventory.</summary>
    Stale,

    /// <summary>Another font task holds the shared execution slot, so nothing ran.</summary>
    TaskActive,

    /// <summary>Every scheduled stage is disabled, so nothing ran.</summary>
    AllStagesDisabled,

    /// <summary>No request of the requested kind was waiting.</summary>
    RequestMissing,

    /// <summary>The matching request is already being executed.</summary>
    RequestActive,

    /// <summary>The scheduled quarantine request for the latest analysis was already processed.</summary>
    RequestAlreadyProcessed,

    /// <summary>Analysis completed and found inventory changes.</summary>
    Analyzed,

    /// <summary>Analysis completed without inventory changes.</summary>
    NoChanges,

    /// <summary>No complete analysis exists to quarantine from.</summary>
    AnalysisMissing,

    /// <summary>The latest analysis no longer matches the published inventory.</summary>
    AnalysisStale,

    /// <summary>The latest analysis has no quarantine candidates.</summary>
    NoCandidates,

    /// <summary>Expired quarantined files were purged.</summary>
    Purged,

    /// <summary>No file needs a rename.</summary>
    RenameCandidatesEmpty,

    /// <summary>The rename-candidate refresh was replaced by newer inputs.</summary>
    Superseded,

    /// <summary>The rename-candidate refresh reused a calculation that had already finished.</summary>
    ReusedCalculation
}
