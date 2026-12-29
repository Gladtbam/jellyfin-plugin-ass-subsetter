using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Collects what single subtitles lack into one entry per font name.</summary>
internal sealed class MissingFontReportBuilder
{
    private readonly Dictionary<(string FontName, bool IsFound), Entry> _entries = new(new KeyComparer());
    private readonly Dictionary<Guid, (string Name, string SortKey)> _videos = [];

    /// <summary>Adds what one subtitle of a video lacks.</summary>
    /// <param name="video">The video.</param>
    /// <param name="subtitlePath">The subtitle.</param>
    /// <param name="missing">The fonts the subtitle lacks.</param>
    internal void Add(Video video, string subtitlePath, IReadOnlyList<MissingFont> missing)
    {
        foreach (var font in missing)
        {
            var key = (font.FontName, font.MatchedPath is not null);
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            entry.Characters.UnionWith(font.Characters);
            if (font.MatchedPath is not null)
            {
                entry.MatchedPaths.Add(font.MatchedPath);
            }

            if (!entry.Subtitles.TryGetValue(video.Id, out var subtitles))
            {
                subtitles = new SortedSet<string>(FontPathComparison.Comparer);
                entry.Subtitles.Add(video.Id, subtitles);
            }

            subtitles.Add(subtitlePath);
            if (!_videos.ContainsKey(video.Id))
            {
                _videos.Add(video.Id, Describe(video));
            }
        }
    }

    /// <summary>Makes the report.</summary>
    /// <param name="generatedUtc">When the check finished.</param>
    /// <param name="subtitleCount">The number of subtitles that were read.</param>
    /// <param name="unreadableSubtitleCount">The number of subtitles that could not be read.</param>
    /// <returns>The report.</returns>
    internal MissingFontReport Build(DateTimeOffset generatedUtc, int subtitleCount, int unreadableSubtitleCount)
        => new(
            generatedUtc,
            subtitleCount,
            unreadableSubtitleCount,
            _videos.Count,
            [
                .. _entries
                    .OrderBy(pair => pair.Key.IsFound)
                    .ThenByDescending(pair => pair.Value.Subtitles.Count)
                    .ThenBy(pair => pair.Key.FontName, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => new MissingFontReport.Font(
                        pair.Key.FontName,
                        pair.Key.IsFound,
                        [.. pair.Value.Characters],
                        [.. pair.Value.MatchedPaths],
                        [
                            .. pair.Value.Subtitles
                                .OrderBy(video => _videos[video.Key].SortKey, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(video => video.Key)
                                .Select(video => new MissingFontReport.Video(video.Key, _videos[video.Key].Name, [.. video.Value]))
                        ]))
            ]);

    private static (string Name, string SortKey) Describe(Video video)
    {
        var name = video.Name ?? string.Empty;
        if (video is not Episode episode)
        {
            return video.ProductionYear is { } year
                ? (string.Create(CultureInfo.InvariantCulture, $"{name} ({year})"), name)
                : (name, name);
        }

        var number = (episode.ParentIndexNumber, episode.IndexNumber) switch
        {
            ({ } season, { } index) => string.Create(CultureInfo.InvariantCulture, $"S{season:D2}E{index:D2}"),
            (null, { } index) => string.Create(CultureInfo.InvariantCulture, $"E{index:D2}"),
            _ => string.Empty
        };
        var sortKey = string.Create(CultureInfo.InvariantCulture, $"{episode.SeriesName}\n{episode.ParentIndexNumber ?? 0:D6}\n{episode.IndexNumber ?? 0:D6}\n{name}");
        return (string.Join(" - ", new[] { episode.SeriesName, number, name }.Where(part => !string.IsNullOrEmpty(part))), sortKey);
    }

    private sealed class Entry
    {
        public SortedSet<uint> Characters { get; } = [];

        public SortedSet<string> MatchedPaths { get; } = new(FontPathComparison.Comparer);

        public Dictionary<Guid, SortedSet<string>> Subtitles { get; } = [];
    }

    /// <summary>Compares font names without case, as libass matches them.</summary>
    private sealed class KeyComparer : IEqualityComparer<(string FontName, bool IsFound)>
    {
        public bool Equals((string FontName, bool IsFound) x, (string FontName, bool IsFound) y)
            => x.IsFound == y.IsFound && string.Equals(x.FontName, y.FontName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string FontName, bool IsFound) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FontName), obj.IsFound);
    }
}
