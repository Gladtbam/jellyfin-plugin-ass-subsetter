using System.Globalization;
using Jellyfin.Plugin.AssSubsetter.Models;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Models;

public sealed class VideoGeometryTests
{
    [Theory]
    [InlineData(1440, 1080, "16:9", true, 1.3333)]
    [InlineData(1920, 1080, "2.40:1", true, 1.35)]
    [InlineData(720, 480, "16:9", true, 1.1852)]
    [InlineData(720, 576, "4:3", true, 1.0667)]
    [InlineData(1920, 1080, "16:9", true, 1)]
    [InlineData(1920, 1088, "16:9", true, 1)]
    [InlineData(1440, 1080, "16:9", false, 1)]
    [InlineData(1440, 1080, "16:9", null, 1)]
    [InlineData(1440, 1080, "0:1", true, 1)]
    [InlineData(1440, 1080, "wide", true, 1)]
    [InlineData(0, 0, "16:9", true, 1)]
    public void FromDisplayAspectRatio_ShouldDerivePixelShapeOnlyForAnamorphicStreams(int width, int height, string ratio, bool? isAnamorphic, double expected)
    {
        var geometry = VideoGeometry.FromDisplayAspectRatio(width, height, ratio, isAnamorphic);

        Assert.Equal(expected, geometry.PixelAspectRatio);
        Assert.Equal(expected != 1, geometry.IsAnamorphic);
    }

    [Fact]
    public void FromDisplayAspectRatio_ShouldReadTheRatioWhateverTheCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            Assert.Equal(1.35, VideoGeometry.FromDisplayAspectRatio(1920, 1080, "2.40:1", true).PixelAspectRatio);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(1440, 1080, 4.0 / 3, 1920, 1080, 1.3333)]
    [InlineData(1920, 1080, 1.35, 2592, 1080, 1.35)]
    [InlineData(720, 480, 32.0 / 27, 720, 480, null)]
    [InlineData(720, 576, 16.0 / 15, 720, 576, null)]
    [InlineData(1920, 1080, 1.005, 1920, 1080, null)]
    [InlineData(1920, 1080, 1, 1920, 1080, null)]
    public void SupCanvas_ShouldHaveTheDisplayedShapeExceptForStandardDefinition(int width, int height, double pixelAspect, int canvasWidth, int canvasHeight, double? canvasAspect)
    {
        var canvas = new VideoGeometry(width, height, pixelAspect).SupCanvas;

        Assert.Equal((canvasWidth, canvasHeight, canvasAspect), canvas);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_ShouldTreatAnUnusablePixelAspectAsSquare(double pixelAspect)
    {
        var geometry = new VideoGeometry(1440, 1080, pixelAspect);

        Assert.False(geometry.IsAnamorphic);
        Assert.Equal(1, geometry.PixelAspectRatio);
    }
}
