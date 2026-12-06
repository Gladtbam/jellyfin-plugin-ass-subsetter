using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Contains immutable evidence and durable state for one manifest item.</summary>
public sealed record QuarantineManifestItem
{
    /// <summary>Gets the selected physical-file identifier.</summary>
    public long FileId { get; init; }

    /// <summary>Gets the original source path stored only as manifest data.</summary>
    public required string SourcePath { get; init; }

    /// <summary>Gets the verified original native identity required for source safety checks.</summary>
    public required string SourcePhysicalIdentity { get; init; }

    /// <summary>Gets the generated staging path.</summary>
    public required string StagingPath { get; init; }

    /// <summary>Gets the generated final quarantine path.</summary>
    public required string QuarantinePath { get; init; }

    /// <summary>Gets the immutable source length.</summary>
    public long Size { get; init; }

    /// <summary>Gets the immutable source modification time.</summary>
    public DateTimeOffset ModifiedUtc { get; init; }

    /// <summary>Gets the immutable source SHA-256 digest.</summary>
    public required ReadOnlyMemory<byte> Sha256 { get; init; }

    /// <summary>Gets every retained replacement that must remain valid.</summary>
    public required IReadOnlyList<QuarantineReplacementEvidence> Replacements { get; init; }

    /// <summary>Gets one persisted directional direct-replacement proof for every Face in the source file.</summary>
    public required IReadOnlyList<QuarantineFaceReplacementProof> FaceReplacementProofs { get; init; }

    /// <summary>Gets the durable item state.</summary>
    public QuarantineItemStatus Status { get; init; }

    /// <summary>Gets the successful quarantine time.</summary>
    public DateTimeOffset? QuarantinedUtc { get; init; }

    /// <summary>Gets the fixed earliest expiry time.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    /// <summary>Gets the successful restore time.</summary>
    public DateTimeOffset? RestoredUtc { get; init; }

    /// <summary>
    ///     Gets the path a restore writes the font to when it is not <see cref="SourcePath"/>, because a different file
    ///     occupies the original path. It is recorded before the file moves, so an interrupted restore finishes at the same
    ///     path; <see langword="null"/> means the original path.
    /// </summary>
    public string? RestoredPath { get; init; }

    /// <summary>Gets the durable diagnostic.</summary>
    public string? Error { get; init; }

    /// <summary>
    ///     Checks whether an item in a given state may still hold the only copy of its font, so that a restore may be
    ///     requested for it. This is every state except <see cref="QuarantineItemStatus.Restored"/> and
    ///     <see cref="QuarantineItemStatus.Purged"/>: a failed purge, restore or recovery leaves the quarantine copy in
    ///     place under its failure state. A restore acts only when the quarantine copy also still matches the manifest's
    ///     size and SHA-256; otherwise it changes nothing.
    /// </summary>
    /// <param name="status">The item's durable state.</param>
    /// <returns><see langword="true"/> when a restore may be requested.</returns>
    public static bool IsRestorable(QuarantineItemStatus status)
        => status is not (QuarantineItemStatus.Restored or QuarantineItemStatus.Purged);

    /// <summary>
    ///     Checks whether a restore request may act on an item in a given state. Items a quarantine is still working on, or
    ///     stopped while working on (<see cref="QuarantineItemStatus.Pending"/>, <see cref="QuarantineItemStatus.Staged"/>,
    ///     <see cref="QuarantineItemStatus.Promoted"/> and <see cref="QuarantineItemStatus.Cancelled"/>), still have their
    ///     original in place and are settled by the quarantine or by recovery, so a restore leaves them alone; every other
    ///     state that may hold a copy can be restored.
    /// </summary>
    /// <param name="status">The item's durable state.</param>
    /// <returns><see langword="true"/> when a restore may act on the item.</returns>
    public static bool CanRequestRestore(QuarantineItemStatus status)
        => IsRestorable(status)
            && status is not (QuarantineItemStatus.Pending or QuarantineItemStatus.Staged or QuarantineItemStatus.Promoted or QuarantineItemStatus.Cancelled);
}
