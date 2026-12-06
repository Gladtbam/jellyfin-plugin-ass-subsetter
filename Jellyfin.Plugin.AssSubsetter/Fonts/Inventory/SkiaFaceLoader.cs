using System;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Opens one Face of a font file with Skia, including a collection Face past the first on macOS.
/// </summary>
/// <remarks>
/// SkiaSharp's macOS font manager (CoreText) returns no typeface for any collection index above 0, whether the bytes
/// come from memory, a stream or a file. There Skia is given that Face as a standalone SFNT instead: a new table
/// directory followed by byte-for-byte copies of the Face's own tables, so it reads the same outlines, metrics, cmap
/// and names. Windows and Linux open every index directly, as before.
/// </remarks>
internal static class SkiaFaceLoader
{
    /// <summary>Opens a Face from the whole file's bytes, which the Face was parsed from.</summary>
    /// <param name="file">The whole font file, shared by every Face of a collection.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from the same bytes.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face.</returns>
    internal static SKTypeface? Open(SKData file, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(face);
        return OpensByIndex(face) ? SKTypeface.FromData(file, face.FaceIndex) : OpenStandalone(face);
    }

    /// <summary>Opens a Face from the whole file's bytes, which the Face was parsed from.</summary>
    /// <param name="file">The whole font file, shared by every Face of a collection.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from the same bytes.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face.</returns>
    internal static SKTypeface? Open(byte[] file, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(face);
        if (!OpensByIndex(face))
        {
            return OpenStandalone(face);
        }

        using var data = SKData.CreateCopy(file);
        return SKTypeface.FromData(data, face.FaceIndex);
    }

    /// <summary>Opens a Face of the font file at a path, which the Face was parsed from.</summary>
    /// <param name="path">The physical font file path.</param>
    /// <param name="face">The bounds-checked Face table directory parsed from that file.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face.</returns>
    internal static SKTypeface? Open(string path, OpenTypeFace face)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(face);
        return OpensByIndex(face) ? SKTypeface.FromFile(path, face.FaceIndex) : OpenStandalone(face);
    }

    /// <summary>Opens a Face from a standalone SFNT of its own tables, the way it is opened on macOS.</summary>
    /// <param name="face">The bounds-checked Face table directory.</param>
    /// <returns>The typeface, or <see langword="null"/> when Skia cannot open the Face or it cannot stand alone.</returns>
    internal static SKTypeface? OpenStandalone(OpenTypeFace face)
    {
        var standalone = StandaloneFace.Copy(face);
        if (standalone is null)
        {
            return null;
        }

        using var data = Wrap(standalone);
        return SKTypeface.FromData(data, 0);
    }

    /// <summary>Wraps bytes for Skia without copying them; they stay pinned until Skia releases the data.</summary>
    /// <param name="data">The bytes to wrap.</param>
    /// <returns>The Skia view of the bytes.</returns>
    internal static SKData Wrap(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            return SKData.Create(pin.AddrOfPinnedObject(), data.Length, static (_, context) => ((GCHandle)context).Free(), pin)
                ?? throw new InvalidOperationException("Skia could not wrap the font bytes.");
        }
        catch
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }

            throw;
        }
    }

    private static bool OpensByIndex(OpenTypeFace face) => face.FaceIndex == 0 || !OperatingSystem.IsMacOS();
}
