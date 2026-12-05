using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Checks the actual bytes consumed by conversion against its cache identity.</summary>
internal sealed class SubtitleFontDependencyValidation : IDisposable, IFontDependencyObserver
{
    private readonly SubtitleFontDependencies _expected;
    private readonly Action _restore;
    private readonly HashSet<string> _observed = new(StringComparer.Ordinal);

    // Each file is read once per conversion however many requests use it, so it is hashed once too.
    private readonly Dictionary<string, string> _hashes = new(FontPathComparison.Comparer);
    private bool _valid = true;
    private bool _fallbackObserved;

    internal SubtitleFontDependencyValidation(SubtitleFontDependencies expected, Action restore)
    {
        _expected = expected;
        _restore = restore;
    }

    // An output whose identity names fallback Faces is complete only once the conversion confirmed it drew them.
    internal bool IsComplete => _valid
        && _observed.Count == _expected.Selections.Count
        && (string.IsNullOrEmpty(_expected.Fallback) || _fallbackObserved);

    /// <inheritdoc />
    public void ObserveFile(string path, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _hashes[FontAcquisition.PathKey(path)] = Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <inheritdoc />
    public void ObserveRequest(FontRequest request, FontSelection? selection)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = SubtitleFontDependencies.RequestKey(request.Descriptor, request.Characters);
        var identity = SubtitleFontDependencies.SelectionIdentity(selection, HashOf);
        if (!_expected.Selections.TryGetValue(key, out var expected) || !StringComparer.Ordinal.Equals(identity, expected))
        {
            _valid = false;
            throw new IOException("Font selection or content changed during subtitle conversion.");
        }

        _observed.Add(key);
    }

    /// <inheritdoc />
    public void ObserveFallback(FontFallbackPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!StringComparer.Ordinal.Equals(plan.Identity(HashOf), _expected.Fallback ?? string.Empty))
        {
            _valid = false;
            throw new IOException("Fallback font selection or content changed during subtitle conversion.");
        }

        _fallbackObserved = true;
    }

    /// <summary>Restores the enclosing font dependency validation scope.</summary>
    public void Dispose() => _restore();

    private string? HashOf(RuntimeFontFace face)
        => _hashes.TryGetValue(FontAcquisition.PathKey(face.Path), out var hash) ? hash : null;
}
