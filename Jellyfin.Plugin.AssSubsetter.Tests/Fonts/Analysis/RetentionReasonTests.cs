using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Analysis;

public sealed class RetentionReasonTests
{
    [Fact]
    public void FromText_ShouldRecoverEveryReasonTheSelectorProduces()
    {
        RetentionReason[] produced =
        [
            RetentionReason.Quality,
            RetentionReason.ProtectedDirectory,
            RetentionReason.LinkedPath,
            RetentionReason.IncompleteEvidence,
            RetentionReason.NoMaintenanceLease,
            RetentionReason.DirectReplacement(12)
        ];

        Assert.Equal(RetentionReason.Codes, produced.Select(reason => reason.Code));
        Assert.All(produced, reason => Assert.Equal(reason, RetentionReason.FromText(reason.Text)));
        Assert.Equal(12, RetentionReason.FromText("Directly replaced by retained file 12.").ReplacementFileId);
    }

    [Theory]
    [InlineData("Kept for a reason an older version wrote.")]
    [InlineData("Directly replaced by retained file 12")]
    [InlineData("Directly replaced by retained file 12..")]
    [InlineData("Directly replaced by retained file x.")]
    [InlineData("Directly replaced by retained file -1.")]
    public void FromText_ShouldKeepUnrecognizedTextWithoutACode(string text)
    {
        RetentionReason reason = RetentionReason.FromText(text);

        Assert.Null(reason.Code);
        Assert.Null(reason.ReplacementFileId);
        Assert.Equal(text, reason.Text);
    }
}
