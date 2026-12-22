using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Runs a <see cref="SupWriter"/> on a thread of its own, so that the next frames are rendered and composed while
///     earlier ones are encoded. Frames are written in the order they are added.
/// </summary>
internal sealed class SupEncodingQueue : IDisposable
{
    // Each composer can hold a whole frame, 33 MB for a 4K video. More than three hardly made rendered subtitles any
    // faster.
    private const int Composers = 3;

    private readonly CancellationToken _cancellationToken;
    private readonly CancellationTokenSource _stop;
    private readonly BlockingCollection<SupFrameComposer> _free = [];
    private readonly BlockingCollection<(long TimeMs, SupFrameComposer Frame)> _composed = [];
    private readonly Task _encoding;

    /// <summary>Initializes a new instance of the <see cref="SupEncodingQueue"/> class.</summary>
    /// <param name="writer">The writer. Nothing else may use it, or its stream, until this queue is disposed.</param>
    /// <param name="cancellationToken">Stops the encoding.</param>
    internal SupEncodingQueue(SupWriter writer, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        for (var i = 0; i < Composers; i++)
        {
            _free.Add(new SupFrameComposer(), CancellationToken.None);
        }

        _encoding = Task.Factory.StartNew(
            () => Encode(writer),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>Waits for a composer whose last frame is written.</summary>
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
            _encoding.GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>Shows the frame a composer holds, or clears the screen when that is empty.</summary>
    /// <param name="timeMs">When it appears, in milliseconds, after every earlier frame's time.</param>
    /// <param name="frame">A composer from <see cref="Take"/>, which the queue takes back.</param>
    internal void Add(long timeMs, SupFrameComposer frame) => _composed.Add((timeMs, frame), CancellationToken.None);

    /// <summary>Waits until every frame is written. The writer may be used again afterwards.</summary>
    internal void Complete()
    {
        _composed.CompleteAdding();
        _encoding.GetAwaiter().GetResult();
    }

    /// <summary>Stops the encoding and waits for it to let go of the writer.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _encoding.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        _free.Dispose();
        _composed.Dispose();
        _stop.Dispose();
    }

    private void Encode(SupWriter writer)
    {
        try
        {
            foreach (var (timeMs, frame) in _composed.GetConsumingEnumerable(_stop.Token))
            {
                if (frame.Bitmaps.IsEmpty)
                {
                    writer.Clear(timeMs);
                }
                else
                {
                    writer.Show(timeMs, frame.Bitmaps);
                }

                _free.Add(frame, CancellationToken.None);
            }
        }
        catch
        {
            _stop.Cancel();
            throw;
        }
    }
}
