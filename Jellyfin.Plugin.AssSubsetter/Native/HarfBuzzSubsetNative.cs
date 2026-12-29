using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>
///     Native P/Invoke bindings for HarfBuzz subsetting.
/// </summary>
public static partial class HarfBuzzSubsetNative
{
    private const string LibName = HarfBuzzSharpLoader.LibraryName;

    // hb_subset_flags_t and hb_subset_sets_t values from hb-subset.h.
    private const uint NoHintingFlag = 0x00000001;
    private const uint RetainGlyphIdsFlag = 0x00000002;
    private const int NoSubsetTableTagSet = 2;
    private const int DropTableTagSet = 3;
    private const int LayoutFeatureTagSet = 6;

    private static readonly uint _cmapTag = OpenTypeTag.FromString("cmap");
    private static readonly uint _kernTag = OpenTypeTag.FromString("kern");
    private static readonly uint _gposTag = OpenTypeTag.FromString("GPOS");
    private static readonly uint _cff2Tag = OpenTypeTag.FromString("CFF2");
    private static readonly uint _fvarTag = OpenTypeTag.FromString("fvar");
    private static readonly uint _wghtTag = OpenTypeTag.FromString("wght");
    private static readonly uint _os2Tag = OpenTypeTag.FromString("OS/2");
    private static readonly uint _headTag = OpenTypeTag.FromString("head");

    // libass turns these on for vertical ('@') fonts and ligatures; hb-subset's default layout feature set lacks vkna,
    // so Japanese kana would lose their vertical forms. Every other feature libass or HarfBuzz's default shaping
    // enables (vert, kern, liga, clig, ccmp, locl, calt, rlig, mark, mkmk, the script shapers' features) is already in
    // the default set of HarfBuzz 8.3.
    private static readonly uint[] _additionalLayoutFeatures = [OpenTypeTag.FromString("vkna")];

