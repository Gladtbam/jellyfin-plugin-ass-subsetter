using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>
///     Works out which characters libass looks up in which font when it renders an Advanced SubStation Alpha (ASS) file.
/// </summary>
public class AssDocumentParser
{
    /// <summary>
    ///     Parses an ASS file and extracts the unique Unicode codepoints used per font.
    /// </summary>
    /// <param name="filePath">The ASS file path.</param>
    /// <returns>A dictionary mapping each requested font to the Unicode codepoints looked up in it.</returns>
    public Dictionary<FontDescriptor, HashSet<uint>> ExtractUsedCharacters(string filePath)
        => ExtractUsedCharacters(SubtitleTextDecoder.ReadAllText(filePath), CancellationToken.None);

    /// <summary>Extracts the Unicode codepoints used per font from decoded ASS text.</summary>
    /// <param name="text">The whole decoded script.</param>
    /// <param name="cancellationToken">Cancels parsing between lines.</param>
    /// <returns>The codepoints used by each font.</returns>
    internal Dictionary<FontDescriptor, HashSet<uint>> ExtractUsedCharacters(ReadOnlySpan<char> text, CancellationToken cancellationToken)
    {
        var collector = new UsageCollector();
        AssScriptReader.Read(text, ref collector, cancellationToken);
        return collector.ToResult();
    }

    /// <summary>
    ///     Finds out whether libass draws any text in <see cref="AssScriptReader.UnnamedFamily"/> without the script naming
    ///     it. Such text has no family name to rewrite, so only a font of that name reaches it.
    /// </summary>
    /// <param name="text">The whole decoded script.</param>
    /// <param name="cancellationToken">Cancels parsing between lines.</param>
    /// <returns>Whether some text has no font name.</returns>
    internal static bool DrawsUnnamedFont(ReadOnlySpan<char> text, CancellationToken cancellationToken)
    {
        var finder = default(UnnamedFontFinder);
        AssScriptReader.Read(text, ref finder, cancellationToken);
        return finder.Found;
    }

    private struct UnnamedFontFinder : IAssScriptVisitor
    {
        public bool Found { get; private set; }

        public readonly bool CollectsCharacters => true;

        public readonly bool ShouldReadEvent(ReadOnlySpan<char> line) => !Found;

        public readonly void OnStyleFontName(int start, int length, int valueEnd)
        {
        }

        public readonly void OnOverrideFontName(int start, int length)
        {
        }

        public void OnFont(ReadOnlySpan<char> family, int weight, bool italic, bool named) => Found |= !named;

        public readonly void OnCharacter(uint codepoint)
        {
        }
    }

    /// <summary>Collects characters per font request into bit sets, so a large script costs no allocation per character.</summary>
    private struct UsageCollector : IAssScriptVisitor
    {
        private readonly Dictionary<string, string> _families;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _familyLookup;
        private readonly Dictionary<RequestKey, CharacterSet> _requests;
        private CharacterSet? _current;

        public UsageCollector()
        {
            // Family names are interned case-insensitively, as libass matches them, so each request has one spelling.
            _families = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _familyLookup = _families.GetAlternateLookup<ReadOnlySpan<char>>();
            _requests = [];
            _current = null;
        }

        public readonly bool CollectsCharacters => true;

        public readonly bool ShouldReadEvent(ReadOnlySpan<char> line) => true;

        public readonly void OnStyleFontName(int start, int length, int valueEnd)
        {
        }

        public readonly void OnOverrideFontName(int start, int length)
        {
        }

        public void OnFont(ReadOnlySpan<char> family, int weight, bool italic, bool named)
        {
            if (!_familyLookup.TryGetValue(family, out var name))
            {
                name = family.ToString();
                _families[name] = name;
            }

            var key = new RequestKey(name, weight, italic);
            if (!_requests.TryGetValue(key, out _current))
            {
                _current = new CharacterSet(new FontDescriptor(name, weight, false, italic));
                _requests[key] = _current;
            }
        }

        public readonly void OnCharacter(uint codepoint) => _current!.Add(codepoint);

        public readonly Dictionary<FontDescriptor, HashSet<uint>> ToResult()
        {
            var result = new Dictionary<FontDescriptor, HashSet<uint>>(_requests.Count);
            foreach (var set in _requests.Values)
            {
                result[set.Descriptor] = set.ToHashSet();
            }

            return result;
        }
    }

    /// <summary>Identifies a request by its interned family, so lookups compare the family by reference.</summary>
    private readonly struct RequestKey(string family, int weight, bool italic) : IEquatable<RequestKey>
    {
        private readonly string _family = family;
        private readonly int _weight = weight;
        private readonly bool _italic = italic;

        public bool Equals(RequestKey other)
            => ReferenceEquals(_family, other._family) && _weight == other._weight && _italic == other._italic;

        public override bool Equals(object? obj) => obj is RequestKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(_family), _weight, _italic);
    }

    /// <summary>The characters looked up in one font: a bit per BMP character, and a set for the rest.</summary>
    private sealed class CharacterSet(FontDescriptor descriptor)
    {
        private readonly ulong[] _basic = new ulong[1024];
        private HashSet<uint>? _supplementary;

        public FontDescriptor Descriptor { get; } = descriptor;

        public void Add(uint codepoint)
        {
            if (codepoint < 0x10000)
            {
                _basic[codepoint >> 6] |= 1UL << (int)(codepoint & 63);
            }
            else
            {
                (_supplementary ??= []).Add(codepoint);
            }
        }

        public HashSet<uint> ToHashSet()
        {
            var count = _supplementary?.Count ?? 0;
            foreach (var word in _basic)
            {
                count += BitOperations.PopCount(word);
            }

            var result = new HashSet<uint>(count);
            for (var index = 0; index < _basic.Length; index++)
            {
                var word = _basic[index];
                while (word != 0)
                {
                    result.Add((uint)((index << 6) + BitOperations.TrailingZeroCount(word)));
                    word &= word - 1;
                }
            }

            if (_supplementary is not null)
            {
                result.UnionWith(_supplementary);
            }

            return result;
        }
    }
}
