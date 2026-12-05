using System.Xml.Serialization;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Xunit;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Configuration;

public class PluginConfigurationTests
{
    [Fact]
    public void Constructor_ShouldSetDefaultValues()
    {
        // The user-visible defaults a new installation starts with.
        // Font concurrency defaults are covered by DeserializeLegacySettings_ShouldDefaultToScheduledAnalysisOnly.
        var config = new PluginConfiguration();

        Assert.Equal(SubtitleProcessingMode.Subsetting, config.SubtitleMode);
        Assert.True(config.EnableAutoScanProcessing);
        Assert.True(config.EnablePrefetchSubsetting);
        Assert.Equal(85, config.PrefetchTriggerPercent);
        Assert.Equal(1024, config.MaxCacheSizeMB);
        Assert.Equal(3, config.FontHistoryRetentionCount);
        Assert.True(config.FallbackToOriginalOnError);
        Assert.False(config.WaitForSupConversion);
    }

    [Fact]
    public void DeserializeLegacySettings_ShouldDefaultToScheduledAnalysisOnly()
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var reader = new StringReader("<PluginConfiguration><FontHistoryRetentionCount>5</FontHistoryRetentionCount></PluginConfiguration>");

        var config = Assert.IsType<PluginConfiguration>(serializer.Deserialize(reader));

        Assert.True(config.EnableScheduledFontAnalysis);
        Assert.False(config.EnableScheduledFontQuarantine);
        Assert.False(config.EnableScheduledFontRenaming);
        Assert.Equal(4, config.FontInventoryScanConcurrency);
        Assert.Equal(2, config.FontDeepAnalysisConcurrency);
    }

    [Fact]
    public void SerializeSettings_ShouldPreserveConfiguredFontConcurrency()
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, new PluginConfiguration { FontInventoryScanConcurrency = 6, FontDeepAnalysisConcurrency = 8 });
        using var reader = new StringReader(writer.ToString());

        var config = Assert.IsType<PluginConfiguration>(serializer.Deserialize(reader));

        Assert.Equal(6, config.FontInventoryScanConcurrency);
        Assert.Equal(8, config.FontDeepAnalysisConcurrency);
    }

    [Fact]
    public void GenerateMks_ShouldUseStableValueTwo()
    {
        Assert.Equal(2, (int)SubtitleProcessingMode.GenerateMks);
    }
}
