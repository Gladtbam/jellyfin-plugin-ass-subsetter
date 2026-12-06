using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Stores recovery manifests under a fixed plugin-internal quarantine root with an append-only journal of item states.</summary>
/// <remarks>
///     A batch's manifest is written once, when the batch is created; a later save appends only the items whose state
///     changed, so a batch's files grow with its transitions instead of with its size times its transitions. Manifests that
///     earlier versions rewrote on every save load unchanged. The journal names the SHA-256 of the manifest it extends, so a
///     manifest rewritten without it, as an earlier version would after a downgrade, makes it stale instead of letting it
///     undo newer states; the next save starts it again. Saves must not run concurrently; the maintenance executor runs one
///     operation at a time. Loads may run at any time.
/// </remarks>
public sealed class FileQuarantineManifestStore : IQuarantineManifestStore
{
    private const string ManifestFileName = "manifest.json";
    private const string JournalFileName = "journal.jsonl";
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions _lineOptions = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly string _manifestRoot;
    private readonly string _quarantineRoot;
    private readonly Lock _cacheSync = new();
    private Dictionary<string, Cached> _cache = new(StringComparer.Ordinal);
    private Stored? _written;

    /// <summary>Initializes a new instance of the <see cref="FileQuarantineManifestStore"/> class.</summary>
    /// <param name="root">The fixed plugin-internal quarantine root.</param>
    public FileQuarantineManifestStore(string root)
        : this(root, root)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="FileQuarantineManifestStore"/> class with separate storage roots.</summary>
    /// <param name="manifestRoot">The fixed plugin-internal recovery-manifest root.</param>
    /// <param name="quarantineRoot">The fixed plugin-internal quarantined-file root.</param>
    public FileQuarantineManifestStore(string manifestRoot, string quarantineRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantineRoot);
        _manifestRoot = Path.GetFullPath(manifestRoot);
        _quarantineRoot = Path.GetFullPath(quarantineRoot);
    }

    /// <summary>Durably records the complete manifest at its generated batch path, writing only the item states that changed.</summary>
    /// <param name="manifest">The complete manifest. Once a batch is stored, only item states may change.</param>
    /// <param name="cancellationToken">A token that cancels before anything is written.</param>
    /// <returns>A task representing durable persistence.</returns>
    public async Task SaveAsync(QuarantineManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var directory = ManifestBatchDirectory(manifest.BatchId);
        var manifestPath = Path.Combine(directory, ManifestFileName);
        var journalPath = Path.Combine(directory, JournalFileName);
        lock (_cacheSync)
        {
            // Loads read the map without the lock, so it is replaced rather than changed.
            if (_cache.ContainsKey(manifestPath))
            {
                var cache = new Dictionary<string, Cached>(_cache, StringComparer.Ordinal);
                cache.Remove(manifestPath);
                _cache = cache;
            }
        }

        var written = _written;
        if (written is null
            || written.Manifest.BatchId != manifest.BatchId
            || FileLength(manifestPath) != written.ManifestLength
            || FileLength(journalPath) != written.JournalLength)
        {
            // Another store instance, an earlier version or an interrupted append changed the files after this store last wrote them.
            written = await LoadBatchAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        }

        if (written is null)
        {
            ValidateGeneratedItemPaths(manifest, QuarantineBatchDirectory(manifest.BatchId));
            Directory.CreateDirectory(directory);
            _written = null;
            _written = await WriteNewAsync(manifestPath, journalPath, manifest, cancellationToken).ConfigureAwait(false);
            return;
        }

        var changes = Changes(written.Manifest, manifest);
        if (changes.Count == 0)
        {
            // Nothing durable changed; keeping the caller's copy lets the next save skip the items it shares.
            _written = written with { Manifest = manifest };
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _written = null;
        var length = await AppendAsync(journalPath, written, changes).ConfigureAwait(false);
        _written = written with { Manifest = manifest, JournalLength = length };
    }

    /// <summary>Loads and validates every manifest stored at a generated batch path, with its journaled item states applied.</summary>
    /// <param name="cancellationToken">A token that cancels enumeration.</param>
    /// <returns>The valid manifests ordered by batch identifier.</returns>
    /// <exception cref="InvalidDataException">A stored manifest or journal is damaged or unsupported.</exception>
    public Task<IReadOnlyList<QuarantineManifest>> LoadAllAsync(CancellationToken cancellationToken)
        => LoadCoreAsync(null, cancellationToken);

    /// <summary>Loads every manifest that can be read and validated, reporting each damaged or unsupported one instead of failing.</summary>
    /// <param name="onUnreadable">Receives the manifest path and the error of each batch that was left out.</param>
    /// <param name="cancellationToken">A token that cancels enumeration.</param>
    /// <returns>The readable manifests ordered by batch identifier.</returns>
    public Task<IReadOnlyList<QuarantineManifest>> LoadReadableAsync(Action<string, Exception> onUnreadable, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onUnreadable);
        return LoadCoreAsync(onUnreadable, cancellationToken);
    }

    // A batch is parsed again only when its manifest or journal changed since the last load, so the many loads that each
    // maintenance step makes cost one directory listing and two file lookups per batch.
    private async Task<IReadOnlyList<QuarantineManifest>> LoadCoreAsync(Action<string, Exception>? onUnreadable, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_manifestRoot))
        {
            return [];
        }

        Dictionary<string, Cached> previous;
        lock (_cacheSync)
        {
            previous = _cache;
        }

        var current = new Dictionary<string, Cached>(StringComparer.Ordinal);
        var manifests = new List<QuarantineManifest>();
        // Only a generated batch directory directly under the root can hold a valid manifest.
        foreach (var directory in Directory.EnumerateDirectories(_manifestRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, ManifestFileName);
            var manifestStamp = FileStamp.Read(path);
            if (!manifestStamp.Exists)
            {
                continue;
            }

            var journalStamp = FileStamp.Read(Path.Combine(directory, JournalFileName));
            if (previous.TryGetValue(path, out var cached) && cached.Manifest == manifestStamp && cached.Journal == journalStamp)
            {
                current.Add(path, cached);
                manifests.Add(cached.Stored.Manifest);
                continue;
            }

            Stored? stored;
            try
            {
                stored = await LoadBatchAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (onUnreadable is not null && exception is not OperationCanceledException)
            {
                onUnreadable(path, exception);
                continue;
            }

            if (stored is not null)
            {
                current.Add(path, new Cached(manifestStamp, journalStamp, stored));
                manifests.Add(stored.Manifest);
            }
        }

        lock (_cacheSync)
        {
            // A save that ran during this load removed its entry from the previous map; dropping the whole map keeps it removed.
            if (ReferenceEquals(_cache, previous))
            {
                _cache = current;
            }
        }

        return [.. manifests.OrderBy(manifest => manifest.BatchId)];
    }

    private async Task<Stored?> LoadBatchAsync(string manifestPath, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            // Sharing deletion lets a save replace a manifest that a load is reading.
            bytes = await ReadAsync(manifestPath, FileShare.Read | FileShare.Delete, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        var manifest = JsonSerializer.Deserialize<QuarantineManifest>(bytes, _jsonOptions);
        if (manifest is null
            || !string.Equals(Path.GetFullPath(manifestPath), Path.Combine(ManifestBatchDirectory(manifest.BatchId), ManifestFileName), FontPathComparison.Comparison))
        {
            return null;
        }

        ValidateGeneratedItemPaths(manifest, QuarantineBatchDirectory(manifest.BatchId));
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        var journalPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, JournalFileName);
        var (states, journalLength) = await ReadJournalAsync(journalPath, sha256, manifest, cancellationToken).ConfigureAwait(false);
        if (states.Count > 0)
        {
            QuarantineManifestItem[] items = [.. manifest.Items];
            foreach (var state in states)
            {
                items[state.Index] = items[state.Index] with
                {
                    Status = state.Status,
                    QuarantinedUtc = state.QuarantinedUtc,
                    ExpiresUtc = state.ExpiresUtc,
                    RestoredUtc = state.RestoredUtc,
                    RestoredPath = state.RestoredPath,
                    Error = state.Error
                };
            }

            manifest = manifest with { Items = items };
        }

        return new(manifest, bytes.Length, sha256, journalLength);
    }

    private static async Task<(List<ItemState> States, long Length)> ReadJournalAsync(
        string path,
        string manifestSha256,
        QuarantineManifest manifest,
        CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            // Loads may run while a save appends, so the file stays open for writing and the unfinished line is skipped.
            bytes = await ReadAsync(path, FileShare.ReadWrite | FileShare.Delete, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return ([], 0);
        }

        var states = new List<ItemState>();
        var complete = 0;
        while (true)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', complete);
            if (end < 0)
            {
                break;
            }

            JournalLine? line;
            try
            {
                line = JsonSerializer.Deserialize<JournalLine>(bytes.AsSpan(complete, end - complete), _lineOptions);
            }
            catch (JsonException) when (Array.IndexOf(bytes, (byte)'\n', end + 1) < 0)
            {
                // Only the last line can be an append a crash cut short, and the save that wrote it never returned.
                break;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("A quarantine journal line is unreadable.", exception);
            }

            if (complete == 0)
            {
                if (line?.ManifestSha256 is null || line.Items is not null)
                {
                    throw new InvalidDataException("A quarantine journal does not name the manifest it extends.");
                }

                if (!string.Equals(line.ManifestSha256, manifestSha256, StringComparison.OrdinalIgnoreCase))
                {
                    // The manifest was rewritten after this journal began, so the manifest already holds the latest states.
                    return ([], 0);
                }
            }
            else
            {
                if (line?.Items is null || line.ManifestSha256 is not null)
                {
                    throw new InvalidDataException("A quarantine journal entry is incomplete.");
                }

                foreach (var state in line.Items)
                {
                    if (state.Index < 0
                        || state.Index >= manifest.Items.Count
                        || manifest.Items[state.Index].FileId != state.FileId
                        || !Enum.IsDefined(state.Status))
                    {
                        throw new InvalidDataException("A quarantine journal entry does not match its manifest.");
                    }
                }

                states.AddRange(line.Items);
            }

            complete = end + 1;
        }

        return (states, complete);
    }

    private static async Task<Stored> WriteNewAsync(string manifestPath, string journalPath, QuarantineManifest manifest, CancellationToken cancellationToken)
    {
        // A journal left without its manifest belongs to no stored batch.
        File.Delete(journalPath);
        var temporaryPath = Path.ChangeExtension(manifestPath, ".tmp");
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, _jsonOptions);
        try
        {
            var stream = new FileStream(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(json, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                RandomAccess.FlushToDisk(stream.SafeFileHandle);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }

        return new(manifest, json.Length, Convert.ToHexString(SHA256.HashData(json)), 0);
    }

    private static async Task<long> AppendAsync(string path, Stored written, List<ItemState> changes)
    {
        var entry = Line(new JournalLine { Items = changes });
        var append = written.JournalLength == 0 ? [.. Line(new JournalLine { ManifestSha256 = written.ManifestSha256 }), .. entry] : entry;
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            // Drops an unfinished line that an interrupted append left, or a journal that a rewritten manifest made stale.
            stream.SetLength(written.JournalLength);
            stream.Position = written.JournalLength;
            await stream.WriteAsync(append, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            RandomAccess.FlushToDisk(stream.SafeFileHandle);
        }

        return written.JournalLength + append.Length;
    }

    private static byte[] Line(JournalLine line) => [.. JsonSerializer.SerializeToUtf8Bytes(line, _lineOptions), (byte)'\n'];

    private static async Task<byte[]> ReadAsync(string path, FileShare share, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
    }

    private static long FileLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    // Returns the item states that changed, after checking that nothing else did. Items shared with the earlier copy are
    // skipped, so a save costs in proportion to its changes.
    private static List<ItemState> Changes(QuarantineManifest previous, QuarantineManifest current)
    {
        if (previous with { Items = current.Items } != current || previous.Items.Count != current.Items.Count)
        {
            throw new InvalidOperationException("A stored quarantine manifest can change only its item states.");
        }

        var changes = new List<ItemState>();
        for (var index = 0; index < current.Items.Count; index++)
        {
            var before = previous.Items[index];
            var after = current.Items[index];
            if (ReferenceEquals(before, after))
            {
                continue;
            }

            if (!SameEvidence(before, after))
            {
                throw new InvalidOperationException("A stored quarantine manifest can change only its item states.");
            }

            var state = State(index, after);
            if (state != State(index, before))
            {
                changes.Add(state);
            }
        }

        return changes;
    }

    private static bool SameEvidence(QuarantineManifestItem before, QuarantineManifestItem after)
    {
        // Record equality compares the remaining fields, including any added later; memory and lists compare by content.
        var scalars = before with
        {
            Sha256 = after.Sha256,
            Replacements = after.Replacements,
            FaceReplacementProofs = after.FaceReplacementProofs,
            Status = after.Status,
            QuarantinedUtc = after.QuarantinedUtc,
            ExpiresUtc = after.ExpiresUtc,
            RestoredUtc = after.RestoredUtc,
            RestoredPath = after.RestoredPath,
            Error = after.Error
        };
        return scalars == after
            && before.Sha256.Span.SequenceEqual(after.Sha256.Span)
            && SameReplacements(before.Replacements, after.Replacements)
            && (ReferenceEquals(before.FaceReplacementProofs, after.FaceReplacementProofs)
                || before.FaceReplacementProofs.SequenceEqual(after.FaceReplacementProofs));
    }

    private static bool SameReplacements(IReadOnlyList<QuarantineReplacementEvidence> before, IReadOnlyList<QuarantineReplacementEvidence> after)
        => ReferenceEquals(before, after)
            || (before.Count == after.Count
                && before.Zip(after).All(pair => pair.First with { Sha256 = pair.Second.Sha256 } == pair.Second
                    && pair.First.Sha256.Span.SequenceEqual(pair.Second.Sha256.Span)));

    private static ItemState State(int index, QuarantineManifestItem item)
        => new(index, item.FileId, item.Status, item.QuarantinedUtc, item.ExpiresUtc, item.RestoredUtc, item.Error) { RestoredPath = item.RestoredPath };

    private static void ValidateGeneratedItemPaths(QuarantineManifest manifest, string batchDirectory)
    {
        manifest.ValidateCurrentFormat();

        var itemRoot = Path.Combine(batchDirectory, "items");
        foreach (var item in manifest.Items)
        {
            var stem = item.FileId.ToString("D20", CultureInfo.InvariantCulture);
            if (!string.Equals(Path.GetFullPath(item.StagingPath), Path.Combine(itemRoot, stem + ".stage"), FontPathComparison.Comparison)
                || !string.Equals(Path.GetFullPath(item.QuarantinePath), Path.Combine(itemRoot, stem + ".font"), FontPathComparison.Comparison))
            {
                throw new InvalidDataException("A manifest contains a non-generated staging or quarantine path.");
            }
        }
    }

    private string ManifestBatchDirectory(long batchId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchId);
        return Path.Combine(_manifestRoot, batchId.ToString("D20", CultureInfo.InvariantCulture));
    }

    private string QuarantineBatchDirectory(long batchId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchId);
        return Path.Combine(_quarantineRoot, batchId.ToString("D20", CultureInfo.InvariantCulture));
    }

    /// <summary>The length and last write time that identify one version of a file, or a missing file.</summary>
    private readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteUtc)
    {
        public static FileStamp Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new(true, info.Length, info.LastWriteTimeUtc) : default;
        }
    }

    /// <summary>A batch as stored: its latest manifest, and the stored file lengths and manifest digest that identify it.</summary>
    private sealed record Stored(QuarantineManifest Manifest, long ManifestLength, string ManifestSha256, long JournalLength);

    /// <summary>One item's durable state at its manifest position.</summary>
    private sealed record ItemState(
        int Index,
        long FileId,
        QuarantineItemStatus Status,
        DateTimeOffset? QuarantinedUtc,
        DateTimeOffset? ExpiresUtc,
        DateTimeOffset? RestoredUtc,
        string? Error)
    {
        /// <summary>Gets the restore destination when it is not the source path. Journals written before it existed omit it.</summary>
        public string? RestoredPath { get; init; }
    }

    /// <summary>A loaded batch and the file stamps it was loaded from.</summary>
    private sealed record Cached(FileStamp Manifest, FileStamp Journal, Stored Stored);

    /// <summary>A journal line: the first names the manifest the journal extends, and each later one holds the states one save changed.</summary>
    private sealed record JournalLine
    {
        public string? ManifestSha256 { get; init; }

        public IReadOnlyList<ItemState>? Items { get; init; }
    }
}