    [LibraryImport(LibName, EntryPoint = "hb_version_string")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbVersionString();

    /// <summary>Returns the loaded HarfBuzz native version used to invalidate deep evidence after a host upgrade.</summary>
    /// <returns>The native version string, or <see langword="null"/> when unavailable.</returns>
    internal static string? GetNativeVersion()
    {
        try
        {
            return Marshal.PtrToStringUTF8(HbVersionString());
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    [LibraryImport(LibName, EntryPoint = "hb_blob_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbBlobCreate(nint data, uint length, int memoryMode, nint userData, nint destroy);

    [LibraryImport(LibName, EntryPoint = "hb_face_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbFaceCreate(nint blob, uint index);

    [LibraryImport(LibName, EntryPoint = "hb_face_reference_table")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbFaceReferenceTable(nint face, uint tag);

    [LibraryImport(LibName, EntryPoint = "hb_font_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbFontCreate(nint face);

    [LibraryImport(LibName, EntryPoint = "hb_font_get_nominal_glyph")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial int HbFontGetNominalGlyph(nint font, uint unicode, out uint glyph);

    [LibraryImport(LibName, EntryPoint = "hb_font_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbFontDestroy(nint font);

    [LibraryImport(LibName, EntryPoint = "hb_subset_input_create_or_fail")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbSubsetInputCreateOrFail();

    [LibraryImport(LibName, EntryPoint = "hb_subset_input_unicode_set")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbSubsetInputUnicodeSet(nint input);

    [LibraryImport(LibName, EntryPoint = "hb_subset_input_set")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbSubsetInputSet(nint input, int setType);

    [LibraryImport(LibName, EntryPoint = "hb_subset_input_set_flags")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbSubsetInputSetFlags(nint input, uint flags);

    [LibraryImport(LibName, EntryPoint = "hb_subset_input_pin_axis_location")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial int HbSubsetInputPinAxisLocation(nint input, nint face, uint axisTag, float axisValue);

    [LibraryImport(LibName, EntryPoint = "hb_set_add")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbSetAdd(nint set, uint codepoint);

    [LibraryImport(LibName, EntryPoint = "hb_set_del")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbSetDel(nint set, uint codepoint);

    [LibraryImport(LibName, EntryPoint = "hb_subset_plan_create_or_fail")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbSubsetPlanCreateOrFail(nint face, nint input);

    [LibraryImport(LibName, EntryPoint = "hb_subset_plan_old_to_new_glyph_mapping")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbSubsetPlanOldToNewGlyphMapping(nint plan);

    [LibraryImport(LibName, EntryPoint = "hb_subset_plan_execute_or_fail")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbSubsetPlanExecuteOrFail(nint plan);

    [LibraryImport(LibName, EntryPoint = "hb_subset_plan_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbSubsetPlanDestroy(nint plan);

    [LibraryImport(LibName, EntryPoint = "hb_map_next")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial int HbMapNext(nint map, ref int index, out uint key, out uint value);

    [LibraryImport(LibName, EntryPoint = "hb_face_reference_blob")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbFaceReferenceBlob(nint face);

    [LibraryImport(LibName, EntryPoint = "hb_blob_get_data")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial IntPtr HbBlobGetData(IntPtr blob, out uint length);

    [LibraryImport(LibName, EntryPoint = "hb_subset_input_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbSubsetInputDestroy(nint input);

    [LibraryImport(LibName, EntryPoint = "hb_face_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbFaceDestroy(nint face);

    [LibraryImport(LibName, EntryPoint = "hb_blob_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbBlobDestroy(nint blob);

    /// <summary>
    ///     Subsets a font in memory keeping only the specified codepoints.
    /// </summary>
    /// <param name="fontData">The raw binary font data.</param>
    /// <param name="faceIndex">The index of the face within a TTC, or 0 for TTF/OTF.</param>
    /// <param name="unicodeCodepoints">A collection of Unicode codepoints to retain.</param>
    /// <param name="logger">The logger for warnings/errors.</param>
    /// <returns>The subsetted binary font data, or null if subsetting failed.</returns>
    public static byte[]? SubsetFont(byte[] fontData, uint faceIndex, IEnumerable<uint> unicodeCodepoints, ILogger logger)
        => SubsetFont(fontData, faceIndex, unicodeCodepoints, HarfBuzzSubsetOptions.Default, logger);

    /// <summary>Subsets a font in memory for libass, optionally pinning a variable font to one instance.</summary>
    /// <param name="fontData">The raw binary font data.</param>
    /// <param name="faceIndex">The index of the face within a TTC, or 0 for TTF/OTF.</param>
    /// <param name="unicodeCodepoints">A collection of Unicode codepoints to retain.</param>
    /// <param name="options">Instance and legacy-table choices for this subset.</param>
    /// <param name="logger">The logger for warnings/errors.</param>
    /// <returns>The subsetted binary font data, or null if this font cannot be subset.</returns>
    /// <exception cref="DllNotFoundException">HarfBuzz is not installed for this platform.</exception>
    /// <exception cref="EntryPointNotFoundException">The HarfBuzz that loaded has no subsetter.</exception>
    internal static byte[]? SubsetFont(byte[] fontData, uint faceIndex, IEnumerable<uint> unicodeCodepoints, HarfBuzzSubsetOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(fontData);
        ArgumentNullException.ThrowIfNull(unicodeCodepoints);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        // hb-subset writes only Unicode cmaps, so a Face that maps characters only through a legacy CJK cmap is subset as
        // the Unicode font that cmap reads as; the client's libass then draws it without converting characters itself.
        // HarfBuzz 8.3 would not find the glyph IDs a format 4 subtable looks up past its declared length, and refuses a
        // Face whose post table it cannot read; those are subset from a copy that HarfBuzz reads as libass does.
        if (faceIndex <= int.MaxValue && SubsetSource.For(fontData, (int)faceIndex) is { } source)
        {
            fontData = source.Data;
            faceIndex = 0;
            if (source.KeepsHinting)
            {
                options = options with { KeepHinting = true };
            }
        }

        return SubsetFont(fontData, faceIndex, unicodeCodepoints, options, null, logger);
    }

    /// <summary>
    ///     Subsets a Face for libass whose glyph outlines are read as they turn out to be needed. The result is the same,
    ///     byte for byte, as from the whole file.
    /// </summary>
    /// <param name="font">The Face.</param>
    /// <param name="unicodeCodepoints">A collection of Unicode codepoints to retain.</param>
    /// <param name="options">Instance and legacy-table choices for this subset.</param>
    /// <param name="logger">The logger for warnings/errors.</param>
    /// <returns>The subsetted binary font data, or null if this font cannot be subset.</returns>
    /// <exception cref="System.IO.IOException">The font file cannot be read.</exception>
    /// <exception cref="DllNotFoundException">HarfBuzz is not installed for this platform.</exception>
    /// <exception cref="EntryPointNotFoundException">The HarfBuzz that loaded has no subsetter.</exception>
    internal static byte[]? SubsetFont(SubsetFontFace font, IEnumerable<uint> unicodeCodepoints, HarfBuzzSubsetOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(unicodeCodepoints);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        return SubsetFont(font.Data, (uint)font.FaceIndex, unicodeCodepoints, font.MapsThroughLegacyCmap ? options with { KeepHinting = true } : options, font.ReadGlyphs, logger);
    }

    private static unsafe byte[]? SubsetFont(
        ReadOnlyMemory<byte> fontData, uint faceIndex, IEnumerable<uint> unicodeCodepoints, HarfBuzzSubsetOptions options, Func<IReadOnlyCollection<uint>, bool>? readGlyphs, ILogger logger)
    {
        using var pin = fontData.Pin();
        var blob = nint.Zero;
        var face = nint.Zero;
        try
        {
            // 1 = HB_MEMORY_MODE_READONLY: HarfBuzz reads the pinned memory directly.
            blob = HbBlobCreate((nint)pin.Pointer, (uint)fontData.Length, 1, nint.Zero, nint.Zero);
            if (blob == nint.Zero)
            {
                logger.LogError("[AssSubsetter] hb_blob_create failed.");
                return null;
            }

            face = HbFaceCreate(blob, faceIndex);
            if (face == nint.Zero)
            {
                logger.LogError("[AssSubsetter] hb_face_create failed.");
                return null;
            }

            uint[] codepoints = [.. unicodeCodepoints];
            var plan = Plan(face, codepoints, options);
            var result = Subset(face, codepoints, plan, readGlyphs, logger);
            if (result is not null && plan.AxisLocations.Count > 0 && options.InstanceStyle is { } style)
            {
                ApplyInstanceStyle(result, style);
            }

            if (result is null && plan.AxisLocations.Count > 0)
            {
                // A location HarfBuzz cannot instance still subsets as the default instance, which libass would draw anyway.
                logger.LogWarning("[AssSubsetter] Instancing a variable font failed; embedding its default instance.");
                result = Subset(face, codepoints, plan with { AxisLocations = [] }, readGlyphs, logger);
            }

            return result;
        }
        catch (Exception ex) when (ex is not (DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or OutOfMemoryException or IOException or UnauthorizedAccessException))
        {
            // Something is wrong with this font. Without a working HarfBuzz, without memory or when the file cannot be
            // read, the font would come out missing, and the caller must not keep that output as if the font were at fault.
            logger.LogError(ex, "[AssSubsetter] Exception occurred during font subsetting via HarfBuzzSharp.");
            return null;
        }
        finally
        {
            if (face != nint.Zero)
            {
                HbFaceDestroy(face);
            }

            if (blob != nint.Zero)
            {
                HbBlobDestroy(blob);
            }
        }
    }

    /// <summary>
    ///     Chooses where to pin a variable font so the embedded font draws the requested weight. libass draws only the
    ///     default instance of an embedded font and fakes bold on top of it, so a bold request would otherwise get a
    ///     smeared regular.
    /// </summary>
    /// <param name="fontData">The raw binary font data.</param>
    /// <param name="faceIndex">The index of the face within a TTC, or 0 for TTF/OTF.</param>
    /// <param name="requestedWeight">The weight the subtitle asks for.</param>
    /// <returns>A location for every axis, or an empty list when the face is not a weight-variable TrueType font.</returns>
    internal static unsafe IReadOnlyList<KeyValuePair<uint, float>> ResolveAxisLocations(ReadOnlyMemory<byte> fontData, uint faceIndex, int requestedWeight)
    {
        using var pin = fontData.Pin();
        var blob = nint.Zero;
        var face = nint.Zero;
        try
        {
            blob = HbBlobCreate((nint)pin.Pointer, (uint)fontData.Length, 1, nint.Zero, nint.Zero);
            face = blob == nint.Zero ? nint.Zero : HbFaceCreate(blob, faceIndex);
            if (face == nint.Zero || ReadTable(face, _cff2Tag, static cff2 => cff2.Length > 0))
            {
                return [];
            }

            return ReadTable(face, _fvarTag, fvar => ChooseAxisLocations(fvar, requestedWeight));
        }
        finally
        {
            if (face != nint.Zero)
            {
                HbFaceDestroy(face);
            }

            if (blob != nint.Zero)
            {
                HbBlobDestroy(blob);
            }
        }
    }

    /// <summary>
    ///     Picks the named instance nearest the requested weight, preferring instances that leave the other axes at
    ///     their defaults, as fontconfig lists them to libass on a desktop; without named instances the weight is
    ///     clamped to the axis and the other axes stay at their defaults.
    /// </summary>
    /// <param name="fvar">The fvar table.</param>
    /// <param name="requestedWeight">The weight the subtitle asks for.</param>
    /// <returns>
    ///     A location for every axis in fvar order, or an empty list when the font has no weight axis on the OpenType
    ///     weight scale.
    /// </returns>
    internal static KeyValuePair<uint, float>[] ChooseAxisLocations(ReadOnlySpan<byte> fvar, int requestedWeight)
    {
        if (fvar.Length < 16)
        {
            return [];
        }

        int axesOffset = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(4, 2));
        int axisCount = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(8, 2));
        int axisSize = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(10, 2));
        int instanceCount = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(12, 2));
        int instanceSize = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(14, 2));
        if (axisCount == 0 || axisSize < 20 || axesOffset + (axisCount * axisSize) > fvar.Length)
        {
            return [];
        }

        var tags = new uint[axisCount];
        var minimums = new float[axisCount];
        var defaults = new float[axisCount];
        var maximums = new float[axisCount];
        var weightAxis = -1;
        for (var axis = 0; axis < axisCount; axis++)
        {
            var record = fvar.Slice(axesOffset + (axis * axisSize), 20);
            tags[axis] = BinaryPrimitives.ReadUInt32BigEndian(record);
            minimums[axis] = ReadFixed(record.Slice(4, 4));
            defaults[axis] = ReadFixed(record.Slice(8, 4));
            maximums[axis] = ReadFixed(record.Slice(12, 4));
            if (tags[axis] == _wghtTag && weightAxis < 0)
            {
                weightAxis = axis;
            }
        }

        // A weight axis on its own scale cannot take a weight class, so the font keeps its default instance.
        if (weightAxis < 0 || !FontVariationAxis.IsOpenTypeWeightRange(minimums[weightAxis], maximums[weightAxis]))
        {
            return [];
        }

        var location = (float[])defaults.Clone();
        location[weightAxis] = Math.Clamp(requestedWeight, minimums[weightAxis], maximums[weightAxis]);
        var instancesOffset = axesOffset + (axisCount * axisSize);
        var bestDistance = float.PositiveInfinity;
        var bestOffAxis = true;
        if (instanceSize >= 4 + (axisCount * 4))
        {
            for (var instance = 0; instance < instanceCount && instancesOffset + ((instance + 1) * instanceSize) <= fvar.Length; instance++)
            {
                var coordinates = fvar.Slice(instancesOffset + (instance * instanceSize) + 4, axisCount * 4);
                var offAxis = false;
                for (var axis = 0; axis < axisCount; axis++)
                {
                    offAxis |= axis != weightAxis && ReadFixed(coordinates.Slice(axis * 4, 4)) != defaults[axis];
                }

                var distance = Math.Abs(ReadFixed(coordinates.Slice(weightAxis * 4, 4)) - requestedWeight);
                if ((bestOffAxis && !offAxis) || (bestOffAxis == offAxis && distance < bestDistance))
                {
                    bestDistance = distance;
                    bestOffAxis = offAxis;
                    for (var axis = 0; axis < axisCount; axis++)
                    {
                        location[axis] = Math.Clamp(ReadFixed(coordinates.Slice(axis * 4, 4)), minimums[axis], maximums[axis]);
                    }
                }
            }
        }

        var result = new KeyValuePair<uint, float>[axisCount];
        for (var axis = 0; axis < axisCount; axis++)
        {
            result[axis] = new(tags[axis], location[axis]);
        }

        return result;
    }

    /// <summary>
    ///     Makes an instanced subset declare its instance's style. HarfBuzz writes the wght and wdth coordinates as the
    ///     weight and width classes, which is not what fontconfig reports for a font whose weight class is not its
    ///     default wght, and leaves the italic bits of the default instance, so an italic instance of an upright font
    ///     would be both chosen for upright text and slanted again by libass.
    /// </summary>
    /// <param name="font">A single-Face subset, changed in place.</param>
    /// <param name="style">The instance's style.</param>
    internal static void ApplyInstanceStyle(byte[] font, HarfBuzzInstanceStyle style)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(style);
        if (font.Length < 12)
        {
            return;
        }

        int tableCount = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4, 2));
        if (12 + (tableCount * 16) > font.Length)
        {
            return;
        }

        for (var table = 0; table < tableCount; table++)
        {
            var record = font.AsSpan(12 + (table * 16), 16);
            var tag = BinaryPrimitives.ReadUInt32BigEndian(record);
            var offset = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4));
            var length = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12, 4));
            if ((ulong)offset + length > (ulong)font.Length)
            {
                return;
            }

            if (tag == _os2Tag && length >= 64)
            {
                var os2 = font.AsSpan((int)offset, (int)length);
                BinaryPrimitives.WriteUInt16BigEndian(os2.Slice(4, 2), (ushort)Math.Clamp(style.Weight, 0, 1000));
                if (style.Width is >= 1 and <= 9)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(os2.Slice(6, 2), (ushort)style.Width);
                }

                // Bit 0 is ITALIC, 6 REGULAR and 9 OBLIQUE; the BOLD bit stays as the font set it, as on a desktop.
                var selection = BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(62, 2));
                selection = (ushort)(style.IsItalic ? (selection | 0x0001) & ~0x0040 : selection & ~0x0201);
                BinaryPrimitives.WriteUInt16BigEndian(os2.Slice(62, 2), selection);
            }
            else if (tag == _headTag && length >= 54)
            {
                // FreeType reads the italic style from macStyle when it does not find OS/2.
                var macStyle = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan((int)offset + 44, 2));
                macStyle = (ushort)(style.IsItalic ? macStyle | 0x0002 : macStyle & ~0x0002);
                BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan((int)offset + 44, 2), macStyle);
            }
        }

        SfntChecksum.Update(font);
    }

    private static float ReadFixed(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data) / 65536f;

    private static SubsetPlan Plan(nint face, uint[] codepoints, HarfBuzzSubsetOptions options)
    {
        // A symbol cmap whose first character cannot be read is addressed as the usual U+F000 page.
        var symbol = ReadTable(face, _cmapTag, static cmap => CmapReader.SymbolSubtable(cmap) is null ? (uint?)null : CmapReader.ReadSymbolOffset(cmap) ?? 0xF000U);

        // HarfBuzz 8.3 keeps the CFF2 charstrings' blends while dropping fvar when asked to instance them, so the
        // result would draw the default outlines under the pinned weight. libass draws that default instance anyway.
        var locations = options.AxisLocations.Count > 0 && !ReadTable(face, _cff2Tag, static cff2 => cff2.Length > 0)
            ? options.AxisLocations
            : [];
        var kerning = options.KeepLegacyKerning && KernsRetainedGlyphs(face, codepoints);
        return new SubsetPlan(symbol, kerning, locations, options.KeepHinting);
    }

    private static byte[]? Subset(nint face, uint[] codepoints, SubsetPlan plan, Func<IReadOnlyCollection<uint>, bool>? readGlyphs, ILogger logger)
    {
        var input = HbSubsetInputCreateOrFail();
        if (input == nint.Zero)
        {
            logger.LogError("[AssSubsetter] hb_subset_input_create_or_fail failed.");
            return null;
        }

        var subsetFace = nint.Zero;
        var resultBlob = nint.Zero;
        try
        {
            var unicodeSet = HbSubsetInputUnicodeSet(input);
            var features = HbSubsetInputSet(input, LayoutFeatureTagSet);
            var passThrough = HbSubsetInputSet(input, NoSubsetTableTagSet);
            var dropped = HbSubsetInputSet(input, DropTableTagSet);
            if (unicodeSet == nint.Zero || features == nint.Zero || passThrough == nint.Zero || dropped == nint.Zero)
            {
                logger.LogError("[AssSubsetter] hb_subset_input sets are unavailable.");
                return null;
            }

            foreach (var codepoint in codepoints)
            {
                HbSetAdd(unicodeSet, codepoint);
                if (codepoint == 0xA0)
                {
                    // Older libass releases, such as 0.17.1, look a no-break space (\h) up as a space.
                    HbSetAdd(unicodeSet, ' ');
                }

                // libass looks a symbol-font character up as GDI does: the low byte, added to the page the cmap starts on.
                if (plan.SymbolOffset is { } offset)
                {
                    if (codepoint <= 0xFF)
                    {
                        HbSetAdd(unicodeSet, offset + codepoint);
                    }
                    else if (codepoint is >= 0xF020 and <= 0xF0FF)
                    {
                        HbSetAdd(unicodeSet, offset + (codepoint & 0xFF));
                    }
                }
            }

            foreach (var feature in _additionalLayoutFeatures)
            {
                HbSetAdd(features, feature);
            }

            // libass renders unhinted by default, so hinting programs and their tables are dead weight: often half a
            // CJK subset. FreeType still runs them for tricky fonts, whose glyphs they assemble.
            var flags = plan.KeepHinting ? 0 : NoHintingFlag;
            if (plan.SymbolOffset is not null)
            {
                // hb-subset only writes Unicode cmap subtables, so a symbol (3,0) cmap would be dropped and every glyph
                // become unreachable. Keeping glyph IDs lets the original cmap pass through unchanged.
                flags |= RetainGlyphIdsFlag;
                HbSetAdd(passThrough, _cmapTag);
            }

            if (plan.KeepKerning)
            {
                // hb-subset 8.3 cannot subset a legacy kern table, so it is copied unchanged, which is only valid when
                // glyph IDs are kept.
                flags |= RetainGlyphIdsFlag;
                HbSetDel(dropped, _kernTag);
                HbSetAdd(passThrough, _kernTag);
            }

            HbSubsetInputSetFlags(input, flags);
            foreach (var location in plan.AxisLocations)
            {
                if (HbSubsetInputPinAxisLocation(input, face, location.Key, location.Value) == 0)
                {
                    logger.LogWarning("[AssSubsetter] The variable font has no {Axis} axis to pin; embedding its default instance.", OpenTypeTag.ToString(location.Key));
                    return null;
                }
            }

            subsetFace = Subset(face, input, readGlyphs);
            if (subsetFace == nint.Zero)
            {
                logger.LogWarning("[AssSubsetter] HarfBuzz could not subset the font. It might be unsupported or empty.");
                return null;
            }

            resultBlob = HbFaceReferenceBlob(subsetFace);
            if (resultBlob == nint.Zero)
            {
                logger.LogError("[AssSubsetter] hb_face_reference_blob failed.");
                return null;
            }

            var resultDataPtr = HbBlobGetData(resultBlob, out var length);
            if (resultDataPtr == nint.Zero || length == 0)
            {
                logger.LogError("[AssSubsetter] hb_blob_get_data failed or returned 0 length.");
                return null;
            }

            var result = new byte[length];
            Marshal.Copy(resultDataPtr, result, 0, (int)length);
            return result;
        }
        finally
        {
            if (resultBlob != nint.Zero)
            {
                HbBlobDestroy(resultBlob);
            }

            if (subsetFace != nint.Zero)
            {
                HbFaceDestroy(subsetFace);
            }

            HbSubsetInputDestroy(input);
        }
    }

    /// <summary>Does what hb_subset_or_fail does, and reads the outlines of the glyphs it keeps first.</summary>
    /// <param name="face">The face to subset.</param>
    /// <param name="input">What to keep.</param>
    /// <param name="readGlyphs">Reads outlines, and returns whether any was not in memory yet; null when all are.</param>
    /// <returns>The subset, or zero when the face cannot be subset.</returns>
    private static nint Subset(nint face, nint input, Func<IReadOnlyCollection<uint>, bool>? readGlyphs)
    {
        while (true)
        {
            var plan = HbSubsetPlanCreateOrFail(face, input);
            if (plan == nint.Zero)
            {
                return nint.Zero;
            }

            try
            {
                // An outline can be made of other glyphs, which the plan includes once it can read that outline. So a plan
                // is carried out only when all of its outlines were in memory before it was made.
                if (readGlyphs is null || !readGlyphs(PlannedGlyphs(plan)))
                {
                    return HbSubsetPlanExecuteOrFail(plan);
                }
            }
            finally
            {
                HbSubsetPlanDestroy(plan);
            }
        }
    }

    private static List<uint> PlannedGlyphs(nint plan)
    {
        // The map belongs to the plan.
        var map = HbSubsetPlanOldToNewGlyphMapping(plan);
        var glyphs = new List<uint>();
        for (var index = -1; HbMapNext(map, ref index, out var glyph, out _) != 0;)
        {
            glyphs.Add(glyph);
        }

        return glyphs;
    }

    /// <summary>Reads one table of the face in place; an absent table reads as empty.</summary>
    private static unsafe T ReadTable<T>(nint face, uint tag, Func<ReadOnlySpan<byte>, T> read)
    {
        var blob = HbFaceReferenceTable(face, tag);
        if (blob == nint.Zero)
        {
            return read([]);
        }

        try
        {
            var data = HbBlobGetData(blob, out var length);
            return read(data == nint.Zero ? [] : new ReadOnlySpan<byte>((void*)data, checked((int)length)));
        }
        finally
        {
            HbBlobDestroy(blob);
        }
    }

    /// <summary>
    ///     Whether a legacy kern table that HarfBuzz would apply kerns any pair of the retained characters. HarfBuzz uses
    ///     the kern table only when GPOS has no kern feature, and keeping it costs empty slots for every unused glyph.
    /// </summary>
    private static bool KernsRetainedGlyphs(nint face, uint[] codepoints)
    {
        if (!ReadTable(face, _kernTag, static kern => kern.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(kern) == 0)
            || ReadTable(face, _gposTag, static gpos => HasFeature(gpos, _kernTag)))
        {
            return false;
        }

        var font = HbFontCreate(face);
        if (font == nint.Zero)
        {
            return false;
        }

        var glyphs = new HashSet<uint>();
        try
        {
            foreach (var codepoint in codepoints)
            {
                if (HbFontGetNominalGlyph(font, codepoint, out var glyph) != 0)
                {
                    glyphs.Add(glyph);
                }
            }
        }
        finally
        {
            HbFontDestroy(font);
        }

        return ReadTable(face, _kernTag, kern => HasKerningPair(kern, glyphs));
    }

    /// <summary>Whether a Windows (version 0) kern table has a format 0 pair whose glyphs are both retained.</summary>
    /// <param name="kern">The kern table.</param>
    /// <param name="glyphs">The glyphs of the retained characters.</param>
    /// <returns>Whether keeping the table can change the subtitle's layout.</returns>
    internal static bool HasKerningPair(ReadOnlySpan<byte> kern, IReadOnlySet<uint> glyphs)
    {
        ArgumentNullException.ThrowIfNull(glyphs);
        if (kern.Length < 4 || BinaryPrimitives.ReadUInt16BigEndian(kern) != 0)
        {
            return false;
        }

        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(2, 2));
        var offset = 4;
        for (var table = 0; table < tableCount && offset + 14 <= kern.Length; table++)
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(offset + 2, 2));
            var coverage = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(offset + 4, 2));
            var pairCount = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(offset + 6, 2));

            // Only horizontal format 0 tables hold pairs; a length that does not fit leaves the rest unread.
            if ((coverage >> 8) == 0 && (coverage & 1) != 0)
            {
                var pairs = offset + 14;
                for (var pair = 0; pair < pairCount && pairs + ((pair + 1) * 6) <= kern.Length; pair++)
                {
                    var left = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(pairs + (pair * 6), 2));
                    var right = BinaryPrimitives.ReadUInt16BigEndian(kern.Slice(pairs + (pair * 6) + 2, 2));
                    if (glyphs.Contains(left) && glyphs.Contains(right))
                    {
                        return true;
                    }
                }
            }

            if (length < 14)
            {
                break;
            }

            offset += length;
        }

        return false;
    }

    /// <summary>Whether a GSUB or GPOS table lists a feature with the given tag.</summary>
    /// <param name="layout">The GSUB or GPOS table.</param>
    /// <param name="feature">The feature tag.</param>
    /// <returns>Whether the feature list names the feature.</returns>
    internal static bool HasFeature(ReadOnlySpan<byte> layout, uint feature)
    {
        if (layout.Length < 10)
        {
            return false;
        }

        int featureList = BinaryPrimitives.ReadUInt16BigEndian(layout.Slice(6, 2));
        if (featureList == 0 || featureList + 2 > layout.Length)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(layout.Slice(featureList, 2));
        for (var index = 0; index < count && featureList + 2 + ((index + 1) * 6) <= layout.Length; index++)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(layout.Slice(featureList + 2 + (index * 6), 4)) == feature)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record SubsetPlan(uint? SymbolOffset, bool KeepKerning, IReadOnlyList<KeyValuePair<uint, float>> AxisLocations, bool KeepHinting);
}
