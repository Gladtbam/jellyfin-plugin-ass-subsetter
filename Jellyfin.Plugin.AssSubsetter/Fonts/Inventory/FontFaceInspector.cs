using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Extracts deterministic OpenType name, style, coverage, vertical, color, and variation evidence.
/// </summary>
public static class FontFaceInspector
{
    private static readonly uint _nameTag = OpenTypeTag.FromString("name");
    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");
    private static readonly uint _headTag = OpenTypeTag.FromString("head");
    private static readonly uint _os2Tag = OpenTypeTag.FromString("OS/2");
    private static readonly uint _postTag = OpenTypeTag.FromString("post");
    private static readonly uint _fvarTag = OpenTypeTag.FromString("fvar");

    /// <summary>The technology of a Face whose outlines are CFF2, which HarfBuzz 8.3 cannot pin to an instance.</summary>
    public const string Cff2Technology = "OpenType CFF2";

    /// <summary>The <see cref="InspectionVersion"/> on every platform but macOS, which adds one to it.</summary>
    internal const int BaseInspectionVersion = 9;

    /// <summary>
    /// Gets the version of the evidence this inspector extracts. Inventory records written by an earlier version are
    /// inspected again on the next scan instead of being reused.
    /// </summary>
    /// <remarks>
    /// Version 1 decoded legacy CJK and Macintosh name encodings as UTF-16 or Latin-1, and refused fonts that map
    /// characters only through a Windows symbol cmap. Version 2 recorded neither the variation axes nor the named
    /// instances that lookup now resolves instance names and weights to. Version 3 refused a cmap format 4 subtable
    /// whose length runs past the end of the cmap table, which FreeType and HarfBuzz cut to fit. On macOS, version 4
    /// also refused every collection Face past the first, which Skia could not open there by its index; macOS is one
    /// version ahead, so those files were inspected again there while Windows and Linux kept what they inspected.
    /// Version 4, 5 on macOS, refused a Face whose Unicode cmap maps a character to two glyphs or maps a surrogate,
    /// where it now leaves those characters out of the coverage. Version 5, 6 on macOS, refused a Face that maps
    /// characters only through a Windows legacy CJK cmap, which it now reads by the cmap's code page. Version 6, 7 on
    /// macOS, refused a cmap format 4 subtable that looks glyph IDs up past its declared length, within the cmap table,
    /// where FreeType reads them. Version 7, 8 on macOS, refused a Mac font suitcase, which the inventory now reads
    /// through its sfnt resources, whatever the file's extension. Version 8, 9 on macOS, recorded a weight class below 10
    /// as it is written and every Face without an OS/2 table as upright and regular, which are now read as libass reads
    /// them; preferred a platform 0 cmap to the Windows symbol cmap that libass draws from; and refused a Face for one
    /// name record whose value lies outside the table.
    /// </remarks>
    public static int InspectionVersion { get; } = OperatingSystem.IsMacOS() ? BaseInspectionVersion + 1 : BaseInspectionVersion;

    /// <summary>Extracts deterministic evidence from a validated Face without opening the source file again.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>A classifiable result, or a refusal result with the failed proof.</returns>
    public static InspectedFontFace Inspect(OpenTypeFace face) => Inspect(face, inventoryOnly: false);

    /// <summary>
    /// Extracts only what the inventory stores, and verifies that Skia can open the Face. The classification, coverage,
    /// names and style are those of the full inspection, but <see cref="InspectedFontFace.UnicodeMappings"/> and
    /// <see cref="InspectedFontFace.VariationMappings"/> are left empty, which spares building them for every Face of a
    /// library on each scan.
    /// </summary>
    /// <param name="data">The whole font file, shared by every Face of a collection.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from the same bytes.</param>
    /// <returns>A classifiable result only when both direct parsing and Skia validation succeed.</returns>
    internal static InspectedFontFace InspectForInventory(SKData data, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(data);
        var inspected = Inspect(face, inventoryOnly: true);
        if (!inspected.IsClassifiable)
        {
            return inspected;
        }

        using var typeface = SkiaFaceLoader.Open(data, face);
        return typeface is null
            ? InspectedFontFace.Unclassifiable(inspected.FaceIndex, "Skia could not open the parsed physical Face.")
            : inspected;
    }

