using TigerACT.Plugin;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "profile")]
public sealed class ProfileConfigurationTests
{
    [Fact]
    public void InvalidDisplayValuesUseDefaultsAndRetentionMatchesTheService()
    {
        var profile = new PluginConfiguration { HistoryLimit = 500, EncounterResetSeconds = 1000 };
        var window = profile.GetOverlayWindowSettings("custom-test");
        window.ZoomFactor = float.NaN;
        profile.Meter.FontScale = float.NaN;
        profile.Meter.BackgroundOpacity = float.NaN;
        profile.Meter.RefreshIntervalMs = int.MaxValue;
        profile.Normalize();
        Assert.Equal(200, profile.HistoryLimit);
        Assert.Equal(120, profile.EncounterResetSeconds);
        Assert.Equal(1f, window.ZoomFactor);
        Assert.Equal(1f, profile.Meter.FontScale);
        Assert.Equal(0.83f, profile.Meter.BackgroundOpacity);
        Assert.Equal(1000, profile.Meter.RefreshIntervalMs);
    }

    [Theory]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    [InlineData(3, false, true)]
    public void VoiceOnlyMigrationRespectsPriorCactbotUse(int version, bool enabled, bool expected)
    {
        var settings = new PluginConfiguration { Version = version, EnableCactbot = enabled, CactbotVoiceOnly = true };

        settings.Normalize();

        Assert.Equal(expected, settings.CactbotVoiceOnly);
    }

    [Theory]
    [InlineData(9f, 999, 2.5f, 120)]
    [InlineData(0f, -1, 0.5f, 0)]
    [InlineData(1.2f, 8, 1.2f, 8)]
    public void NormalizeBoundsOverlaySettings(float zoom, int delay, float expectedZoom, int expectedDelay)
    {
        var settings = new PluginConfiguration();
        var overlay = settings.GetOverlayWindowSettings("custom-test");
        overlay.DisplayName = "Custom overlay";
        overlay.SourceUrl = "https://example.com/overlay";
        overlay.ZoomFactor = zoom;
        overlay.AutoHideDelaySeconds = delay;

        settings.Normalize();

        Assert.Same(overlay, settings.GetOverlayWindowSettings("custom-test"));
        Assert.Equal(expectedZoom, overlay.ZoomFactor);
        Assert.Equal(expectedDelay, overlay.AutoHideDelaySeconds);
    }

    [Fact]
    public void RemoveOverlayWindowDeletesTheCustomOverlay()
    {
        var settings = new PluginConfiguration();
        var overlay = settings.GetOverlayWindowSettings("custom-test");
        overlay.SourceUrl = "https://example.com/overlay";
        settings.Normalize();

        Assert.True(settings.RemoveOverlayWindow("custom-test"));
        Assert.DoesNotContain("custom-test", settings.OverlayWindows);
    }
}
