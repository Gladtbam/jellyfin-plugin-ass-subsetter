namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Bounds shared by every paged font-management read.</summary>
internal static class FontPageLimits
{
    /// <summary>The most rows one page holds. The configuration page caps its requests at the same size.</summary>
    public const int MaximumPageSize = 200;
}
