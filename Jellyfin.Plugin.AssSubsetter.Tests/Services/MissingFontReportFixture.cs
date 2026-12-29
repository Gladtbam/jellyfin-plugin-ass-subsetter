using System.Collections.Concurrent;
using System.Globalization;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Runtime;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

/// <summary>A media library of subtitle files and a font library of names and coverage, checked by the real report service.</summary>
internal sealed class MissingFontReportFixture : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("missing-fonts-").FullName;
    private readonly InMemoryFontRepository _repository = new();
    private readonly RuntimeFontLibraryFixture _library;
    private readonly RecordedSubtitleStreams _subtitles = new();
    private readonly ConcurrentDictionary<Guid, BaseItem> _items = new();
    private readonly CancellationTokenSource _stopping = new();

    public MissingFontReportFixture()
    {
        _library = new RuntimeFontLibraryFixture(_repository);
        LibraryManager.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(() => [.. _items.Keys]);
        LibraryManager.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _items.GetValueOrDefault(id));
        Service = new MissingFontReportService(
            LibraryManager.Object,
            _subtitles.Resolver,
            _library.Library,
            () => Configuration,
            Mock.Of<IHostApplicationLifetime>(lifetime => lifetime.ApplicationStopping == _stopping.Token),
            TimeProvider.System,
            NullLogger<MissingFontReportService>.Instance);
    }

    public Mock<ILibraryManager> LibraryManager { get; } = new();

    public PluginConfiguration Configuration { get; } = new();

    public MissingFontReportService Service { get; }

    /// <summary>Publishes a font library in which each font covers the characters of a text, or records no coverage.</summary>
    public async Task PublishAsync(params (string Family, string? Covers)[] fonts)
    {
        var token = TestContext.Current.CancellationToken;
        var generation = await _repository.BeginGenerationAsync(FontAnalysisInputSnapshot.Empty, [], token);
        await _repository.WriteInventoryAsync(
            generation,
            [
                .. fonts.Select(font => new FontFileRecord
                {
                    GenerationId = generation,
                    Path = PathOf(font.Family),
                    NormalizedPath = PathOf(font.Family),
                    PhysicalIdentity = font.Family,
                    Sha256 = new byte[32],
                    Health = FontFileHealth.Healthy,
                    Faces =
                    [
                        new FontFaceRecord
                        {
                            FaceIndex = 0,
                            StrictFingerprint = new byte[32],
                            FamilyName = font.Family,
                            StyleName = "Regular",
                            Names = [font.Family],
                            Weight = 400,
                            Width = 5,
                            Technology = "TrueType",
                            UnicodeCoverage = [.. (font.Covers ?? string.Empty).EnumerateRunes().Select(rune => (uint)rune.Value).Distinct().Order().Select(value => new UnicodeRange(value, value))]
                        }
                    ]
                })
            ],
            token);
        await _library.Library.PublishAnalyzedGenerationAsync(new AnalysisBatch { GenerationId = generation, Status = AnalysisBatchStatus.Complete, SummaryJson = "{\"faceScores\":[]}" }, token);
    }

    public static string PathOf(string family) => "/fonts/" + family + ".ttf";

    /// <summary>Adds a video whose subtitles each draw texts in fonts.</summary>
    public string[] AddVideo(Video video, params (string Font, string Text)[][] subtitles)
    {
        video.Id = Guid.NewGuid();
        string[] paths = [.. subtitles.Select((lines, index) =>
        {
            var path = Path.Join(_directory, string.Create(CultureInfo.InvariantCulture, $"{video.Id:N}.{index}.ass"));
            File.WriteAllText(path, "[V4+ Styles]\nFormat: Name, Fontname\nStyle: Default,Unused\n[Events]\nFormat: Style, Text\n"
                + string.Concat(lines.Select(line => $"Dialogue: Default,{{\\fn{line.Font}}}{line.Text}\n")));
            return path;
        })];
        _items[video.Id] = video;
        _subtitles.Record(video.Id, paths);
        return paths;
    }

    public async Task<MissingFontReport> CheckAsync()
    {
        Service.Start();
        await Service.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var state = Service.GetState();
        Assert.False(state.IsRunning);
        Assert.False(state.HasFailed);
        return Assert.IsType<MissingFontReport>(state.Report);
    }

    public void StopServer() => _stopping.Cancel();

    public void Dispose()
    {
        _library.Dispose();
        _stopping.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}
