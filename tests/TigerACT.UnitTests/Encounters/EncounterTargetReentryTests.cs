using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class EncounterTargetReentryTests
{
    public enum Reentry { SameId, NoTargetability, Multiple, AfterDeath, NewId, SurvivingBoss }

    [Theory]
    [InlineData(Reentry.SameId, 521)]
    [InlineData(Reentry.NoTargetability, 521)]
    [InlineData(Reentry.Multiple, 511)]
    [InlineData(Reentry.AfterDeath, 521)]
    [InlineData(Reentry.NewId, 521)]
    [InlineData(Reentry.SurvivingBoss, 551)]
    public void DamageDurationExcludesOnlyDowntimeInThisEncounter(Reentry scenario, int expectedSeconds)
    {
        var start = new DateTimeOffset(2026, 9, 5, 12, 0, 0, TimeSpan.Zero);
        ActPlayerIdentity[] party = [new("Player", "", "PLD", true, false) { EntityId = 0x10000001 }];
        var tracker = new EncounterDurationTracker();
        void Hit(int second, string id = "40000010")
            => tracker.ObserveConfirmedDamage(start.AddSeconds(second), "10000001", "Player", "", id, "Boss");
        void Raw(int second, string payload) => tracker.ObserveRawLine(start.AddSeconds(second), payload, party);

        tracker.ObserveTargetPresence(start.AddSeconds(-1), "40000010", "Boss");
        if (scenario == Reentry.SurvivingBoss) tracker.ObserveTargetPresence(start.AddSeconds(-1), "40000020", "Other boss");
        tracker.StartEncounter(start, party);
        Hit(0);
        if (scenario == Reentry.SurvivingBoss) Hit(1, "40000020");
        if (scenario != Reentry.NoTargetability) tracker.ObserveTargetability(start.AddSeconds(300), "40000010", "Boss", false);
        Raw(300, scenario == Reentry.AfterDeath ? "25|time|40000010|Boss" : "261|time|Remove|40000010");
        var returnedId = scenario == Reentry.NewId ? "40000011" : "40000010";
        Raw(330, $"261|time|Add|{returnedId}|Name|Boss");
        // Duplicate presence reports must preserve known downtime.
        Raw(331, $"03|time|{returnedId}|Boss|0|0|0");
        if (scenario != Reentry.NoTargetability) tracker.ObserveTargetability(start.AddSeconds(330), returnedId, "Boss", true);
        Hit(330, returnedId);
        if (scenario == Reentry.Multiple)
        {
            Raw(380, "261|time|Remove|40000010");
            Raw(390, "261|time|Add|40000010|Name|Boss");
            Hit(390);
        }
        Hit(551, returnedId);

        Assert.Equal(expectedSeconds, tracker.ResolveDamageMetricDurationSeconds(start.AddSeconds(551), true), 0.001);
        if (scenario != Reentry.SurvivingBoss)
        {
            Assert.True(tracker.IsTransitioningAt(start.AddSeconds(310)));
            Assert.False(tracker.IsTransitioningAt(start.AddSeconds(340)));
        }

        tracker.StartEncounter(start.AddSeconds(600), party);
        Hit(600, returnedId);
        Hit(610, returnedId);
        Assert.Equal(10, tracker.ResolveDamageMetricDurationSeconds(start.AddSeconds(610), true), 0.001);
    }
}
