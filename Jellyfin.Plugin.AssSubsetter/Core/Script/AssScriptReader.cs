using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>Reads an ASS script the way libass does, for both the font-usage parser and the font-name rewriter.</summary>
/// <remarks>
///     Clients render the rewritten script with libass, so every rule here follows libass (ass.c, ass_parse.c,
///     ass_render.c) rather than the ASS specification: which lines and sections count, how fields and override
///     tags split, which tags change the font, and which characters each font must cover. The parser and the
///     rewriter share this reader so that a font is renamed exactly where the parser saw it being used.
///     The script is read twice: styles and Script Info first, because libass resolves \r and the wrap style after
///     the whole file is parsed; then the events, where Style fields only see the styles defined above them.
/// </remarks>
internal static class AssScriptReader
{
    /// <summary>The family of libass's built-in style, and of a style whose Format line has no Fontname field.</summary>
    internal const string UnnamedFamily = "Arial";

    private const int BuiltInStyle = 0;
    private const int MaximumArguments = 8;
    private const int CancellationInterval = 1024;
    private const char NoBreakSpace = ' ';
    private static readonly SearchValues<char> _lineEnds = SearchValues.Create("\r\n\0");
    private static readonly SearchValues<char> _textSpecials = SearchValues.Create("{\\\t");
    private static readonly SearchValues<char> _tagNameEnds = SearchValues.Create("(\\");
    private static readonly SearchValues<char> _argumentEnds = SearchValues.Create(",\\)");

    // libass's ass_style_format; its SSA format puts the fields read here at the same positions.
    private static readonly StyleField[] _defaultStyleFormat =
    [
        StyleField.Name, StyleField.FontName, StyleField.Other, StyleField.Other, StyleField.Other, StyleField.Other,
        StyleField.Other, StyleField.Bold, StyleField.Italic
    ];

    // libass's ass_event_format; its SSA format differs only in the first field.
    private static readonly EventField[] _defaultEventFormat =
    [
        EventField.Other, EventField.Other, EventField.Other, EventField.Style, EventField.Other, EventField.Other,
        EventField.Other, EventField.Other, EventField.Effect, EventField.Text
    ];

    /// <summary>The sections of a script that libass reads.</summary>
    internal enum Section
    {
        None,
        Info,
        Styles,
        Events,
        Fonts
    }

    private enum StyleField : byte
    {
        Other,
        Name,
        FontName,
        Bold,
        Italic
    }

    private enum EventField : byte
    {
        Other,
        Style,
        Effect,
        Text
    }

    /// <summary>Reads a decoded script.</summary>
    /// <typeparam name="TVisitor">The visitor type.</typeparam>
    /// <param name="text">The whole script.</param>
    /// <param name="visitor">Receives the font names and characters.</param>
    /// <param name="cancellationToken">Cancels reading between lines.</param>
    internal static void Read<TVisitor>(ReadOnlySpan<char> text, ref TVisitor visitor, CancellationToken cancellationToken)
        where TVisitor : struct, IAssScriptVisitor
    {
        var header = ReadHeader(text, ref visitor, cancellationToken);
        var events = new EventReader<TVisitor>(text, header, ref visitor);
        events.Read(cancellationToken);
    }

    /// <summary>
    ///     Reads whether libass kerns the script: the last "Kerning:" line of [Script Info] wins, read as libass's
    ///     parse_bool does, and the default is off.
    /// </summary>
    /// <param name="text">The whole script.</param>
    /// <returns>Whether kerning is enabled.</returns>
    internal static bool ReadKerning(ReadOnlySpan<char> text)
    {
        var section = Section.None;
        var position = 0;
        var kerning = false;
        while (NextLine(text, ref position, out var start, out var end))
        {
            var line = text[SkipSpaces(text, start, end)..end];
            if (!ReadSectionHeader(line, ref section) && section == Section.Info && line.StartsWith("Kerning:", StringComparison.Ordinal))
            {
                kerning = ParseBool(line[8..]);
            }
        }

        return kerning;
    }

