using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Immutable identities for the exact font requests in one source subtitle.</summary>
internal sealed class SubtitleFontDependencies
{
    internal SubtitleFontDependencies(IReadOnlyDictionary<string, string> selections, string? fallback = null)
    {
        Selections = selections;
        Fallback = fallback;

        // Preserve the empty identity for sources without font usage, and the identity of every output that needs no
        // fallback Face, so rendering missing characters with one changes no other cache entry. Request keys are
        // Base64 at the start, so the '*' line cannot collide with one.
        var lines = selections.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + ":" + pair.Value);
        if (!string.IsNullOrEmpty(fallback))
        {
            lines = lines.Append("*fallback:" + fallback);
        }

        Fingerprint = selections.Count == 0
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
    }

    internal IReadOnlyDictionary<string, string> Selections { get; }

    /// <summary>
    /// Gets the identity of the fallback Faces the output embeds (see <see cref="FontFallbackPlan.Identity"/>):
    /// empty when none is needed, <see langword="null"/> when the output draws no fallback at all.
    /// </summary>
    internal string? Fallback { get; }

    internal string Fingerprint { get; }

    internal static string RequestKey(FontDescriptor descriptor, IReadOnlyCollection<uint> characters)
        => RequestKeyFromSortedCharacters(descriptor, characters.Order());

    internal static string RequestKeyFromSortedCharacters(FontDescriptor descriptor, IEnumerable<uint> sortedCharacters)
    {
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(descriptor.FontName.ToUpperInvariant()));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{name}:{descriptor.RequestedWeight}:{descriptor.IsBoldRequest}:{descriptor.IsItalic}:{string.Join(",", sortedCharacters)}");
    }

    internal static string FaceIdentity(string hash, int faceIndex)
        => string.Create(CultureInfo.InvariantCulture, $"{hash.ToUpperInvariant()}:{faceIndex}");

    /// <summary>
    ///     A selected Face's identity. A Face pinned to a variable-font instance adds the instance's coordinates and the
    ///     style it declares: instances share the Face's bytes but embed different outlines and style bits.
    /// </summary>
    private static string FaceIdentity(string hash, RuntimeFontFace face)
    {
        var identity = FaceIdentity(hash, face.FaceIndex);
        if (face.Instance is not { } instance)
        {
            return identity;
        }

        var coordinates = string.Join(',', instance.Coordinates.Select(location => string.Create(CultureInfo.InvariantCulture, $"{location.Tag:X8}={location.Value:R}")));
        return string.Create(CultureInfo.InvariantCulture, $"{identity}@{coordinates}/{instance.Weight}/{instance.Width}/{(instance.IsItalic ? 'i' : 'r')}");
    }

    /// <summary>
    /// Describes exactly what a selection embeds. A single Face keeps the plain Face identity, so caches built before
    /// supplementary Faces existed stay valid; each supplement adds its Face and the characters it supplies, because
    /// which Face supplies a character depends on the rest of the library, not only on the request.
    /// </summary>
    /// <param name="selection">The selection, or <see langword="null"/> when no Face matched.</param>
    /// <param name="hash">Returns a Face's content hash, or <see langword="null"/> when its bytes were not read.</param>
    /// <returns>The identity.</returns>
    internal static string SelectionIdentity(FontSelection? selection, Func<RuntimeFontFace, string?> hash)
    {
        if (selection is null)
        {
            return "missing";
        }

        var builder = new StringBuilder();
        for (var index = 0; index < selection.Parts.Count; index++)
        {
            var part = selection.Parts[index];
            var partHash = hash(part.Face);
            if (partHash is null)
            {
                return "unreadable";
            }

            if (index > 0)
            {
                builder.Append('+').Append(FaceIdentity(partHash, part.Face)).Append('[').AppendJoin(',', part.Characters).Append(']');
            }
            else
            {
                builder.Append(FaceIdentity(partHash, part.Face));
            }
        }

        return builder.ToString();
    }
}
