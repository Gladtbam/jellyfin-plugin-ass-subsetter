namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>A composed RGBA region of a subtitle frame, to become one PGS object in its own window.</summary>
/// <param name="X">The left edge on screen.</param>
/// <param name="Y">The top edge on screen.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Pixels">Straight-alpha RGBA bytes, <paramref name="Width"/> × <paramref name="Height"/> of them at the start.</param>
internal readonly record struct SupBitmap(int X, int Y, int Width, int Height, byte[] Pixels);
