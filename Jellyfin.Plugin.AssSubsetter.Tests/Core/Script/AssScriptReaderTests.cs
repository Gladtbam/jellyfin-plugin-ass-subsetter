using Jellyfin.Plugin.AssSubsetter.Core.Script;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core.Script;

public sealed class AssScriptReaderTests
{
    [Theory]
    [InlineData("[Script Info]\nKerning: yes", true)]
    [InlineData("[Script Info]\nKerning: YES", true)]
    [InlineData("[Script Info]\nKerning:1", true)]
    [InlineData("[Script Info]\nKerning: +007", true)]
    [InlineData("[Script Info]\n  Kerning: yes", true)]
    [InlineData("[Script Info]\rKerning: yes\r[Events]\r", true)]
    [InlineData("[Script Info]\nKerning: no", false)]
    [InlineData("[Script Info]\nKerning: 0", false)]
    [InlineData("[Script Info]\nKerning: -1", false)]
    [InlineData("[Script Info]\nKerning:", false)]
    [InlineData("[Script Info]\nkerning: yes", false)]
    [InlineData("[Script Info]\nKerning: yes\nKerning: no", false)]
    [InlineData("[Script Info]\nKerning: no\n[Events]\n[Script Info]\nKerning: 1", true)]
    [InlineData("Kerning: yes", false)]
    [InlineData("[Script Info]\n[Events]\nKerning: yes", false)]
    [InlineData("[V4+ Styles]\nKerning: yes", false)]
    public void ReadKerning_ShouldReadTheValueLibassEndsUpWith(string script, bool expected)
    {
        // Only [Script Info] counts, the last line wins, CR alone ends a line, and the key is case-sensitive.
        Assert.Equal(expected, AssScriptReader.ReadKerning(script));
    }
}
