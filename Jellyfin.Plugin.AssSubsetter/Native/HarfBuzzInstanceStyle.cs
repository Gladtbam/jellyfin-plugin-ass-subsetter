namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>
/// The style fontconfig reports for a named instance. Several instances of one family are embedded under one new
/// family name, among which libass chooses by OS/2 weight class and italic bit alone, so each subset must declare its
/// instance's style the way lookup ranked it.
/// </summary>
/// <param name="Weight">The OpenType weight class.</param>
/// <param name="Width">The OpenType width class.</param>
/// <param name="IsItalic">Whether the instance is italic.</param>
internal sealed record HarfBuzzInstanceStyle(int Weight, int Width, bool IsItalic);
