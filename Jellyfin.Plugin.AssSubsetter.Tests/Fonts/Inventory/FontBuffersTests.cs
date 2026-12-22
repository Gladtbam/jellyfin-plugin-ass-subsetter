using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontBuffersTests
{
    [Fact]
    public void Rent_ShouldLendAReturnedArrayAgain()
    {
        var buffers = new FontBuffers();
        byte[] array;
        using (var first = buffers.Rent(1000))
        {
            array = first.Array;
            Assert.Equal(1000, first.Memory.Length);
        }

        using var second = buffers.Rent(10);
        using var third = buffers.Rent(10);

        Assert.Same(array, second.Array);
        Assert.Equal(10, second.Memory.Length);
        Assert.NotSame(array, third.Array);
    }

    [Fact]
    public void Rent_ShouldReplaceOneArrayWhenNoneIsLargeEnough()
    {
        var buffers = new FontBuffers();
        var small = buffers.Rent(1000);
        var large = buffers.Rent(2000);
        var (smallArray, largeArray) = (small.Array, large.Array);
        small.Dispose();
        large.Dispose();

        // The smallest free array goes, so there are never more of them than there were loans at once.
        using var larger = buffers.Rent(2001);
        using var fitting = buffers.Rent(500);
        using var added = buffers.Rent(500);

        Assert.Equal(2001, larger.Array.Length);
        Assert.Same(largeArray, fitting.Array);
        Assert.NotSame(smallArray, added.Array);
    }

    [Fact]
    public void Loan_ShouldLastUntilSkiaReleasesTheFile()
    {
        var buffers = new FontBuffers();
        byte[] array;
        var loan = buffers.Rent(16);
        array = loan.Array;
        var data = SkiaFaceLoader.Wrap(loan);
        loan.Dispose();

        using (var other = buffers.Rent(16))
        {
            Assert.NotSame(array, other.Array);
        }

        Assert.Equal(16, data.Size);
        data.Dispose();
        using var first = buffers.Rent(16);
        using var second = buffers.Rent(16);
        Assert.Contains(array, new[] { first.Array, second.Array });
    }
}
