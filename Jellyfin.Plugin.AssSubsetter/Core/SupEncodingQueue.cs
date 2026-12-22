using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Encodes composed frames on threads of their own while the next ones are rendered. The stream receives exactly
///     what one <see cref="SupWriter"/> would write.
/// </summary>
/// <remarks>
///     Frames only share a bitmap with others in the same windows, so each run of frames whose windows stay the same is
///     encoded by one writer, and runs are encoded side by side. The first unfinished run is written as it is encoded;
///     what later ones give is held until their turn.
/// </remarks>
internal sealed class SupEncodingQueue : IDisposable
{
    // Besides the frames being encoded, one is composed and one waits. More hardly made rendered subtitles any faster,
    // and each composer can hold a whole frame, 33 MB for a 4K video.
    private const int SpareComposers = 2;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The caller owns the stream.")]
    private readonly Stream _stream;
    private readonly int _videoWidth;
    private readonly int _videoHeight;
    private readonly CancellationToken _cancellationToken;
    private readonly CancellationTokenSource _stop;
    private readonly BlockingCollection<SupFrameComposer> _free = [];
    private readonly BlockingCollection<Run> _runs = [];
    private readonly Task _encoding;

    // Guards the stream, and what is held for it by the number of its run.
    private readonly Lock _gate = new();
    private readonly Dictionary<int, byte[]> _held = [];

    // The windows of the open run's frames.
    private readonly PgsWindow[] _windows = new PgsWindow[PgsEncoder.MaxObjects];
    private int _windowCount;

    // The run frames are added to, null while the screen is empty.
    private Run? _open;
    private int _runCount;
    private int _writtenRuns;
    private int _displaySetCount;
    private ExceptionDispatchInfo? _failure;

