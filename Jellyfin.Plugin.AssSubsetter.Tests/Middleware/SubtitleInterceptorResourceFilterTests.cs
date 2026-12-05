using Jellyfin.Plugin.AssSubsetter.Middleware;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Middleware;

public sealed class SubtitleInterceptorResourceFilterTests
{
    [Theory]
    [InlineData("GET", "/System/Info")]
    [InlineData("GET", "/Videos/0123456789abcdef0123456789abcdef/source/Subtitles/0/Stream.srt")]
    [InlineData("POST", "/Videos/0123456789abcdef0123456789abcdef/source/Subtitles/0/Stream.ass")]
    public async Task OtherRequests_PassThroughWithoutBuildingTheInterceptor(string method, string path)
    {
        // Every MVC request on the server runs this filter; one that is not a subtitle stream must cost no service lookups.
        var http = new DefaultHttpContext { RequestServices = new RefusingServiceProvider() };
        http.Request.Method = method;
        http.Request.Path = path;
        var (context, executed) = CreateContext(http);
        var called = false;

        await new SubtitleInterceptorResourceFilter().OnResourceExecutionAsync(context, () =>
        {
            called = true;
            return Task.FromResult(executed);
        });

        Assert.True(called);
    }

    [Fact]
    public async Task SubtitleRequests_RunThroughTheInterceptor()
    {
        var cacheDirectory = Path.Join(Path.GetTempPath(), "ResourceFilterTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuthorization(options => options.DefaultPolicy = new AuthorizationPolicyBuilder("Jellyfin-Test").RequireAuthenticatedUser().Build());
            services.AddSingleton<IPolicyEvaluator, PolicyEvaluator>();
            services.AddSingleton<IAuthorizationMiddlewareResultHandler, AuthorizationMiddlewareResultHandler>();
            var authentication = new Mock<IAuthenticationService>();
            authentication.Setup(x => x.AuthenticateAsync(It.IsAny<HttpContext>(), "Jellyfin-Test")).ReturnsAsync(AuthenticateResult.NoResult());
            authentication.Setup(x => x.ChallengeAsync(It.IsAny<HttpContext>(), "Jellyfin-Test", It.IsAny<AuthenticationProperties>()))
                .Callback<HttpContext, string, AuthenticationProperties>((request, _, _) => request.Response.StatusCode = 401)
                .Returns(Task.CompletedTask);
            services.AddSingleton(authentication.Object);
            using var cache = new SubtitleCacheService(() => new Jellyfin.Plugin.AssSubsetter.Configuration.PluginConfiguration(), null!, null, cacheDirectory, NullLogger<SubtitleCacheService>.Instance);
            services.AddSingleton(cache);
            services.AddSingleton(new Mock<ILibraryManager>().Object);
            services.AddSingleton(new SubtitleStreamResolver(new Mock<IMediaSourceManager>().Object));
            services.AddSingleton(new Mock<IHostApplicationLifetime>().Object);
            await using var provider = services.BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = provider };
            http.Request.Method = "GET";
            http.Request.Path = $"/Videos/{Guid.NewGuid():N}/source/Subtitles/0/Stream.ass";
            var (context, executed) = CreateContext(http);
            var called = false;

            await new SubtitleInterceptorResourceFilter().OnResourceExecutionAsync(context, () =>
            {
                called = true;
                return Task.FromResult(executed);
            });

            // The interceptor's own authentication answered, so it was built and ran instead of the remaining pipeline.
            Assert.Equal(401, http.Response.StatusCode);
            Assert.False(called);
        }
        finally
        {
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, true);
            }
        }
    }

    private static (ResourceExecutingContext Executing, ResourceExecutedContext Executed) CreateContext(HttpContext http)
    {
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return (new ResourceExecutingContext(action, [], []), new ResourceExecutedContext(action, []));
    }

    private sealed class RefusingServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException($"Resolved {serviceType} for a request the interceptor does not handle.");
    }
}
