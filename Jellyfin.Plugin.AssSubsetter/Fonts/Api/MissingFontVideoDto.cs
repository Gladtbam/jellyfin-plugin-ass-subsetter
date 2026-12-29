using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Describes a video whose subtitles ask for a listed font.</summary>
/// <param name="Id">The Jellyfin item identifier.</param>
/// <param name="Name">The display name, with the series and episode number for an episode.</param>
/// <param name="Subtitles">The file names of the subtitles that ask for the font.</param>
public sealed record MissingFontVideoDto(Guid Id, string Name, IReadOnlyList<string> Subtitles);
