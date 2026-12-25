using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Contains the bounded deep evidence needed to classify one candidate Face pair.</summary>
public sealed record FontFaceEvidence
{
    /// <summary>Gets the persisted Face identifier.</summary>
    public long FaceId { get; init; }

    /// <summary>Gets the persisted containing-file identifier.</summary>
    public long FileId { get; init; }

    /// <summary>
    /// Gets a value indicating whether the evidence can be trusted: the file was re-hashed against the inventory and the
    /// Face was parsed and fingerprinted completely. Exact-content relationships need only this.
    /// </summary>
    public bool IsClassifiable { get; init; }

    /// <summary>
    /// Gets a value indicating whether the Face loads: Skia and HarfBuzz passed and no available native or structural
    /// verifier failed. A verifier that could not run (Unknown) does not count against it. An exact-content copy may
    /// replace another only when the copy that stays loads.
    /// </summary>
    public bool IsLoadVerified { get; init; }

    /// <summary>
    /// Gets a value indicating whether every native loader passed and every optional capability passed or is absent.
    /// Relationships between Faces whose content differs need this on both sides.
    /// </summary>
    public bool IsFunctionallyVerified { get; init; }

    /// <summary>Gets the reason evidence is incomplete.</summary>
    public string? ClassificationError { get; init; }

    /// <summary>Gets a value indicating whether the Face is functionally verified and every encoded character has rendering evidence.</summary>
    public bool IsDeepEvidenceComplete { get; init; }

    /// <summary>Gets the stable identity of the containing physical file.</summary>
    public required string PhysicalFileId { get; init; }

    /// <summary>Gets the zero-based Face index inside the containing file.</summary>
    public int FaceIndex { get; init; }

    /// <summary>Gets the SHA-256 digest of the complete containing file.</summary>
    public ReadOnlyMemory<byte> FileHash { get; init; }

    /// <summary>Gets the canonical strict Face digest.</summary>
    public ReadOnlyMemory<byte> StrictFingerprint { get; init; }

    /// <summary>Gets normalized digests partitioned by semantic responsibility.</summary>
    public IReadOnlyDictionary<FontSemanticGroup, ReadOnlyMemory<byte>> SemanticFingerprints { get; init; }
        = new Dictionary<FontSemanticGroup, ReadOnlyMemory<byte>>();

    /// <summary>
    /// Gets the digest of the font-wide metrics that lay out every glyph: line, caret, strikeout and underline metrics,
    /// units per em and the glyph count, without the extremes a redrawn glyph moves. Empty when it was not computed.
    /// </summary>
    public ReadOnlyMemory<byte> FontMetricsFingerprint { get; init; }

    /// <summary>Gets normalized identity and version declarations.</summary>
    public required FontIdentityEvidence Identity { get; init; }

    /// <summary>Gets the outline and rendering technology label.</summary>
    public required string Technology { get; init; }

    /// <summary>Gets the design-space units per em.</summary>
    public int UnitsPerEm { get; init; }

    /// <summary>Gets a value indicating whether the Face declares fixed-pitch glyphs.</summary>
    public bool IsFixedPitch { get; init; }

    /// <summary>Gets normalized encoded Unicode coverage ranges.</summary>
    public IReadOnlyList<UnicodeRange> UnicodeCoverage { get; init; } = [];

    /// <summary>Gets supported Unicode variation selectors.</summary>
    public IReadOnlySet<uint> VariationSelectors { get; init; } = new HashSet<uint>();

    /// <summary>Gets complete rendering evidence keyed by selector shifted 21 bits plus base scalar.</summary>
    public IReadOnlyDictionary<ulong, ReadOnlyMemory<byte>> VariationFingerprints { get; init; }
        = new Dictionary<ulong, ReadOnlyMemory<byte>>();

    /// <summary>
    /// Gets the glyph each encoded character maps to: one big-endian 16-bit glyph ID per scalar, in
    /// <see cref="UnicodeCoverage"/> order. Empty when the mapping was not verified.
    /// </summary>
    public ReadOnlyMemory<byte> GlyphMap { get; init; }

    /// <summary>Gets the glyph of every Unicode variation sequence, keyed by selector shifted 21 bits plus base scalar.</summary>
    public IReadOnlyDictionary<ulong, ushort> VariationGlyphs { get; init; } = new Dictionary<ulong, ushort>();

    /// <summary>Gets normalized rendering fingerprints for every comparable encoded character.</summary>
    public IReadOnlyDictionary<uint, ReadOnlyMemory<byte>> CharacterFingerprints { get; init; }
        = new Dictionary<uint, ReadOnlyMemory<byte>>();

    /// <summary>Gets the encoded characters whose glyph draws nothing, such as spaces, among <see cref="CharacterFingerprints"/>.</summary>
    public IReadOnlySet<uint> BlankCharacters { get; init; } = new HashSet<uint>();

    /// <summary>
    /// Gets the digest of every glyph that no character or variation sequence maps to, such as the vertical and alternate
    /// forms only layout tables reach. Empty when it was not computed.
    /// </summary>
    public ReadOnlyMemory<byte> UnencodedGlyphsFingerprint { get; init; }

    /// <summary>Gets a value indicating whether mapping validation succeeded with per-character fingerprinting deferred.</summary>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool IsMappingOnlyEvidence { get; init; }

    /// <summary>Gets or initializes a value indicating whether the inventory scan recorded runtime preference; analysis keeps it for a Face it does not inspect.</summary>
    [JsonIgnore]
    internal bool ScannedRuntimePreferred { get; init; }

    /// <summary>Gets the retention score the inventory scan recorded; analysis keeps it for a Face it does not inspect.</summary>
    [JsonIgnore]
    internal int ScannedRetentionScore { get; init; }
}
