using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Checks whether libass can render a mapped glyph using only the supplied font attachment.</summary>
internal static class LibassFontVerifier
{
    // Letters only, so the name survives every name-table encoding and libass's name normalisation.
    private const string ProbeFamily = "AssSubsetterQualityProbe";
    private const uint NameTag = 0x6E616D65; // 'name'
    private const uint TrueTypeScaler = 0x00010000;
    private const uint AppleTrueTypeScaler = 0x74727565; // 'true'
    private const uint OpenTypeCffScaler = 0x4F54544F; // 'OTTO'

    private static readonly Lazy<bool> _available = new(CheckAvailability);
    private static readonly Lazy<string?> _version = new(ReadVersion);
    private static readonly LibassNative.AssLogCallback _silentLog = (_, _, _, _) => { };

    internal static bool IsAvailable => _available.Value;

    /// <summary>Gets the loaded libass version, or <see langword="null"/> when libass is unavailable.</summary>
    internal static string? NativeVersion => _version.Value;

    /// <summary>
    /// Renders one mapped character from the face at <see cref="InspectedFontFace.FaceIndex"/> and nothing else.
    /// The face is copied out of its collection and renamed to a probe name, exactly as subtitle embedding renames
    /// every subset, so libass can neither pick a sibling face of the same family nor fall back to another font.
    /// </summary>
    /// <param name="data">The complete font file.</param>
    /// <param name="inspected">The inspected face to render.</param>
    /// <returns>The probe status.</returns>
    internal static unsafe FontVerificationStatus Verify(byte[] data, InspectedFontFace inspected)
    {
        if (!IsAvailable)
        {
            return FontVerificationStatus.Unknown;
        }

        var probe = data.Length == 0 ? null : StandaloneProbeFace(data, inspected.FaceIndex);
        if (probe is null)
        {
            return FontVerificationStatus.Failed;
        }

        var scalar = inspected.UnicodeMappings.Keys
            .Where(IsPrintable)
            .DefaultIfEmpty(0U)
            .Min();
        if (scalar == 0)
        {
            return FontVerificationStatus.Unknown;
        }

        var library = nint.Zero;
        var renderer = nint.Zero;
        var track = nint.Zero;
        try
        {
            library = LibassNative.AssLibraryInit();
            if (library == nint.Zero)
            {
                return FontVerificationStatus.Failed;
            }

            LibassNative.AssSetMessageCb(library, _silentLog, nint.Zero);
            fixed (byte* fontData = probe)
            {
                LibassNative.AssAddFont(library, "quality-probe.ttf", fontData, probe.Length);
            }

            renderer = LibassNative.AssRendererInit(library);
            if (renderer == nint.Zero)
            {
                return FontVerificationStatus.Failed;
            }

            LibassNative.AssSetFrameSize(renderer, 640, 360);
            // No default family and no font provider: if libass does not index the probe name, nothing renders.
            LibassNative.AssSetFonts(renderer, null, null, 0, null, 0);
            var script = Encoding.UTF8.GetBytes(BuildScript(ProbeFamily, scalar));
            fixed (byte* scriptData = script)
            {
                track = LibassNative.AssReadMemory(library, scriptData, checked((nuint)script.Length), "UTF-8");
            }

            return track != nint.Zero && LibassNative.AssRenderFrame(renderer, track, 1000, out _) != nint.Zero
                ? FontVerificationStatus.Passed
                : FontVerificationStatus.Failed;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return FontVerificationStatus.Unknown;
        }
        finally
        {
            if (track != nint.Zero)
            {
                LibassNative.AssFreeTrack(track);
            }

            if (renderer != nint.Zero)
            {
                LibassNative.AssRendererDone(renderer);
            }

            if (library != nint.Zero)
            {
                LibassNative.AssLibraryDone(library);
            }
        }
    }

