using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>The metadata used to select a report page and its snapshot-scoped evidence reader.</summary>
internal sealed record FontReportSnapshot(
    long BatchId,
    IReadOnlyList<FontReportSnapshot.FontReportRelation> Relations,
    IReadOnlyList<FontReportSnapshot.FontReportGroup> Groups,
    IReadOnlyList<FontReportSnapshot.FontReportFile> Files,
    Func<long[], long[], CancellationToken, Task<FontReportSnapshot.FontReportEvidence>> LoadEvidenceAsync)
{
    /// <summary>Gets an object shared by every snapshot that carries these same relations, groups, and files.</summary>
    /// <remarks>
    /// Null when they were read for this snapshot alone. A reader that keeps a report's metadata between reads sets it, so
    /// work derived only from that metadata can be kept for as long as the reader keeps it.
    /// </remarks>
    internal object? MetadataKey { get; init; }

    internal readonly record struct FontReportRelation(
        long Id,
        long LeftFaceId,
        long RightFaceId,
        FontRelationshipKind RelationshipKind,
        FontReplacementDirection ReplacementDirection);

    internal readonly record struct FontReportMember(long FaceId, long FileId, DuplicateGroupMemberDecision Decision, string Reason);

    internal readonly record struct FontReportFace(long Id, string Technology);

    internal sealed record FontReportGroup(long Id, long ReclaimableBytes, IReadOnlyList<FontReportMember> Members);

    internal sealed record FontReportFile(long Id, string Path, FontFileHealth Health, string? Error, IReadOnlyList<FontReportFace> Faces);

    internal sealed record FontReportEvidence(
        IReadOnlyList<FontRelationRecord> Relations,
        IReadOnlyList<FontFaceRecord> Faces,
        IReadOnlyList<FontFaceAnalysisRecord> Scores);
}