    private static ScriptHeader ReadHeader<TVisitor>(ReadOnlySpan<char> text, ref TVisitor visitor, CancellationToken cancellationToken)
        where TVisitor : struct, IAssScriptVisitor
    {
        var header = new ScriptHeader();
        var section = Section.None;
        var styleFormat = _defaultStyleFormat;
        var position = 0;
        var lines = 0;
        while (NextLine(text, ref position, out var start, out var end))
        {
            if (++lines % CancellationInterval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            start = SkipSpaces(text, start, end);
            var line = text[start..end];
            if (ReadSectionHeader(line, ref section))
            {
                continue;
            }

            if (section == Section.Info)
            {
                if (line.StartsWith("WrapStyle:", StringComparison.Ordinal))
                {
                    header.WrapStyle = ParseIntHeader(line[10..]);
                }
            }
            else if (section == Section.Styles)
            {
                if (line.StartsWith("Format:", StringComparison.Ordinal))
                {
                    styleFormat = ParseStyleFormat(line[7..]);
                }
                else if (line.StartsWith("Style:", StringComparison.Ordinal))
                {
                    header.Add(ReadStyle(text, SkipSpaces(text, start + 6, end), end, styleFormat, ref visitor));
                }
            }
        }

        return header;
    }

    private static StyleInfo ReadStyle<TVisitor>(ReadOnlySpan<char> text, int position, int end, StyleField[] format, ref TVisitor visitor)
        where TVisitor : struct, IAssScriptVisitor
    {
        string? name = null;
        int familyStart = -1, familyEnd = -1;
        int bold = 0, italic = 0;
        foreach (var field in format)
        {
            if (!NextValue(text, ref position, end, out var valueStart, out var valueEnd))
            {
                break;
            }

            switch (field)
            {
                case StyleField.Name:
                    // libass drops leading '*' (VSFilter treats it as meaningless) but keeps trailing spaces.
                    while (valueStart < valueEnd && text[valueStart] == '*')
                    {
                        valueStart++;
                    }

                    name = text[valueStart..valueEnd].ToString();
                    break;
                case StyleField.FontName:
                    familyStart = valueStart;
                    familyEnd = valueEnd;
                    break;
                case StyleField.Bold:
                    // libass keeps only whether the field is non-zero: Bold 600 is plain bold, as -1 and 1 are.
                    bold = ParseIntHeader(text[valueStart..valueEnd]) != 0 ? 1 : 0;
                    break;
                case StyleField.Italic:
                    italic = ParseIntHeader(text[valueStart..valueEnd]) != 0 ? 1 : 0;
                    break;
            }
        }

        var family = UnnamedFamily;
        if (familyStart >= 0)
        {
            // libass keeps trailing spaces in the family and then finds no font; the rewriter drops them with the
            // old name, so the renamed family matches the embedded font.
            var nameEnd = SkipSpacesBackward(text, familyEnd, familyStart);
            var nameStart = familyStart < nameEnd && text[familyStart] == '@' ? familyStart + 1 : familyStart;
            family = text[nameStart..nameEnd].ToString();
            visitor.OnStyleFontName(nameStart, nameEnd - nameStart, familyEnd);
        }

        return new StyleInfo(string.IsNullOrEmpty(name) ? "Default" : name, family, familyStart >= 0, bold, italic);
    }

    private static StyleField[] ParseStyleFormat(ReadOnlySpan<char> format)
    {
        var fields = new List<StyleField>();
        var position = 0;
        while (NextName(format, ref position, out var name))
        {
            fields.Add(ToStyleField(name));
        }

        return [.. fields];
    }

    private static EventField[] ParseEventFormat(ReadOnlySpan<char> format)
    {
        // Fields after Text are never read; a format without Text makes libass discard every event.
        var fields = new List<EventField>();
        var position = 0;
        while (NextName(format, ref position, out var name))
        {
            if (Ascii.EqualsIgnoreCase(name, "Text"))
            {
                fields.Add(EventField.Text);
                break;
            }

            fields.Add(ToEventField(name));
        }

        return [.. fields];
    }

    private static StyleField ToStyleField(ReadOnlySpan<char> name)
    {
        // Field names compare case-insensitively, ASCII only, as libass's ass_strcasecmp does.
        if (Ascii.EqualsIgnoreCase(name, "Name"))
        {
            return StyleField.Name;
        }

        if (Ascii.EqualsIgnoreCase(name, "FontName"))
        {
            return StyleField.FontName;
        }

        if (Ascii.EqualsIgnoreCase(name, "Bold"))
        {
            return StyleField.Bold;
        }

        return Ascii.EqualsIgnoreCase(name, "Italic") ? StyleField.Italic : StyleField.Other;
    }

    private static EventField ToEventField(ReadOnlySpan<char> name)
    {
        if (Ascii.EqualsIgnoreCase(name, "Style"))
        {
            return EventField.Style;
        }

        return Ascii.EqualsIgnoreCase(name, "Effect") ? EventField.Effect : EventField.Other;
    }

    /// <summary>Moves to the section a line opens.</summary>
    /// <param name="line">The line.</param>
    /// <param name="section">The current section, replaced when the line is a section header.</param>
    /// <returns>Whether the line is a section header.</returns>
    internal static bool ReadSectionHeader(ReadOnlySpan<char> line, ref Section section)
    {
        // libass compares these as case-insensitive prefixes and leaves any other bracketed line in the current section.
        if (line.IsEmpty || line[0] != '[')
        {
            return false;
        }

        if (StartsWithAsciiIgnoreCase(line, "[Script Info]"))
        {
            section = Section.Info;
        }
        else if (StartsWithAsciiIgnoreCase(line, "[V4 Styles]") || StartsWithAsciiIgnoreCase(line, "[V4+ Styles]"))
        {
            section = Section.Styles;
        }
        else if (StartsWithAsciiIgnoreCase(line, "[Events]"))
        {
            section = Section.Events;
        }
        else if (StartsWithAsciiIgnoreCase(line, "[Fonts]"))
        {
            section = Section.Fonts;
        }
        else
        {
            return false;
        }

        return true;
    }

    private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<char> line, string prefix)
        => line.Length >= prefix.Length && Ascii.EqualsIgnoreCase(line[..prefix.Length], prefix);