    /// <summary>Copies one face into a standalone SFNT and renames it the way subtitle embedding does.</summary>
    /// <param name="data">The complete font file, possibly a collection.</param>
    /// <param name="faceIndex">The face to copy.</param>
    /// <returns>The renamed single-face font, or <see langword="null"/> when it cannot be built.</returns>
    internal static byte[]? StandaloneProbeFace(byte[] data, int faceIndex)
    {
        OpenTypeContainer container;
        try
        {
            container = OpenTypeFontReader.Read(data);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        if (faceIndex < 0 || faceIndex >= container.Faces.Count)
        {
            return null;
        }

        // The renamer handles TrueType and CFF outlines only, and needs a name table to rename.
        var face = container.Faces[faceIndex];
        if (face.ScalerType is not (TrueTypeScaler or AppleTrueTypeScaler or OpenTypeCffScaler)
            || !face.Tables.TryGetValue(NameTag, out var nameTable))
        {
            return null;
        }

        // Rename first and lay the renamed name table out in place of the face's own, so the face is copied once.
        var renamedName = FontNameRewriter.BuildRenamedNameTable(nameTable.Data.Span, ProbeFamily, null);
        if (renamedName is null)
        {
            return null;
        }

        var tables = face.Tables.Values.OrderBy(table => table.Tag).ToArray();
        var offset = Align4(12 + (tables.Length * 16));
        var length = tables.Aggregate((long)offset, (total, table) => total + Align4(table.Tag == NameTag ? renamedName.Length : table.Length));
        if (length > int.MaxValue)
        {
            return null;
        }

        var font = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(font, face.ScalerType);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4, 2), (ushort)tables.Length);
        var power = 1;
        var exponent = 0;
        while (power * 2 <= tables.Length)
        {
            power *= 2;
            exponent++;
        }

        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6, 2), (ushort)(power * 16));
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8, 2), (ushort)exponent);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10, 2), (ushort)((tables.Length - power) * 16));
        for (var index = 0; index < tables.Length; index++)
        {
            var record = 12 + (index * 16);
            var tableData = tables[index].Tag == NameTag ? new ReadOnlyMemory<byte>(renamedName) : tables[index].Data;
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record, 4), tables[index].Tag);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 8, 4), (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 12, 4), (uint)tableData.Length);
            tableData.Span.CopyTo(font.AsSpan(offset));
            offset = Align4(offset + tableData.Length);
        }

        // Fills in every table checksum, which the loop leaves at zero, and head.checksumAdjustment.
        FontNameRewriter.UpdateChecksums(font, (ushort)tables.Length);
        return font;
    }

    private static int Align4(int value) => (value + 3) & ~3;

    private static bool CheckAvailability()
    {
        try
        {
            NativeLibraryResolver.Register();
            var library = LibassNative.AssLibraryInit();
            if (library == nint.Zero)
            {
                return false;
            }

            LibassNative.AssLibraryDone(library);
            return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private static string? ReadVersion()
    {
        if (!IsAvailable)
        {
            return null;
        }

        try
        {
            return LibassNative.AssLibraryVersion().ToString("x8", CultureInfo.InvariantCulture);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool IsPrintable(uint scalar)
    {
        if (scalar is < 33 or > 0x10FFFF || scalar is '\\' or '{' or '}' || scalar is >= 0xD800 and <= 0xDFFF)
        {
            return false;
        }

        var category = Rune.GetUnicodeCategory(new Rune(checked((int)scalar)));
        return category is not UnicodeCategory.Control and not UnicodeCategory.Format
            and not UnicodeCategory.SpaceSeparator and not UnicodeCategory.LineSeparator
            and not UnicodeCategory.ParagraphSeparator and not UnicodeCategory.NonSpacingMark
            and not UnicodeCategory.EnclosingMark and not UnicodeCategory.Surrogate
            and not UnicodeCategory.PrivateUse and not UnicodeCategory.OtherNotAssigned;
    }

    private static string BuildScript(string family, uint scalar)
    {
        return "[Script Info]\nScriptType: v4.00+\nPlayResX: 640\nPlayResY: 360\n"
            + "[V4+ Styles]\n"
            + "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n"
            + "Style: Probe," + family + ",48,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,5,10,10,10,1\n"
            + "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
            + "Dialogue: 0,0:00:00.00,0:00:02.00,Probe,,0,0,0,," + char.ConvertFromUtf32(checked((int)scalar)) + '\n';
    }
}
