using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.AssSubsetter.Middleware;

/// <summary>
///     ASP.NET Core middleware to intercept Jellyfin ASS subtitle streams and replace them with subsetted fonts version.
/// </summary>
public class SubtitleInterceptorMiddleware
{
    // Not [GeneratedRegex]: this regex takes its case mappings from the runtime culture when it is built; GeneratedRegex would fix them at compile time.
    private static readonly Regex _subtitleRouteRegex = new(
        @"^/Videos/(?<ItemId>[a-f0-9]{32}|[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12})/(?<MediaSourceId>[^/]+)/Subtitles/(?<SubtitleIndex>\d+)(?:/\d+)?/Stream\.ass/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SubtitleCacheService _cacheService;
    private readonly ILibraryManager _libraryManager;
    private readonly SubtitleStreamResolver _subtitleStreamResolver;
    private readonly ILogger<SubtitleInterceptorMiddleware> _logger;
    private readonly RequestDelegate _next;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SubtitleInterceptorMiddleware" /> class.
    /// </summary>
    /// <param name="next">The next middleware in pipeline.</param>
    /// <param name="cacheService">The subtitle cache service.</param>
    /// <param name="libraryManager">The library manager to locate physical files.</param>
    /// <param name="subtitleStreamResolver">The service that resolves the requested subtitle stream.</param>
    /// <param name="logger">The logger instance.</param>
    public SubtitleInterceptorMiddleware(
        RequestDelegate next,
        SubtitleCacheService cacheService,
        ILibraryManager libraryManager,
        SubtitleStreamResolver subtitleStreamResolver,
        ILogger<SubtitleInterceptorMiddleware> logger)
    {
        _next = next;
        _cacheService = cacheService;
        _libraryManager = libraryManager;
        _subtitleStreamResolver = subtitleStreamResolver;
        _logger = logger;
    }

    /// <summary>
    ///     Determines whether a request is one this middleware intercepts, without resolving any service.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <returns><see langword="true" /> for a GET or HEAD of an ASS subtitle stream.</returns>
    internal static bool IsSubtitleStreamRequest(HttpContext context) => TryMatchRoute(context, out _, out _, out _);

    /// <summary>
    ///     Invokes the middleware to process requests.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TryMatchRoute(context, out var itemIdString, out var mediaSourceId, out var subtitleIndexString))
        {
            // Keep security checks outside the conversion fallback: a denied request
            // must never reach the native subtitle action (which permits anonymous streams).
            // They come before the route values are read, so nothing in the request decides whether they run.
            var policyProvider = context.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>();
            var evaluator = context.RequestServices.GetRequiredService<IPolicyEvaluator>();
            var policy = await policyProvider.GetDefaultPolicyAsync().ConfigureAwait(false);
            var authentication = await evaluator.AuthenticateAsync(policy, context).ConfigureAwait(false);
            var authorization = await evaluator.AuthorizeAsync(policy, authentication, context, context).ConfigureAwait(false);
            if (!authentication.Succeeded || !authorization.Succeeded)
            {
                var handler = context.RequestServices.GetRequiredService<IAuthorizationMiddlewareResultHandler>();
                await handler.HandleAsync(
                    _ => Task.CompletedTask,
                    context,
                    policy,
                    authentication.Succeeded ? authorization : PolicyAuthorizationResult.Challenge()).ConfigureAwait(false);
                return;
            }

            if (!Guid.TryParse(itemIdString, out var itemId) || !int.TryParse(subtitleIndexString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var subtitleIndex))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[AssSubsetter] Intercepted ASS subtitle request for item: {ItemId}", itemId);
            }

            // These claim names match the Jellyfin 12.x authentication contract.
            // API keys have no user and are unrestricted by Jellyfin's default policy.
            var principal = authentication.Principal!;
            var isApiKey = bool.TryParse(principal.Claims.FirstOrDefault(c => string.Equals(c.Type, "Jellyfin-IsApiKey", StringComparison.OrdinalIgnoreCase))?.Value, out var apiKey) && apiKey;
            var userId = Guid.Empty;
            if (!isApiKey && (!Guid.TryParse(principal.Claims.FirstOrDefault(c => string.Equals(c.Type, "Jellyfin-UserId", StringComparison.OrdinalIgnoreCase))?.Value, out userId) || userId == Guid.Empty))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var video = _libraryManager.GetItemById<Video>(itemId, userId);
            if (video is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // Jellyfin's legacy query parameter overrides the route item inside its
            // action. Never fall back to a different, unchecked item.
            if (context.Request.Query.TryGetValue("itemId", out var queryItemId)
                && (!Guid.TryParse(queryItemId.ToString(), out var requestedItemId) || requestedItemId != itemId))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            try
            {
                if (!OverridesRoute(context.Request.Query, mediaSourceId, subtitleIndex)
                    && await TryServeProcessedSubtitleAsync(context, video, itemId, mediaSourceId, subtitleIndex).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client is gone: there is nobody to answer or fall back for, and nothing went wrong.
                return;
            }
            catch (Exception ex) when (!context.Response.HasStarted)
            {
                // A file result sets its status, range and validator headers before it opens the file, so a cache file
                // evicted in between leaves them behind; Jellyfin must answer from a clean response, or the client gets
                // the original under the cached file's Content-Range and ETag.
                context.Response.Clear();
                _logger.LogError(ex, "[AssSubsetter] Error occurred while intercepting subtitle stream. Falling back to native pipeline.");
            }

            // An exception after the response started is not caught: the native action cannot write over a partial
            // response, and the host aborting the connection keeps the client from taking a truncated file as complete.
        }

        await _next(context).ConfigureAwait(false);
    }

    // Matches the subtitle routes on the selected MVC route values or, without them, on the path.
    private static bool TryMatchRoute(HttpContext context, out string? itemId, out string mediaSourceId, out string? subtitleIndex)
    {
        itemId = null;
        mediaSourceId = string.Empty;
        subtitleIndex = null;
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            return false;
        }

        var route = context.Request.RouteValues;
        var action = Convert.ToString(route["action"], CultureInfo.InvariantCulture);
        var selectedSubtitleAction = string.Equals(Convert.ToString(route["controller"], CultureInfo.InvariantCulture), "Subtitle", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(action, "GetSubtitle", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action, "GetSubtitleWithTicks", StringComparison.OrdinalIgnoreCase))
            && string.Equals(Convert.ToString(route["routeFormat"], CultureInfo.InvariantCulture), "ass", StringComparison.OrdinalIgnoreCase);

        // MVC's selected route is authoritative: do not independently reject path forms
        // accepted by host routing, such as trailing slashes or alternate Guid formats.
        if (selectedSubtitleAction)
        {
            itemId = Convert.ToString(route["routeItemId"], CultureInfo.InvariantCulture);
            mediaSourceId = Convert.ToString(route["routeMediaSourceId"], CultureInfo.InvariantCulture) ?? string.Empty;
            subtitleIndex = Convert.ToString(route["routeIndex"], CultureInfo.InvariantCulture);
            return true;
        }

        var match = _subtitleRouteRegex.Match(context.Request.Path.Value ?? string.Empty);
        if (!match.Success)
        {
            return false;
        }

        itemId = match.Groups["ItemId"].Value;
        mediaSourceId = match.Groups["MediaSourceId"].Value;
        subtitleIndex = match.Groups["SubtitleIndex"].Value;
        return true;
    }

