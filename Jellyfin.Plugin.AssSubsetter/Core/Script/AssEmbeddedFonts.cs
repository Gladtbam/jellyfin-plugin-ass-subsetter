using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Core.Script;

/// <summary>Reads the names of the fonts a script carries in its own [Fonts] section.</summary>
/// <remarks>
///     A client loads these fonts itself, so a script that carries a font does not need it from the library. Only the
///     name table is read, by the plugin's own bounds-checked reader; no font engine loads the untrusted data.
/// </remarks>
internal static class AssEmbeddedFonts
{
    private const string FontNamePrefix = "fontname:";

    /// <summary>Lists every name by which the embedded fonts can be requested.</summary>
    /// <param name="text">The whole decoded script.</param>
    /// <returns>The family, full and PostScript names, compared without case as libass does; empty without readable fonts.</returns>
    internal static HashSet<string> ReadNames(ReadOnlySpan<char> text)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var section = AssScriptReader.Section.None;
        var position = 0;
        List<byte>? encoded = null;
        while (AssScriptReader.NextLine(text, ref position, out var start, out var end))
        {
            var line = text[start..end];
            if (AssScriptReader.ReadSectionHeader(line, ref section) || section != AssScriptReader.Section.Fonts)
            {
                continue;
            }

            if (line.StartsWith(FontNamePrefix, StringComparison.Ordinal))
            {
                AddNames(encoded, names);
                encoded = [];
                continue;
            }

            foreach (var character in encoded is null ? [] : line)
            {
                encoded!.Add((byte)((character - 33) & 0x3F));
            }
        }

        AddNames(encoded, names);
        return names;
    }

    private static void AddNames(List<byte>? encoded, HashSet<string> names)
    {
        // libass rejects a font whose encoded length leaves a single character over.
        if (encoded is null || encoded.Count == 0 || encoded.Count % 4 == 1)
        {
            return;
        }

        try
        {
            foreach (var face in OpenTypeFontReader.Read(Decode(encoded)).Faces)
            {
                names.UnionWith(FontFaceInspector.ReadNames(face).Where(record => record.NameId is 1 or 4 or 6 or 16).Select(record => record.Value));
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or OverflowException)
        {
            // A font that cannot be read supplies nothing, so requests for it stay missing.
        }
    }

    /// <summary>Joins the 6-bit values: 4 make 3 bytes, and a final 2 or 3 make 1 or 2 bytes.</summary>
    private static byte[] Decode(List<byte> encoded)
    {
        var data = new byte[encoded.Count * 3 / 4];
        for (var index = 0; index < data.Length; index++)
        {
            var first = index / 3 * 4;
            data[index] = (byte)((index % 3) switch
            {
                0 => (encoded[first] << 2) | (encoded[first + 1] >> 4),
                1 => (encoded[first + 1] << 4) | (encoded[first + 2] >> 2),
                _ => (encoded[first + 2] << 6) | encoded[first + 3]
            });
        }

        return data;
    }
}
