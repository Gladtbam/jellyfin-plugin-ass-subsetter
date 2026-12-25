using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;

/// <summary>One physical font file as the walk found it, before it is opened.</summary>
/// <param name="Path">The path it is listed under.</param>
/// <param name="PhysicalIdentity">Its physical identity, or its path when none could be read.</param>
/// <param name="LinkKind">Whether the path is a link.</param>
/// <param name="Policy">The policies of every folder it is reached through.</param>
/// <param name="Aliases">Its other paths.</param>
/// <param name="IdentityError">Why its identity could not be read, if so.</param>
internal sealed record ObservedFontFile(
    string Path,
    string PhysicalIdentity,
    FontLinkKind LinkKind,
    FontDirectoryPolicy Policy,
    IReadOnlyList<string> Aliases,
    string? IdentityError);
