using System;
using System.Collections.Generic;
using System.Threading;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>Renames the font families an ASS script refers to, wherever libass reads them.</summary>
/// <remarks>
///     The script is read by <see cref="AssScriptReader"/>, the reader the font-usage parser uses, so a Style
///     Fontname or \fn tag is renamed exactly when the parser counted it, including \fn inside \t, and nothing the
///     parser ignores, such as Comment lines or tags libass does not recognize. Everything else, line endings
///     included, is copied unchanged.
/// </remarks>
internal static class AssFontReferenceRewriter
{
    /// <summary>Renames font families in a script.</summary>
    /// <param name="content">The decoded script.</param>
    /// <param name="fontNameMap">Maps original family names, compared case-insensitively, to their new names.</param>
    /// <returns>The script with every applied family name replaced, or the same instance when nothing changed.</returns>
    internal static string Rewrite(string content, IReadOnlyDictionary<string, string> fontNameMap)
    {
        if (fontNameMap.Count == 0)
        {
            return content;
        }

        // libass matches families case-insensitively, so every spelling of a mapped family must be renamed.
        var names = new Dictionary<string, string>(fontNameMap.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in fontNameMap)
        {
            names.TryAdd(pair.Key, pair.Value);
        }

        var edits = new EditCollector(content, names);
        AssScriptReader.Read(content, ref edits, CancellationToken.None);
        return edits.Apply();
    }

    private readonly struct EditCollector(string content, Dictionary<string, string> names) : IAssScriptVisitor
    {
        private readonly string _content = content;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _names = names.GetAlternateLookup<ReadOnlySpan<char>>();
        private readonly List<Edit> _edits = [];

        public bool CollectsCharacters => false;

        // A line without "fn" has no \fn tag, so the reader skips it before splitting its fields.
        public bool ShouldReadEvent(ReadOnlySpan<char> line) => line.Contains("fn", StringComparison.Ordinal);

        public void OnStyleFontName(int start, int length, int valueEnd) => Add(start, length, valueEnd);

        public void OnOverrideFontName(int start, int length) => Add(start, length, start + length);

        public void OnFont(ReadOnlySpan<char> family, int weight, bool italic, bool named)
        {
        }

        public void OnCharacter(uint codepoint)
        {
        }

        public string Apply()
        {
            if (_edits.Count == 0)
            {
                return _content;
            }

            // Styles are read before events, so edits arrive in document order only within each pass.
            _edits.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            var length = _content.Length;
            foreach (var edit in _edits)
            {
                length += edit.Replacement.Length - (edit.End - edit.Start);
            }

            return string.Create(length, (_content, _edits), static (destination, state) =>
            {
                var source = state._content.AsSpan();
                var copied = 0;
                foreach (var edit in state._edits)
                {
                    source[copied..edit.Start].CopyTo(destination);
                    destination = destination[(edit.Start - copied)..];
                    edit.Replacement.CopyTo(destination);
                    destination = destination[edit.Replacement.Length..];
                    copied = edit.End;
                }

                source[copied..].CopyTo(destination);
            });
        }

        private void Add(int start, int length, int end)
        {
            if (_names.TryGetValue(_content.AsSpan(start, length), out var replacement))
            {
                _edits.Add(new Edit(start, end, replacement));
            }
        }
    }

    private readonly record struct Edit(int Start, int End, string Replacement);
}