    /// <summary>Initializes a new instance of the <see cref="SupEncodingQueue"/> class.</summary>
    /// <param name="stream">The output stream. Nothing else may use it until this queue is disposed.</param>
    /// <param name="videoWidth">The full video frame width.</param>
    /// <param name="videoHeight">The full video frame height.</param>
    /// <param name="encoders">The number of threads that encode.</param>
    /// <param name="cancellationToken">Stops the encoding.</param>
    internal SupEncodingQueue(Stream stream, int videoWidth, int videoHeight, int encoders, CancellationToken cancellationToken)
    {
        _stream = stream;
        _videoWidth = videoWidth;
        _videoHeight = videoHeight;
        _cancellationToken = cancellationToken;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        for (var i = 0; i < encoders + SpareComposers; i++)
        {
            _free.Add(new SupFrameComposer(), CancellationToken.None);
        }

        var tasks = new Task[encoders];
        for (var i = 0; i < encoders; i++)
        {
            tasks[i] = Task.Factory.StartNew(Encode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        _encoding = Task.WhenAll(tasks);
    }

    /// <summary>Waits for a composer whose last frame is encoded.</summary>
    /// <returns>A composer to pass to <see cref="Add"/>.</returns>
    /// <exception cref="OperationCanceledException">The encoding was cancelled. If it failed, its own exception is thrown.</exception>
    internal SupFrameComposer Take()
    {
        try
        {
            return _free.Take(_stop.Token);
        }
        catch (OperationCanceledException) when (!_cancellationToken.IsCancellationRequested)
        {
            WaitForEncoders();
            throw;
        }
    }

    /// <summary>Shows the frame a composer holds, or clears the screen when that is empty.</summary>
    /// <param name="timeMs">When it appears, in milliseconds, after every earlier frame's time.</param>
    /// <param name="frame">A composer from <see cref="Take"/>, which the queue takes back.</param>
    internal void Add(long timeMs, SupFrameComposer frame)
    {
        var bitmaps = frame.Bitmaps;
        if (bitmaps.IsEmpty)
        {
            EndRun(timeMs, clear: true);
            _free.Add(frame, CancellationToken.None);
            return;
        }

        if (_open is null || !PgsWindow.Match(bitmaps, _windows.AsSpan(0, _windowCount)))
        {
            EndRun(timeMs, clear: false);
            _windowCount = PgsWindow.Fill(bitmaps, _windows);
            _open = new Run(_runCount++, _displaySetCount);
            _runs.Add(_open, CancellationToken.None);
        }

        _displaySetCount++;
        _open.Frames.Add((timeMs, frame), CancellationToken.None);
    }

    /// <summary>Clears the screen, unless it is empty, and waits until everything is written.</summary>
    /// <param name="timeMs">When the screen is cleared, in milliseconds.</param>
    internal void Complete(long timeMs)
    {
        EndRun(timeMs, clear: true);
        _runs.CompleteAdding();
        WaitForEncoders();
    }

    /// <summary>Stops the encoding and waits for it to let go of the stream.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _encoding.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        _free.Dispose();
        _runs.Dispose();
        _stop.Dispose();
    }

    private void EndRun(long timeMs, bool clear)
    {
        if (_open is null)
        {
            return;
        }

        // Every frame is one display set, and so is clearing the screen.
        _displaySetCount += clear ? 1 : 0;
        _open.EndMs = timeMs;
        _open.Clears = clear;
        _open.Frames.CompleteAdding();
        _open = null;
    }

    // Throws what stopped the first encoder that failed; the others were only told to stop.
    private void WaitForEncoders()
    {
        _encoding.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        _failure?.Throw();
    }

    private void Encode()
    {
        try
        {
            using var output = new MemoryStream();
            var writer = new SupWriter(output, _videoWidth, _videoHeight);
            foreach (var run in _runs.GetConsumingEnumerable(_stop.Token))
            {
                writer.CompositionNumber = unchecked((ushort)run.FirstDisplaySet);
                foreach (var (timeMs, frame) in run.Frames.GetConsumingEnumerable(_stop.Token))
                {
                    writer.Show(timeMs, frame.Bitmaps);
                    _free.Add(frame, CancellationToken.None);
                    Write(run, output, isComplete: false);
                }

                if (run.Clears)
                {
                    writer.Clear(run.EndMs);
                }
                else
                {
                    writer.End(run.EndMs);
                }

                Write(run, output, isComplete: true);
            }
        }
        catch (Exception exception)
        {
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(exception), null);
            _stop.Cancel();
        }
    }

    // Moves what a run gave so far to the stream when all runs before it are written, or else holds it once complete.
    private void Write(Run run, MemoryStream output, bool isComplete)
    {
        lock (_gate)
        {
            if (run.Index == _writtenRuns)
            {
                output.WriteTo(_stream);
                if (isComplete)
                {
                    _writtenRuns++;
                    while (_held.Remove(_writtenRuns, out var held))
                    {
                        _stream.Write(held);
                        _writtenRuns++;
                    }
                }
            }
            else if (isComplete)
            {
                _held.Add(run.Index, output.ToArray());
            }
            else
            {
                return;
            }
        }

        output.SetLength(0);
    }

    /// <summary>Consecutive frames in the same windows.</summary>
    /// <param name="index">The number of runs before it.</param>
    /// <param name="firstDisplaySet">The number of display sets before it.</param>
    private sealed class Run(int index, int firstDisplaySet)
    {
        internal int Index { get; } = index;

        internal int FirstDisplaySet { get; } = firstDisplaySet;

        /// <summary>
        ///     Gets the frames. The collection is never disposed: neither side knows when the other has let go of it, and
        ///     it holds nothing but memory.
        /// </summary>
        internal BlockingCollection<(long TimeMs, SupFrameComposer Frame)> Frames { get; } = [];

        /// <summary>Gets or sets when the last frame disappears; set before <see cref="Frames"/> is completed.</summary>
        internal long EndMs { get; set; }

        /// <summary>Gets or sets a value indicating whether the screen is empty afterwards.</summary>
        internal bool Clears { get; set; }
    }
}
