using Newtonsoft.Json;
using TigerACT.Audio;
using TigerACT.Plugin;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "audio")]
public sealed class AudioSettingsTests
{
    [Fact]
    public void DefaultsUseWindowsSpeechWithoutFallback()
    {
        var settings = new AudioSettings();

        Assert.Equal(TtsBackendMode.NativeWindows, settings.TtsBackend);
        Assert.False(settings.AllowFallback);
        Assert.Equal(ResolvedTtsBackend.NativeWindows, Assert.Single(NativeAudioManager.BuildBackendOrder(settings)));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(999)]
    public void UnknownBackendResetsToWindowsSpeech(int backend)
    {
        var settings = new AudioSettings { TtsBackend = (TtsBackendMode)backend };

        Assert.True(settings.Normalize());
        Assert.Equal(TtsBackendMode.NativeWindows, settings.TtsBackend);
    }

    [Fact]
    public void NormalizeRepairsMissingVoicesAndDevices()
    {
        var settings = new AudioSettings
        {
            BuiltInEdgeVoice = "",
            BuiltInEdgeProxy = null!,
            OutputDeviceId = null!,
            OutputDeviceName = null!,
            NativeVoiceId = null!,
        };

        Assert.True(settings.Normalize());
        Assert.Empty(settings.BuiltInEdgeVoice);
        Assert.Equal("zh-TW-HsiaoChenNeural", NativeEdgeTtsSynthesizer.ResolveDefaultVoiceForLanguage("zh-TW"));
        Assert.Equal(string.Empty, settings.BuiltInEdgeProxy);
        Assert.Equal(string.Empty, settings.OutputDeviceId);
        Assert.Equal(string.Empty, settings.OutputDeviceName);
        Assert.Equal(string.Empty, settings.NativeVoiceId);
    }

    [Fact]
    public void NormalizeClampsAudioLevelsAndQueueLimits()
    {
        var settings = new AudioSettings
        {
            QueuePolicy = (TtsQueuePolicy)(-1),
            MasterVolume = 250,
            TtsVolume = -10,
            SoundVolume = 150,
            BuiltInEdgeSpeed = 500,
            BuiltInEdgePitch = 10,
            NativeTtsRate = 99,
            EdgeTtsSpeed = 500,
            EdgeTtsPitch = 0,
            EdgeTtsVolume = 120,
            MaxQueueLength = 0,
        };

        Assert.True(settings.Normalize());
        Assert.Equal(TtsQueuePolicy.Queue, settings.QueuePolicy);
        Assert.Equal(100, settings.MasterVolume);
        Assert.Equal(0, settings.TtsVolume);
        Assert.Equal(100, settings.SoundVolume);
        Assert.Equal(200, settings.BuiltInEdgeSpeed);
        Assert.Equal(50, settings.BuiltInEdgePitch);
        Assert.Equal(10, settings.NativeTtsRate);
        Assert.Equal(200, settings.EdgeTtsSpeed);
        Assert.Equal(1, settings.EdgeTtsPitch);
        Assert.Equal(100, settings.EdgeTtsVolume);
        Assert.Equal(1, settings.MaxQueueLength);
        Assert.False(settings.Normalize());
    }

    [Fact]
    public void ProfileRoundTripPreservesSpeechSettingsAndEffectiveGain()
    {
        var config = new PluginConfiguration();
        config.Audio.TtsBackend = TtsBackendMode.NativeEdgeNeural;
        config.Audio.BuiltInEdgeVoice = "zh-CN-YunxiNeural";
        config.Audio.BuiltInEdgeSpeed = 120;
        config.Audio.BuiltInEdgePitch = 105;
        config.Audio.OutputDeviceId = "{0.0.0.00000000}.{test-device}";
        config.Audio.OutputDeviceName = "CABLE Input (VB-Audio Virtual Cable)";
        config.Audio.MasterVolume = 80;
        config.Audio.TtsVolume = 75;

        var restored = JsonConvert.DeserializeObject<PluginConfiguration>(JsonConvert.SerializeObject(config));
        Assert.NotNull(restored);
        restored.Normalize();

        Assert.Equal(TtsBackendMode.NativeEdgeNeural, restored.Audio.TtsBackend);
        Assert.Equal("zh-CN-YunxiNeural", restored.Audio.BuiltInEdgeVoice);
        Assert.Equal(120, restored.Audio.BuiltInEdgeSpeed);
        Assert.Equal(105, restored.Audio.BuiltInEdgePitch);
        Assert.Equal(config.Audio.OutputDeviceId, restored.Audio.OutputDeviceId);
        Assert.Equal(config.Audio.OutputDeviceName, restored.Audio.OutputDeviceName);
        Assert.Equal(0.6f, restored.Audio.ComputeEffectiveTtsGain(), 3);
    }

    [Fact]
    public void EdgeOptionsPreserveSpeedAndPitchAndApplyMasterVolume()
    {
        var settings = new AudioSettings
        {
            MasterVolume = 50,
            EdgeTtsSpeed = 150,
            EdgeTtsPitch = 90,
            EdgeTtsVolume = 80,
        };

        Assert.Equal((150, 90, 40), EdgeTtsDalamudClient.ClampEdgeTtsOptions(settings));
    }

    [Theory]
    [InlineData("1.0.9.0", true, 8000)]
    [InlineData("1.0.1.0", false, 2500)]
    public void PreflightTimeoutDependsOnEdgeProtocol(string version, bool supportsStop, int milliseconds)
    {
        var status = new EdgeTtsStatus(true, true, true, version, supportsStop);

        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), EdgeTtsDalamudClient.GetPreflightTimeout(status));
    }
}
