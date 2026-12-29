using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class MissingFontReportServiceTests : IDisposable
{
    private readonly MissingFontReportFixture _library = new();

    public void Dispose() => _library.Dispose();

    [Fact]
    public async Task Check_ShouldListMissingFontsAndMissingCharactersWithTheirVideos()
    {
        await _library.PublishAsync(("Song", "AB"), ("Kai", null));
        var movie = new Movie { Name = "Film", ProductionYear = 2024 };
        var moviePaths = _library.AddVideo(movie, [("Song", "ABC"), ("Absent", "xy")], [("ABSENT", "z")]);
        var other = new Movie { Name = "Other" };
        var otherPaths = _library.AddVideo(other, [("Absent", "x"), ("Kai", "anything")]);
        _library.AddVideo(new Movie { Name = "Complete" }, [("Song", "AB")]);

        var report = await _library.CheckAsync();

        Assert.Equal((4, 0, 2), (report.SubtitleCount, report.UnreadableSubtitleCount, report.AffectedVideoCount));
        Assert.Equal(2, report.Fonts.Count);

        // Names that differ only in case are one font to libass, so they are one entry.
        var absent = report.Fonts[0];
        Assert.Equal("Absent", absent.FontName, ignoreCase: true);
        Assert.False(absent.IsFound);
        Assert.Empty(absent.MatchedPaths);
        Assert.Equal<uint>(['x', 'y', 'z'], absent.Characters);
        Assert.Equal([(movie.Id, "Film (2024)"), (other.Id, "Other")], absent.Videos.Select(video => (video.Id, video.Name)));
        Assert.Equal(moviePaths, absent.Videos[0].SubtitlePaths);
        Assert.Equal(otherPaths, absent.Videos[1].SubtitlePaths);

        var song = report.Fonts[1];
        Assert.True(song.IsFound);
        Assert.Equal("Song", song.FontName);
        Assert.Equal<uint>(['C'], song.Characters);
        Assert.Equal([MissingFontReportFixture.PathOf("Song")], song.MatchedPaths);
        Assert.Equal([moviePaths[0]], Assert.Single(song.Videos).SubtitlePaths);
    }

    [Fact]
    public async Task Check_ShouldIgnoreCharactersThatDrawNothing()
    {
        await _library.PublishAsync(("Song", "A"));
        _library.AddVideo(new Movie { Name = "Film" }, [("Song", "A\u3000\u00A0\u200B\u200DA\uFE0F\U000E0100"), ("Absent", "\u3000 \u200E")]);

        Assert.Empty((await _library.CheckAsync()).Fonts);
    }

    [Fact]
    public async Task Check_ShouldOrderFontsByVideosAndEpisodesByNumber()
    {
        await _library.PublishAsync(("Song", "A"));
        foreach (var (season, number) in new[] { (1, 100), (2, 1), (1, 11), (1, 2) })
        {
            _library.AddVideo(new Episode { Name = "Part", SeriesName = "Show", ParentIndexNumber = season, IndexNumber = number }, [("Usual", "x")]);
        }

        _library.AddVideo(new Episode { Name = "Special", SeriesName = "Show" }, [("Rare", "x"), ("Song", "B")]);

        var report = await _library.CheckAsync();

        Assert.Equal(["Usual", "Rare", "Song"], report.Fonts.Select(font => font.FontName));
        Assert.Equal(["Show - S01E02 - Part", "Show - S01E11 - Part", "Show - S01E100 - Part", "Show - S02E01 - Part"], report.Fonts[0].Videos.Select(video => video.Name));
        Assert.Equal("Show - Special", Assert.Single(report.Fonts[1].Videos).Name);
    }

    [Fact]
    public async Task Check_ShouldTrustFontsInTheScriptUnlessTheServerRendersIt()
    {
        await _library.PublishAsync(("Song", "A"));
        var path = Assert.Single(_library.AddVideo(new Movie { Name = "Film" }, [("Carried", "x"), ("Absent", "x"), ("Song", "B")]));
        await using (var writer = new StreamWriter(path, append: true) { NewLine = "\n" })
        {
            await writer.WriteAsync("[Fonts]\nfontname: a.ttf\n");
            await AssFontSection.WriteFontAsync(writer, TestFontBuilder.Sfnt().WithNames((1, "carried"), (4, "Song")).Build(), TestContext.Current.CancellationToken);
        }

        // The library's Song is embedded in place of the script's own, so what it lacks stays missing.
        Assert.Equal(["Absent", "Song"], (await _library.CheckAsync()).Fonts.Select(font => font.FontName));

        _library.Configuration.SubtitleMode = SubtitleProcessingMode.ConvertToSup;
        Assert.True(_library.Service.GetState().IsStale);
        Assert.Equal(["Absent", "Carried", "Song"], (await _library.CheckAsync()).Fonts.Select(font => font.FontName));
        Assert.False(_library.Service.GetState().IsStale);
    }

    [Fact]
    public async Task State_ShouldTurnStaleWhenFontsArePublishedAfterTheReport()
    {
        Assert.False(_library.Service.CanStart);
        await _library.PublishAsync(("Song", "A"));
        Assert.True(_library.Service.CanStart);
        _library.AddVideo(new Movie { Name = "Film" }, [("Absent", "x")]);
        Assert.False(_library.Service.GetState().IsStale);

        Assert.Single((await _library.CheckAsync()).Fonts);
        Assert.False(_library.Service.GetState().IsStale);

        await _library.PublishAsync(("Song", "A"), ("Absent", "x"));
        Assert.True(_library.Service.GetState().IsStale);
        Assert.Empty((await _library.CheckAsync()).Fonts);
        Assert.False(_library.Service.GetState().IsStale);
    }

    [Fact]
    public async Task Check_ShouldCountUnreadableSubtitlesAndGoOn()
    {
        await _library.PublishAsync(("Song", "A"));
        var paths = _library.AddVideo(new Movie { Name = "Film" }, [("Hidden", "x")], [("Absent", "x")]);
        await using var locked = new FileStream(paths[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var report = await _library.CheckAsync();

        Assert.Equal((1, 1), (report.SubtitleCount, report.UnreadableSubtitleCount));
        Assert.Equal("Absent", Assert.Single(report.Fonts).FontName);
    }

    [Fact]
    public async Task Start_ShouldRunOneCheckAtATimeAndReportItsProgress()
    {
        await _library.PublishAsync(("Song", "A"));
        _library.AddVideo(new Movie { Name = "One" }, [("Absent", "x")]);
        _library.AddVideo(new Movie { Name = "Two" }, [("Absent", "x")]);
        var first = await _library.CheckAsync();
        using var release = new SemaphoreSlim(0);
        using var reached = new SemaphoreSlim(0);
        var read = 0;
        _library.LibraryManager.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns(() =>
        {
            if (Interlocked.Increment(ref read) == 2)
            {
                reached.Release();
                release.Wait(TimeSpan.FromSeconds(30));
            }

            return null;
        });

        _library.Service.Start();
        var running = _library.Service.Completion;
        Assert.True(await reached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        _library.Service.Start();
        var state = _library.Service.GetState();
        release.Release();
        await running;

        Assert.Same(running, _library.Service.Completion);
        Assert.Equal((true, 1, 2), (state.IsRunning, state.CheckedVideoCount, state.TotalVideoCount));
        Assert.Same(first, state.Report);
        Assert.Equal(0, _library.Service.GetState().Report!.SubtitleCount);
    }

    [Fact]
    public async Task FailedCheck_ShouldKeepThePreviousReport()
    {
        await _library.PublishAsync(("Song", "A"));
        _library.AddVideo(new Movie { Name = "Film" }, [("Absent", "x")]);
        var first = await _library.CheckAsync();
        _library.LibraryManager.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Throws(new InvalidOperationException("database"));

        _library.Service.Start();
        await _library.Service.Completion;

        var state = _library.Service.GetState();
        Assert.Equal((false, true), (state.IsRunning, state.HasFailed));
        Assert.Same(first, state.Report);
    }

    [Fact]
    public async Task StoppingServer_ShouldEndTheCheckWithoutAFailure()
    {
        await _library.PublishAsync(("Song", "A"));
        _library.AddVideo(new Movie { Name = "Film" }, [("Absent", "x")]);
        _library.StopServer();

        _library.Service.Start();
        await _library.Service.Completion;

        var state = _library.Service.GetState();
        Assert.Equal((false, false), (state.IsRunning, state.HasFailed));
        Assert.Null(state.Report);
    }

    [Fact]
    public async Task Check_ShouldAskOnlyForVideosWithSubtitles()
    {
        await _library.PublishAsync(("Song", "A"));

        await _library.CheckAsync();

        _library.LibraryManager.Verify(manager => manager.GetItemIds(It.Is<InternalItemsQuery>(query
            => query.HasSubtitles == true && query.IsVirtualItem == false && query.IsFolder == false && query.MediaTypes.SequenceEqual(new[] { MediaType.Video }))));
    }
}
