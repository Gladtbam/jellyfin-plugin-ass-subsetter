using System;

namespace Jellyfin.Plugin.AssSubsetter.Models;

/// <summary>
///     Uniquely identifies a requested font variant, including weight and italic properties.
/// </summary>
/// <remarks>
///     Values are canonical: libass asks its font provider for one family, weight and slant, so requests that ask for
///     the same thing compare equal. Weights 400 and 700 are stored as the regular and bold requests, which keeps the
///     cache keys of existing regular and bold requests unchanged, and family names compare case-insensitively as
///     libass matches them.
/// </remarks>
public sealed record FontDescriptor
{
    /// <summary>The weight libass requests for regular text.</summary>
    public const int RegularWeight = 400;

    /// <summary>The weight libass requests for bold text.</summary>
    public const int BoldWeight = 700;

    /// <summary>Initializes a new instance of the <see cref="FontDescriptor"/> class.</summary>
    /// <param name="fontName">The family name of the font.</param>
    /// <param name="requestedWeight">The exact weight requested (e.g., 600), or null for the regular or bold request.</param>
    /// <param name="isBoldRequest">True if bold was requested; ignored when <paramref name="requestedWeight"/> is set.</param>
    /// <param name="isItalic">True if italic was requested.</param>
    public FontDescriptor(string fontName, int? requestedWeight, bool isBoldRequest, bool isItalic)
    {
        FontName = fontName;
        Weight = requestedWeight ?? (isBoldRequest ? BoldWeight : RegularWeight);
        IsItalic = isItalic;
    }

    /// <summary>Gets the family name of the font.</summary>
    public string FontName { get; init; }

    /// <summary>Gets the weight requested from the font provider.</summary>
    public int Weight { get; init; }

    /// <summary>Gets the exact weight requested, or null for the regular and bold requests.</summary>
    public int? RequestedWeight => Weight is RegularWeight or BoldWeight ? null : Weight;

    /// <summary>Gets a value indicating whether bold (weight 700) was requested.</summary>
    public bool IsBoldRequest => Weight == BoldWeight;

    /// <summary>Gets a value indicating whether italic was requested.</summary>
    public bool IsItalic { get; init; }

    /// <summary>Compares two requests the way libass does: family names ignore case.</summary>
    /// <param name="other">The other request.</param>
    /// <returns>True if both requests ask for the same font.</returns>
    public bool Equals(FontDescriptor? other)
        => other is not null
            && Weight == other.Weight
            && IsItalic == other.IsItalic
            && string.Equals(FontName, other.FontName, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override int GetHashCode()
        => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(FontName), Weight, IsItalic);
}
