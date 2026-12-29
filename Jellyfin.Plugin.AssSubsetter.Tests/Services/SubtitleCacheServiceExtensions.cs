using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

/// <summary>Requests for a video with square pixels, whose size is unknown when it is left out.</summary>
internal static class SubtitleCacheServiceExtensions
{
    internal static Task<SubtitleResult> GetOrGenerateSubtitleAsync(this SubtitleCacheService service, Guid itemId, string originalAssPath, int videoWidth = 0, int videoHeight = 0, CancellationToken cancellationToken = default)
        => service.GetOrGenerateSubtitleAsync(itemId, originalAssPath, new VideoGeometry(videoWidth, videoHeight), cancellationToken);

    internal static Task<SubtitleResult> PrepareSubtitleAsync(this SubtitleCacheService service, Guid itemId, string originalAssPath, int videoWidth = 0, int videoHeight = 0, CancellationToken cancellationToken = default)
        => service.PrepareSubtitleAsync(itemId, originalAssPath, new VideoGeometry(videoWidth, videoHeight), cancellationToken);

    internal static Task<SubtitleResult> PrepareLibrarySubtitleAsync(this SubtitleCacheService service, Guid itemId, string originalAssPath, int videoWidth = 0, int videoHeight = 0, CancellationToken cancellationToken = default)
        => service.PrepareLibrarySubtitleAsync(itemId, originalAssPath, new VideoGeometry(videoWidth, videoHeight), cancellationToken);
}
