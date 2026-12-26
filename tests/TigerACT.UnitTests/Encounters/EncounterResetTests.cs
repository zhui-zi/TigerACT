using Newtonsoft.Json;
using TigerACT.ActRuntime;
using TigerACT.Plugin;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class EncounterResetTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly EncounterResetOptions Delayed = new(EncounterResetMode.AfterCombat, 5);
    private static readonly EncounterResetOptions Immediate = new(EncounterResetMode.AfterCombat, 0);
    private readonly EncounterResetTimer timer = new();

    [Fact]
    public void DefaultModeKeepsStatistics()
    {
        timer.ObserveActivity();
        Assert.False(timer.Observe(default, false, At.AddHours(1)));
    }

    [Fact]
    public void ReentryRestartsCountdownAndOnlyResetsOnce()
    {
        timer.ObserveActivity();
        Assert.False(timer.Observe(Delayed, true, At));
        Assert.False(timer.Observe(Delayed, false, At.AddSeconds(1)));
        Assert.False(timer.Observe(Delayed, false, At.AddSeconds(5.999)));
        Assert.False(timer.Observe(Delayed, true, At.AddSeconds(6)));
        Assert.False(timer.Observe(Delayed, false, At.AddSeconds(7)));
        Assert.True(timer.Observe(Delayed, false, At.AddSeconds(12)));
        Assert.False(timer.Observe(Delayed, false, At.AddHours(2)));
    }

    [Fact]
    public void ZeroDelayResetsAtCombatExit()
    {
        timer.ObserveActivity();
        Assert.False(timer.Observe(Delayed, true, At));
        Assert.True(timer.Observe(Immediate, false, At.AddSeconds(1)));
    }

    [Fact]
    public void DamageArrivingBeforeTheCombatFlagSurvivesReset()
    {
        timer.ObserveActivity();
        Assert.False(timer.Observe(Delayed, true, At));
        Assert.False(timer.Observe(Delayed, false, At.AddSeconds(1)));
        timer.ObserveActivity();
        Assert.False(timer.Observe(Delayed, false, At.AddSeconds(6)));
        timer.ObserveActivity();
        Assert.False(timer.Observe(Immediate, false, At.AddSeconds(7)));
    }

    [Fact]
    public void MissingSettingsKeepTheDefaultMode()
    {
        var config = JsonConvert.DeserializeObject<PluginConfiguration>("{}")!;
        Assert.Equal(EncounterResetMode.DactDefault, config.EncounterResetMode);
    }

    [Fact]
    public void SelectedDelaySurvivesSerialization()
    {
        var selected = new PluginConfiguration { EncounterResetMode = EncounterResetMode.AfterCombat, EncounterResetSeconds = 37 };
        var restored = JsonConvert.DeserializeObject<PluginConfiguration>(JsonConvert.SerializeObject(selected))!;
        restored.Normalize();
        Assert.Equal(EncounterResetMode.AfterCombat, restored.EncounterResetMode);
        Assert.Equal(37, restored.EncounterResetSeconds);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(int.MaxValue, 120)]
    public void InvalidSettingsResetModeAndClampDelay(int seconds, int expected)
    {
        var config = new PluginConfiguration { EncounterResetMode = (EncounterResetMode)123, EncounterResetSeconds = seconds };
        config.Normalize();
        Assert.Equal(EncounterResetMode.DactDefault, config.EncounterResetMode);
        Assert.Equal(expected, config.EncounterResetSeconds);
    }
}
