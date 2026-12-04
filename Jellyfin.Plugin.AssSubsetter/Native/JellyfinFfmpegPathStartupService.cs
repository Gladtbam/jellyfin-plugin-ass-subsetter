using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.AssSubsetter.Native;

/// <summary>Points FFmpeg and libass lookups at the encoder Jellyfin itself uses.</summary>
public sealed class JellyfinFfmpegPathStartupService : IHostedService
{
    private readonly IMediaEncoder _mediaEncoder;

    /// <summary>Initializes a new instance of the <see cref="JellyfinFfmpegPathStartupService"/> class.</summary>
    /// <param name="mediaEncoder">Jellyfin's media encoder, which owns the FFmpeg path in use.</param>
    public JellyfinFfmpegPathStartupService(IMediaEncoder mediaEncoder)
    {
        _mediaEncoder = mediaEncoder ?? throw new ArgumentNullException(nameof(mediaEncoder));
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Read on every lookup so a path Jellyfin revalidates later is picked up.
        FfmpegLocator.UseJellyfinEncoderPath(() => _mediaEncoder.EncoderPath);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        FfmpegLocator.UseJellyfinEncoderPath(null);
        return Task.CompletedTask;
    }
}