    /// <summary>Finds the next line as libass's process_text does: CR and LF each end a line, empty lines and
    /// line-leading byte order marks are skipped, and a NUL ends the script.</summary>
    /// <param name="text">The whole decoded script.</param>
    /// <param name="position">Where to continue, moved past the line.</param>
    /// <param name="start">Receives where the line starts.</param>
    /// <param name="end">Receives where the line ends, without its line break.</param>
    /// <returns>Whether there was another line.</returns>
    internal static bool NextLine(ReadOnlySpan<char> text, ref int position, out int start, out int end)
    {
        var p = position;
        while (p < text.Length && text[p] is '\r' or '\n' or '﻿')
        {
            p++;
        }

        start = p;
        if (p >= text.Length || text[p] == '\0')
        {
            position = end = text.Length;
            return false;
        }

        var length = text[p..].IndexOfAny(_lineEnds);
        end = length < 0 ? text.Length : p + length;
        position = end < text.Length && text[end] == '\0' ? text.Length : end;
        return true;
    }

    /// <summary>Reads a format field name: spaces are trimmed from both ends.</summary>
    private static bool NextName(ReadOnlySpan<char> format, ref int position, out ReadOnlySpan<char> name)
    {
        if (!NextValue(format, ref position, format.Length, out var start, out var end))
        {
            name = default;
            return false;
        }

        name = format[start..SkipSpacesBackward(format, end, start)];
        return true;
    }

