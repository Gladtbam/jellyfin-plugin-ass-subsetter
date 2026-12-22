using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Contains immutable authorization and the latest durable rename state.</summary>
/// <param name="Request">The immutable authorized operation.</param>
/// <param name="Batch">The latest durable per-item states.</param>
/// <param name="RefreshRequired">Whether a moved path still requires catalog refresh.</param>
public sealed record RenameManifest(OperationRequest Request, MaintenanceBatch Batch, bool RefreshRequired)
{
    // Keyed by the request text instance, which every copy of a manifest shares, so a batch parses its authorization once
    // rather than on every save.
    private static readonly ConditionalWeakTable<string, StrongBox<long>> _sourceBatchIds = new();

    /// <summary>Gets the immutable rules used for this execution.</summary>
    public FontNamingRules Rules { get; init; } = new(FontNamingRules.DefaultFileNameTemplate, string.Empty, false);

    /// <summary>Gets the immutable rule digest.</summary>
    public string RuleFingerprint { get; init; } = string.Empty;

    /// <summary>Gets the durable directory intent and result journal.</summary>
    public IReadOnlyList<RenameDirectoryRecord> Directories { get; init; } = [];

    /// <summary>Gets the analysis batch that authorized a rename, or the rename batch that a rollback undoes.</summary>
    [JsonIgnore]
    internal long SourceBatchId
    {
        get
        {
            if (!_sourceBatchIds.TryGetValue(Request.RequestJson, out var sourceBatchId))
            {
                sourceBatchId = new(Request.Kind == FontOperationKind.NormalizeNames
                    ? FontOperationRequestPayloadCodec.ParseRenameExecution(Request.RequestJson).AnalysisBatchId
                    : FontOperationRequestPayloadCodec.ParseSelection(Request.RequestJson).BatchId);
                _sourceBatchIds.AddOrUpdate(Request.RequestJson, sourceBatchId);
            }

            return sourceBatchId.Value;
        }
    }

    /// <summary>Returns this manifest with its batch summary derived from the request, rules and directory journal.</summary>
    /// <returns>The manifest with a current batch summary.</returns>
    internal RenameManifest WithSummary()
        => this with { Batch = Batch with { SummaryJson = JsonSerializer.Serialize(new { SourceBatchId, RefreshRequired, Rules, RuleFingerprint, Directories }) } };
}
