using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

/// <summary>
/// Memory-only Face information consumed by subtitle font lookup.
/// </summary>
/// <param name="FaceId">Persisted Face identifier.</param>
/// <param name="Path">Physical font path.</param>
/// <param name="FaceIndex">Zero-based Face index.</param>
/// <param name="FamilyName">Preferred family name.</param>
/// <param name="StyleName">Preferred style name.</param>
/// <param name="Names">Lookup aliases.</param>
/// <param name="Weight">OpenType weight class.</param>
/// <param name="Width">OpenType width class.</param>
/// <param name="Slant">Normalized slant.</param>
/// <param name="IsItalic">Whether the Face is italic.</param>
/// <param name="IsFixedPitch">Whether the Face is fixed pitch.</param>
/// <param name="Technology">Font technology label.</param>
/// <param name="RetentionScore">Fixed retention score.</param>
/// <param name="IsRuntimePreferred">Whether runtime lookup should prefer the Face.</param>
public sealed record RuntimeFontFace(
    long FaceId,
    string Path,
    int FaceIndex,
    string FamilyName,
    string StyleName,
    IReadOnlyList<string> Names,
    int Weight,
    int Width,
    int Slant,
    bool IsItalic,
    bool IsFixedPitch,
    string Technology,
    int RetentionScore,
    bool IsRuntimePreferred)
{
    /// <summary>Gets the published SHA-256 of the font container, independent of its location.</summary>
    public string ContentHash { get; init; } = string.Empty;

    /// <summary>Gets the size the font container had when <see cref="ContentHash"/> was published.</summary>
    public long FileSize { get; init; }

    /// <summary>Gets the modification time the font container had when <see cref="ContentHash"/> was published.</summary>
    public DateTimeOffset FileModifiedUtc { get; init; }

    /// <summary>Gets typed OpenType names used to distinguish family aliases from Face-specific names.</summary>
    public IReadOnlyList<OpenTypeNameRecord> NameRecords { get; init; } = [];

    /// <summary>Gets ordinary Unicode scalar coverage; empty means coverage was unavailable or no scalar mappings were recorded.</summary>
    public UnicodeRangeCollection UnicodeCoverage { get; init; } = [];

    /// <summary>Gets the variation axes in fvar order; empty for a static Face or one inspected before axes were recorded.</summary>
    public IReadOnlyList<FontVariationAxis> VariationAxes { get; init; } = [];

    /// <summary>Gets the named instances of the physical Face in fvar order.</summary>
    public IReadOnlyList<FontNamedInstance> NamedInstances { get; init; } = [];

    /// <summary>
    /// Gets the instance this Face stands for when lookup chose one instance of a variable Face, whose coordinates the
    /// subset is pinned to; <see langword="null"/> for a static Face or a published Face as loaded.
    /// </summary>
    public FontNamedInstance? Instance { get; init; }
}
