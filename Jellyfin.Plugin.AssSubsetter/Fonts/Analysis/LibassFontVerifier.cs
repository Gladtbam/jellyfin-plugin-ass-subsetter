using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Checks whether libass can render a mapped glyph using only the supplied font attachment.</summary>
internal static class LibassFontVerifier
{
    private static readonly Lazy<bool> _available = new(CheckAvailability);
    private static readonly Lazy<string?> _version = new(ReadVersion);
    private static readonly LibassNative.AssLogCallback _silentLog = (_, _, _, _) => { };

    internal static bool IsAvailable => _available.Value;

    /// <summary>Gets the loaded libass version, or <see langword="null"/> when libass is unavailable.</summary>
    internal static string? NativeVersion => _version.Value;

    internal static unsafe FontVerificationStatus Verify(byte[] data, InspectedFontFace inspected)
    {
        if (!IsAvailable)
        {
            return FontVerificationStatus.Unknown;
        }

        if (data.Length == 0 || inspected.FamilyName.IndexOfAny([',', '\r', '\n']) >= 0)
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
            fixed (byte* fontData = data)
            {
                LibassNative.AssAddFont(library, "quality-probe.ttf", fontData, data.Length);
            }

            renderer = LibassNative.AssRendererInit(library);
            if (renderer == nint.Zero)
            {
                return FontVerificationStatus.Failed;
            }

            LibassNative.AssSetFrameSize(renderer, 640, 360);
            LibassNative.AssSetFonts(renderer, null, inspected.FamilyName, 0, null, 0);
            var script = Encoding.UTF8.GetBytes(BuildScript(inspected.FamilyName, scalar));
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

    private static bool CheckAvailability()
    {
        try
        {
            LibassNative.RegisterResolver();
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
