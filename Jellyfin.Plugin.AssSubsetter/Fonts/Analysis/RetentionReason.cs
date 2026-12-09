using System;
using System.Collections.Generic;
using System.Globalization;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>
///     Why the retention selector kept or replaced a file. Reports persist <see cref="Text" />, while the management
///     page translates <see cref="Code" />, so rewording a reason here cannot silently break its translations.
/// </summary>
/// <param name="Code">A stable reason code, or <see langword="null" /> for text this version does not produce.</param>
/// <param name="ReplacementFileId">The retained file that directly replaces this one, for a direct replacement.</param>
/// <param name="Text">The persisted English reason.</param>
public sealed record RetentionReason(string? Code, long? ReplacementFileId, string Text)
{
    /// <summary>The file was kept by quality score and deterministic tie-breaks.</summary>
    public const string QualityCode = "quality";

    /// <summary>The file was kept because its directory is protected.</summary>
    public const string ProtectedDirectoryCode = "protectedDirectory";

    /// <summary>The file was kept because linked paths are never cleanup candidates.</summary>
    public const string LinkedPathCode = "linkedPath";

    /// <summary>The file was kept because its classification evidence is incomplete.</summary>
    public const string IncompleteEvidenceCode = "incompleteEvidence";

    /// <summary>The file was kept because it is in use and no maintenance lease is available.</summary>
    public const string NoMaintenanceLeaseCode = "noMaintenanceLease";

    /// <summary>The file is directly replaced by the retained file <see cref="ReplacementFileId" />.</summary>
    public const string DirectReplacementCode = "directReplacement";

    private const string DirectReplacementPrefix = "Directly replaced by retained file ";

    /// <summary>Gets every reason code the retention selector produces.</summary>
    public static IReadOnlyList<string> Codes { get; } =
        [QualityCode, ProtectedDirectoryCode, LinkedPathCode, IncompleteEvidenceCode, NoMaintenanceLeaseCode, DirectReplacementCode];

    /// <summary>Gets the reason for a file kept by quality score.</summary>
    public static RetentionReason Quality { get; } = new(QualityCode, null, "Selected by quality and deterministic tie-breaks.");

    /// <summary>Gets the reason for a file kept because its directory is protected.</summary>
    public static RetentionReason ProtectedDirectory { get; } = new(ProtectedDirectoryCode, null, "Retained because its directory is protected.");

    /// <summary>Gets the reason for a file kept because it is reached through a link.</summary>
    public static RetentionReason LinkedPath { get; } = new(LinkedPathCode, null, "Retained because linked paths are not cleanup candidates.");

    /// <summary>Gets the reason for a file kept because its classification evidence is incomplete.</summary>
    public static RetentionReason IncompleteEvidence { get; } = new(IncompleteEvidenceCode, null, "Retained because complete classification evidence is unavailable.");

    /// <summary>Gets the reason for a file kept because no maintenance lease is available.</summary>
    public static RetentionReason NoMaintenanceLease { get; } = new(NoMaintenanceLeaseCode, null, "Retained because no maintenance lease is available.");

    /// <summary>Creates the reason for a file directly replaced by a retained file.</summary>
    /// <param name="replacementFileId">The retained replacement file.</param>
    /// <returns>The direct-replacement reason.</returns>
    public static RetentionReason DirectReplacement(long replacementFileId)
        => new(DirectReplacementCode, replacementFileId, string.Create(CultureInfo.InvariantCulture, $"{DirectReplacementPrefix}{replacementFileId}."));

    /// <summary>Recovers the reason behind persisted text; text this version does not produce keeps its wording without a code.</summary>
    /// <param name="text">The persisted reason text.</param>
    /// <returns>The recognized reason, or a reason with a <see langword="null" /> code.</returns>
    public static RetentionReason FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReadOnlySpan<RetentionReason> reasons = [Quality, ProtectedDirectory, LinkedPath, IncompleteEvidence, NoMaintenanceLease];
        foreach (var reason in reasons)
        {
            if (string.Equals(reason.Text, text, StringComparison.Ordinal))
            {
                return reason;
            }
        }

        if (text.StartsWith(DirectReplacementPrefix, StringComparison.Ordinal)
            && long.TryParse(text.AsSpan(DirectReplacementPrefix.Length).TrimEnd('.'), NumberStyles.None, CultureInfo.InvariantCulture, out var fileId)
            && DirectReplacement(fileId) is { } replacement
            && string.Equals(replacement.Text, text, StringComparison.Ordinal))
        {
            return replacement;
        }

        return new RetentionReason(null, null, text);
    }
}