    private static InspectedFontFace Inspect(OpenTypeFace face, bool inventoryOnly)
    {
        ArgumentNullException.ThrowIfNull(face);
        try
        {
            var nameRecords = ReadNames(GetRequiredTable(face, _nameTag));
            var familyName = SelectName(nameRecords, 16) ?? SelectName(nameRecords, 1) ?? SelectName(nameRecords, 4) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(familyName))
            {
                return InspectedFontFace.Unclassifiable(face.FaceIndex, "No usable family identity exists in the name table.");
            }

            var styleName = SelectName(nameRecords, 17) ?? SelectName(nameRecords, 2) ?? "Regular";
            var cmap = CmapReader.Read(GetRequiredTable(face, _cmapTag).Data.Span, inventoryOnly);
            if (cmap.Coverage.Count == 0)
            {
                return InspectedFontFace.Unclassifiable(face.FaceIndex, cmap.Failure ?? "No valid encoded Unicode coverage could be proven from cmap.");
            }

            (var weight, var width, var italic) = ReadStyle(face);
            var unitsPerEm = ReadUnitsPerEm(face);
            var axes = ReadVariationAxes(face);
            var instances = axes.Count == 0
                ? []
                : FontNamedInstanceReader.Read(face.Tables[_fvarTag].Data.Span, axes, nameRecords, weight, width, italic);
            var headRevision = ReadHeadVersion(face);
            var version = SelectName(nameRecords, 5) ?? headRevision;
            string[] aliases =
            [
                .. nameRecords
                    .Where(record => record.NameId is 1 or 4 or 6 or 16)
                    .Select(record => record.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            ];

            return new InspectedFontFace
            {
                FaceIndex = face.FaceIndex,
                IsClassifiable = true,
                FamilyName = familyName,
                StyleName = styleName,
                Names = aliases,
                NameRecords = nameRecords,
                Weight = weight,
                Width = width,
                Slant = italic ? 1 : 0,
                IsItalic = italic,
                IsFixedPitch = ReadFixedPitch(face),
                Technology = GetTechnology(face),
                UnitsPerEm = unitsPerEm,
                Version = version,
                HeadRevision = headRevision,
                VendorId = ReadVendorId(face),
                ValidCmapCount = cmap.ValidCount,

                // Characters with neither a valid Unicode nor a symbol subtable can only come from a legacy one.
                MapsThroughLegacyCmap = cmap.ValidCount == 0,
                UnicodeCoverage = cmap.Coverage,
                UnicodeMappings = cmap.Mappings,
                IsMappingComplete = cmap.IsComplete,
                VariationSelectors = cmap.Selectors,
                VariationMappings = cmap.VariationMappings,
                VariationAxes = axes,
                NamedInstances = instances
            };
        }
        catch (InvalidDataException exception)
        {
            return InspectedFontFace.Unclassifiable(face.FaceIndex, exception.Message);
        }
    }

    private static OpenTypeTable GetRequiredTable(OpenTypeFace face, uint tag)
    {
        if (!face.Tables.TryGetValue(tag, out var table))
        {
            throw new InvalidDataException($"Required table {OpenTypeTag.ToString(tag)} is missing.");
        }

        return table;
    }

    /// <summary>Reads the names a Face gives itself, without loading its glyphs.</summary>
    /// <param name="face">The parsed Face.</param>
    /// <returns>Every readable name record; empty for a Face without a name table.</returns>
    /// <exception cref="InvalidDataException">The name table is malformed.</exception>
    internal static IReadOnlyList<OpenTypeNameRecord> ReadNames(OpenTypeFace face)
        => face.Tables.TryGetValue(_nameTag, out var table) ? ReadNames(table) : [];

