using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Models;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Models;

public sealed class FontDescriptorTests
{
    public static TheoryData<FontDescriptor, FontDescriptor> SameRequests => new()
    {
        // libass asks for weight 400 for \b0 and 700 for \b1, so the explicit weights are the same request.
        { new FontDescriptor("Example", 400, false, false), new FontDescriptor("Example", null, false, false) },
        { new FontDescriptor("Example", 700, false, true), new FontDescriptor("Example", null, true, true) },
        { new FontDescriptor("Example", 700, false, false), new FontDescriptor("Example", 700, true, false) },
        // libass matches family names without regard to case.
        { new FontDescriptor("EXAMPLE sans", 600, false, false), new FontDescriptor("Example Sans", 600, false, false) },
    };

    [Theory]
    [MemberData(nameof(SameRequests))]
    public void RequestsForTheSameFontShouldShareOneIdentity(FontDescriptor first, FontDescriptor second)
    {
        uint[] characters = ['A'];

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal(SubtitleFontDependencies.RequestKey(first, characters), SubtitleFontDependencies.RequestKey(second, characters));
    }

    [Theory]
    [InlineData(null, false, 400, null, false)]
    [InlineData(null, true, 700, null, true)]
    [InlineData(400, true, 400, null, false)]
    [InlineData(700, false, 700, null, true)]
    [InlineData(200, false, 200, 200, false)]
    [InlineData(600, true, 600, 600, false)]
    public void ShouldStoreTheWeightLibassRequests(int? requestedWeight, bool bold, int weight, int? canonicalWeight, bool canonicalBold)
    {
        var descriptor = new FontDescriptor("Example", requestedWeight, bold, false);

        Assert.Equal(weight, descriptor.Weight);
        Assert.Equal(canonicalWeight, descriptor.RequestedWeight);
        Assert.Equal(canonicalBold, descriptor.IsBoldRequest);
    }

    [Fact]
    public void DifferentRequestsShouldStayDistinct()
    {
        var regular = new FontDescriptor("Example", null, false, false);

        Assert.NotEqual(regular, new FontDescriptor("Example", null, true, false));
        Assert.NotEqual(regular, new FontDescriptor("Example", null, false, true));
        Assert.NotEqual(regular, new FontDescriptor("Example", 500, false, false));
        Assert.NotEqual(regular, new FontDescriptor("Example2", null, false, false));
    }
}
