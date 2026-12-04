using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
/// Resolves external ASS subtitles from the subtitle streams Jellyfin records for a video.
/// </summary>
public sealed class SubtitleStreamResolver
{
    private readonly IMediaSourceManager _mediaSourceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitleStreamResolver"/> class.
    /// </summary>
    /// <param name="mediaSourceManager">The Jellyfin media source manager.</param>
    public SubtitleStreamResolver(IMediaSourceManager mediaSourceManager)
    {
        _mediaSourceManager = mediaSourceManager;
    }

    /// <summary>
    /// Resolves an existing external ASS path by media source and stream index.
    /// </summary>
    /// <param name="video">The requested video.</param>
    /// <param name="mediaSourceId">The requested media source identifier.</param>
    /// <param name="subtitleIndex">The requested subtitle stream index.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved ASS path, or <see langword="null"/> when the requested stream is not usable.</returns>
    public async Task<string?> ResolveExternalAssPathAsync(
        Video video,
        string mediaSourceId,
        int subtitleIndex,
        CancellationToken cancellationToken)
    {
        var mediaSource = await _mediaSourceManager.GetMediaSource(
            video,
            mediaSourceId,
            null,
            false,
            cancellationToken).ConfigureAwait(false);
        return ExternalAssPath(mediaSource.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Subtitle && stream.Index == subtitleIndex));
    }

    /// <summary>
    /// Lists the external ASS files Jellyfin records for a video across all its media sources, which are the files playback requests resolve to.
    /// </summary>
    /// <param name="video">The video whose subtitles are listed.</param>
    /// <returns>The existing external ASS paths, without duplicates.</returns>
    public IReadOnlyList<string> GetExternalAssPaths(Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        return
        [
            .. _mediaSourceManager.GetStaticMediaSources(video, false)
                .SelectMany(source => source.MediaStreams)
                .Select(ExternalAssPath)
                .OfType<string>()
                // Early plugin versions wrote their output next to the video as "*.subsetted.ass".
                .Where(path => !Path.GetFileName(path).Contains("subsetted", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
        ];
    }

    [SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The path comes from a media stream stored in Jellyfin's media source model.")]
    private static string? ExternalAssPath(MediaStream? stream)
    {
        string? path = stream?.Path;
        return stream is { Type: MediaStreamType.Subtitle, IsExternal: true }
            && !string.IsNullOrWhiteSpace(path)
            && string.Equals(Path.GetExtension(path), ".ass", StringComparison.OrdinalIgnoreCase)
            && File.Exists(path)
                ? path
                : null;
    }
}
