using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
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
        ArgumentNullException.ThrowIfNull(video);

        // A local video's own media source is identified by its item id, so that request needs only the one stream
        // row, not every stream and attachment of every version. Any other id, such as another version of the video,
        // takes the full lookup, which only finds sources that belong to the video.
        if (Guid.TryParseExact(mediaSourceId, "N", out var sourceItemId) && sourceItemId == video.Id)
        {
            var streams = _mediaSourceManager.GetMediaStreams(new MediaStreamQuery { ItemId = video.Id, Type = MediaStreamType.Subtitle, Index = subtitleIndex }) ?? [];
            return ExternalAssPath(streams.FirstOrDefault(stream => stream.Index == subtitleIndex));
        }

        var mediaSource = await _mediaSourceManager.GetMediaSource(
            video,
            mediaSourceId,
            null,
            false,
            cancellationToken).ConfigureAwait(false);
        return ExternalAssPath(mediaSource?.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Subtitle && stream.Index == subtitleIndex));
    }

    /// <summary>
    /// Gets the stored size and pixel shape a SUP of the video is rendered for. Playback, prefetch and library scans
    /// all ask here, so they name the same cache entry.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <returns>The video's size, with the pixel aspect ratio of its default video stream.</returns>
    public VideoGeometry GetVideoGeometry(Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var streams = _mediaSourceManager.GetMediaStreams(new MediaStreamQuery { ItemId = video.Id, Type = MediaStreamType.Video }) ?? [];
        var stream = streams.FirstOrDefault(stream => stream.Index == video.DefaultVideoStreamIndex) ?? (streams.Count > 0 ? streams[0] : null);

        // The size stays the item's, as before, so square-pixel video keeps its SUP; the stream supplies the shape.
        var shape = stream is null
            ? new VideoGeometry(video.Width, video.Height)
            : VideoGeometry.FromDisplayAspectRatio(stream.Width ?? video.Width, stream.Height ?? video.Height, stream.AspectRatio, stream.IsAnamorphic);
        return new VideoGeometry(video.Width, video.Height, shape.PixelAspectRatio);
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

    private static string? ExternalAssPath(MediaStream? stream)
    {
        var path = stream?.Path;
        return stream is { Type: MediaStreamType.Subtitle, IsExternal: true }
            && !string.IsNullOrWhiteSpace(path)
            && string.Equals(Path.GetExtension(path), ".ass", StringComparison.OrdinalIgnoreCase)
            && File.Exists(path)
                ? path
                : null;
    }
}
