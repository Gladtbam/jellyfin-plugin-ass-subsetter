using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core.Script;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
///     Checks every external ASS subtitle of the media library against the published fonts, one check at a time, and
///     keeps the latest report in memory.
/// </summary>
/// <remarks>
///     The check resolves fonts exactly as a conversion does but opens no font file and converts nothing, so its cost is
///     reading and parsing the subtitles. It runs on one thread, so playback keeps the rest.
/// </remarks>
public sealed class MissingFontReportService
{
    private readonly ILibraryManager _libraryManager;
    private readonly SubtitleStreamResolver _subtitleStreamResolver;
    private readonly RuntimeFontLibrary _fonts;
    private readonly Func<PluginConfiguration> _configuration;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly TimeProvider _time;
    private readonly ILogger<MissingFontReportService> _logger;
    private readonly Lock _gate = new();
    private MissingFontReportState _state = new(false, 0, 0, false, null, false);

    // What the current report was made with; a different value now makes it stale.
    private (long Fonts, bool UsesEmbeddedFonts) _reportInputs;

    /// <summary>Initializes a new instance of the <see cref="MissingFontReportService"/> class.</summary>
    /// <param name="libraryManager">Lists the videos.</param>
    /// <param name="subtitleStreamResolver">Lists the external ASS subtitles of a video.</param>
    /// <param name="fonts">The published fonts.</param>
    /// <param name="configuration">Provides the subtitle mode.</param>
    /// <param name="lifetime">Stops a running check with the server.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public MissingFontReportService(
        ILibraryManager libraryManager,
        SubtitleStreamResolver subtitleStreamResolver,
        RuntimeFontLibrary fonts,
        Func<PluginConfiguration> configuration,
        IHostApplicationLifetime lifetime,
        TimeProvider time,
        ILogger<MissingFontReportService> logger)
    {
        _libraryManager = libraryManager;
        _subtitleStreamResolver = subtitleStreamResolver;
        _fonts = fonts;
        _configuration = configuration;
        _lifetime = lifetime;
        _time = time;
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether there is any font to check against; without one, every font would be missing.</summary>
    internal bool CanStart => _fonts.HasFonts;

    /// <summary>Gets the task of the latest check, for tests.</summary>
    internal Task Completion { get; private set; } = Task.CompletedTask;

    // The fonts a subtitle carries itself are drawn by the client; the server-side SUP renderer does not load them.
    private (long Fonts, bool UsesEmbeddedFonts) Inputs => (_fonts.SnapshotVersion, _configuration().SubtitleMode != SubtitleProcessingMode.ConvertToSup);

    /// <summary>Gets the latest report and the progress of a running check.</summary>
    /// <returns>The state.</returns>
    internal MissingFontReportState GetState()
    {
        var inputs = Inputs;
        lock (_gate)
        {
            return _state with { IsStale = _state.Report is not null && _reportInputs != inputs };
        }
    }

    /// <summary>Starts a check in the background unless one is running already.</summary>
    internal void Start()
    {
        lock (_gate)
        {
            if (_state.IsRunning)
            {
                return;
            }

            _state = _state with { IsRunning = true, CheckedVideoCount = 0, TotalVideoCount = 0, HasFailed = false };
            Completion = Task.Run(() => RunAsync(_lifetime.ApplicationStopping), CancellationToken.None);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Taken before the first subtitle, so fonts published during the check make the report stale.
            var inputs = Inputs;
            var report = await CheckAsync(inputs.UsesEmbeddedFonts, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _reportInputs = inputs;
                _state = _state with { IsRunning = false, Report = report };
            }

            _logger.LogInformation(
                "[AssSubsetter] Checked the fonts of {SubtitleCount} external ASS subtitles: {FontCount} fonts are missing or lack characters, in {VideoCount} videos.",
                report.SubtitleCount,
                report.Fonts.Count,
                report.AffectedVideoCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                _state = _state with { IsRunning = false };
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[AssSubsetter] Could not check the subtitles for missing fonts.");
            lock (_gate)
            {
                _state = _state with { IsRunning = false, HasFailed = true };
            }
        }
    }

    private async Task<MissingFontReport> CheckAsync(bool usesEmbeddedFonts, CancellationToken cancellationToken)
    {
        // Only identifiers are listed, so a large library is not held in memory. Other versions of a video are not
        // listed on their own; the resolver returns their subtitles with the video.
        var ids = _libraryManager.GetItemIds(new InternalItemsQuery { MediaTypes = [MediaType.Video], IsFolder = false, IsVirtualItem = false, HasSubtitles = true, Recursive = true });
        var builder = new MissingFontReportBuilder();
        var parser = new AssDocumentParser();
        var subtitleCount = 0;
        var unreadable = 0;
        for (var index = 0; index < ids.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _state = _state with { CheckedVideoCount = index, TotalVideoCount = ids.Count };
            }

            // A video can be removed while the check runs.
            if (_libraryManager.GetItemById(ids[index]) is not Video video)
            {
                continue;
            }

            foreach (var path in ListSubtitles(video, ref unreadable))
            {
                try
                {
                    var missing = await FindMissingFontsAsync(parser, path, usesEmbeddedFonts, cancellationToken).ConfigureAwait(false);
                    subtitleCount++;
                    builder.Add(video, path, missing);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    unreadable++;
                    _logger.LogWarning(exception, "[AssSubsetter] Could not read {SubtitlePath} to check its fonts.", path);
                }
            }
        }

        return builder.Build(_time.GetUtcNow(), subtitleCount, unreadable);
    }

    // One item Jellyfin cannot describe does not end the check of all others.
    private string[] ListSubtitles(Video video, ref int unreadable)
    {
        try
        {
            return [.. _subtitleStreamResolver.GetExternalAssSubtitles(video).Select(subtitle => subtitle.Path).Distinct()];
        }
        catch (Exception exception)
        {
            unreadable++;
            _logger.LogWarning(exception, "[AssSubsetter] Could not list the subtitles of item {ItemId} to check their fonts.", video.Id);
            return [];
        }
    }

    // Parses without the request cache, which playback needs for the subtitles it uses.
    private async Task<IReadOnlyList<MissingFont>> FindMissingFontsAsync(AssDocumentParser parser, string path, bool usesEmbeddedFonts, CancellationToken cancellationToken)
    {
        var text = (await SubtitleTextDecoder.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).Text;
        var missing = _fonts.FindMissingFonts(parser.ExtractUsedCharacters(text, cancellationToken));
        if (!usesEmbeddedFonts || missing.All(font => font.MatchedPath is not null))
        {
            return missing;
        }

        // A conversion leaves the name of a font it does not find alone, so the script's own copy still draws the text.
        var embedded = AssEmbeddedFonts.ReadNames(text);
        return embedded.Count == 0 ? missing : [.. missing.Where(font => font.MatchedPath is not null || !embedded.Contains(font.FontName))];
    }
}
