using System.Security.Cryptography;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontFileContentTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "FontFileContentTests_" + Guid.NewGuid().ToString("N"));

    public FontFileContentTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData((512 * 1024) + 3)]
    [InlineData((3 * 512 * 1024) + 1)]
    public async Task ReadAllBytes_ShouldReturnTheWholeFile(int length)
    {
        var data = RandomNumberGenerator.GetBytes(length);
        var path = Path.Join(_root, "font.ttf");
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);

        Assert.Equal(data, await FontFileContent.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(512 * 1024)]
    [InlineData((3 * 512 * 1024) + 1)]
    public async Task ReadHashAndReadAll_ShouldMatchTheFileAcrossBufferBoundaries(int length)
    {
        var data = RandomNumberGenerator.GetBytes(length);
        var path = Path.Join(_root, "font.ttf");
        await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);

        Assert.Equal(SHA256.HashData(data), await FontFileContent.ReadHashAsync(handle, length, TestContext.Current.CancellationToken));
        Assert.Equal(data, await FontFileContent.ReadAllAsync(handle, length, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadAll_ShouldReturnNullWhenTheFileIsShorterThanItsRecordedSize()
    {
        var path = Path.Join(_root, "font.ttf");
        await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.Current.CancellationToken);
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);

        Assert.Null(await FontFileContent.ReadAllAsync(handle, 4, TestContext.Current.CancellationToken));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }
}
