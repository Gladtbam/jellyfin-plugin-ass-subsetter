using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed class UnicodeCoverageCodecTests
{
    [Fact]
    public void Decode_ShouldKeepLargeCoverageSnapshotWithinMemoryBudget()
    {
        const int RangeCount = 100_000;
        var encoded = new byte[RangeCount * 8];
        for (var index = 0; index < RangeCount; index++)
        {
            var scalar = (uint)(index * 2);
            BinaryPrimitives.WriteUInt32BigEndian(encoded.AsSpan(index * 8, 4), scalar);
            BinaryPrimitives.WriteUInt32BigEndian(encoded.AsSpan((index * 8) + 4, 4), scalar);
        }

        _ = UnicodeCoverageCodec.Decode([0, 0, 0, 1, 0, 0, 0, 1], new CoveragePages());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var ranges = UnicodeCoverageCodec.Decode(encoded, new CoveragePages());
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(RangeCount, ranges.Count);
        Assert.True(allocated < 2_000_000, $"Coverage decoding allocated {allocated:N0} bytes for {RangeCount:N0} ranges.");
    }
}
