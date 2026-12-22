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
        return Wrap(data, data.Length, null);
    }

    /// <summary>Wraps a lent font file for Skia without copying it; its array stays on loan until Skia releases the data.</summary>
    /// <param name="file">The font file.</param>
    /// <returns>The Skia view of the file.</returns>
    internal static SKData Wrap(FontBuffers.Loan file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return Wrap(file.Array, file.Memory.Length, file.Hold());
    }

    private static SKData Wrap(byte[] data, int length, FontBuffers.Loan? loan)
    {
        var held = new HeldBytes(data, loan);
        try
        {
            return SKData.Create(held.Address, length, static (_, context) => ((HeldBytes)context).Release(), held)
                ?? throw new InvalidOperationException("Skia could not wrap the font bytes.");
        }
        catch
        {
            held.Release();
            throw;
        }
    }

    private static bool OpensByIndex(OpenTypeFace face) => face.FaceIndex == 0 || !OperatingSystem.IsMacOS();

    // What Skia reads the bytes from: a pinned array, and the loan it may be under.
    private sealed class HeldBytes(byte[] data, FontBuffers.Loan? loan)
    {
        private GCHandle _pin = GCHandle.Alloc(data, GCHandleType.Pinned);

        internal nint Address => _pin.AddrOfPinnedObject();

        internal void Release()
        {
            if (_pin.IsAllocated)
            {
                _pin.Free();
                loan?.Dispose();
            }
        }
    }
}
