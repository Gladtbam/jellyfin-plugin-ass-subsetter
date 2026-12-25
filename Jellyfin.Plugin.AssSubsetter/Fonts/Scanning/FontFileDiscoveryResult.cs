using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;

/// <summary>What one walk of the font folders found.</summary>
/// <param name="Files">The files, ordered by path.</param>
/// <param name="InaccessibleDirectories">Folders that exist but could not be read.</param>
/// <param name="VanishedLinks">Folder links whose target is gone.</param>
internal sealed record FontFileDiscoveryResult(ObservedFontFile[] Files, IReadOnlyList<string> InaccessibleDirectories, IReadOnlyList<string> VanishedLinks);
