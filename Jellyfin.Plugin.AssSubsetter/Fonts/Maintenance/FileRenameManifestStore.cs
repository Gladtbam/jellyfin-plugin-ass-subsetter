using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.Naming;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Stores immutable rename intents and an append-only journal of their durable transitions.</summary>
/// <remarks>
///     A save appends only what changed since the previous save, so a batch's journal grows with its transitions instead of
///     with its size times its transitions. Batches that earlier versions stored as full state snapshots still load, and
///     <see cref="CompactLegacySnapshotsAsync"/> folds those snapshots into one journal entry. Saves and compaction must not
///     run concurrently; the filename normalizer serializes them. Loads may run at any time.
/// </remarks>
public sealed class FileRenameManifestStore
{
    private const string IntentFileName = "intent.json";
    private const string JournalFileName = "journal.jsonl";
    private const string LegacySnapshotPattern = "state-*.json";
    private readonly string _root;
    private Written? _written;

    /// <summary>Initializes a new instance of the <see cref="FileRenameManifestStore"/> class.</summary>
    /// <param name="root">The fixed internal rename-manifest directory.</param>
    public FileRenameManifestStore(string root) => _root = Path.GetFullPath(root);

    /// <summary>Durably records a state without overwriting the immutable intent or any earlier transition.</summary>
    /// <param name="manifest">The immutable request and latest batch state.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>A task representing durable publication.</returns>
    public async Task SaveAsync(RenameManifest manifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var directory = BatchDirectory(manifest.Batch.Id);
        var journalPath = Path.Combine(directory, JournalFileName);
        var written = _written?.BatchId == manifest.Batch.Id ? _written : null;
        if (written is null || !File.Exists(Path.Combine(directory, IntentFileName)) || JournalLength(journalPath) != written.JournalLength)
        {
            // Another store instance or an interrupted append changed the files after this store last wrote them.
            var stored = await LoadBatchAsync(directory, cancellationToken).ConfigureAwait(false);
            written = stored is null ? null : new(manifest.Batch.Id, stored.Latest, stored.Journal.Length);
        }

        if (written is null)
        {
            Validate(manifest);
            Directory.CreateDirectory(directory);
            await WriteNewAsync(Path.Combine(directory, IntentFileName), manifest, cancellationToken).ConfigureAwait(false);
            _written = new(manifest.Batch.Id, manifest, 0);
            return;
        }

        var entry = Transition(written.Manifest, manifest, checkpoint: false);
        if (entry is null)
        {
            // Nothing durable changed; keeping the caller's copy lets the next save skip the items it shares.
            _written = written with { Manifest = manifest };
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _written = null;
        var length = await AppendAsync(journalPath, written.JournalLength, entry).ConfigureAwait(false);
        _written = new(manifest.Batch.Id, manifest, length);
    }

    /// <summary>Loads the latest validated state of every durable rename intent.</summary>
    /// <param name="cancellationToken">Cancels file reads.</param>
    /// <returns>Validated batch manifests in original execution order.</returns>
    public async Task<IReadOnlyList<RenameManifest>> LoadAllAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        var manifests = new List<RenameManifest>();
        foreach (var directory in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal))
        {
            var stored = await LoadBatchAsync(directory, cancellationToken).ConfigureAwait(false);
            if (stored is not null)
            {
                manifests.Add(stored.Latest.WithSummary());
            }
        }

