namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>A PGS window: the screen area a display set may draw in for the rest of its epoch.</summary>
/// <param name="X">The left edge on screen.</param>
/// <param name="Y">The top edge on screen.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
internal readonly record struct PgsWindow(int X, int Y, int Width, int Height);
