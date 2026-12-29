using System.Reflection;
using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using Jellyfin.Plugin.AssSubsetter.Tests.Services;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Api;

public sealed class MissingFontControllerTests : IDisposable
{
    private readonly MissingFontReportFixture _library = new();
    private readonly MissingFontController _controller;

    public MissingFontControllerTests()
    {
        _controller = new MissingFontController(_library.Service);
    }

    public void Dispose() => _library.Dispose();

    [Fact]
    public void Controller_ShouldRequireElevationAndACatalog()
    {
        var attributes = typeof(MissingFontController);
        Assert.Equal("RequiresElevation", attributes.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(typeof(FontCatalogReadinessFilter), attributes.GetCustomAttribute<TypeFilterAttribute>()?.ImplementationType);
    }

    [Fact]
    public async Task StartCheck_ShouldRefuseAnEmptyFontLibrary()
    {
        var refused = Assert.IsType<ConflictObjectResult>(_controller.StartCheck());
        Assert.Equal("font-library-empty", refused.Value!.GetType().GetProperty("code")!.GetValue(refused.Value));
        Assert.False(_controller.GetReport().IsRunning);

        await _library.PublishAsync(("Song", "A"));
        Assert.IsType<MissingFontReportDto>(Assert.IsType<AcceptedResult>(_controller.StartCheck()).Value);
        await _library.Service.Completion;
        Assert.NotNull(_controller.GetReport().GeneratedUtc);
    }

    [Fact]
    public void GetReport_ShouldBeEmptyBeforeTheFirstCheck()
    {
        var report = _controller.GetReport();

        Assert.Null(report.GeneratedUtc);
        Assert.Empty(report.Fonts.Items);
        Assert.False(report.IsStale);
        Assert.IsType<NotFoundResult>(_controller.GetVideos("Absent").Result);
    }

    [Fact]
    public async Task Reads_ShouldPageFontsAndVideosAndLimitCharacters()
    {
        var chinese = string.Concat(Enumerable.Range(0x4E00, MissingFontController.MaximumListedCharacters + 5).Select(character => (char)character));
        await _library.PublishAsync(("Latin", "A"));
        var paths = _library.AddVideo(new Movie { Name = "A" }, [("First", "x"), ("Latin", chinese)]);
        _library.AddVideo(new Movie { Name = "B" }, [("First", "x"), ("Second", "x")]);
        await _library.CheckAsync();

        var page = _controller.GetReport(page: 2, pageSize: 2);
        Assert.Equal((2, 2, 3L), (page.Fonts.Page, page.Fonts.PageSize, page.Fonts.TotalCount));
        var latin = Assert.Single(page.Fonts.Items);
        Assert.True(latin.IsFound);
        Assert.Equal(MissingFontController.MaximumListedCharacters + 5, latin.CharacterCount);
        Assert.Equal(chinese[..MissingFontController.MaximumListedCharacters].Select(character => (uint)character), latin.Characters);
        Assert.Equal((2, 2), (page.AffectedVideoCount, page.SubtitleCount));
        Assert.Empty(_controller.GetReport(page: int.MaxValue, pageSize: int.MaxValue).Fonts.Items);
        Assert.Equal(3, _controller.GetReport(page: 0, pageSize: 500).Fonts.Items.Count);

        var videos = Assert.IsType<PagedResult<MissingFontVideoDto>>(_controller.GetVideos("FIRST", page: 1, pageSize: 1).Value);
        Assert.Equal(2, videos.TotalCount);
        var video = Assert.Single(videos.Items);
        Assert.Equal("A", video.Name);
        Assert.Equal([Path.GetFileName(paths[0])], video.Subtitles);
        Assert.IsType<NotFoundResult>(_controller.GetVideos("First", isFound: true).Result);
    }
}
