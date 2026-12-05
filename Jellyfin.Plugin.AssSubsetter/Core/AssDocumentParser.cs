using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     A lightweight parser for Advanced SubStation Alpha (ASS) files, extracting required font characters.
/// </summary>
public class AssDocumentParser
{
    /// <summary>
    ///     Parses an ASS file and extracts the unique Unicode codepoints used per font.
    /// </summary>
    /// <param name="filePath">The ASS file path.</param>
    /// <returns>A dictionary mapping FontName to a HashSet of used Unicode codepoints.</returns>
    public Dictionary<FontDescriptor, HashSet<uint>> ExtractUsedCharacters(string filePath)
    {
        using var reader = File.OpenText(filePath);
        return ExtractUsedCharacters(reader, CancellationToken.None);
    }

    /// <summary>Extracts the Unicode codepoints used per font from decoded ASS text.</summary>
    /// <param name="reader">The caller-owned reader positioned at the start of the ASS text.</param>
    /// <param name="cancellationToken">Cancels parsing between lines.</param>
    /// <returns>The codepoints used by each font.</returns>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Preserves the instance API used by consumers that receive this parser through dependency injection.")]
    internal Dictionary<FontDescriptor, HashSet<uint>> ExtractUsedCharacters(TextReader reader, CancellationToken cancellationToken)
    {
        var usedChars = new Dictionary<FontDescriptor, HashSet<uint>>();
        var styles = new Dictionary<string, FontDescriptor>(StringComparer.OrdinalIgnoreCase);

        var inStyles = false;
        var inEvents = false;

        var styleNameIndex = -1;
        var styleFontIndex = -1;
        var styleBoldIndex = -1;
        var styleItalicIndex = -1;

        var eventStyleIndex = 3;
        var eventTextIndex = 9;

        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trimmedLine = line.Trim();
            if (string.IsNullOrEmpty(trimmedLine))
            {
                continue;
            }

            if (trimmedLine.StartsWith('['))
            {
                inStyles = trimmedLine.Equals("[V4+ Styles]", StringComparison.OrdinalIgnoreCase) ||
                           trimmedLine.Equals("[V4 Styles]", StringComparison.OrdinalIgnoreCase);
                inEvents = trimmedLine.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inStyles)
            {
                if (trimmedLine.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    var formatStr = trimmedLine[7..].Trim();
                    var columns = formatStr.Split(',').Select(s => s.Trim().ToLowerInvariant()).ToList();
                    styleNameIndex = columns.IndexOf("name");
                    styleFontIndex = columns.IndexOf("fontname");
                    styleBoldIndex = columns.IndexOf("bold");
                    styleItalicIndex = columns.IndexOf("italic");
                }
                else if (trimmedLine.StartsWith("Style:", StringComparison.OrdinalIgnoreCase))
                {
                    var styleStr = trimmedLine[6..].Trim();
                    var parts = styleStr.Split(',');
                    if (styleNameIndex >= 0 && styleNameIndex < parts.Length &&
                        styleFontIndex >= 0 && styleFontIndex < parts.Length)
                    {
                        var name = NormalizeStyleName(parts[styleNameIndex].Trim());
                        var fontName = parts[styleFontIndex].Trim();
                        if (fontName.StartsWith('@'))
                        {
                            fontName = fontName[1..]; // Ignore @ vertical font prefix
                        }

                        int? weight = null;
                        var isBoldReq = false;
                        var isItalic = false;

                        if (styleBoldIndex >= 0 && styleBoldIndex < parts.Length)
                        {
                            var bStr = parts[styleBoldIndex].Trim();
                            if (bStr == "-1")
                            {
                                isBoldReq = true;
                            }
                            else if (int.TryParse(bStr, out var w))
                            {
                                if (w == 1)
                                {
                                    isBoldReq = true;
                                }
                                else if (w > 1)
                                {
                                    weight = w;
                                }
                            }
                        }

                        if (styleItalicIndex >= 0 && styleItalicIndex < parts.Length)
                        {
                            var iStr = parts[styleItalicIndex].Trim();
                            isItalic = iStr == "-1" || iStr == "1";
                        }

                        var desc = new FontDescriptor(fontName, weight, isBoldReq, isItalic);
                        styles[name] = desc;
                        if (!usedChars.ContainsKey(desc))
                        {
                            usedChars[desc] = [];
                        }
                    }
                }
            }
            else if (inEvents)
            {
                if (trimmedLine.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    var formatStr = trimmedLine[7..].Trim();
                    var columns = formatStr.Split(',').Select(s => s.Trim().ToLowerInvariant()).ToList();
                    eventStyleIndex = columns.IndexOf("style");
                    eventTextIndex = columns.IndexOf("text");
                }
                else if (trimmedLine.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                {
                    var dialogueStr = trimmedLine[9..].Trim();
                    var parts = dialogueStr.Split(',', eventTextIndex + 1);

                    if (eventStyleIndex >= 0 && eventStyleIndex < parts.Length &&
                        eventTextIndex >= 0 && eventTextIndex < parts.Length)
                    {
                        var styleName = NormalizeStyleName(parts[eventStyleIndex].Trim());

                        var text = parts[eventTextIndex];

                        var currentFont = styles.TryGetValue(styleName, out var f) ? f : new FontDescriptor("Arial", null, false, false);
                        var defaultFont = currentFont;

                        if (!usedChars.ContainsKey(currentFont))
                        {
                            usedChars[currentFont] = [];
                        }

                        ParseTextLine(text, currentFont, defaultFont, styles, usedChars);
                    }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<FontDescriptor, HashSet<uint>>();
        // codeql[cs/linq/missed-where] Justification: Traditional foreach avoids LINQ delegate allocation overhead in hot paths.
        foreach (var kvp in usedChars)
        {
            if (kvp.Value.Count > 0)
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        return result;
    }

    private static void ParseTextLine(string text, FontDescriptor currentFont, FontDescriptor defaultFont, Dictionary<string, FontDescriptor> styles, Dictionary<FontDescriptor, HashSet<uint>> usedChars)
    {
        var inDrawingMode = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '{')
            {
                var endTag = text.IndexOf('}', i);
                if (endTag == -1)
                {
                    endTag = text.Length;
                }

                var tagContent = text.Substring(i + 1, endTag - i - 1);

                ApplyOverrideTags(tagContent, ref currentFont, defaultFont, styles, ref inDrawingMode);
                if (!usedChars.ContainsKey(currentFont))
                {
                    usedChars[currentFont] = [];
                }

                i = endTag;
            }
            else
            {
                if (inDrawingMode)
                {
                    continue;
                }

                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    var codepoint = (uint)char.ConvertToUtf32(c, text[i + 1]);
                    usedChars[currentFont].Add(codepoint);
                    i++;
                }
                else
                {
                    if (c == '\\' && i + 1 < text.Length)
                    {
                        var next = text[i + 1];
                        if (next == 'N' || next == 'n' || next == 'h')
                        {
                            i++;
                            continue;
                        }
                    }

                    usedChars[currentFont].Add(c);
                }
            }
        }
    }

    private static void ApplyOverrideTags(
        string content,
        ref FontDescriptor currentFont,
        FontDescriptor defaultFont,
        Dictionary<string, FontDescriptor> styles,
        ref bool inDrawingMode)
    {
        var position = 0;
        while (position < content.Length)
        {
            var slash = content.IndexOf('\\', position);
            if (slash < 0)
            {
                break;
            }

            var start = slash + 1;
            var nameEnd = start;
            // Font and reset names are free-form strings, including letters and parentheses.
            if (content.AsSpan(start).StartsWith("fn", StringComparison.OrdinalIgnoreCase))
            {
                nameEnd += 2;
            }
            else if (start < content.Length && (content[start] == 'r' || content[start] == 'R'))
            {
                nameEnd++;
            }
            else
            {
                while (nameEnd < content.Length && char.IsLetter(content[nameEnd]))
                {
                    nameEnd++;
                }
            }

            var name = content[start..nameEnd].ToLowerInvariant();
            var end = nameEnd;
            var depth = 0;
            var stringArgument = name is "fn" or "r";
            while (end < content.Length)
            {
                var c = content[end];
                if (c == '\\' && (stringArgument || depth == 0))
                {
                    break;
                }

                if (!stringArgument)
                {
                    if (c == '(')
                    {
                        depth++;
                    }
                    else if (c == ')' && depth > 0)
                    {
                        depth--;
                    }
                }

                end++;
            }

            // Parenthesized tags (notably nested transforms) are consumed as a unit.
            // Their children must not leak into the static font/drawing state.
            var value = content[nameEnd..end].Trim();
            position = end;
            switch (name)
            {
                case "fn":
                    if (value.StartsWith('@'))
                    {
                        value = value[1..];
                    }

                    currentFont = currentFont with { FontName = value.Length == 0 ? defaultFont.FontName : value };
                    break;
                case "b":
                    if (int.TryParse(value, out var weight))
                    {
                        currentFont = currentFont with
                        {
                            IsBoldRequest = weight == 1,
                            RequestedWeight = weight is 0 or 1 ? null : weight
                        };
                    }

                    break;
                case "i":
                    if (value is "0" or "1")
                    {
                        currentFont = currentFont with { IsItalic = value == "1" };
                    }

                    break;
                case "r":
                    currentFont = styles.TryGetValue(NormalizeStyleName(value), out var resetFont) ? resetFont : defaultFont;
                    inDrawingMode = false;
                    break;
                case "p":
                    if (int.TryParse(value, out var drawingScale))
                    {
                        inDrawingMode = drawingScale > 0;
                    }

                    break;
            }
        }
    }

    private static string NormalizeStyleName(string styleName)
    {
        if (string.IsNullOrEmpty(styleName))
        {
            return styleName;
        }

        if (styleName.StartsWith('*') || styleName.StartsWith('@'))
        {
            return styleName[1..];
        }

        return styleName;
    }
}
