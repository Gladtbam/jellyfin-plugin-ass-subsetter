using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Retains parsed font requests and canonical keys within fixed size limits.</summary>
/// <remarks>
///     A parse depends only on the subtitle's bytes, so all instances share one store for the process. That lets the
///     subtitle processor reuse the parse that computed a subtitle's cache identity instead of parsing it again.
/// </remarks>
internal sealed class SubtitleFontRequestCache
{
    private static readonly Store _sharedStore = new();
    private readonly Store _store;

    /// <summary>Initializes a new instance of the <see cref="SubtitleFontRequestCache"/> class over the process-wide store.</summary>
    internal SubtitleFontRequestCache()
    {
        _store = _sharedStore;
    }

    internal IReadOnlyList<Request> Get(string path)
    {
        path = Path.GetFullPath(path);
        var source = new FileInfo(path);
        var length = source.Exists ? source.Length : -1;
        var modified = source.Exists ? source.LastWriteTimeUtc.Ticks : 0;
        if (_store.TryGet(path, length, modified) is { } cached)
        {
            return cached;
        }

        Request[] requests = length < 0
            ? []
            : [
                .. new AssDocumentParser().ExtractUsedCharacters(path)
                    .Select(pair =>
                    {
                        uint[] characters = [.. pair.Value.Order()];
                        return new Request(pair.Key, characters, SubtitleFontDependencies.RequestKeyFromSortedCharacters(pair.Key, characters));
                    })
              ];
        source.Refresh();
        if ((source.Exists ? source.Length : -1) != length || (source.Exists ? source.LastWriteTimeUtc.Ticks : 0) != modified)
        {
            throw new IOException("Subtitle changed while parsing its font dependencies.");
        }

        _store.Set(path, length, modified, requests);
        return requests;
    }

    /// <summary>Returns the cached parse of one version of a subtitle, if it is still retained.</summary>
    /// <param name="path">The subtitle path.</param>
    /// <param name="length">The size of the version that was read.</param>
    /// <param name="modified">The last write time, in UTC ticks, of the version that was read.</param>
    /// <returns>The characters used per font, in parse order, or null when that version was not parsed or was evicted.</returns>
    internal static Dictionary<FontDescriptor, HashSet<uint>>? TryGetParsed(string path, long length, long modified)
    {
        if (length < 0 || _sharedStore.TryGet(Path.GetFullPath(path), length, modified) is not { } requests)
        {
            return null;
        }

        var result = new Dictionary<FontDescriptor, HashSet<uint>>(requests.Count);
        foreach (var request in requests)
        {
            result[request.Descriptor] = [.. request.Characters];
        }

        return result;
    }

    /// <summary>The sorted Unicode scalars and canonical key for one font request.</summary>
    /// <param name="Descriptor">The requested font attributes.</param>
    /// <param name="Characters">The Unicode scalars in ascending order.</param>
    /// <param name="CanonicalKey">The stable cache key for the descriptor and its characters.</param>
    internal readonly record struct Request(FontDescriptor Descriptor, uint[] Characters, string CanonicalKey);

    private sealed record Entry(long Length, long Modified, IReadOnlyList<Request> Requests, int Characters, long KeyCharacters);

    private sealed class Store
    {
        private const int MaximumEntries = 128;
        private const int MaximumCharacters = 262144;
        private const int MaximumKeyCharacters = 2 * 1024 * 1024;
        private readonly Lock _gate = new();
        private readonly Dictionary<string, Entry> _entries = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private int _characters;
        private long _keyCharacters;

        public IReadOnlyList<Request>? TryGet(string path, long length, long modified)
        {
            lock (_gate)
            {
                return _entries.TryGetValue(path, out var cached) && cached.Length == length && cached.Modified == modified
                    ? cached.Requests
                    : null;
            }
        }

        public void Set(string path, long length, long modified, Request[] requests)
        {
            var count = requests.Sum(request => request.Characters.Length);
            var keyCharacters = requests.Sum(request => (long)request.CanonicalKey.Length);
            lock (_gate)
            {
                if (_entries.Remove(path, out var previous))
                {
                    _characters -= previous.Characters;
                    _keyCharacters -= previous.KeyCharacters;
                }

                if (count > MaximumCharacters || keyCharacters > MaximumKeyCharacters)
                {
                    return;
                }

                while (_entries.Count >= MaximumEntries || _characters + count > MaximumCharacters || _keyCharacters + keyCharacters > MaximumKeyCharacters)
                {
                    var oldest = _entries.Keys.First();
                    var removed = _entries[oldest];
                    _characters -= removed.Characters;
                    _keyCharacters -= removed.KeyCharacters;
                    _entries.Remove(oldest);
                }

                _entries[path] = new Entry(length, modified, requests, count, keyCharacters);
                _characters += count;
                _keyCharacters += keyCharacters;
            }
        }
    }
}
