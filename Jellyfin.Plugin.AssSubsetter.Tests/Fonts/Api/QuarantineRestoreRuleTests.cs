using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Api;

public sealed class QuarantineRestoreRuleTests
{
    [Theory]
    [InlineData(QuarantineItemStatus.Quarantined, false, true)]
    [InlineData(QuarantineItemStatus.Restoring, false, true)]
    [InlineData(QuarantineItemStatus.ReplacementMissing, true, true)]
    [InlineData(QuarantineItemStatus.EvidenceDrift, true, true)]
    [InlineData(QuarantineItemStatus.DestinationOccupied, true, true)]
    [InlineData(QuarantineItemStatus.ReplacementMissing, false, false)]
    [InlineData(QuarantineItemStatus.FailedIo, false, false)]
    [InlineData(QuarantineItemStatus.Pending, true, false)]
    [InlineData(QuarantineItemStatus.Staged, true, false)]
    [InlineData(QuarantineItemStatus.Promoted, true, false)]
    [InlineData(QuarantineItemStatus.Cancelled, true, false)]
    [InlineData(QuarantineItemStatus.Restored, true, false)]
    [InlineData(QuarantineItemStatus.Purged, true, false)]
    public void CanRestore_ShouldOfferQuarantinedItemsAndOtherSettledItemsWhoseCopyIsStillOnDisk(QuarantineItemStatus status, bool copyExists, bool expected)
    {
        var item = new QuarantineItemRecord
        {
            SourcePath = "/fonts/a.ttf",
            StagingPath = "/quarantine/staging/1.font",
            QuarantinePath = "/quarantine/items/1.font",
            Sha256 = new byte[] { 1 },
            Status = status
        };

        Assert.Equal(expected, QuarantineRestoreRule.CanRestore(item, path => copyExists && path == item.QuarantinePath));
    }
}
