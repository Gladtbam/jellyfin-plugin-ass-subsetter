using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>
/// Coordinates runtime readers with quarantine and rename writers per physical path.
/// </summary>
public sealed class FontMaintenanceCoordinator
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, PathState> _states = new(FontPathComparison.Comparer);
    private readonly HashSet<string> _unavailablePaths = new(FontPathComparison.Comparer);
    private readonly HashSet<string> _renamedPaths = new(FontPathComparison.Comparer);
    private int _unavailableCount;

    /// <summary>Gets the number of paths with lease state, for tests that check the map does not grow.</summary>
    internal int TrackedPathCount
    {
        get
        {
            lock (_sync)
            {
                return _states.Count;
            }
        }
    }

    /// <summary>Checks the memory-only maintenance fence without inspecting a file or waiting for a writer.</summary>
    /// <param name="path">The selected runtime file path.</param>
    /// <returns>True when maintenance has not invalidated the path.</returns>
    public bool IsPathAvailable(string path)
    {
        if (Volatile.Read(ref _unavailableCount) == 0)
        {
            return true;
        }

        var normalized = Path.GetFullPath(path);
        lock (_sync)
        {
            return !_unavailablePaths.Contains(normalized) && !_renamedPaths.Contains(normalized);
        }
    }

    /// <summary>Fences a path before mutation or reopens it after verified restoration while its exclusive lease is held.</summary>
    /// <param name="path">The exact affected path.</param>
    /// <param name="available">Whether verified bytes are safely selectable again.</param>
    public void SetPathAvailable(string path, bool available)
        => SetPathAvailable(_unavailablePaths, path, available);

    /// <summary>Fences a renamed path separately from quarantine until a complete runtime generation replaces it.</summary>
    /// <param name="path">The path still present in the previous runtime generation.</param>
    /// <param name="available">Whether a verified rollback makes that path selectable again.</param>
    public void SetRenamePathAvailable(string path, bool available)
        => SetPathAvailable(_renamedPaths, path, available);

    /// <summary>Releases rename-only fences after a complete analyzed runtime generation is published.</summary>
    public void ClearRenameFences()
    {
        lock (_sync)
        {
            _renamedPaths.Clear();
            Volatile.Write(ref _unavailableCount, _unavailablePaths.Count);
        }
    }

    /// <summary>Replaces every quarantine fence with the set computed for a newly published runtime generation.</summary>
    /// <param name="paths">The paths the new generation still lists for a font that is no longer at its path.</param>
    public void ReplaceQuarantineFences(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] normalized = [.. paths.Select(Path.GetFullPath)];
        lock (_sync)
        {
            _unavailablePaths.Clear();
            _unavailablePaths.UnionWith(normalized);
            Volatile.Write(ref _unavailableCount, _unavailablePaths.Count + _renamedPaths.Count);
        }
    }

    private void SetPathAvailable(HashSet<string> unavailable, string path, bool available)
    {
        var normalized = Path.GetFullPath(path);
        lock (_sync)
        {
            if (available)
            {
                unavailable.Remove(normalized);
            }
            else
            {
                unavailable.Add(normalized);
            }

            Volatile.Write(ref _unavailableCount, _unavailablePaths.Count + _renamedPaths.Count);
        }
    }

    /// <summary>Checks whether runtime readers or maintenance currently hold a path.</summary>
    /// <param name="path">The exact path to check without waiting.</param>
    /// <returns>True when the file is in use.</returns>
    public bool IsInUse(string path)
    {
        var normalized = Path.GetFullPath(path);
        lock (_sync)
        {
            return _states.TryGetValue(normalized, out var state) && (state.ReaderCount != 0 || state.WriterGate.CurrentCount == 0);
        }
    }

    /// <summary>Checks active descendant file leases before removing an empty ancestor.</summary>
    /// <param name="directory">The physical directory boundary.</param>
    /// <returns>True when any reader or writer references the directory.</returns>
    public bool IsDirectoryInUse(string directory)
    {
        lock (_sync)
        {
            return _states.Any(pair => (pair.Value.ReaderCount != 0 || pair.Value.WriterGate.CurrentCount == 0) && FontPathComparison.IsWithin(pair.Key, directory));
        }
    }

    /// <summary>Acquires a shared read lease for a selected runtime Face.</summary>
    /// <param name="face">The runtime Face whose file must remain stable.</param>
    /// <param name="cancellationToken">A token that cancels while a writer is active.</param>
    /// <returns>A read lease that must be disposed after font bytes are copied.</returns>
    public async Task<FontFileLease> AcquireReadAsync(RuntimeFontFace face, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(face);
        var state = GetState(face.Path);
        try
        {
            await AcquireSharedAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Unreference(state);
            throw;
        }

        return new FontFileLease(face.Path, face.FaceIndex, () =>
        {
            ReleaseRead(state);
            Unreference(state);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Acquires exclusive access after all active readers of every path have completed.</summary>
    /// <param name="paths">The exact physical paths that a maintenance operation will mutate.</param>
    /// <param name="cancellationToken">A token that cancels exclusive acquisition.</param>
    /// <returns>An exclusive lease that reopens the paths to readers when disposed.</returns>
    public Task<IAsyncDisposable> AcquireExclusiveAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
        => AcquireAsync(paths, [], cancellationToken);

    /// <summary>
    ///     Acquires exclusive access to the paths a maintenance operation mutates and shared access to the paths it only
    ///     verifies, so subtitle generation can keep reading a verified file while no other maintenance changes it.
    /// </summary>
    /// <param name="exclusivePaths">The exact physical paths that the operation may move, create or delete.</param>
    /// <param name="sharedPaths">The exact physical paths that the operation reads but never changes. A path in both sets is exclusive.</param>
    /// <param name="cancellationToken">A token that cancels acquisition.</param>
    /// <returns>A lease that releases every path when disposed.</returns>
    public async Task<IAsyncDisposable> AcquireAsync(IEnumerable<string> exclusivePaths, IEnumerable<string> sharedPaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exclusivePaths);
        ArgumentNullException.ThrowIfNull(sharedPaths);
        var requested = new Dictionary<string, bool>(FontPathComparison.Comparer);
        foreach (var path in sharedPaths)
        {
            requested.TryAdd(Path.GetFullPath(path), false);
        }

        foreach (var path in exclusivePaths)
        {
            requested[Path.GetFullPath(path)] = true;
        }

        // Every holder takes its paths in this one order, so holding earlier paths while waiting for a later one cannot deadlock.
        (PathState State, bool Exclusive)[] states = [.. requested.OrderBy(pair => pair.Key, FontPathComparison.Comparer).Select(pair => (GetState(pair.Key), pair.Value))];
        var acquired = new List<(PathState State, bool Exclusive)>(states.Length);
        try
        {
            foreach (var (state, exclusive) in states)
            {
                if (!exclusive)
                {
                    await AcquireSharedAsync(state, cancellationToken).ConfigureAwait(false);
                    acquired.Add((state, false));
                    continue;
                }

                await state.WriterGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired.Add((state, true));
                Task readersDrained;
                lock (_sync)
                {
                    readersDrained = state.ReaderCount == 0 ? Task.CompletedTask : state.ReadersDrained.Task;
                }

                await readersDrained.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new MaintenanceLease(this, states, acquired);
        }
        catch
        {
            Release(states, acquired);
            throw;
        }
    }

    private async Task AcquireSharedAsync(PathState state, CancellationToken cancellationToken)
    {
        await state.WriterGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            state.ReaderCount++;
            state.WriterGate.Release();
        }
    }

    private void Release(IReadOnlyList<(PathState State, bool Exclusive)> referenced, IReadOnlyList<(PathState State, bool Exclusive)> acquired)
    {
        for (var index = acquired.Count - 1; index >= 0; index--)
        {
            var (state, exclusive) = acquired[index];
            if (exclusive)
            {
                state.WriterGate.Release();
            }
            else
            {
                ReleaseRead(state);
            }
        }

        foreach (var (state, _) in referenced)
        {
            Unreference(state);
        }
    }

    // An entry lives only while a lease or a waiting caller references it, so the map does not grow with every path
    // ever read. The reference is taken under the lock, so no caller can wait on an entry that was already removed.
    private PathState GetState(string path)
    {
        var normalized = Path.GetFullPath(path);
        lock (_sync)
        {
            if (!_states.TryGetValue(normalized, out var state))
            {
                state = new PathState(normalized);
                _states.Add(normalized, state);
            }

            state.References++;
            return state;
        }
    }

    private void Unreference(PathState state)
    {
        lock (_sync)
        {
            if (--state.References == 0 && state.ReaderCount == 0)
            {
                _states.Remove(state.Path);
            }
        }
    }

    private void ReleaseRead(PathState state)
    {
        lock (_sync)
        {
            state.ReaderCount--;
            if (state.ReaderCount == 0)
            {
                state.ReadersDrained.TrySetResult();
                state.ReadersDrained = NewSignal();
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class PathState(string path)
    {
        public string Path { get; } = path;

        public SemaphoreSlim WriterGate { get; } = new(1, 1);

        public int ReaderCount { get; set; }

        public int References { get; set; }

        public TaskCompletionSource ReadersDrained { get; set; } = NewSignal();
    }

    private sealed class MaintenanceLease(
        FontMaintenanceCoordinator owner,
        IReadOnlyList<(PathState State, bool Exclusive)> referenced,
        IReadOnlyList<(PathState State, bool Exclusive)> acquired) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(referenced, acquired);
            }

            return ValueTask.CompletedTask;
        }
    }
}
