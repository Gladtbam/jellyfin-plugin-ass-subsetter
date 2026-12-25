using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontNameTextTests
{
    // .NET throws on these instead of normalizing them, which would stop a scan or a subtitle over one name.
    [Theory]
    [InlineData("Odd\uFFFEName", "Odd\uFFFDName")]
    [InlineData("\uFF2F\uFF44\uFF44\uFFFE", "Odd\uFFFD")]
    [InlineData("\uFF2F\uFF44\uFF44", "Odd")]
    [InlineData("\U00020BB7", "\U00020BB7")]
    public void ToCompatibilityForm_ShouldReadWhatCannotBeNormalizedAsAReplacementCharacter(string value, string expected)
    {
        Assert.Equal(expected, FontNameText.ToCompatibilityForm(value));
        Assert.Equal(expected.ToUpperInvariant(), FontIdentityResolver.NormalizeValue(value));
        Assert.Equal(!expected.Contains('\uFFFD', StringComparison.Ordinal), FontNameText.IsNormalizable(value));
    }

    // An attribute cannot carry an unpaired surrogate.
    [Fact]
    public void ToCompatibilityForm_ShouldReadAnUnpairedSurrogateAsAReplacementCharacter()
        => Assert.Equal("Odd\uFFFDName", FontNameText.ToCompatibilityForm("Odd\uD800Name"));

    [Fact]
    public void IsNormalizable_ShouldRefuseExactlyWhatDotNetRefuses()
    {
        foreach (var character in Enumerable.Range(0, 0x10000).Select(value => (char)value))
        {
            var text = "a" + character;
            var accepted = true;
            try
            {
                _ = text.Normalize(NormalizationForm.FormKC);
            }
            catch (ArgumentException)
            {
                accepted = false;
            }

            Assert.True(accepted || !FontNameText.IsNormalizable(text), $"U+{(int)character:X4}");
        }
    }
}
