using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Meter;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "replay")]
public sealed class MeterHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 14, 0, 0, TimeSpan.FromHours(8));
    private readonly Encounter first = CreateSimpleEncounter("Boss A", Start.AddMinutes(-10), false, 100_000);
    private readonly Encounter second = CreateSimpleEncounter("Boss A", Start.AddMinutes(-5), false, 200_000);
    private readonly Encounter openWorld = CreateSimpleEncounter("Striking Dummy", Start.AddMinutes(-2), false, 50_000);
    private readonly EncounterStateStore store = new();
    private readonly MeterSettings settings = new() { AutoReturnToLiveOnCombat = true };
    private readonly MeterService meter;

    public MeterHistoryTests()
    {
        meter = new MeterService(store, () => settings);
        var folder = second with { Id = Guid.NewGuid(), SegmentRecords = [first, second] };
        store.Replace(openWorld, [folder, openWorld]);
    }

    [Fact]
    public void DutyFoldersExpandInReversePullOrder()
    {
        var options = meter.GetQuickHistoryOptions();

        Assert.Equal(new[] { second.Id, first.Id, openWorld.Id }, options.Select(o => o.EncounterId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveCombatHonorsAutoReturnSetting(bool autoReturn)
    {
        settings.AutoReturnToLiveOnCombat = autoReturn;
        Assert.True(meter.SelectHistoryEncounter(first.Id));
        Assert.Equal(first.Id, meter.DisplayEncounter?.Id);
        Assert.True(meter.IsViewingHistory);

        var live = CreateSimpleEncounter("Boss B", Start, true, 15_000);
        store.UpdateCurrent(live);

        Assert.Equal(autoReturn ? live.Id : first.Id, meter.DisplayEncounter?.Id);
        Assert.Equal(!autoReturn, meter.IsViewingHistory);
    }

    [Fact]
    public void ClearingReplayRestoresLiveCombatAndAllowsPinningHistory()
    {
        var live = CreateSimpleEncounter("Boss B", Start, true, 15_000);
        store.UpdateCurrent(live);
        Assert.Equal(live.Id, meter.DisplayEncounter?.Id);

        meter.PinExternalEncounter(second, isReplay: true);
        Assert.True(meter.IsViewingReplay);
        Assert.Equal(second.Id, meter.DisplayEncounter?.Id);

        meter.ClearReplayEncounter();
        Assert.False(meter.IsViewingReplay);
        Assert.Equal(live.Id, meter.DisplayEncounter?.Id);

        settings.AutoReturnToLiveOnCombat = false;
        Assert.True(meter.SelectHistoryEncounter(first.Id));
        store.UpdateCurrent(CreateSimpleEncounter("Boss C", Start.AddMinutes(1), true, 25_000));
        Assert.Equal(first.Id, meter.DisplayEncounter?.Id);
        Assert.True(meter.IsViewingHistory);
    }

    private static Encounter CreateSimpleEncounter(string enemyName, DateTimeOffset startTime, bool active, long damage)
    {
        var combatant = new Combatant(
            "Alice",
            "Alice",
            "SAM",
            IsLocalPlayer: true,
            TotalDamage: damage,
            TotalHealing: 0,
            Deaths: 0,
            Dps: damage / 60.0,
            Rdps: damage / 60.0);
        return new Encounter(
            Guid.NewGuid(),
            startTime,
            active ? null : startTime.AddMinutes(1),
            "Test Zone",
            enemyName,
            [combatant],
            [],
            [])
        {
            CombatDuration = TimeSpan.FromMinutes(1),
        };
    }
}
