using System;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

/// <summary>Decides which rename candidates and refresh requests belong to the published analysis, whatever stores them.</summary>
internal static class FontRenameCandidateRules
{
    // Reads what a refresh request was asked to calculate.
    internal static FontRenameCandidateRefreshPayload ParseRefresh(string json)
        => JsonSerializer.Deserialize<FontRenameCandidateRefreshPayload>(json, JsonSerializerOptions.Web) ?? throw new InvalidOperationException("Invalid candidate refresh request.");

    // Whether a refresh request still describes the published analysis and the naming inputs in use.
    internal static bool MatchesPublication(FontRenameCandidateReadContext context, FontRenameCandidateRefreshPayload payload, FontRenameCandidateReadRequirements requirements)
        => context.Publication is { } publication && publication.GenerationId == payload.GenerationId && publication.AnalysisBatchId == payload.AnalysisBatchId
            && publication.Matches(requirements) && payload.RuleFingerprint == requirements.RuleFingerprint
            && payload.CalculatorVersion == requirements.CalculatorVersion;

    // Decides whether the stored candidates may be used with the published analysis and the naming inputs in use.
    internal static FontRenameCandidateReadContext Evaluate(FontPublishedAnalysisContext? publication, FontRenameCandidateState? state, FontRenameCandidateReadRequirements requirements)
    {
        var compatible = publication is not null && state is not null
            && publication.GenerationId == state.GenerationId && publication.AnalysisBatchId == state.AnalysisBatchId
            && publication.Matches(requirements)
            && state.RuleFingerprint == requirements.RuleFingerprint && state.RuleFingerprint == state.Rules.GetFingerprint()
            && state.CalculatorVersion == requirements.CalculatorVersion;
        if (state is not null && !compatible)
        {
            state = state with { Status = FontRenameCandidateGenerationStatus.Stale };
        }

        var current = compatible && state!.Status == FontRenameCandidateGenerationStatus.Ready;
        var reason = current
            ? null
            : publication is null
                ? "A complete current font analysis is required."
                : state is null
                    ? "Rename candidates have not been generated."
                    : state.Status == FontRenameCandidateGenerationStatus.Failed
                        ? state.Error ?? "Rename candidate generation failed."
                        : "Rename candidates are " + state.Status.ToString().ToLowerInvariant() + ".";
        return new(publication, state, current, reason);
    }

    // Rejects a calculated result whose publication or inputs changed while it was calculated.
    internal static void ValidateWrite(FontRenameCandidateReadContext context, FontRenameCandidateState state, FontRenameCandidateReadRequirements requirements)
    {
        if (!Evaluate(context.Publication, state with { Status = FontRenameCandidateGenerationStatus.Ready }, requirements).IsCurrent)
        {
            throw new InvalidOperationException("The rename candidate publication or compatible inputs changed.");
        }
    }

    // Rejects candidates that were not prepared for the analysis they are published with.
    internal static void ValidatePreparation(AnalysisBatch batch, FontRenameCandidatePreparation preparation)
    {
        var state = preparation.State;
        if (state.GenerationId != batch.GenerationId || state.AnalysisBatchId != 0
            || state.OperationRequestId is not null || state.RuleFingerprint != state.Rules.GetFingerprint()
            || state.Status is not (FontRenameCandidateGenerationStatus.Ready or FontRenameCandidateGenerationStatus.Failed or FontRenameCandidateGenerationStatus.Stale)
            || (state.Status != FontRenameCandidateGenerationStatus.Ready && preparation.Items.Count != 0)
            || preparation.Items.Any(item => item.File.GenerationId != batch.GenerationId))
        {
            throw new InvalidOperationException("Rename candidate preparation does not belong to the new analysis.");
        }
    }

    // Rejects a filename status that no list shows.
    internal static void ValidateStatusFilter(string status)
    {
        if (status is not "pending" and not "skipped" and not "failed" and not "renamed" and not "rolledback")
        {
            throw new ArgumentException("Unknown filename status filter.", nameof(status));
        }
    }
}
