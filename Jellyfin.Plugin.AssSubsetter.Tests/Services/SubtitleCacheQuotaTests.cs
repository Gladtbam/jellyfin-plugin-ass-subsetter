using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Services;

public sealed class SubtitleCacheQuotaTests : IDisposable
{
    private const long Limit = 1000;

    private readonly string _root = Path.Join(Path.GetTempPath(), "SubtitleCacheQuotaTests_" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();
    private readonly SubtitleCacheQuota _quota;

    public SubtitleCacheQuotaTests()
    {
        Directory.CreateDirectory(_root);
        _quota = new SubtitleCacheQuota(_root, NullLogger.Instance, _clock);
    }

    [Fact]
    public void UnwantedOutput_ShouldReplaceOnlyTheIdleEntriesItNeeds()
    {
        AddFile("idle-longest.ass", 300, idleDays: 30);
        AddFile("idle.sup", 300, idleDays: 7);
        AddFile("recent.mks", 300, idleDays: 6.9);

        Assert.True(_quota.EnsureCapacity(400, Limit, wanted: false));

        // Its size is only an estimate until now, so nothing was deleted for it.
        Assert.Equal(["idle-longest.ass", "idle.sup", "recent.mks"], CachedFiles());
        Assert.True(Publish("new.ass", 400, wanted: false));
        Assert.Equal(["idle.sup", "new.ass", "recent.mks"], CachedFiles());
    }

    [Fact]
    public void UnwantedOutput_ShouldBeRefusedWithoutDeletingAnythingWhenRecentEntriesLeaveNoRoom()
    {
        AddFile("idle.ass", 100, idleDays: 30);
        AddFile("used.ass", 400, idleDays: 1);
        AddFile("made.ass", 400, idleDays: 0);

        Assert.True(_quota.EnsureCapacity(200, Limit, wanted: false));
        Assert.False(_quota.EnsureCapacity(201, Limit, wanted: false));
        Assert.False(Publish("new.ass", 201, wanted: false));

        Assert.Equal(["idle.ass", "made.ass", "used.ass"], CachedFiles());
    }

    [Fact]
    public void WantedOutput_ShouldReplaceTheEntriesUsedLongestAgo()
    {
        AddFile("older.ass", 500, idleDays: 2);
        AddFile("newer.ass", 500, idleDays: 1);

        Assert.True(_quota.EnsureCapacity(100, Limit, wanted: true));
        Assert.Equal(["newer.ass"], CachedFiles());
        Assert.True(Publish("new.ass", 700, wanted: true));
        Assert.Equal(["new.ass"], CachedFiles());
    }

    [Fact]
    public void ARefusedOutput_ShouldKeepOthersFromBeingGeneratedForAnHour()
    {
        AddFile("recent.sup", 500, idleDays: 1);
        Assert.True(_quota.EnsureCapacity(10, Limit, wanted: false));
        Assert.False(Publish("large.sup", 600, wanted: false));

        // The estimate still says 10 bytes, but the last one that did turned out to need 600.
        Assert.False(_quota.EnsureCapacity(10, Limit, wanted: false));
        Assert.True(_quota.EnsureCapacity(10, Limit, wanted: true));
        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.False(_quota.EnsureCapacity(10, Limit, wanted: false));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(_quota.EnsureCapacity(10, Limit, wanted: false));
    }

    [Fact]
    public void ARefusedOutput_ShouldNotHoldBackOthersOnceThereIsRoomForItsSize()
    {
        AddFile("recent.sup", 500, idleDays: 1);
        Assert.False(Publish("large.sup", 600, wanted: false));

        File.Delete(Path.Join(_root, "recent.sup"));
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.True(_quota.EnsureCapacity(10, Limit, wanted: false));
    }

    [Fact]
    public void AnOutputLargerThanTheLimit_ShouldBeKeptUntilARecentEntryWouldMakeWay()
    {
        AddFile("idle.sup", 500, idleDays: 8);

        Assert.True(Publish("huge.sup", 1500, wanted: false));
        Assert.Equal(["huge.sup"], CachedFiles());

        Assert.False(_quota.EnsureCapacity(1, Limit, wanted: false));
        Assert.False(Publish("next.sup", 1500, wanted: false));
        Assert.Equal(["huge.sup"], CachedFiles());
    }

    [Fact]
    public void ReplacingAnEntry_ShouldNotCountItAsOneToKeep()
    {
        AddFile("same.ass", 600, idleDays: 0);
        AddFile("recent.ass", 300, idleDays: 0);
        AddFile("idle.ass", 100, idleDays: 8);

        Assert.True(Publish("same.ass", 700, wanted: false));

        Assert.Equal(700, new FileInfo(Path.Join(_root, "same.ass")).Length);
        Assert.Equal(["recent.ass", "same.ass"], CachedFiles());
    }

    public void Dispose() => Directory.Delete(_root, true);

    private void AddFile(string name, int length, double idleDays)
    {
        var path = Path.Join(_root, name);
        File.WriteAllBytes(path, new byte[length]);
        File.SetLastAccessTimeUtc(path, _clock.GetUtcNow().UtcDateTime.AddDays(-idleDays));
    }

    private bool Publish(string name, int length, bool wanted)
    {
        var temporaryPath = Path.Join(_root, "output.partial" + Path.GetExtension(name));
        File.WriteAllBytes(temporaryPath, new byte[length]);
        var published = _quota.Publish(temporaryPath, Path.Join(_root, name), Limit, wanted);

        // The caller deletes an output that was refused.
        Assert.Equal(!published, File.Exists(temporaryPath));
        File.Delete(temporaryPath);
        return published;
    }

    private string[] CachedFiles() => [.. Directory.EnumerateFiles(_root).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    private sealed class ManualClock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private TimeSpan _elapsed;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _elapsed.Ticks;

        public override DateTimeOffset GetUtcNow() => _start + _elapsed;

        internal void Advance(TimeSpan time) => _elapsed += time;
    }
}