    private static List<OpenTypeNameRecord> ReadNames(OpenTypeTable table)
    {
        var data = table.Data.Span;
        OpenTypeFontReader.EnsureRange(data.Length, 0, 6, "name header");
        var format = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        if (format is not 0 and not 1)
        {
            throw new InvalidDataException("The name-table format is unsupported.");
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        OpenTypeFontReader.EnsureRange(data.Length, 6, checked(count * 12), "name records");
        if (stringOffset > data.Length)
        {
            throw new InvalidDataException("The name string storage offset lies outside the table.");
        }

        var records = new List<OpenTypeNameRecord>(count);
        for (var index = 0; index < count; index++)
        {
            var offset = 6 + (index * 12);
            var platformId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            var encodingId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            var languageId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 4, 2));
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 6, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 8, 2));
            var relativeOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 10, 2));
            var valueOffset = checked(stringOffset + relativeOffset);
            if (valueOffset > data.Length - length)
            {
                // FreeType leaves out only the record whose value is not in the table.
                continue;
            }

            var value = FontNameDecoder.Decode(platformId, encodingId, languageId, data.Slice(valueOffset, length))?.TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(value) && value.All(character => !char.IsControl(character)))
            {
                records.Add(new OpenTypeNameRecord(platformId, encodingId, languageId, nameId, value.Trim()));
            }
        }

        return records;
    }

    private static string? SelectName(IReadOnlyList<OpenTypeNameRecord> records, ushort nameId)
    {
        return OpenTypeNameSelector.SelectPreferred(records.Where(record => record.NameId == nameId));
    }

    // The style as FreeType and libass read it: from head.macStyle when there is no OS/2 table, with fsSelection's oblique
    // bit counted as italic, and with weight classes 1-9 on the scale old Windows fonts wrote them in.
    private static (int Weight, int Width, bool Italic) ReadStyle(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_os2Tag, out var table))
        {
            var macStyle = face.Tables.TryGetValue(_headTag, out var head) && head.Data.Length >= 46
                ? BinaryPrimitives.ReadUInt16BigEndian(head.Data.Span.Slice(44, 2))
                : 0;
            return ((macStyle & 1) != 0 ? 700 : 400, 5, (macStyle & 2) != 0);
        }

        var data = table.Data.Span;
        OpenTypeFontReader.EnsureRange(data.Length, 4, 4, "OS/2 weight and width");
        int weightClass = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        int width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6, 2));
        var selection = data.Length >= 64 ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(62, 2)) : 0;
        var weight = weightClass switch
        {
            0 => (selection & 0x20) != 0 ? 700 : 400,
            4 => 350,
            5 => 400,
            <= 3 or (>= 6 and <= 9) => weightClass * 100,
            _ => weightClass
        };
        return (weight, width, (selection & 0x201) != 0);
    }

    private static bool ReadFixedPitch(OpenTypeFace face)
    {
        return face.Tables.TryGetValue(_postTag, out var table)
            && table.Data.Length >= 16
            && BinaryPrimitives.ReadUInt32BigEndian(table.Data.Span.Slice(12, 4)) != 0;
    }

    private static int ReadUnitsPerEm(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_headTag, out var table) || table.Data.Length < 20)
        {
            return 0;
        }

        return BinaryPrimitives.ReadUInt16BigEndian(table.Data.Span.Slice(18, 2));
    }

    private static string? ReadHeadVersion(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_headTag, out var table) || table.Data.Length < 8)
        {
            return null;
        }

        var raw = BinaryPrimitives.ReadInt32BigEndian(table.Data.Span.Slice(4, 4));
        return (raw / 65536f).ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string? ReadVendorId(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_os2Tag, out var table) || table.Data.Length < 62)
        {
            return null;
        }

        var vendorId = Encoding.ASCII.GetString(table.Data.Span.Slice(58, 4)).Trim();
        return vendorId.Length > 0 && vendorId.All(character => !char.IsControl(character))
            ? vendorId
            : null;
    }

    private static List<FontVariationAxis> ReadVariationAxes(OpenTypeFace face)
    {
        if (!face.Tables.TryGetValue(_fvarTag, out var table))
        {
            return [];
        }

        var data = table.Data.Span;
        OpenTypeFontReader.EnsureRange(data.Length, 0, 16, "fvar header");
        int axesOffset = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        int axisCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8, 2));
        int axisSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(10, 2));
        if (axisCount > 64 || axisSize < 20)
        {
            throw new InvalidDataException("The fvar axis layout is invalid.");
        }

        OpenTypeFontReader.EnsureRange(data.Length, axesOffset, checked(axisCount * axisSize), "fvar axes");
        var axes = new List<FontVariationAxis>(axisCount);
        for (var index = 0; index < axisCount; index++)
        {
            var offset = axesOffset + (index * axisSize);
            var tag = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            var minimum = ReadFixed(data.Slice(offset + 4, 4));
            var defaultValue = ReadFixed(data.Slice(offset + 8, 4));
            var maximum = ReadFixed(data.Slice(offset + 12, 4));
            if (minimum > defaultValue || defaultValue > maximum)
            {
                throw new InvalidDataException("An fvar axis default lies outside its bounds.");
            }

            axes.Add(new FontVariationAxis(
                tag,
                minimum,
                defaultValue,
                maximum,
                BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 16, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 18, 2))));
        }

        return axes;
    }

    private static string GetTechnology(OpenTypeFace face)
    {
        if (HasAnyTable(face, "CFF2"))
        {
            return Cff2Technology;
        }

        if (HasAnyTable(face, "CFF "))
        {
            return "OpenType CFF";
        }

        if (HasTables(face, "glyf", "loca"))
        {
            return "TrueType";
        }

        return "OpenType";
    }

    private static bool HasTables(OpenTypeFace face, params string[] tags) => tags.All(tag => face.Tables.ContainsKey(OpenTypeTag.FromString(tag)));

    private static bool HasAnyTable(OpenTypeFace face, params string[] tags) => tags.Any(tag => face.Tables.ContainsKey(OpenTypeTag.FromString(tag)));

    private static float ReadFixed(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data) / 65536f;
}
