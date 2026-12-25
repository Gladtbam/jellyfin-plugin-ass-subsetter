using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>
///     Records in a small file which analysis request is running and which stage it reached, so the next start can tell an
///     analysis that a Jellyfin shutdown interrupted from one that ended because the process died.
/// </summary>
/// <remarks>
///     A native crash while fonts are verified ends the whole process. Startup closes the request it left running and queues
///     an analysis to catch up, which would crash again on every start. The journal counts the analyses in a row that ended
///     with the process dying; an analysis that runs to its end inside the process, successfully or not, resets the count.
///     Writes are best effort: a journal that cannot be written only loses this protection and never fails the analysis.
/// </remarks>
public sealed class FontAnalysisRunJournal
{
    /// <summary>The number of analyses in a row that may end with Jellyfin dying before startup stops queueing another one.</summary>
    public const int AbnormalExitLimit = 2;

    /// <summary>The journal's file name beneath the plugin data directory.</summary>
    internal const string FileName = "analysis-run.json";

    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _sync = new();
    private bool _stopping;

    /// <summary>Initializes a new instance of the <see cref="FontAnalysisRunJournal"/> class beneath the plugin data directory.</summary>
    /// <param name="paths">The plugin's fixed storage paths.</param>
    /// <param name="logger">Records journal files that cannot be read or written.</param>
    public FontAnalysisRunJournal(FontStoragePaths paths, ILogger<FontAnalysisRunJournal> logger)
        : this(Path.Join((paths ?? throw new ArgumentNullException(nameof(paths))).RootPath, FileName), logger, TimeProvider.System)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FontAnalysisRunJournal"/> class at an explicit path.</summary>
    /// <param name="path">The journal file.</param>
    /// <param name="logger">Records journal files that cannot be read or written.</param>
    /// <param name="timeProvider">The clock for run start times.</param>
    internal FontAnalysisRunJournal(string path, ILogger? logger = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Records that an analysis request started running in this process.</summary>
    /// <param name="request">The claimed analysis or derived-data rebuild request.</param>
    public void Begin(OperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_sync)
        {
            var state = Read();
            Write(state with { Running = new RunningAnalysis(request.Id, request.Kind, "claimed", _timeProvider.GetUtcNow(), _stopping) });
        }
    }

    /// <summary>Records the stage that a running analysis entered.</summary>
    /// <param name="requestId">The running analysis request.</param>
    /// <param name="stage">The stage name, as the analysis log writes it.</param>
    public void SetStage(long requestId, string stage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        lock (_sync)
        {
            var state = Read();
            if (state.Running is { } running && running.RequestId == requestId && !string.Equals(running.Stage, stage, StringComparison.Ordinal))
            {
                Write(state with { Running = running with { Stage = stage } });
            }
        }
    }

    /// <summary>Records that a running analysis returned inside this process.</summary>
    /// <param name="requestId">The analysis request.</param>
    /// <param name="finished">
    ///     <see langword="true"/> when the analysis ran to its end, successfully or with an error, which shows it does not take
    ///     the process down and resets the count; <see langword="false"/> when it was cancelled before it could show that.
    /// </param>
    public void End(long requestId, bool finished)
    {
        lock (_sync)
        {
            var state = Read();
            if (state.Running?.RequestId == requestId)
            {
                Write(state with { Running = null, AbnormalExits = finished ? 0 : state.AbnormalExits });
            }
            else if (finished && state.AbnormalExits > 0)
            {
                // Another process instance already took over the run, but this analysis still showed it can finish.
                Write(state with { AbnormalExits = 0 });
            }
        }
    }

    /// <summary>Records that Jellyfin began a clean shutdown, so a run it cuts short does not count as a crash.</summary>
    public void MarkStopping()
    {
        lock (_sync)
        {
            _stopping = true;
            var state = Read();
            if (state.Running is { Stopping: false } running)
            {
                Write(state with { Running = running with { Stopping = true } });
            }
        }
    }

    /// <summary>
    ///     Takes over the analysis that the previous process left running, if any, and counts it when that process died
    ///     without shutting down. Call once at startup, before any analysis can start.
    /// </summary>
    /// <returns>The interrupted analysis, or <see langword="null"/> when none was running.</returns>
    public FontAnalysisInterruption? Recover()
    {
        lock (_sync)
        {
            var state = Read();
            if (state.Running is not { } running)
            {
                return null;
            }

            var abnormal = !running.Stopping;
            var exits = abnormal ? state.AbnormalExits + 1 : state.AbnormalExits;
            Write(state with { Running = null, AbnormalExits = exits });
            return new FontAnalysisInterruption(running.RequestId, running.Kind, running.Stage, running.StartedUtc, abnormal, exits);
        }
    }

    private JournalState Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return JournalState.Empty;
            }

            var state = JsonSerializer.Deserialize<JournalState>(File.ReadAllBytes(_path), _jsonOptions);
            if (state is null || state.Version != CurrentVersion || state.AbnormalExits < 0)
            {
                throw new JsonException("The font analysis run journal has an unsupported shape.");
            }

            return state;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _logger.LogWarning(exception, "[AssSubsetter] Could not read the font analysis run journal; it starts over. Path: {Path}.", _path);
            return JournalState.Empty;
        }
    }

    private void Write(JournalState state)
    {
        var temporaryPath = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state, _jsonOptions);
                stream.Flush();
                RandomAccess.FlushToDisk(stream.SafeFileHandle);
            }

            File.Move(temporaryPath, _path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "[AssSubsetter] Could not write the font analysis run journal. Path: {Path}.", _path);
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The next write replaces the temporary file.
            }
        }
    }

    /// <summary>The journal file's content.</summary>
    /// <param name="Version">The file format version.</param>
    /// <param name="Running">The analysis this process or the previous one was running.</param>
    /// <param name="AbnormalExits">The analyses in a row that ended with the process dying.</param>
    internal sealed record JournalState(int Version, RunningAnalysis? Running, int AbnormalExits)
    {
        /// <summary>Gets the state before any analysis ran.</summary>
        public static JournalState Empty { get; } = new(CurrentVersion, null, 0);
    }

    /// <summary>An analysis that has not returned yet.</summary>
    /// <param name="RequestId">The analysis request.</param>
    /// <param name="Kind">The request kind.</param>
    /// <param name="Stage">The last stage it entered.</param>
    /// <param name="StartedUtc">When it started.</param>
    /// <param name="Stopping">Whether Jellyfin had begun a clean shutdown.</param>
    internal sealed record RunningAnalysis(long RequestId, FontOperationKind Kind, string Stage, DateTimeOffset StartedUtc, bool Stopping);
}