    /// <summary>Reads a Style or Dialogue value as libass's next_token does: leading spaces are skipped, trailing ones kept.</summary>
    private static bool NextValue(ReadOnlySpan<char> text, ref int position, int end, out int start, out int valueEnd)
    {
        start = SkipSpaces(text, position, end);
        if (start >= end)
        {
            valueEnd = position = end;
            return false;
        }

        var comma = text[start..end].IndexOf(',');
        valueEnd = comma < 0 ? end : start + comma;
        position = comma < 0 ? end : valueEnd + 1;
        return true;
    }

    private static int SkipSpaces(ReadOnlySpan<char> text, int position, int end)
    {
        while (position < end && text[position] is ' ' or '\t')
        {
            position++;
        }

        return position;
    }

    private static int SkipSpacesBackward(ReadOnlySpan<char> text, int end, int start)
    {
        while (end > start && text[end - 1] is ' ' or '\t')
        {
            end--;
        }

        return end;
    }

    /// <summary>Reads a value as libass's parse_bool does: "yes" in any case, or a decimal integer above zero.</summary>
    private static bool ParseBool(ReadOnlySpan<char> value)
    {
        var position = SkipSpaces(value, 0, value.Length);
        if (StartsWithAsciiIgnoreCase(value[position..], "yes"))
        {
            return true;
        }

        // strtol skips any C white space, takes one sign and stops at the first non-digit; an overflow stays positive.
        while (position < value.Length && value[position] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
        {
            position++;
        }

        var negative = position < value.Length && value[position] == '-';
        if (position < value.Length && value[position] is '+' or '-')
        {
            position++;
        }

        var nonzero = false;
        for (; position < value.Length && char.IsAsciiDigit(value[position]); position++)
        {
            nonzero |= value[position] != '0';
        }

        return nonzero && !negative;
    }

    /// <summary>Parses a header integer as libass's parse_int_header does: "&amp;H" or "0x" selects hexadecimal,
    /// the value wraps modulo 2^32, and text without digits is zero.</summary>
    private static int ParseIntHeader(ReadOnlySpan<char> value)
    {
        var hexadecimal = StartsWithAsciiIgnoreCase(value, "&h") || StartsWithAsciiIgnoreCase(value, "0x");
        var position = hexadecimal ? 2 : 0;
        position = SkipSpaces(value, position, value.Length);
        var negative = false;
        if (position < value.Length && value[position] is '+' or '-')
        {
            negative = value[position] == '-';
            position++;
        }

        if (hexadecimal && StartsWithAsciiIgnoreCase(value[position..], "0x"))
        {
            position += 2;
        }

        var result = 0u;
        for (; position < value.Length; position++)
        {
            var digit = HexDigit(value[position]);
            if (digit < 0 || digit >= (hexadecimal ? 16 : 10))
            {
                break;
            }

            result = unchecked((result * (hexadecimal ? 16u : 10u)) + (uint)digit);
        }

        return unchecked((int)(negative ? 0u - result : result));
    }

    private static int HexDigit(char value) => value switch
    {
        >= '0' and <= '9' => value - '0',
        >= 'a' and <= 'f' => value - 'a' + 10,
        >= 'A' and <= 'F' => value - 'A' + 10,
        _ => -1
    };

    /// <summary>Parses a tag argument as libass's argtoi32 does with strtoll: leading whitespace and a sign are
    /// accepted, the value saturates to 32 bits, and text without digits is zero.</summary>
    private static int ParseArgument(ReadOnlySpan<char> text, int start, int end)
    {
        while (start < end && text[start] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
        {
            start++;
        }

        var negative = false;
        if (start < end && text[start] is '+' or '-')
        {
            negative = text[start] == '-';
            start++;
        }

        var result = 0L;
        for (; start < end && text[start] is >= '0' and <= '9'; start++)
        {
            result = Math.Min((result * 10) + (text[start] - '0'), int.MaxValue + 1L);
        }

        return (int)Math.Clamp(negative ? -result : result, int.MinValue, int.MaxValue);
    }

    /// <summary>Reads the events with libass's renderer state: the current style, font, drawing mode and wrap style.</summary>
    private ref struct EventReader<TVisitor>
        where TVisitor : struct, IAssScriptVisitor
    {
        private readonly ReadOnlySpan<char> _text;
        private readonly ScriptHeader _header;
        private readonly ref TVisitor _visitor;
        private readonly bool _collectsCharacters;
        private int _visibleStyles;
        private int _defaultStyle;
        private int _eventStyle;
        private int _style;
        private int _familyStyle;
        private int _familyStart;
        private int _familyLength;
        private int _bold;
        private int _italic;
        private int _drawingScale;
        private int _wrapStyle;
        private bool _fontChanged;

        // The end of an override block and the position from which it has no more ')'. An unclosed "\t(" is read again from
        // its arguments on, so without this a long chain of them would scan the rest of the block once for each.
        private int _unclosedEnd;
        private int _unclosedStart;

        public EventReader(ReadOnlySpan<char> text, ScriptHeader header, ref TVisitor visitor)
        {
            _text = text;
            _header = header;
            _visitor = ref visitor;
            _collectsCharacters = visitor.CollectsCharacters;
            _visibleStyles = 1;
            _defaultStyle = BuiltInStyle;
        }

        public void Read(CancellationToken cancellationToken)
        {
            var section = Section.None;
            var eventFormat = _defaultEventFormat;
            var position = 0;
            var lines = 0;
            while (NextLine(_text, ref position, out var start, out var end))
            {
                if (++lines % CancellationInterval == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                start = SkipSpaces(_text, start, end);
                var line = _text[start..end];
                if (ReadSectionHeader(line, ref section))
                {
                    continue;
                }

                if (section == Section.Styles)
                {
                    // Styles become visible to Style fields in file order; libass's default style is the last one
                    // named exactly "Default" so far, or its built-in one.
                    if (line.StartsWith("Style:", StringComparison.Ordinal))
                    {
                        var index = _visibleStyles++;
                        if (string.Equals(_header.Styles[index].Name, "Default", StringComparison.Ordinal))
                        {
                            _defaultStyle = index;
                        }
                    }
                }
                else if (section == Section.Events)
                {
                    if (line.StartsWith("Format:", StringComparison.Ordinal))
                    {
                        eventFormat = ParseEventFormat(line[7..]);
                    }
                    else if (line.StartsWith("Dialogue:", StringComparison.Ordinal) && _visitor.ShouldReadEvent(line))
                    {
                        ReadDialogue(SkipSpaces(_text, start + 9, end), end, eventFormat);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        private void ReadDialogue(int position, int end, EventField[] format)
        {
            // An event without a Style field uses the built-in style, not the script's default style.
            var style = BuiltInStyle;
            var banner = false;
            foreach (var field in format)
            {
                if (field == EventField.Text)
                {
                    // Text keeps its leading spaces; libass trims trailing CR, tab and space.
                    var textEnd = end;
                    while (textEnd > position && _text[textEnd - 1] is '\r' or '\t' or ' ')
                    {
                        textEnd--;
                    }

                    ReadText(position, textEnd, style, banner);
                    return;
                }

                // libass discards an event that runs out of fields before Text.
                if (!NextValue(_text, ref position, end, out var valueStart, out var valueEnd))
                {
                    return;
                }

                if (field == EventField.Style)
                {
                    style = FindEventStyle(_text[valueStart..valueEnd]);
                }
                else if (field == EventField.Effect)
                {
                    banner = _text[valueStart..valueEnd].StartsWith("Banner;", StringComparison.Ordinal);
                }
            }
        }

        /// <summary>Finds a Dialogue's style as libass's ass_lookup_style does when the event is read.</summary>
        private readonly int FindEventStyle(ReadOnlySpan<char> name)
        {
            while (!name.IsEmpty && name[0] == '*')
            {
                name = name[1..];
            }

            if (Ascii.EqualsIgnoreCase(name, "Default"))
            {
                name = "Default";
            }

            // Names compare exactly, and a later definition wins over an earlier one of the same name.
            if (_header.ByName.TryGetValue(name, out var indexes))
            {
                for (var i = indexes.Count - 1; i >= 0; i--)
                {
                    if (indexes[i] < _visibleStyles)
                    {
                        return indexes[i];
                    }
                }
            }

            return _defaultStyle;
        }

        private void ReadText(int position, int end, int style, bool banner)
        {
            _eventStyle = style;
            ResetToStyle(style);
            _drawingScale = 0;
            _wrapStyle = banner ? 2 : _header.WrapStyle;
            var lastClose = _text[position..end].LastIndexOf('}');
            lastClose = lastClose < 0 ? -1 : position + lastClose;
            while (position < end)
            {
                var c = _text[position];

                // A brace opens an override block only when a closing brace follows it somewhere in the text.
                if (c == '{' && position < lastClose)
                {
                    var close = position + 1 + _text[(position + 1)..end].IndexOf('}');
                    ParseTags(position, close);
                    position = close + 1;
                    continue;
                }

                // Drawing commands run to the next brace and are not looked up in any font.
                if (_drawingScale != 0)
                {
                    var from = c == '{' ? position + 1 : position;
                    var next = _text[from..end].IndexOf('{');
                    position = next < 0 ? end : from + next;
                    continue;
                }

                if (c is not ('{' or '\\' or '\t'))
                {
                    var run = _text[position..end].IndexOfAny(_textSpecials);
                    var runEnd = run < 0 ? end : position + run;
                    if (_collectsCharacters)
                    {
                        EmitRun(position, runEnd);
                    }

                    position = runEnd;
                    continue;
                }

                position = ReadSpecialCharacter(position, end, c);
            }
        }

        /// <summary>Handles the characters libass's ass_get_next_char treats specially.</summary>
        private int ReadSpecialCharacter(int position, int end, char c)
        {
            if (c == '\t')
            {
                Emit(' ');
                return position + 1;
            }

            if (c == '\\' && position + 1 < end)
            {
                switch (_text[position + 1])
                {
                    case 'N':
                        return position + 2;
                    case 'n':
                        // A soft break is a space unless the wrap style is 2, where it breaks the line.
                        if (_wrapStyle != 2)
                        {
                            Emit(' ');
                        }

                        return position + 2;
                    case 'h':
                        Emit(NoBreakSpace);
                        return position + 2;
                    case '{':
                    case '}':
                        Emit(_text[position + 1]);
                        return position + 2;
                }
            }

            // A backslash before anything else, and a brace without a closing one, are literal.
            Emit(c);
            return position + 1;
        }

        /// <summary>Applies the override tags of one block as libass's ass_parse_tags does.</summary>
        private void ParseTags(int position, int end)
        {
            Span<int> arguments = stackalloc int[2 * MaximumArguments];
            while (position < end)
            {
                var slash = _text[position..end].IndexOf('\\');
                if (slash < 0)
                {
                    break;
                }

                position += slash + 1;
                position = SkipSpaces(_text, position, end);
                var nameEnd = _text[position..end].IndexOfAny(_tagNameEnds);
                nameEnd = nameEnd < 0 ? end : position + nameEnd;
                var next = nameEnd;
                if (nameEnd == position)
                {
                    continue;
                }

                // Parenthesized arguments are split for every tag, before the argument that follows the name.
                var count = 0;
                var backslashArgument = false;
                if (next < end && _text[next] == '(')
                {
                    next = SplitArguments(next + 1, end, arguments, ref count, ref backslashArgument);
                }

                var name = _text[position..nameEnd];
                switch (name[0])
                {
                    case 'f' when name.StartsWith("fn", StringComparison.Ordinal):
                        PushArgument(arguments, ref count, position + 2, nameEnd);
                        ApplyFontName(arguments, count);
                        break;
                    case 'b' when !name.StartsWith("blur", StringComparison.Ordinal) && !name.StartsWith("bord", StringComparison.Ordinal) && !name.StartsWith("be", StringComparison.Ordinal):
                        PushArgument(arguments, ref count, position + 1, nameEnd);
                        ApplyBold(arguments, count);
                        break;
                    case 'i' when !name.StartsWith("iclip", StringComparison.Ordinal):
                        PushArgument(arguments, ref count, position + 1, nameEnd);
                        ApplyItalic(arguments, count);
                        break;
                    case 'r':
                        PushArgument(arguments, ref count, position + 1, nameEnd);
                        ApplyReset(arguments, count);
                        break;
                    case 'p' when !name.StartsWith("pos", StringComparison.Ordinal) && !name.StartsWith("pbo", StringComparison.Ordinal):
                        PushArgument(arguments, ref count, position + 1, nameEnd);
                        var scale = count > 0 ? ParseArgument(_text, arguments[0], arguments[1]) : 0;
                        _drawingScale = Math.Max(0, scale);
                        break;
                    case 'q':
                        PushArgument(arguments, ref count, position + 1, nameEnd);
                        var wrap = count > 0 ? ParseArgument(_text, arguments[0], arguments[1]) : 0;
                        _wrapStyle = count > 0 && wrap is >= 0 and <= 3 ? wrap : _header.WrapStyle;
                        break;
                    case 't':
                        // \t applies its tags whatever the transition's progress; font, weight, slant, reset and
                        // drawing tags do not interpolate, so they take effect at once.
                        var last = count - 1;
                        if (last is >= 0 and <= 3 && backslashArgument)
                        {
                            var nestedStart = arguments[2 * last];
                            var nestedEnd = arguments[(2 * last) + 1];
                            if (nestedEnd < end)
                            {
                                ParseTags(nestedStart, nestedEnd);
                            }
                            else
                            {
                                next = nestedStart;
                            }
                        }

                        break;
                }

                position = next;
            }
        }

        private int SplitArguments(int position, int end, scoped Span<int> arguments, ref int count, ref bool backslashArgument)
        {
            while (true)
            {
                position = SkipSpaces(_text, position, end);
                var stop = _text[position..end].IndexOfAny(_argumentEnds);
                var argumentEnd = stop < 0 ? end : position + stop;
                if (argumentEnd < end && _text[argumentEnd] == ',')
                {
                    PushArgument(arguments, ref count, position, argumentEnd);
                    position = argumentEnd + 1;
                    continue;
                }

                // From a backslash on, commas no longer split: the rest up to the first ')' is one argument.
                if (argumentEnd < end && _text[argumentEnd] == '\\')
                {
                    backslashArgument = true;
                    argumentEnd = FindClosingParenthesis(argumentEnd, end);
                }

                PushArgument(arguments, ref count, position, argumentEnd);
                return argumentEnd < end ? argumentEnd + 1 : end;
            }
        }

        private int FindClosingParenthesis(int position, int end)
        {
            if (_unclosedEnd == end && position >= _unclosedStart)
            {
                return end;
            }

            var close = _text[position..end].IndexOf(')');
            if (close >= 0)
            {
                return position + close;
            }

            _unclosedEnd = end;
            _unclosedStart = position;
            return end;
        }

        private readonly void PushArgument(Span<int> arguments, ref int count, int start, int end)
        {
            if (count >= MaximumArguments)
            {
                return;
            }

            end = SkipSpacesBackward(_text, end, start);
            if (end > start)
            {
                arguments[2 * count] = start;
                arguments[(2 * count) + 1] = end;
                count++;
            }
        }

        private void ApplyFontName(scoped ReadOnlySpan<int> arguments, int count)
        {
            // libass resets to the current style's font for an empty \fn and for exactly "\fn0".
            if (count > 0 && !(arguments[1] - arguments[0] == 1 && _text[arguments[0]] == '0'))
            {
                var start = SkipSpaces(_text, arguments[0], arguments[1]);
                if (start < arguments[1] && _text[start] == '@')
                {
                    start++;
                }

                _visitor.OnOverrideFontName(start, arguments[1] - start);
                _familyStyle = -1;
                _familyStart = start;
                _familyLength = arguments[1] - start;
            }
            else
            {
                _familyStyle = _style;
            }

            _fontChanged = true;
        }

        private void ApplyBold(scoped ReadOnlySpan<int> arguments, int count)
        {
            // Text without digits reads as 0, so it is valid and means regular; other values reset to the style.
            var value = count > 0 ? ParseArgument(_text, arguments[0], arguments[1]) : 0;
            _bold = count > 0 && (value is 0 or 1 || value >= 100) ? value : _header.Styles[_style].Bold;
            _fontChanged = true;
        }

        private void ApplyItalic(scoped ReadOnlySpan<int> arguments, int count)
        {
            var value = count > 0 ? ParseArgument(_text, arguments[0], arguments[1]) : 0;
            _italic = count > 0 && value is 0 or 1 ? value : _header.Styles[_style].Italic;
            _fontChanged = true;
        }

        private void ApplyReset(scoped ReadOnlySpan<int> arguments, int count)
        {
            // \r looks the name up exactly among all styles of the file; an unknown name means the event's style.
            // It leaves drawing mode and the wrap style alone.
            var style = _eventStyle;
            if (count > 0 && _header.ByName.TryGetValue(_text[arguments[0]..arguments[1]], out var indexes))
            {
                style = indexes[^1];
            }

            ResetToStyle(style);
        }

        private void ResetToStyle(int style)
        {
            var info = _header.Styles[style];
            _style = style;
            _familyStyle = style;
            _bold = info.Bold;
            _italic = info.Italic;
            _fontChanged = true;
        }

        private void EmitRun(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                var c = _text[i];
                if (char.IsHighSurrogate(c) && i + 1 < end && char.IsLowSurrogate(_text[i + 1]))
                {
                    Emit((uint)char.ConvertToUtf32(c, _text[i + 1]));
                    i++;
                }
                else
                {
                    Emit(c);
                }
            }
        }

        private void Emit(uint codepoint)
        {
            if (!_collectsCharacters)
            {
                return;
            }

            if (_fontChanged)
            {
                _fontChanged = false;

                // libass's ass_update_font: 1 is bold (700), 0 is regular (400), and 100 or more is an exact weight.
                var weight = _bold is 1 or -1 ? 700 : _bold <= 0 ? 400 : _bold;
                var style = _familyStyle >= 0 ? _header.Styles[_familyStyle] : null;
                var family = style is null ? _text.Slice(_familyStart, _familyLength) : style.Family.AsSpan();
                _visitor.OnFont(family, weight, _italic != 0, style is null || style.NamesFamily);
            }

            _visitor.OnCharacter(codepoint);
        }
    }

    private sealed record StyleInfo(string Name, string Family, bool NamesFamily, int Bold, int Italic);

    /// <summary>The styles and Script Info values libass has after reading the whole file.</summary>
    private sealed class ScriptHeader
    {
        private readonly Dictionary<string, List<int>> _indexesByName = new(StringComparer.Ordinal);

        public ScriptHeader()
        {
            // libass's built-in default style comes first: Arial, with the exact weight 200 it gives Bold.
            Add(new StyleInfo("Default", UnnamedFamily, false, 200, 0));
            ByName = _indexesByName.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        public List<StyleInfo> Styles { get; } = [];

        public int WrapStyle { get; set; }

        public Dictionary<string, List<int>>.AlternateLookup<ReadOnlySpan<char>> ByName { get; }

        public void Add(StyleInfo style)
        {
            if (!_indexesByName.TryGetValue(style.Name, out var indexes))
            {
                indexes = [];
                _indexesByName[style.Name] = indexes;
            }

            indexes.Add(Styles.Count);
            Styles.Add(style);
        }
    }
}
