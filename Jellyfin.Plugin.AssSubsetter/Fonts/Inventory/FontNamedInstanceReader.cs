using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Reads the named instances of a variable Face and names them as fontconfig and FreeType expose them to libass on a
/// desktop: fontconfig lists each instance that differs from the default instance as a font of the same family whose
/// full name is the English family, a space and the instance's subfamily name, and FreeType gives it the PostScript
/// name of the instance's postScriptNameID or one built from the variations prefix and the subfamily name.
/// </summary>
internal static class FontNamedInstanceReader
{
    // FreeType replaces a PostScript name longer than this with a hash it would be pointless to imitate.
    private const int MaximumPostScriptNameLength = 127;

    // fcfreetype.c reads names platform by platform in this order, and within a platform by these name IDs.
    private static readonly ushort[] _platformOrder = [3, 0, 1, 2];
    private static readonly ushort[] _familyNameIds = [21, 16, 1];

    // sfdriver.c builds the variations PostScript prefix from the first of these name IDs the font has.
    private static readonly ushort[] _prefixNameIds = [25, 16, 1];

    private static readonly uint _weightTag = OpenTypeTag.FromString("wght");
    private static readonly uint _widthTag = OpenTypeTag.FromString("wdth");

    /// <summary>Reads every named instance of fvar that has a subfamily name.</summary>
    /// <param name="fvar">The fvar table.</param>
    /// <param name="axes">The axes already read from the same table.</param>
    /// <param name="names">The Face's decoded name records.</param>
    /// <param name="weightClass">The Face's OS/2 weight class.</param>
    /// <param name="widthClass">The Face's OS/2 width class.</param>
    /// <param name="isItalic">Whether the Face itself is italic.</param>
    /// <returns>The instances in fvar order, or none when fvar does not describe them consistently.</returns>
    internal static List<FontNamedInstance> Read(
        ReadOnlySpan<byte> fvar,
        IReadOnlyList<FontVariationAxis> axes,
        IReadOnlyList<OpenTypeNameRecord> names,
        int weightClass,
        int widthClass,
        bool isItalic)
    {
        // Axes that share a tag cannot be pinned one by one, so such a Face is treated as static.
        if (axes.Count == 0 || fvar.Length < 16 || !HasDistinctTags(axes))
        {
            return [];
        }

        int axesOffset = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(4, 2));
        int axisSize = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(10, 2));
        int instanceCount = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(12, 2));
        int instanceSize = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(14, 2));
        var instancesOffset = axesOffset + (axes.Count * axisSize);

        // FreeType accepts only these two record sizes and refuses instances that run past the table.
        var hasPostScriptNameId = instanceSize == (axes.Count * 4) + 6;
        if ((instanceSize != (axes.Count * 4) + 4 && !hasPostScriptNameId)
            || (long)instancesOffset + ((long)instanceCount * instanceSize) > fvar.Length)
        {
            return [];
        }

        var family = FirstEnglish(InFontconfigOrder(names, _familyNameIds));
        var prefix = PostScriptPrefix(names);
        var weightAxis = IndexOf(axes, _weightTag);
        var widthAxis = IndexOf(axes, _widthTag);
        var instances = new List<FontNamedInstance>(instanceCount);
        for (var index = 0; index < instanceCount; index++)
        {
            var record = fvar.Slice(instancesOffset + (index * instanceSize), instanceSize);
            var subfamilyNameId = BinaryPrimitives.ReadUInt16BigEndian(record);
            ushort? postScriptNameId = hasPostScriptNameId ? BinaryPrimitives.ReadUInt16BigEndian(record[^2..]) : null;
            var styles = InFontconfigOrder(names, subfamilyNameId);
            var style = FirstEnglish(styles);

            // fontconfig refuses an instance whose style it cannot name, so libass never sees it.
            if (family is null || style is null)
            {
                continue;
            }

            var coordinates = new FontAxisLocation[axes.Count];
            for (var axis = 0; axis < axes.Count; axis++)
            {
                coordinates[axis] = new(axes[axis].Tag, BinaryPrimitives.ReadInt32BigEndian(record.Slice(4 + (axis * 4), 4)) / 65536f);
            }

            instances.Add(new FontNamedInstance
            {
                Index = index,
                SubfamilyName = style,
                FullName = family.TrimEnd() + " " + style.TrimStart(),
                PostScriptName = PostScriptName(names, prefix, postScriptNameId, subfamilyNameId),
                Coordinates = coordinates,
                Weight = Weight(weightClass, axes, weightAxis, coordinates),
                Width = Width(widthClass, axes, widthAxis, coordinates),
                IsItalic = styles.Any(record => ContainsSlant(record.Value)) || isItalic
            });
        }

        return instances;
    }

    /// <summary>Whether every axis has its own tag, which pinning and persistence both key axes by.</summary>
    /// <param name="axes">The axes.</param>
    /// <returns>Whether the tags are distinct.</returns>
    internal static bool HasDistinctTags(IReadOnlyList<FontVariationAxis> axes)
        => axes.Select(axis => axis.Tag).Distinct().Count() == axes.Count;

    /// <summary>
    /// Maps a wdth coordinate, a percentage of normal width, to the OS/2 width class the way HarfBuzz writes it into an
    /// instanced subset.
    /// </summary>
    /// <param name="width">The width in percent.</param>
    /// <returns>The width class from 1 through 9.</returns>
    internal static int WidthClassFromPercent(double width)
    {
        if (width < 50)
        {
            return 1;
        }

        if (width > 200)
        {
            return 9;
        }

        // Classes 1-7 are 12.5% apart from 50% to 125%; 8 is 150% and 9 is 200%, so interpolate between neighbors.
        var ratio = (width - 50) / 12.5;
        var lower = (int)Math.Floor(ratio);
        var upper = (int)Math.Ceiling(ratio);
        if (upper <= 6)
        {
            if (lower == upper)
            {
                return lower + 1;
            }
        }
        else if (upper == 7)
        {
            (lower, upper) = (6, 8);
        }
        else if (upper == 8)
        {
            if (lower == upper)
            {
                return 8;
            }

            lower = 6;
        }
        else
        {
            if (lower == upper && lower == 12)
            {
                return 9;
            }

            (lower, upper) = (8, 12);
        }

        var lowerWidth = 50 + (lower * 12.5);
        var upperWidth = 50 + (upper * 12.5);
        return (int)Math.Round(lower + ((width - lowerWidth) / (upperWidth - lowerWidth)) + 1, MidpointRounding.AwayFromZero);
    }

    private static int IndexOf(IReadOnlyList<FontVariationAxis> axes, uint tag)
    {
        for (var index = 0; index < axes.Count; index++)
        {
            if (axes[index].Tag == tag)
            {
                return index;
            }
        }

        return -1;
    }

    // fontconfig scales the weight class by the instance's wght relative to the default, as libass then sees it. A wght
    // axis on its own scale is not a weight to this plugin, which keeps such a Face at its default for every weight, so
    // its instances keep the Face's weight class: the class the pinned subset then declares to libass.
    private static int Weight(int weightClass, IReadOnlyList<FontVariationAxis> axes, int weightAxis, FontAxisLocation[] coordinates)
    {
        if (weightAxis < 0
            || axes[weightAxis].DefaultValue == 0
            || !FontVariationAxis.IsOpenTypeWeightRange(axes[weightAxis].MinimumValue, axes[weightAxis].MaximumValue))
        {
            return weightClass;
        }

        var multiplier = coordinates[weightAxis].Value / (double)axes[weightAxis].DefaultValue;
        return (int)Math.Clamp(Math.Round(weightClass * multiplier, MidpointRounding.AwayFromZero), 1, 1000);
    }

    private static int Width(int widthClass, IReadOnlyList<FontVariationAxis> axes, int widthAxis, FontAxisLocation[] coordinates)
    {
        if (widthAxis < 0)
        {
            return widthClass;
        }

        var percent = widthClass switch
        {
            1 => 50d,
            2 => 62.5,
            3 => 75,
            4 => 87.5,
            6 => 112.5,
            7 => 125,
            8 => 150,
            9 => 200,
            _ => 100
        };
        var multiplier = axes[widthAxis].DefaultValue == 0 ? 1d : coordinates[widthAxis].Value / (double)axes[widthAxis].DefaultValue;
        return WidthClassFromPercent(percent * multiplier);
    }

    /// <summary>The records of the given name IDs in the order fontconfig reads them.</summary>
    private static List<OpenTypeNameRecord> InFontconfigOrder(IReadOnlyList<OpenTypeNameRecord> names, params ushort[] nameIds)
    {
        var ordered = new List<OpenTypeNameRecord>();
        foreach (var platform in _platformOrder)
        {
            foreach (var nameId in nameIds)
            {
                // OrderBy is stable, so records that tie keep their name-table order, as fontconfig's sort does.
                ordered.AddRange(names
                    .Where(record => record.PlatformId == platform && record.NameId == nameId)
                    .OrderBy(record => record.EncodingId)
                    .ThenBy(record => record.LanguageId));
            }
        }

        return ordered;
    }

    /// <summary>
    /// The first English value, as fontconfig picks a family and style for the full name it synthesizes, or the first
    /// value when none is English. fontconfig drops a value equal to an earlier one ignoring blanks and case, so an
    /// English name that repeats an earlier non-English one is not English to it.
    /// </summary>
    private static string? FirstEnglish(List<OpenTypeNameRecord> records)
    {
        var seen = new List<string>();
        string? first = null;
        foreach (var record in records)
        {
            var key = new string([.. record.Value.Where(character => character != ' ').Select(char.ToLowerInvariant)]);
            if (seen.Contains(key))
            {
                continue;
            }

            seen.Add(key);
            first ??= record.Value;
            if ((record.PlatformId == 3 && (record.LanguageId & 0x3FF) == 0x009) || (record.PlatformId == 1 && record.LanguageId == 0))
            {
                return record.Value;
            }
        }

        return first;
    }

    // fontconfig's FcContainsSlant: the style names "italic", "kursiv" and "oblique" make a pattern slanted.
    private static bool ContainsSlant(string style)
    {
        var compact = style.Replace(" ", string.Empty, StringComparison.Ordinal);
        return compact.Contains("italic", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("kursiv", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("oblique", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// FreeType's variations PostScript name prefix: the ASCII letters and digits of the first of name IDs 25, 16 and
    /// 1 the font has, from its US-English or first Windows record, else from its English or first Macintosh one.
    /// </summary>
    private static string? PostScriptPrefix(IReadOnlyList<OpenTypeNameRecord> names)
    {
        foreach (var nameId in _prefixNameIds)
        {
            OpenTypeNameRecord? windows = null;
            OpenTypeNameRecord? apple = null;
            foreach (var record in names)
            {
                if (record.NameId != nameId)
                {
                    continue;
                }

                if (record.PlatformId == 3 && record.EncodingId is 0 or 1 && (record.LanguageId == 0x0409 || windows is null))
                {
                    windows = record;
                }

                if (record.PlatformId == 1 && record.EncodingId == 0 && (record.LanguageId == 0 || apple is null))
                {
                    apple = record;
                }
            }

            if (windows is null && apple is null)
            {
                continue;
            }

            // The first name ID present decides; FreeType does not fall back to the next when it yields nothing.
            var prefix = windows is null ? string.Empty : AlphanumericAscii(windows.Value);
            if (prefix.Length == 0 && apple is not null)
            {
                prefix = AlphanumericAscii(apple.Value);
            }

            return prefix.Length == 0 ? null : prefix[..Math.Min(prefix.Length, MaximumPostScriptNameLength - 36)];
        }

        return null;
    }

    private static string? PostScriptName(IReadOnlyList<OpenTypeNameRecord> names, string? prefix, ushort? postScriptNameId, ushort subfamilyNameId)
    {
        // FreeType gives instances no PostScript name at all when it cannot build the prefix.
        if (prefix is null)
        {
            return null;
        }

        string? name = null;
        if (postScriptNameId is 6 or (> 255 and < 32768))
        {
            name = FreeTypeName(names, postScriptNameId.Value);
        }

        if (string.IsNullOrEmpty(name))
        {
            var subfamily = FreeTypeName(names, subfamilyNameId);
            name = subfamily is null ? null : prefix + "-" + AlphanumericAscii(subfamily);
        }

        return name is null || name.Length > MaximumPostScriptNameLength ? null : name;
    }

    /// <summary>
    /// The value FreeType's tt_face_get_name returns: the last English or else first Windows record unless only a
    /// Macintosh record is English, then a Macintosh or Unicode one, with every non-ASCII character as '?'.
    /// </summary>
    private static string? FreeTypeName(IReadOnlyList<OpenTypeNameRecord> names, ushort nameId)
    {
        OpenTypeNameRecord? windows = null;
        OpenTypeNameRecord? appleEnglish = null;
        OpenTypeNameRecord? appleRoman = null;
        OpenTypeNameRecord? unicode = null;
        var windowsEnglish = false;
        foreach (var record in names)
        {
            if (record.NameId != nameId)
            {
                continue;
            }

            switch (record.PlatformId)
            {
                case 0 or 2:
                    unicode = record;
                    break;
                case 1:
                    if (record.LanguageId == 0)
                    {
                        appleEnglish = record;
                    }
                    else if (record.EncodingId == 0)
                    {
                        appleRoman = record;
                    }

                    break;
                case 3 when record.EncodingId is 0 or 1 or 10 && (windows is null || (record.LanguageId & 0x3FF) == 0x009):
                    windows = record;
                    windowsEnglish = (record.LanguageId & 0x3FF) == 0x009;
                    break;
            }
        }

        var apple = appleEnglish ?? appleRoman;
        var chosen = windows is not null && !(apple is not null && !windowsEnglish) ? windows : apple ?? unicode;
        if (chosen is null)
        {
            return null;
        }

        var builder = new StringBuilder(chosen.Value.Length);
        foreach (var character in chosen.Value)
        {
            builder.Append(character is < ' ' or > '\x7F' ? '?' : character);
        }

        return builder.ToString();
    }

    private static string AlphanumericAscii(string value)
        => new([.. value.Where(char.IsAsciiLetterOrDigit)]);
}