        return manifests;
    }

    /// <summary>Folds the full state snapshots that earlier versions wrote into each batch's journal, then deletes them.</summary>
    /// <param name="cancellationToken">Cancels between batches.</param>
    /// <returns>A task representing compaction. A batch whose files cannot be rewritten keeps its snapshots, which still load.</returns>
    public async Task CompactLegacySnapshotsAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshots = Directory.GetFiles(directory, LegacySnapshotPattern);
            if (snapshots.Length == 0)
            {
                continue;
            }

            try
            {
                await CompactAsync(directory, snapshots, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The snapshots still load, and the next reconcile tries again.
            }
        }
    }

    private async Task CompactAsync(string directory, string[] snapshots, CancellationToken cancellationToken)
    {
        var stored = await LoadBatchAsync(directory, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return;
        }

        if (!stored.SnapshotsSuperseded)
        {
            // The checkpoint stands in for every snapshot, so entries appended after the snapshots still apply on top of it.
            var checkpoint = Transition(stored.Intent, stored.Snapshot, checkpoint: true) ?? Entry(stored.Snapshot, true, [], []);
            var journalPath = Path.Combine(directory, JournalFileName);
            var temporaryPath = journalPath + ".tmp";
            try
            {
                var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(Line(checkpoint), cancellationToken).ConfigureAwait(false);
                    await stream.WriteAsync(stored.Journal, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    RandomAccess.FlushToDisk(stream.SafeFileHandle);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryPath, journalPath, true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }

            _written = null;
        }

        // A checkpoint at the start of the journal makes loads skip the snapshots, so a crash part way through deleting
        // them leaves nothing that changes the loaded state.
        foreach (var snapshot in snapshots)
        {
            File.Delete(snapshot);
        }

        foreach (var temporary in Directory.GetFiles(directory, LegacySnapshotPattern + ".tmp"))
        {
            File.Delete(temporary);
        }
    }

    private async Task<StoredBatch?> LoadBatchAsync(string directory, CancellationToken cancellationToken)
    {
        var intentPath = Path.Combine(directory, IntentFileName);
        if (!File.Exists(intentPath))
        {
            return null;
        }

        var intent = Read(await File.ReadAllBytesAsync(intentPath, cancellationToken).ConfigureAwait(false));
        Validate(intent);
        if (!string.Equals(directory, BatchDirectory(intent.Batch.Id), StringComparison.Ordinal))
        {
            throw new InvalidDataException("A rename manifest is outside its generated batch directory.");
        }

        var (entries, journal) = await ReadJournalAsync(Path.Combine(directory, JournalFileName), cancellationToken).ConfigureAwait(false);
        var superseded = entries.Count > 0 && entries[0].Checkpoint;
        var snapshot = intent;
        if (!superseded)
        {
            foreach (var statePath in Directory.EnumerateFiles(directory, LegacySnapshotPattern).Order(StringComparer.Ordinal))
            {
                var next = Read(await File.ReadAllBytesAsync(statePath, cancellationToken).ConfigureAwait(false));
                ValidateIdentity(intent, next);
                ValidateSnapshotProgress(snapshot, next);
                snapshot = next;
            }
        }

        var latest = snapshot;
        foreach (var entry in entries)
        {
            latest = Apply(latest, entry);
        }

        return new(intent, snapshot, latest, journal, superseded);
    }

    private static async Task<(List<JournalEntry> Entries, ReadOnlyMemory<byte> Journal)> ReadJournalAsync(string path, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            // Loads may run while a save appends, so the file stays open for writing and the unfinished line is skipped.
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                bytes = buffer.ToArray();
            }
        }
        catch (FileNotFoundException)
        {
            return ([], ReadOnlyMemory<byte>.Empty);
        }

        var entries = new List<JournalEntry>();
        var complete = 0;
        while (true)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', complete);
            if (end < 0)
            {
                break;
            }

            JournalEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<JournalEntry>(bytes.AsSpan(complete, end - complete));
            }
            catch (JsonException) when (Array.IndexOf(bytes, (byte)'\n', end + 1) < 0)
            {
                // Only the last line can be an append a crash cut short, and the save that wrote it never returned.
                break;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("A rename journal entry is unreadable.", exception);
            }

            if (entry?.Items is null || entry.Directories is null)
            {
                throw new InvalidDataException("A rename journal entry is incomplete.");
            }

            entries.Add(entry);
            complete = end + 1;
        }

        return (entries, bytes.AsMemory(0, complete));
    }

    private static async Task<long> AppendAsync(string path, long length, JournalEntry entry)
    {
        var line = Line(entry);
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            // Drops an unfinished line that an interrupted append left after the last complete entry.
            stream.SetLength(length);
            stream.Position = length;
            await stream.WriteAsync(line, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            RandomAccess.FlushToDisk(stream.SafeFileHandle);
        }

        return length + line.Length;
    }

    private static byte[] Line(JournalEntry entry) => [.. JsonSerializer.SerializeToUtf8Bytes(entry), (byte)'\n'];

    private static long JournalLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    private static RenameManifest Read(byte[] json)
        => JsonSerializer.Deserialize<RenameManifest>(json) ?? throw new InvalidDataException("A rename manifest is empty.");

    private static async Task WriteNewAsync(string path, RenameManifest manifest, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await using (stream.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            RandomAccess.FlushToDisk(stream.SafeFileHandle);
        }

        cancellationToken.ThrowIfCancellationRequested();
        File.Move(temporary, path, false);
    }

    // Validates a state against the one before it as a full check of both would, and returns what changed. Unchanged items
    // and directory lists are shared with the state before, so the check costs in proportion to the change.
    private static JournalEntry? Transition(RenameManifest previous, RenameManifest current, bool checkpoint)
    {
        var before = previous.Batch;
        var after = current.Batch;
        if (previous.Request != current.Request
            || before.Id != after.Id || before.Kind != after.Kind || before.OperationRequestId != after.OperationRequestId
            || before.RenameItems.Count != after.RenameItems.Count
            || previous.Rules != current.Rules || previous.RuleFingerprint != current.RuleFingerprint)
        {
            throw new InvalidDataException("A rename snapshot changed its immutable authorization.");
        }

        List<ItemChange>? items = null;
        for (var index = 0; index < after.RenameItems.Count; index++)
        {
            var old = before.RenameItems[index];
            var item = after.RenameItems[index];
            if (ReferenceEquals(old, item))
            {
                continue;
            }

            if (JsonSerializer.Serialize(old with { Status = item.Status, Error = item.Error }) != JsonSerializer.Serialize(item))
            {
                throw new InvalidDataException("A rename snapshot changed its immutable file evidence.");
            }

            if (old.Status != item.Status || old.Error != item.Error)
            {
                (items ??= []).Add(new(index, item.Status, item.Error));
            }
        }

        var directories = DirectoryChanges(previous, current, checkpoint);
        if (items is null && directories is null && before.Status == after.Status && before.StartedUtc == after.StartedUtc
            && before.CompletedUtc == after.CompletedUtc && previous.RefreshRequired == current.RefreshRequired)
        {
            return null;
        }

        return Entry(current, checkpoint, items ?? [], directories ?? []);
    }

    private static List<RenameDirectoryRecord>? DirectoryChanges(RenameManifest previous, RenameManifest current, bool checkpoint)
    {
        if (ReferenceEquals(previous.Directories, current.Directories))
        {
            return null;
        }

        if (current.Directories.Count < previous.Directories.Count)
        {
            throw ConfirmedDirectoryChanged();
        }

        List<RenameDirectoryRecord>? changes = null;
        HashSet<string>? keys = null;
        for (var index = 0; index < current.Directories.Count; index++)
        {
            var record = current.Directories[index];
            if (index < previous.Directories.Count)
            {
                var old = previous.Directories[index];
                if (old == record)
                {
                    continue;
                }

                // A record keeps its place in the journal, so one in another place moved or replaced another record.
                if (old.Action != record.Action || !FontPathComparison.Comparer.Equals(old.Path, record.Path))
                {
                    throw ConfirmedDirectoryChanged();
                }

                ValidateDirectoryProgress(old, record);
            }
            else
            {
                // A checkpoint stands in for many saves, so it carries records whose intent an earlier snapshot saved.
                if (!checkpoint && record.Status != RenameDirectoryStatus.Planned)
                {
                    throw new InvalidDataException("Directory intent must be persisted before its result.");
                }

                keys ??= new HashSet<string>(previous.Directories.Select(DirectoryKey), FontPathComparison.Comparer);
                if (!keys.Add(DirectoryKey(record)))
                {
                    throw UnauthorizedDirectory();
                }
            }

            ValidateDirectory(current, record);
            (changes ??= []).Add(record);
        }

        return changes;
    }

    private static RenameManifest Apply(RenameManifest previous, JournalEntry entry)
    {
        var items = previous.Batch.RenameItems;
        if (entry.Items.Count > 0)
        {
            var changed = items.ToArray();
            foreach (var change in entry.Items)
            {
                if (change.Index < 0 || change.Index >= changed.Length)
                {
                    throw new InvalidDataException("A rename journal entry names an unknown file.");
                }

                changed[change.Index] = changed[change.Index] with { Status = change.Status, Error = change.Error };
            }

            items = changed;
        }

        var directories = previous.Directories;
        if (entry.Directories.Count > 0)
        {
            var changed = directories.ToList();
            foreach (var record in entry.Directories)
            {
                var index = changed.FindIndex(existing => existing.Action == record.Action && FontPathComparison.Comparer.Equals(existing.Path, record.Path));
                if (index < 0)
                {
                    changed.Add(record);
                }
                else
                {
                    changed[index] = record;
                }
            }

            directories = changed;
        }

        var next = previous with
        {
            RefreshRequired = entry.RefreshRequired,
            Directories = directories,
            Batch = previous.Batch with { Status = entry.Status, StartedUtc = entry.StartedUtc, CompletedUtc = entry.CompletedUtc, RenameItems = items }
        };

        // Repeats the checks of the save that wrote the entry, so an altered journal cannot move a confirmed result back.
        Transition(previous, next, entry.Checkpoint);
        return next;
    }

    private static JournalEntry Entry(RenameManifest current, bool checkpoint, IReadOnlyList<ItemChange> items, IReadOnlyList<RenameDirectoryRecord> directories) => new()
    {
        Checkpoint = checkpoint,
        Status = current.Batch.Status,
        StartedUtc = current.Batch.StartedUtc,
        CompletedUtc = current.Batch.CompletedUtc,
        RefreshRequired = current.RefreshRequired,
        Items = items,
        Directories = directories
    };

    private static void ValidateIdentity(RenameManifest original, RenameManifest current)
    {
        Validate(current);
        if (original.Request != current.Request
            || original.Batch.Id != current.Batch.Id || original.Batch.Kind != current.Batch.Kind
            || original.Batch.RenameItems.Count != current.Batch.RenameItems.Count
            || original.Rules != current.Rules || original.RuleFingerprint != current.RuleFingerprint)
        {
            throw new InvalidDataException("A rename snapshot changed its immutable authorization.");
        }

        for (var index = 0; index < original.Batch.RenameItems.Count; index++)
        {
            var before = original.Batch.RenameItems[index];
            var after = current.Batch.RenameItems[index];
            if (JsonSerializer.Serialize(before with { Status = after.Status, Error = after.Error }) != JsonSerializer.Serialize(after))
            {
                throw new InvalidDataException("A rename snapshot changed its immutable file evidence.");
            }
        }
    }

    private static void ValidateSnapshotProgress(RenameManifest previous, RenameManifest current)
    {
        foreach (var before in previous.Directories)
        {
            var after = current.Directories.SingleOrDefault(record => record.Action == before.Action && FontPathComparison.Comparer.Equals(record.Path, before.Path))
                ?? throw ConfirmedDirectoryChanged();
            ValidateDirectoryProgress(before, after);
        }

        if (current.Directories.Skip(previous.Directories.Count).Any(record => record.Status != RenameDirectoryStatus.Planned))
        {
            throw new InvalidDataException("Directory intent must be persisted before its result.");
        }
    }

    private static void ValidateDirectoryProgress(RenameDirectoryRecord before, RenameDirectoryRecord after)
    {
        if (before.Path != after.Path || before.SourceRoot != after.SourceRoot
            || (before.Status != RenameDirectoryStatus.Planned && before.CreatedByBatch != after.CreatedByBatch)
            || (before.Status is RenameDirectoryStatus.Completed or RenameDirectoryStatus.Retained && before != after)
            || (before.Status != RenameDirectoryStatus.Planned && after.Status == RenameDirectoryStatus.Planned))
        {
            throw ConfirmedDirectoryChanged();
        }
    }

    private static void Validate(RenameManifest manifest)
    {
        if (manifest.Batch.Id <= 0 || manifest.Request.Id != manifest.Batch.OperationRequestId
            || manifest.Request.Kind != manifest.Batch.Kind
            || manifest.Batch.Kind is not FontOperationKind.NormalizeNames and not FontOperationKind.RollbackNames
            || manifest.Rules is null || manifest.Rules.FormatVersion != FontNamingRules.CurrentFormatVersion
            || manifest.RuleFingerprint != manifest.Rules.GetFingerprint())
        {
            throw new InvalidDataException("Invalid rename manifest identity, rule format, or fingerprint.");
        }

        if (manifest.Batch.Kind == FontOperationKind.NormalizeNames)
        {
            FontRenameExecutionPayload authorization;
            try
            {
                authorization = FontOperationRequestPayloadCodec.ParseRenameExecution(manifest.Request.RequestJson);
            }
            catch (Exception exception) when (exception is ArgumentException or JsonException)
            {
                throw new InvalidDataException("Invalid saved filename authorization.", exception);
            }

            if (authorization.Rules != manifest.Rules || authorization.RuleFingerprint != manifest.RuleFingerprint
                || JsonSerializer.Serialize(authorization.Items) != JsonSerializer.Serialize(manifest.Batch.RenameItems.Select(item => item with { TemporaryPath = string.Empty, Status = RenameItemStatus.Pending, Error = null }).ToArray()))
            {
                throw new InvalidDataException("The rename journal differs from its immutable authorization.");
            }
        }

        foreach (var item in manifest.Batch.RenameItems)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(item.OldPath));
            if (item.Evidence.Sha256.Length != 32 || item.Evidence.Id != item.FileId || item.Evidence.Path != item.OldPath
                || !Path.IsPathFullyQualified(item.SourceRoot) || !Path.IsPathFullyQualified(item.OldPath) || !Path.IsPathFullyQualified(item.NewPath)
                || !FontPathComparison.IsWithin(item.OldPath, item.SourceRoot) || !FontPathComparison.IsWithin(item.NewPath, item.SourceRoot)
                || !string.Equals(Path.GetExtension(item.OldPath), Path.GetExtension(item.NewPath), StringComparison.OrdinalIgnoreCase) || !FontDirectoryPolicyResolver.IsSupportedFont(item.NewPath)
                || !string.Equals(item.TemporaryPath, Path.Combine(parent!, ".ass-subsetter-rename-" + manifest.Batch.Id.ToString(CultureInfo.InvariantCulture) + "-" + item.FileId.ToString(CultureInfo.InvariantCulture) + ".tmp"), StringComparison.Ordinal))
            {
                throw new InvalidDataException("A rename manifest contains invalid root-bounded file evidence.");
            }
        }

        var directoryKeys = new HashSet<string>(FontPathComparison.Comparer);
        foreach (var record in manifest.Directories)
        {
            if (!directoryKeys.Add(DirectoryKey(record)))
            {
                throw UnauthorizedDirectory();
            }

            ValidateDirectory(manifest, record);
        }
    }

    private static void ValidateDirectory(RenameManifest manifest, RenameDirectoryRecord record)
    {
        var rollback = manifest.Batch.Kind == FontOperationKind.RollbackNames;
        var related = manifest.Batch.RenameItems.Any(item => item.SourceRoot == record.SourceRoot
            && (FontPathComparison.IsWithin(Path.GetDirectoryName(item.OldPath)!, record.Path) || FontPathComparison.IsWithin(Path.GetDirectoryName(item.NewPath)!, record.Path)));
        var target = manifest.Batch.RenameItems.Any(item => item.SourceRoot == record.SourceRoot && FontPathComparison.IsWithin(Path.GetDirectoryName(rollback ? item.OldPath : item.NewPath)!, record.Path));
        var owned = manifest.Directories.Any(created => created.Action == RenameDirectoryAction.Create && created.Path == record.Path && created.CreatedByBatch == true);
        if (!Enum.IsDefined(record.Action) || !Enum.IsDefined(record.Status) || !Path.IsPathFullyQualified(record.Path)
            || !Path.IsPathFullyQualified(record.SourceRoot) || !FontPathComparison.IsWithin(record.Path, record.SourceRoot)
            || FontPathComparison.Comparer.Equals(record.Path, record.SourceRoot) || !related
            || (record.Action == RenameDirectoryAction.Create && !target)
            || (record.Action == RenameDirectoryAction.RemoveEmpty && (record.CreatedByBatch is not null || (!manifest.Rules.RemoveEmptyDirectories && !owned)))
            || (record.Status == RenameDirectoryStatus.Planned && record.CreatedByBatch is not null))
        {
            throw UnauthorizedDirectory();
        }
    }

    private static string DirectoryKey(RenameDirectoryRecord record) => record.Action + ":" + record.Path;

    private static InvalidDataException ConfirmedDirectoryChanged() => new("A rename snapshot changed a confirmed directory result.");

    private static InvalidDataException UnauthorizedDirectory() => new("A rename manifest contains an unauthorized directory action.");

    private string BatchDirectory(long id) => Path.Combine(_root, id.ToString("D20", CultureInfo.InvariantCulture));

    private sealed record Written(long BatchId, RenameManifest Manifest, long JournalLength);

    private sealed record StoredBatch(RenameManifest Intent, RenameManifest Snapshot, RenameManifest Latest, ReadOnlyMemory<byte> Journal, bool SnapshotsSuperseded);

    private sealed record ItemChange(int Index, RenameItemStatus Status, string? Error);

    // One durable transition. A checkpoint replaces the snapshots an earlier version wrote and applies to the intent.
    private sealed record JournalEntry
    {
        public bool Checkpoint { get; init; }

        public MaintenanceBatchStatus Status { get; init; }

        public DateTimeOffset StartedUtc { get; init; }

        public DateTimeOffset? CompletedUtc { get; init; }

        public bool RefreshRequired { get; init; }

        public IReadOnlyList<ItemChange> Items { get; init; } = [];

        public IReadOnlyList<RenameDirectoryRecord> Directories { get; init; } = [];
    }
}
