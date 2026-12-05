namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>A run-length encoded PGS object and the on-screen rectangle its window covers.</summary>
/// <param name="X">The left edge on screen.</param>
/// <param name="Y">The top edge on screen.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="RleOffset">Where its encoding starts in the shared run-length buffer.</param>
/// <param name="RleLength">The length of its encoding.</param>
internal readonly record struct PgsObject(int X, int Y, int Width, int Height, int RleOffset, int RleLength);
