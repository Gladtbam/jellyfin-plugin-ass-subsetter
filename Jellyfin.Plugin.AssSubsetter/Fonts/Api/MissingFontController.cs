using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Provides elevated administrator routes for the report of fonts that subtitles need and the library lacks.</summary>
[ApiController]
[Route("AssSubsetter/Fonts/missing-fonts")]
[Authorize(Policy = "RequiresElevation")]
[TypeFilter(typeof(FontCatalogReadinessFilter))]
public sealed class MissingFontController : ControllerBase
{
    /// <summary>The most characters listed for one font. A Latin font used for Chinese text can lack thousands.</summary>
    internal const int MaximumListedCharacters = 100;

    private readonly MissingFontReportService _reports;

    /// <summary>Initializes a new instance of the <see cref="MissingFontController"/> class.</summary>
    /// <param name="reports">Runs checks and keeps the latest report.</param>
    public MissingFontController(MissingFontReportService reports)
    {
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
    }

    /// <summary>Gets the latest report and the progress of a running check.</summary>
    /// <param name="page">The requested one-based page of fonts.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <returns>The report page; without fonts when no check has finished since the server started.</returns>
    [HttpGet]
    public MissingFontReportDto GetReport(int page = 1, int pageSize = 50)
    {
        var state = _reports.GetState();
        var report = state.Report;
        return new MissingFontReportDto(
            state.IsRunning,
            state.CheckedVideoCount,
            state.TotalVideoCount,
            state.HasFailed,
            report?.GeneratedUtc,
            state.IsStale,
            report?.SubtitleCount ?? 0,
            report?.UnreadableSubtitleCount ?? 0,
            report?.AffectedVideoCount ?? 0,
            Page(report?.Fonts ?? [], page, pageSize, font => new MissingFontDto(
                font.FontName,
                font.IsFound,
                [.. font.Characters.Take(MaximumListedCharacters)],
                font.Characters.Count,
                font.MatchedPaths,
                font.Videos.Count)));
    }

    /// <summary>Gets the videos affected by one font of the latest report.</summary>
    /// <param name="fontName">The font name as the report lists it.</param>
    /// <param name="isFound">Whether the entry for a font that lacks characters is meant, not the one for a font that was not found.</param>
    /// <param name="page">The requested one-based page.</param>
    /// <param name="pageSize">The requested page size.</param>
    /// <returns>The videos, or a not-found response when the latest report does not list the font.</returns>
    [HttpGet("videos")]
    public ActionResult<PagedResult<MissingFontVideoDto>> GetVideos([FromQuery] string fontName, bool isFound = false, int page = 1, int pageSize = 50)
    {
        var font = _reports.GetState().Report?.Fonts.FirstOrDefault(font => font.IsFound == isFound && string.Equals(font.FontName, fontName, StringComparison.OrdinalIgnoreCase));
        return font is null
            ? NotFound()
            : Page(font.Videos, page, pageSize, video => new MissingFontVideoDto(video.Id, video.Name, [.. video.SubtitlePaths.Select(path => Path.GetFileName(path))]));
    }

    /// <summary>Starts a check of every external ASS subtitle; a check that is running already continues.</summary>
    /// <returns>An accepted response, or a conflict while the library has no fonts, when every font would be missing.</returns>
    [HttpPost("check")]
    public IActionResult StartCheck()
    {
        if (!_reports.CanStart)
        {
            return Conflict(new { error = "The font library is empty. Analyze the fonts first.", code = "font-library-empty" });
        }

        _reports.Start();
        return Accepted(GetReport());
    }

    private static PagedResult<TResult> Page<TSource, TResult>(IReadOnlyList<TSource> items, int page, int pageSize, Func<TSource, TResult> convert)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, FontPageLimits.MaximumPageSize);
        return new PagedResult<TResult>([.. items.Skip((int)Math.Min((page - 1L) * pageSize, items.Count)).Take(pageSize).Select(convert)], page, pageSize, items.Count);
    }
}
