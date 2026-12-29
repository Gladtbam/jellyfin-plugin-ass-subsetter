using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontFileImageTests : IDisposable
{
    private const int Megabyte = 1024 * 1024;
    private readonly string _path = Path.Join(Path.GetTempPath(), "FontFileImageTests_" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _file = [.. Enumerable.Range(0, 4 * Megabyte).Select(index => (byte)((index % 251) + 1))];

    public FontFileImageTests() => File.WriteAllBytes(_path, _file);

    [Fact]
    public void Read_ShouldFillOnlyThePartsAskedForAndTheirSmallGaps()
    {
        using var image = Open();

        Assert.Equal(_file.Length, image.Data.Length);
        Assert.True(image.Read([(3 * Megabyte, (3 * Megabyte) + 10), (100, 200), (5000, 5010), (0, 0)]));

        var data = image.Data.Span;
        Assert.Equal(_file.AsSpan(100, 4910), data.Slice(100, 4910));
        Assert.Equal(_file.AsSpan(3 * Megabyte, 10), data.Slice(3 * Megabyte, 10));
        Assert.Equal(4910 + 10, data.Length - data.Count((byte)0));

        // Parts in memory, together or alone, are not read again.
        Assert.False(image.Read([(100, 5010), (4990, 5005), (3 * Megabyte, (3 * Megabyte) + 1), (7, 7)]));
        Assert.True(image.Read([(5009, 5011)]));
        Assert.Equal(_file[5010], image.Data.Span[5010]);
    }

    [Fact]
    public void Read_ShouldLeaveOutWhatLiesOutsideTheFile()
    {
        using var image = Open();

        Assert.False(image.Read([(_file.Length, long.MaxValue), (-5, 0), (10, 5)]));
        Assert.True(image.Read([(_file.Length - 3, uint.MaxValue)]));

        Assert.Equal(_file.AsSpan(_file.Length - 3), image.Data.Span[^3..]);
    }

    [Fact]
    public void Read_ShouldKeepBytesChangedInMemory()
    {
        using var image = Open();
        image.Read([(1000, 1010)]);
        image.Overwrite(1002, [0xFE, 0xFF]);

        image.Read([(0, 100), (2000, 2100)]);
        image.ReadAll();

        var expected = _file.ToArray();
        (expected[1002], expected[1003]) = (0xFE, 0xFF);
        Assert.Equal(expected, image.Data.ToArray());
        Assert.False(image.Read([(0, _file.Length)]));
    }

    [Fact]
    public void Append_ShouldKeepWhatWasReadAndLeaveTheRestReadable()
    {
        using var image = Open();
        image.Read([(10, 20)]);

        var first = image.Append([1, 2, 3, 4, 5]);
        var second = image.Append([6]);

        Assert.Equal(_file.Length, first);
        Assert.Equal(first + 8, second);
        Assert.Equal(_file.AsSpan(10, 10), image.Data.Span.Slice(10, 10));
        Assert.Equal(0, image.Data.Span[2 * Megabyte]);
        image.Read([(0, _file.Length)]);
        Assert.Equal([.. _file, 1, 2, 3, 4, 5, 0, 0, 0, 6], image.Data.ToArray());
    }

    [Fact]
    public void Overwrite_ShouldRefuseBytesThatWereNotRead()
    {
        using var image = Open();
        image.Read([(10, 20)]);

        Assert.Throws<InvalidOperationException>(() => image.Overwrite(19, [1, 2]));
    }

    [Fact]
    public void FromBytes_ShouldHoldTheWholeFile()
    {
        using var image = FontFileImage.FromBytes([1, 2, 3]);

        Assert.False(image.Read([(0, 3)]));
        Assert.Equal(4, image.Append([4]));
        image.EnsureUnchanged();
        Assert.Equal([1, 2, 3, 0, 4], image.Data.ToArray());
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void Open_ShouldRefuseAFileWithAnotherSizeOrModificationTime(int sizeDifference, int ticksDifference)
    {
        var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(_path));

        Assert.Null(FontFileImage.Open(_path, _file.Length + sizeDifference, modified.AddTicks(ticksDifference)));

        // The refused file is closed again.
        File.Delete(_path);
    }

    [Fact]
    public void EnsureUnchanged_ShouldThrowWhenTheFileWasWrittenToWhileOpen()
    {
        using var image = Open();
        image.EnsureUnchanged();

        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddMinutes(5));

        Assert.Throws<IOException>(image.EnsureUnchanged);
    }

    [Fact]
    public void Read_ShouldThrowWhenTheFileBecameShorter()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows does not let an open font file be cut short.");
        }

        using var image = Open();
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.SetLength(Megabyte);
        }

        Assert.Throws<IOException>(() => image.Read([(2 * Megabyte, 3 * Megabyte)]));
    }

    [Fact]
    public void Data_ShouldNotBeReadableAfterAnAppendReplacedItOrTheImageWasDisposedOf()
    {
        var image = Open();
        var replaced = image.Data;
        image.Append([1]);
        var disposed = image.Data;
        image.Dispose();

        Assert.Throws<ObjectDisposedException>(() => replaced.ToArray());
        Assert.Throws<ObjectDisposedException>(() => disposed.ToArray());
        Assert.True(image.Data.IsEmpty);
    }

    public void Dispose() => File.Delete(_path);

    private FontFileImage Open() => Assert.IsType<FontFileImage>(FontFileImage.Open(_path, _file.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(_path))));
}
