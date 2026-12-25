using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Middleware;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Middleware;

[Collection("PluginInstance")]
public sealed class SubtitleInterceptorMiddlewareTests : IDisposable
{
    private readonly string _tempDataPath;
    private readonly Mock<SubtitleCacheService> _mockCacheService;
    private readonly Mock<ILibraryManager> _mockLibraryManager;
    private readonly Mock<IMediaSourceManager> _mockMediaSourceManager;
    private bool _nextCalled;
    private readonly RequestDelegate _nextDelegate;
    private readonly Guid _userId = Guid.NewGuid();
    private bool _hostAllowsRequest = true;

    public SubtitleInterceptorMiddlewareTests()
    {
        _tempDataPath = Path.Join(Path.GetTempPath(), "MiddlewareTests_" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDataPath);

        _mockLibraryManager = new Mock<ILibraryManager>();
        _mockMediaSourceManager = new Mock<IMediaSourceManager>();

        _mockCacheService = new Mock<SubtitleCacheService>(
            null!, null!, null!, _tempDataPath, new NullLogger<SubtitleCacheService>());

        _nextCalled = false;
        _nextDelegate = context =>
        {
            _nextCalled = true;
            return Task.CompletedTask;
        };
    }

    [Fact]
    public async Task InvokeAsync_ShouldCallNext_WhenRouteDoesNotMatch()
    {
        var middleware = CreateMiddleware();

        var context = new DefaultHttpContext();
        context.Request.Path = "/System/Info";

        await middleware.InvokeAsync(context);

        Assert.True(_nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_DoesNotUseNativeFallbackWhenCacheReturnsEmptyPath()
    {
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "source.ass");
        await File.WriteAllTextAsync(source, "source", TestContext.Current.CancellationToken);
        var video = new Video { Id = itemId };
        _mockLibraryManager.Setup(m => m.GetItemById<Video>(itemId, It.IsAny<Guid>())).Returns(video);
        _mockMediaSourceManager.Setup(m => m.GetMediaSource(video, "source", null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaSourceInfo
            {
                Id = "source",
                MediaStreams = [new MediaStream { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = true, Path = source }]
            });
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(string.Empty, "text/x-ssa", false));
        var (context, capture) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";
        await CreateMiddleware().InvokeAsync(context);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
    }

    [Fact]
    public async Task InvokeAsync_ShouldRequestTheSupForTheVideosPixelShape()
    {
        var itemId = Guid.NewGuid();
        var source = Path.Join(_tempDataPath, "anamorphic.ass");
        await File.WriteAllTextAsync(source, "source", TestContext.Current.CancellationToken);
        var video = new Video { Id = itemId, Width = 1440, Height = 1080 };
        _mockLibraryManager.Setup(m => m.GetItemById<Video>(itemId, It.IsAny<Guid>())).Returns(video);
        _mockMediaSourceManager.Setup(m => m.GetMediaSource(video, "source", null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaSourceInfo
            {
                Id = "source",
                MediaStreams = [new MediaStream { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = true, Path = source }]
            });
        _mockMediaSourceManager.Setup(m => m.GetMediaStreams(It.Is<MediaStreamQuery>(query => query.ItemId == itemId && query.Type == MediaStreamType.Video)))
            .Returns([new MediaStream { Type = MediaStreamType.Video, Index = 0, Width = 1440, Height = 1080, AspectRatio = "16:9", IsAnamorphic = true }]);
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(string.Empty, "text/x-ssa", false));
        var (context, _) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";

        await CreateMiddleware().InvokeAsync(context);

        _mockCacheService.Verify(
            s => s.GetOrGenerateSubtitleAsync(itemId, source, new VideoGeometry(1440, 1080, 4.0 / 3), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "/")]
    [InlineData(true, "/")]
    public async Task InvokeAsync_ShouldUseRequestedMediaSourceAndSubtitleIndex(bool includeStartPositionTicks, string trailingSlash)
    {
        var middleware = CreateMiddleware();
        var itemId = Guid.NewGuid();
        const string MediaSourceId = "requested-source";
        const int RequestedIndex = 3;
        var requestedPath = Path.Join(_tempDataPath, "requested.ass");
        var otherPath = Path.Join(_tempDataPath, "other.ass");
        var cachedPath = Path.Join(_tempDataPath, "cached.ass");
        await File.WriteAllTextAsync(requestedPath, "requested", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(otherPath, "other", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(cachedPath, "cached", TestContext.Current.CancellationToken);

        var video = new Video { Id = itemId, Path = Path.Join(_tempDataPath, "movie.mkv") };
        _mockLibraryManager.Setup(m => m.GetItemById<Video>(itemId, It.IsAny<Guid>())).Returns(video);
        _mockMediaSourceManager
            .Setup(m => m.GetMediaSource(video, MediaSourceId, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaSourceInfo
            {
                Id = MediaSourceId,
                MediaStreams =
                [
                    new() { Type = MediaStreamType.Subtitle, Index = 1, IsExternal = true, Path = otherPath },
                    new() { Type = MediaStreamType.Subtitle, Index = RequestedIndex, IsExternal = true, Path = requestedPath }
                ]
            });
        _mockCacheService
            .Setup(s => s.GetOrGenerateSubtitleAsync(itemId, requestedPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(cachedPath, "text/x-ssa", true));

        var (context, _) = CreateFileResultContext();
        context.Request.Path = includeStartPositionTicks
            ? $"/Videos/{itemId:N}/{MediaSourceId}/Subtitles/{RequestedIndex}/0/Stream.ass"
            : $"/Videos/{itemId:N}/{MediaSourceId}/Subtitles/{RequestedIndex}/Stream.ass";
        context.Request.QueryString = new QueryString("?ApiKey=redacted");
        context.Request.Path += trailingSlash;
        context.Request.Headers.Remove("Authorization");

        await middleware.InvokeAsync(context);

        Assert.False(_nextCalled);
        _mockLibraryManager.Verify(m => m.GetItemById<Video>(itemId, Guid.Empty), Times.Once);
        _mockCacheService.Verify(
            s => s.GetOrGenerateSubtitleAsync(itemId, requestedPath, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task InvokeAsync_ShouldCallNext_WhenRequestedStreamIsNotUsable()
    {
        // Each kind of unusable stream is covered by SubtitleStreamResolverTests; here an external SRT stands for all of them.
        // Embedded tracks take this path on every request, so it must not warn.
        var logger = new RecordingLogger<SubtitleInterceptorMiddleware>();
        var middleware = CreateMiddleware(logger);
        var itemId = Guid.NewGuid();
        const string MediaSourceId = "source";
        var subtitlePath = Path.Join(_tempDataPath, "subtitle.srt");
        await File.WriteAllTextAsync(subtitlePath, "subtitle", TestContext.Current.CancellationToken);

        var video = new Video { Id = itemId, Path = Path.Join(_tempDataPath, "movie.mkv") };
        _mockLibraryManager.Setup(m => m.GetItemById<Video>(itemId, It.IsAny<Guid>())).Returns(video);
        _mockMediaSourceManager
            .Setup(m => m.GetMediaSource(video, MediaSourceId, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaSourceInfo
            {
                Id = MediaSourceId,
                MediaStreams =
                [
                    new() { Type = MediaStreamType.Subtitle, Index = 3, IsExternal = true, Path = subtitlePath }
                ]
            });

        var (context, _) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/{MediaSourceId}/Subtitles/3/Stream.ass";

        await middleware.InvokeAsync(context);

        Assert.True(_nextCalled);
        _mockCacheService.Verify(
            s => s.GetOrGenerateSubtitleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task InvokeAsync_LetsJellyfinServeTheOriginal_WhenTheCacheFallsBack()
    {
        // A SUP not converted yet, a failed generation and a missing generator all answer with the original.
        // Jellyfin detects its character set and converts it to UTF-8; served raw, GBK or Big5 bytes reach the client.
        var itemId = Guid.NewGuid();
        var source = SetupExternalAss(itemId, "fallback.ass");
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(source, "text/x-ssa", false));
        var (context, capture) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";

        await CreateMiddleware().InvokeAsync(context);

        Assert.True(_nextCalled);
        Assert.Null(capture.Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvokeAsync_ReturnsQuietly_WhenTheClientAborts(bool cacheThrows)
    {
        var itemId = Guid.NewGuid();
        var source = SetupExternalAss(itemId, "aborted.ass");
        using var aborted = new CancellationTokenSource();
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await aborted.CancelAsync();

                // Waiting on the keyed lock throws; an MKS generation that was cancelled returns its fallback.
                return cacheThrows ? throw new OperationCanceledException(aborted.Token) : new SubtitleResult(source, "text/x-ssa", false);
            });
        var logger = new RecordingLogger<SubtitleInterceptorMiddleware>();
        var (context, capture) = CreateFileResultContext();
        context.RequestAborted = aborted.Token;
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";

        await CreateMiddleware(logger).InvokeAsync(context);

        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task InvokeAsync_DoesNotFallBack_OnceTheResponseHasStarted()
    {
        var itemId = Guid.NewGuid();
        var source = SetupExternalAss(itemId, "started.ass");
        var cached = Path.Join(_tempDataPath, "started-cached.ass");
        await File.WriteAllTextAsync(cached, "cached", TestContext.Current.CancellationToken);
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(cached, "text/x-ssa", true));
        var response = new StartableResponseFeature();
        var (context, _) = CreateFileResultContext(onExecute: () =>
        {
            response.Started = true;
            throw new IOException("Connection reset while sending the file.");
        });
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(response);
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";

        await Assert.ThrowsAsync<IOException>(() => CreateMiddleware().InvokeAsync(context));

        Assert.False(_nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_AnswersRepeatLoadsWith304AndKeepsRangesConsistent()
    {
        var token = TestContext.Current.CancellationToken;
        var itemId = Guid.NewGuid();
        var source = SetupExternalAss(itemId, "conditional.ass");
        var cached = Path.Join(_tempDataPath, $"{itemId:N}_fingerprint.ass");
        await File.WriteAllTextAsync(cached, "0123456789", token);
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(cached, "text/x-ssa", true));
        async Task<(int Status, string Body, IHeaderDictionary Headers)> SendAsync(params (string Name, string Value)[] headers)
        {
            var (context, _) = CreateFileResultContext(realExecutor: true);
            context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";
            foreach (var (name, value) in headers)
            {
                context.Request.Headers[name] = value;
            }

            using var body = new MemoryStream();
            context.Response.Body = body;
            await CreateMiddleware().InvokeAsync(context);
            return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()), context.Response.Headers);
        }

        var first = await SendAsync();
        var etag = first.Headers.ETag.ToString();
        var lastModified = first.Headers.LastModified.ToString();
        Assert.Equal(200, first.Status);
        Assert.Equal("0123456789", first.Body);
        Assert.Equal($"W/\"{itemId:N}_fingerprint\"", etag);
        Assert.NotEmpty(lastModified);
        Assert.Equal("private, no-cache", first.Headers.CacheControl.ToString());

        Assert.Equal(304, (await SendAsync(("If-None-Match", etag))).Status);
        Assert.Equal(304, (await SendAsync(("If-Modified-Since", lastModified))).Status);
        Assert.Equal(304, (await SendAsync(("If-None-Match", etag), ("Range", "bytes=2-4"))).Status);
        var range = await SendAsync(("Range", "bytes=2-4"));
        Assert.Equal(206, range.Status);
        Assert.Equal("234", range.Body);

        // A weak tag never validates a range: a regenerated file has the same tag but different bytes.
        var weakRange = await SendAsync(("Range", "bytes=2-4"), ("If-Range", etag));
        Assert.Equal(200, weakRange.Status);
        Assert.Equal("0123456789", weakRange.Body);
        var datedRange = await SendAsync(("Range", "bytes=2-4"), ("If-Range", lastModified));
        Assert.Equal(206, datedRange.Status);
        Assert.Equal("234", datedRange.Body);
        Assert.False(_nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_FallsBackWithACleanResponse_WhenTheCachedFileCannotBeOpened()
    {
        var token = TestContext.Current.CancellationToken;
        var itemId = Guid.NewGuid();
        var source = SetupExternalAss(itemId, "evicted.ass");
        var cached = Path.Join(_tempDataPath, $"{itemId:N}_fingerprint.ass");
        await File.WriteAllTextAsync(cached, "0123456789", token);
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(cached, "text/x-ssa", true));
        var (context, _) = CreateFileResultContext(realExecutor: true);
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";
        context.Request.Headers.Range = "bytes=2-4";

        // An exclusive handle stands in for a file being evicted: it exists when checked, then cannot be opened, after
        // the file result has already set its status and headers.
        using (new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await CreateMiddleware().InvokeAsync(context);
        }

        Assert.True(_nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Headers.ContentRange.Count);
        Assert.Equal(0, context.Response.Headers.ETag.Count);
        Assert.Equal(0, context.Response.Headers.LastModified.Count);
        Assert.Equal(0, context.Response.Headers.CacheControl.Count);
        Assert.Null(context.Response.ContentLength);
    }

    [Theory]
    [InlineData("text/x-ssa", ".ass")]
    [InlineData("video/x-matroska", ".mks")]
    public async Task InvokeAsync_ShouldInterceptAndSetContentType_WhenRouteMatchesAndFileExists(string contentType, string extension)
    {
        var mockLogger = new Mock<ILogger<SubtitleInterceptorMiddleware>>();
        mockLogger.Setup(x => x.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception>(),
            (Func<It.IsAnyType, Exception?, string>)It.IsAny<object>()))
        .Callback((LogLevel l, EventId e, object v, Exception ex, object f) => throw new InvalidOperationException("Middleware threw: " + ex, ex));

        var middleware = CreateMiddleware(mockLogger.Object);

        var itemId = Guid.NewGuid();
        var (context, capture) = CreateFileResultContext();
        const string MediaSourceId = "stream";
        context.Request.Path = $"/Videos/{itemId:N}/{MediaSourceId}/Subtitles/2/Stream.ass";

        var videoPath = Path.Join(_tempDataPath, "movie.mkv");
        var originalAssPath = Path.Join(_tempDataPath, "movie.ass");
        var cachedAssPath = Path.Join(_tempDataPath, "movie_cached" + extension);

        await File.WriteAllTextAsync(videoPath, "dummy video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(originalAssPath, "dummy original sub", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(cachedAssPath, "dummy subset sub", TestContext.Current.CancellationToken);

        var video = new Video { Id = itemId, Path = videoPath };
        _mockLibraryManager.Setup(m => m.GetItemById<Video>(itemId, It.IsAny<Guid>())).Returns(video);
        _mockMediaSourceManager
            .Setup(m => m.GetMediaSource(video, MediaSourceId, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaSourceInfo
            {
                Id = MediaSourceId,
                MediaStreams =
                [
                    new() { Type = MediaStreamType.Subtitle, Index = 2, IsExternal = true, Path = originalAssPath }
                ]
            });

        _mockCacheService
            .Setup(s => s.GetOrGenerateSubtitleAsync(itemId, It.IsAny<string>(), It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(cachedAssPath, contentType, true));

        await middleware.InvokeAsync(context);

        Assert.False(_nextCalled, "Middleware should short-circuit the pipeline.");
        Assert.Equal(contentType, context.Response.ContentType);
        Assert.NotNull(capture.Result);
        Assert.True(capture.Result.EnableRangeProcessing);
    }

    private SubtitleInterceptorMiddleware CreateMiddleware(ILogger<SubtitleInterceptorMiddleware>? logger = null)
    {
        return new SubtitleInterceptorMiddleware(
            _nextDelegate,
            _mockCacheService.Object,
            _mockLibraryManager.Object,
            new SubtitleStreamResolver(_mockMediaSourceManager.Object),
            logger ?? new NullLogger<SubtitleInterceptorMiddleware>());
    }

    // Records an existing external ASS as stream 0 of media source "source" of a new video.
    private string SetupExternalAss(Guid itemId, string fileName)
    {
        var source = Path.Join(_tempDataPath, fileName);
        File.WriteAllText(source, "source");
        var video = new Video { Id = itemId };
        _mockLibraryManager.Setup(m => m.GetItemById<Video>(itemId, It.IsAny<Guid>())).Returns(video);
        _mockMediaSourceManager.Setup(m => m.GetMediaSource(video, "source", null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaSourceInfo
            {
                Id = "source",
                MediaStreams = [new MediaStream { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = true, Path = source }]
            });
        return source;
    }

    private (DefaultHttpContext Context, FileResultCapture Capture) CreateFileResultContext(bool realExecutor = false, Action? onExecute = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Headers.Authorization = "valid-user";
        var capture = new FileResultCapture();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(options => options.DefaultPolicy = new AuthorizationPolicyBuilder("Jellyfin-Test")
            .RequireAuthenticatedUser()
            .RequireAssertion(_ => _hostAllowsRequest)
            .Build());
        services.AddSingleton<IPolicyEvaluator, PolicyEvaluator>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, AuthorizationMiddlewareResultHandler>();
        var authentication = new Mock<IAuthenticationService>();
        authentication.Setup(x => x.AuthenticateAsync(It.IsAny<HttpContext>(), "Jellyfin-Test"))
            .ReturnsAsync((HttpContext request, string _) =>
            {
                var apiKey = request.Request.Query["ApiKey"] == "redacted";
                if (!apiKey && request.Request.Headers.Authorization != "valid-user")
                {
                    return string.IsNullOrEmpty(request.Request.Headers.Authorization)
                        ? AuthenticateResult.NoResult()
                        : AuthenticateResult.Fail("Invalid credentials");
                }

                var principal = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim("Jellyfin-UserId", (apiKey ? Guid.Empty : _userId).ToString("N")),
                    new Claim("Jellyfin-IsApiKey", apiKey.ToString())
                ], "Jellyfin-Test"));
                return AuthenticateResult.Success(new AuthenticationTicket(principal, "Jellyfin-Test"));
            });
        authentication.Setup(x => x.ChallengeAsync(It.IsAny<HttpContext>(), "Jellyfin-Test", It.IsAny<AuthenticationProperties>()))
            .Callback<HttpContext, string, AuthenticationProperties>((request, _, _) => request.Response.StatusCode = 401)
            .Returns(Task.CompletedTask);
        authentication.Setup(x => x.ForbidAsync(It.IsAny<HttpContext>(), "Jellyfin-Test", It.IsAny<AuthenticationProperties>()))
            .Callback<HttpContext, string, AuthenticationProperties>((request, _, _) => request.Response.StatusCode = 403)
            .Returns(Task.CompletedTask);
        services.AddSingleton(authentication.Object);
        if (realExecutor)
        {
            services.AddSingleton<IActionResultExecutor<PhysicalFileResult>, PhysicalFileResultExecutor>();
        }
        else
        {
            var mockExecutor = new Mock<IActionResultExecutor<PhysicalFileResult>>();
            mockExecutor
                .Setup(x => x.ExecuteAsync(It.IsAny<ActionContext>(), It.IsAny<PhysicalFileResult>()))
                .Callback<ActionContext, PhysicalFileResult>((_, result) =>
                {
                    capture.Result = result;
                    context.Response.ContentType = result.ContentType;
                    onExecute?.Invoke();
                })
                .Returns(Task.CompletedTask);
            services.AddSingleton(mockExecutor.Object);
        }

        context.RequestServices = services.BuildServiceProvider();
        return (context, capture);
    }

    [Theory]
    [InlineData("", "GET")]
    [InlineData("invalid-token", "GET")]
    [InlineData("", "HEAD")]
    [InlineData("invalid-token", "HEAD")]
    public async Task InvokeAsync_RejectsUnauthenticatedRequestsBeforeLookingUpMedia(string credential, string method)
    {
        var (context, capture) = CreateFileResultContext();
        context.Request.Headers.Authorization = credential;
        context.Request.Method = method;
        context.Request.Path = $"/Videos/{Guid.NewGuid():N}/source/Subtitles/0/Stream.ass";
        // A prepopulated principal must not turn a failed host authentication into success.
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-IsApiKey", "True")], "untrusted"));

        await CreateMiddleware().InvokeAsync(context);

        Assert.Equal(401, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockMediaSourceManager.VerifyNoOtherCalls();
        _mockCacheService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("valid-user", "not-a-guid", "0", 400)]
    [InlineData("", "not-a-guid", "0", 401)]
    [InlineData("valid-user", "00000000-0000-0000-0000-000000000001", "first", 400)]
    [InlineData("", "00000000-0000-0000-0000-000000000001", "first", 401)]
    public async Task InvokeAsync_ChecksAccessBeforeReadingRouteValues(string credential, string itemId, string index, int expected)
    {
        var (context, capture) = CreateFileResultContext();
        context.Request.Headers.Authorization = credential;
        context.Request.Path = $"/Videos/{itemId}/source/Subtitles/{index}/Stream.ass";
        context.Request.RouteValues["controller"] = "Subtitle";
        context.Request.RouteValues["action"] = "GetSubtitle";
        context.Request.RouteValues["routeFormat"] = "ass";
        context.Request.RouteValues["routeItemId"] = itemId;
        context.Request.RouteValues["routeMediaSourceId"] = "source";
        context.Request.RouteValues["routeIndex"] = index;

        await CreateMiddleware().InvokeAsync(context);

        // A malformed request learns that it is malformed only once it is allowed in.
        Assert.Equal(expected, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockMediaSourceManager.VerifyNoOtherCalls();
        _mockCacheService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task InvokeAsync_HonorsHostPolicyDenialBeforeLookingUpMedia()
    {
        _hostAllowsRequest = false;
        var (context, capture) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{Guid.NewGuid():N}/source/Subtitles/0/Stream.ass";

        await CreateMiddleware().InvokeAsync(context);

        Assert.Equal(403, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockCacheService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task InvokeAsync_RejectsItemHiddenFromAuthenticatedUserWithoutFallback()
    {
        var itemId = Guid.NewGuid();
        var (context, capture) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";
        _mockLibraryManager.Setup(x => x.GetItemById<Video>(itemId, _userId)).Returns(default(Video));

        await CreateMiddleware().InvokeAsync(context);

        Assert.Equal(404, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        _mockLibraryManager.Verify(x => x.GetItemById<Video>(itemId, _userId), Times.Once);
        _mockMediaSourceManager.VerifyNoOtherCalls();
        _mockCacheService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("?index=1", true)]
    [InlineData("?mediaSourceId=other", true)]
    [InlineData("?format=srt", true)]
    [InlineData("?index=0&mediaSourceId=SOURCE&format=ass", false)]
    [InlineData("?index=&mediaSourceId=&format=", false)]
    public async Task InvokeAsync_LetsJellyfinServeWhatALegacyQueryAsksForInsteadOfTheRoute(string query, bool native)
    {
        var itemId = Guid.NewGuid();
        var source = SetupExternalAss(itemId, "query.ass");
        var cached = Path.Join(_tempDataPath, $"{itemId:N}_fingerprint.ass");
        await File.WriteAllTextAsync(cached, "cached", TestContext.Current.CancellationToken);
        _mockCacheService.Setup(s => s.GetOrGenerateSubtitleAsync(itemId, source, It.IsAny<VideoGeometry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubtitleResult(cached, "text/x-ssa", true));
        var (context, capture) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";
        context.Request.QueryString = new QueryString(query);

        await CreateMiddleware().InvokeAsync(context);

        Assert.Equal(native, _nextCalled);
        Assert.Equal(native, capture.Result is null);
    }

    [Fact]
    public async Task InvokeAsync_RejectsDifferentLegacyQueryItemBeforeFallback()
    {
        var itemId = Guid.NewGuid();
        var (context, capture) = CreateFileResultContext();
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0/Stream.ass";
        context.Request.QueryString = new QueryString($"?itemId={Guid.NewGuid():N}");
        _mockLibraryManager.Setup(x => x.GetItemById<Video>(itemId, _userId)).Returns(new Video { Id = itemId });

        await CreateMiddleware().InvokeAsync(context);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        _mockMediaSourceManager.VerifyNoOtherCalls();
        _mockCacheService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("GetSubtitle", "GET", false)]
    [InlineData("GetSubtitleWithTicks", "GET", false)]
    [InlineData("GetSubtitle", "HEAD", false)]
    [InlineData("GetSubtitle", "GET", true)]
    [InlineData("GetSubtitleWithTicks", "HEAD", true)]
    public async Task InvokeAsync_TrailingSlashCannotBypassAuthentication(string action, string method, bool useSelectedRoute)
    {
        var (context, capture) = CreateFileResultContext();
        context.Request.Headers.Remove("Authorization");
        context.Request.Method = method;
        var itemId = Guid.NewGuid();
        var ticks = action == "GetSubtitleWithTicks" ? "/0" : string.Empty;
        context.Request.Path = $"/Videos/{itemId:N}/source/Subtitles/0{ticks}/Stream.ass/";
        if (useSelectedRoute)
        {
            // A Guid form accepted by MVC but outside the old hand-written regex.
            context.Request.Path = $"/Videos/{itemId:B}/source/Subtitles/+0{ticks}/Stream.ass/";
            context.Request.RouteValues["controller"] = "Subtitle";
            context.Request.RouteValues["action"] = action;
            context.Request.RouteValues["routeFormat"] = "ass";
            context.Request.RouteValues["routeItemId"] = itemId.ToString("B");
            context.Request.RouteValues["routeMediaSourceId"] = "source";
            context.Request.RouteValues["routeIndex"] = "+0";
        }

        await CreateMiddleware().InvokeAsync(context);

        Assert.Equal(401, context.Response.StatusCode);
        Assert.False(_nextCalled);
        Assert.Null(capture.Result);
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockMediaSourceManager.VerifyNoOtherCalls();
        _mockCacheService.VerifyNoOtherCalls();
    }

    private sealed class FileResultCapture
    {
        public PhysicalFileResult? Result { get; set; }
    }

    private sealed class StartableResponseFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        public bool Started { get; set; }

        public override bool HasStarted => Started;
    }

    internal sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDataPath))
        {
            Directory.Delete(_tempDataPath, true);
        }
    }
}