    // Jellyfin's other legacy query parameters replace the route's track or format too, so such a request can ask for a
    // track or format other than the one its path names.
    private static bool OverridesRoute(IQueryCollection query, string mediaSourceId, int subtitleIndex)
    {
        return Overrides("mediaSourceId", mediaSourceId)
            || Overrides("index", subtitleIndex.ToString(CultureInfo.InvariantCulture))
            || Overrides("format", "ass");

        bool Overrides(string name, string routeValue)
            => query[name].ToString() is { Length: > 0 } value && !string.Equals(value, routeValue, StringComparison.OrdinalIgnoreCase);
    }

    // Returns false when Jellyfin should serve the request itself.
    private async Task<bool> TryServeProcessedSubtitleAsync(HttpContext context, Video video, Guid itemId, string mediaSourceId, int subtitleIndex)
    {
        if (await _subtitleStreamResolver.ResolveExternalAssAsync(video, mediaSourceId, subtitleIndex, context.RequestAborted).ConfigureAwait(false) is not { } subtitle)
        {
            // Embedded and non-ASS tracks are Jellyfin's to serve; that is routine, not a problem.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[AssSubsetter] Subtitle {Index} of item {ItemId} is not an external ASS file; Jellyfin serves it.", subtitleIndex, itemId);
            }

            return false;
        }

        var result = await _cacheService.GetOrGenerateSubtitleAsync(
            itemId,
            subtitle.Path,
            subtitle.Geometry,
            context.RequestAborted).ConfigureAwait(false);
        if (context.RequestAborted.IsCancellationRequested)
        {
            // Generation may end with a fallback when its request was cancelled; there is nobody left to send it to.
            return true;
        }

        if (!result.IsReady)
        {
            if (string.IsNullOrEmpty(result.Path))
            {
                // An empty result explicitly disables fallback on conversion failure.
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return true;
            }

            // The original goes through Jellyfin's own pipeline, which detects its character set and converts it to
            // UTF-8; served raw, a GBK, Big5 or Shift-JIS file reaches the client as bytes it cannot decode.
            return false;
        }

        var file = new FileInfo(result.Path);
        if (!file.Exists)
        {
            return false;
        }

        await ServeCachedFileAsync(context, file, result).ConfigureAwait(false);
        return true;
    }

    private static async Task ServeCachedFileAsync(HttpContext context, FileInfo file, SubtitleResult result)
    {
        if (context.RequestServices.GetService<ICorsService>() is { } cors
            && context.RequestServices.GetService<ICorsPolicyProvider>() is { } policies
            && await policies.GetPolicyAsync(context, null).ConfigureAwait(false) is { } policy)
        {
            cors.ApplyResult(cors.EvaluatePolicy(context, policy), context.Response);
        }

        // Without this a client may reuse its copy for a while without asking, and show the subtitle as it was before an
        // edit or a font change. The access token belongs to one user, so shared caches are kept out.
        context.Response.Headers.CacheControl = "private, no-cache";

        // The cache file name is the cache identity, so a repeat load of a multi-megabyte subtitle can be answered with
        // 304. The tag is weak because regenerating the same identity picks new random font names: the content is
        // equivalent but not byte-identical, so an If-Range must not splice two generations and gets the whole file.
        var fileResult = new PhysicalFileResult(file.FullName, result.ContentType)
        {
            EnableRangeProcessing = true,
            EntityTag = new EntityTagHeaderValue($"\"{Path.GetFileNameWithoutExtension(file.Name)}\"", isWeak: true),
            LastModified = file.LastWriteTimeUtc
        };

        var actionContext = new ActionContext(
            context,
            new RouteData(),
            new ActionDescriptor());

        await fileResult.ExecuteResultAsync(actionContext).ConfigureAwait(false);
    }
}
