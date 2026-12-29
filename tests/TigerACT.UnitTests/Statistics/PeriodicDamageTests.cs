using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class PeriodicDamageTests
{
    private static readonly ActPlayerIdentity[] Party =
    [
        new("Caster", "", "BLM", true, false) { EntityId = 0x10000001 },
        new("Healer", "", "WHM", false, false) { EntityId = 0x10000002 },
    ];

    [Theory]
    [InlineData("0", false)]
    [InlineData("0000", false)]
    [InlineData("2ED", true)]
    public void OnlyTaggedTicksIdentifyAnAttacker(string status, bool tagged)
    {
        var at = DateTimeOffset.UnixEpoch;
        var line = $"24|{at:O}|40000001|Target|DoT|{status}|64|500|500|0|0|||0|0|0|0|10000001|Caster|0";
        Assert.Equal(tagged, NetworkDamageFallbackParser.TryParse(line, out var damage));
        if (tagged) Assert.Equal(100, damage.Damage);

        var tracker = new EncounterDurationTracker();
        tracker.StartEncounter(at, Party);
        tracker.ObserveConfirmedDamage(at, "10000001", "Caster", "", "40000001", "Target");
        tracker.ObserveRawLine(at.AddSeconds(9), line, Party);
        Assert.Equal(tagged ? 9 : 0, tracker.ResolveDamageMetricDurationSeconds(at.AddSeconds(9), true));
    }

    [Theory]
    [InlineData("0", "DoT")]
    [InlineData("2ED", "Boss")]
    public void IncomingTicksKeepDamageWithoutInventingASource(string status, string attacker)
    {
        var at = DateTimeOffset.UnixEpoch;
        var details = new EncounterDetailTracker();
        details.StartEncounter(Party);
        details.ObserveRawLine(at,
            $"24|{at:O}|10000001|Caster|DoT|{status}|64|500|500|0|0|||0|0|0|0|40000001|Boss|0", Party);
        var row = Assert.Single(details.BuildSnapshot(EncounterMode.DutyAttempt).ActionSummaries);
        Assert.Equal(100, row.TotalDamage);
        Assert.Equal(attacker, row.CounterpartyName);
    }

    private static void Tick(EffectiveDamageLedger ledger, DateTimeOffset at, int amount, int hp = 500)
        => ledger.ObserveRawLine(at, $"24|{at:O}|40000001|Target|DoT|0|{amount:X}|{hp}|500|0|0|||0|0|0|0|10000001|Caster|0");

    private static void Estimate(EffectiveDamageLedger ledger, DateTimeOffset at, int player, int amount)
    {
        var actor = Party[player];
        ledger.ObserveNormalizedDamage(new(at, actor.EntityId.ToString("X8"), actor.Name, "",
            "40000001", "Target", "Dot (*)", amount, true, true, false), Party);
    }

    private static void RemoveEffect(EffectiveDamageLedger ledger, DateTimeOffset at,
        string source = "10000002", string target = "40000001", string effect = "Dot")
        => ledger.ObserveRawLine(at, $"30|{at:O}|123|{effect}|0.00|{source}|Player|{target}|Target|00|0|0|");

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void FirstTickSurvivesRemovalBeforeTheEncounterCallback(int delay)
    {
        var ledger = new EffectiveDamageLedger();
        ledger.SetPeriodicEffects(new(_ => 30));
        var at = DateTimeOffset.UnixEpoch;
        ledger.ObserveRawLine(at, $"26|{at:O}|A2|Thunder|18.00|10000001|Caster|40000001|Target|00|0|0|");
        at = at.AddSeconds(delay);
        Tick(ledger, at, 22, 19);
        ledger.ObserveRawLine(at, $"30|{at:O}|A2|Thunder|0.00|10000001|Caster|40000001|Target|00|0|0|");
        ledger.StartEncounter(Party);
        Assert.Equal(19, ledger.GetSnapshot().OwnerDamage);
    }

    [Theory]
    [InlineData(false, 35)]
    [InlineData(true, 0)]
    public void PlayerTargetTicksUseActualPartyMembership(bool friendly, long expected)
    {
        ActPlayerIdentity[] roster = friendly ? Party : [Party[0]];
        var ledger = new EffectiveDamageLedger((source, target) => ParserScopePolicy.IsHostileTarget(source, target, roster));
        ledger.SetPeriodicEffects(new(_ => 30));
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        ledger.ObserveRawLine(at, $"26|{at:O}|A2|Thunder|18.00|10000001|Caster|10000002|Healer|00|0|0|");
        ledger.ObserveRawLine(at, $"24|{at:O}|10000002|Healer|DoT|0|16|200|500|0|0|||0|0|0|0|10000001|Caster|0");
        ledger.ObserveRawLine(at, $"24|{at:O}|10000002|Healer|DoT|2ED|D|178|500|0|0|||0|0|0|0|10000001|Caster|0");
        roster = friendly ? [Party[0]] : Party;
        Assert.Equal(expected, ledger.GetSnapshot().OwnerDamage);
    }

    [Theory]
    [InlineData(0, "40000001", 478, "40900000", "10000002", 22)]
    [InlineData(3, "40000001", 478, "40900000", "10000002", 22)]
    [InlineData(20, "40000001", 478, "40900000", "10000002", 0)]
    [InlineData(-1, "40000001", 478, "40900000", "10000002", 0)]
    [InlineData(1, "40000002", 478, "40900000", "10000002", 0)]
    [InlineData(1, "40000001", 477, "40900000", "10000002", 0)]
    [InlineData(1, "40000001", 478, "7FC00000", "10000002", 0)]
    [InlineData(1, "40000001", 478, "40900000", "E0000000", 0)]
    public void FirstTickRequiresAMatchingStatusList(int delay, string target, int hp, string duration, string caster, int expected)
    {
        var at = DateTimeOffset.UnixEpoch;
        var ledger = new EffectiveDamageLedger(resolveStatusName: _ => "Thunder");
        ledger.SetPeriodicEffects(new(id => id == 0xA2 ? 30 : 0));
        Tick(ledger, at, 22);
        var time = at.AddMilliseconds(delay);
        var list = $"38|{time:O}|{target}|Target|0064641F|{hp}|500|0|0|||0|0|0|0|0|0|0|3200A2|{duration}|{caster}|deadbeef";
        Assert.True(ParsedLogLine.IsCombatInput(list));
        ledger.ObserveRawLine(time, list);
        ledger.StartEncounter(Party);
        ledger.ObserveRawLine(time, list);
        // A subsequent application by another caster cannot claim the preceding tick.
        ledger.ObserveRawLine(time, $"26|{time:O}|A2|Thunder|18.00|10000001|Caster|40000001|Target|00|0|0|");
        var result = ledger.GetSnapshot();
        Assert.Equal(expected, result.OwnerDamage);
        Assert.Equal(expected, result.OwnerTotals.GetValueOrDefault("10000002"));
        if (expected > 0)
        {
            var events = new List<EffectiveDamageEvent>();
            ledger.CopyCommittedEvents(0, events);
            Assert.Equal("Thunder (*)", Assert.Single(events).AbilityName);
        }
    }

    [Theory]
    [InlineData(true, 22)]
    [InlineData(false, 0)]
    public void UnnamedCasterStillUsesTheConfiguredScope(bool include, int expected)
    {
        var at = DateTimeOffset.UnixEpoch;
        var ledger = new EffectiveDamageLedger((source, _) => include && source == "10000002", waitForPlayerIdentity: true);
        ledger.SetPeriodicEffects(new(_ => 30));
        ledger.StartEncounter([Party[0]]);
        ledger.ObserveRawLine(at, $"26|{at:O}|A2|Thunder|18.00|10000002||40000001|Target|00|0|0|");
        Tick(ledger, at, 22);
        ledger.Advance(at.AddSeconds(3));
        Assert.Equal(0, ledger.GetSnapshot().OwnerDamage);
        ledger.PrepareFinalSnapshot(Party);
        ledger.PrepareFinalSnapshot(Party);
        Assert.Equal(expected, ledger.GetSnapshot().OwnerTotals.GetValueOrDefault("10000002"));
    }

    [Theory]
    [InlineData("10000003", 55679, 2000)]
    [InlineData("10000003", 55678, 0)]
    [InlineData("40000003", 55679, 0)]
    public void StatusAtTickCanIncludeOnePlayerRegenStep(string target, int after, long expected)
    {
        var at = DateTimeOffset.UnixEpoch;
        var ledger = new EffectiveDamageLedger((_, _) => true);
        ledger.SetPeriodicEffects(new(id => id == 0xBDE ? 5000 : 0));
        ledger.StartEncounter(Party);
        ledger.ObserveRawLine(at, $"24|{at:O}|{target}|Enemy|DoT|0|7D0|56389|64500|0|0|||0|0|0|0|E0000000||0");
        var time = at.AddMilliseconds(3);
        ledger.ObserveRawLine(time, $"38|{time:O}|{target}|Enemy|0064641F|{after}|64500|0|0|||0|0|0|0|0|0|0|BDE|3C23D70A|10000001|0");
        Assert.Equal(expected, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void PlayerHealingAndRespawnRefreshTheDamageCap()
    {
        var at = DateTimeOffset.UnixEpoch;
        var ledger = new EffectiveDamageLedger((_, _) => true);
        ledger.StartEncounter(Party);
        void Damage(int amount, int hp)
        {
            ledger.ObserveRawLine(at, $"24|{at:O}|10000003|Opponent|DoT|2ED|{amount:X}|{hp}|10000|0|0|||0|0|0|0|10000001|Caster|0");
            at = at.AddSeconds(3);
        }
        Damage(46, 100);
        ledger.ObserveRawLine(at, $"37|{at:O}|10000003|Opponent|ABCD|6160|10000");
        Damage(1732, 54);
        ledger.ObserveRawLine(at, $"37|{at:O}|10000003|Opponent|BCDE|40|10000");
        Damage(300, 4428);
        ledger.ObserveRawLine(at, $"25|{at:O}|10000003|Opponent|10000001|Caster");
        ledger.ObserveRawLine(at, $"03|{at:O}|10000003|Opponent|19|64|00000000|00||0|0|10000|10000");
        Damage(500, 10000);
        ledger.ObserveStatusHp(at, $"38|{at:O}|10000003|Opponent|0064641F|2831|10000|0|0");
        Damage(5169, 4121);
        var entries = new List<EffectiveDamageEvent>();
        ledger.PrepareFinalSnapshot();
        ledger.CopyCommittedEvents(0, entries);
        Assert.Equal(new long[] { 46, 1732, 40, 500, 4121 }, entries.Select(e => e.Amount));
    }

    [Theory]
    [InlineData(41415, 3675)]
    [InlineData(41414, 0)]
    public void MissingHealthRequiresAMatchingSpawnAndStatusList(int hp, int expected)
    {
        var at = DateTimeOffset.UnixEpoch;
        var ledger = new EffectiveDamageLedger((_, _) => true);
        ledger.StartEncounter(Party);
        ledger.ObserveRawLine(at, $"24|{at:O}|10000003|Opponent|DoT|2ED|E5B|||0|0|||0|0|0|0|10000001|Caster|0");
        ledger.ObserveRawLine(at, $"03|{at:O}|10000003|Opponent|19|64|00000000|00||0|0|45090|52500");
        ledger.ObserveStatusHp(at, $"38|{at:O}|10000003|Opponent|0064641F|{hp}|52500|0|0");
        Assert.Equal(expected, ledger.GetSnapshot().OwnerDamage);
    }

    [Theory]
    [InlineData(5, 99)]
    [InlineData(101, 1)]
    public void TrackedEffectsKeepTheSameSharesRegardlessOfSimulatedTicks(int first, int second)
    {
        var ledger = new EffectiveDamageLedger();
        ledger.SetPeriodicEffects(new(id => id switch { 0xA1 => 45, 0xA2 => 30, _ => 0 }));
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        ledger.ObserveRawLine(at, $"26|{at:O}|A1|Thunder|18.00|10000001|Caster|40000001|Target|00|0|0|");
        ledger.ObserveRawLine(at, $"26|{at:O}|A2|Aero|6.00|10000002|Healer|40000001|Target|00|0|0|");
        at = at.AddSeconds(2);
        Tick(ledger, at, 71);
        ledger.ObserveRawLine(at, $"30|{at:O}|A1|Thunder|0.00|10000001|Caster|40000001|Target|00|0|0|");
        Estimate(ledger, at, 0, first);
        Estimate(ledger, at, 1, second);
        Tick(ledger, at.AddSeconds(3), 22);
        Tick(ledger, at.AddSeconds(6), 80);
        ledger.PrepareFinalSnapshot();
        var events = new List<EffectiveDamageEvent>();
        ledger.CopyCommittedEvents(0, events);
        Assert.Equal(new long[] { 42, 29, 22 }, events.Select(item => item.Amount));
        Assert.Equal(["Thunder (*)", "Aero (*)", "Aero (*)"], events.Select(item => item.AbilityName));
        Assert.All(events, item => Assert.False(item.Critical || item.DirectHit));
        Assert.Equal(93, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void UntrackedPlayersKeepTheirShareAndDeathClearsAllEffectsOnTheTarget()
    {
        var ledger = new EffectiveDamageLedger();
        ledger.SetPeriodicEffects(new(_ => 30));
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        ledger.ObserveRawLine(at, $"26|{at:O}|A1|Thunder|18.00|10000001|Caster|40000001|Target|00|0|0|");
        ledger.ObserveRawLine(at, $"26|{at:O}|A2|Aero|18.00|10000003|Other|40000001|Target|00|0|0|");
        Tick(ledger, at, 50);
        ledger.ObserveRawLine(at, $"25|{at:O}|40000001|Target|10000001|Caster");
        Tick(ledger, at.AddSeconds(3), 40);
        Assert.Equal(25, ledger.GetSnapshot().OwnerDamage);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ExplicitAndSharedDamageAtTheSameInstantKeepTheirOwnSources(bool taggedFirst, bool estimated)
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        void Tagged() => ledger.ObserveRawLine(at,
            $"24|{at:O}|40000001|Target|DoT|2ED|D|500|500|0|0|||0|0|0|0|10000002|Healer|0");
        if (taggedFirst) Tagged();
        Tick(ledger, at, 100);
        if (!taggedFirst) Tagged();
        Estimate(ledger, at, 0, 90);
        if (estimated) Estimate(ledger, at, 1, 13);
        var totals = ledger.GetSnapshot().OwnerTotals;
        Assert.Equal(100, totals["10000001"]);
        Assert.Equal(13, totals["10000002"]);
        var events = new List<EffectiveDamageEvent>();
        ledger.CopyCommittedEvents(0, events);
        Assert.Equal("10000001", Assert.Single(events, item => item.ConfirmsSharedDamageTime).SourceId);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(500, true)]
    public void SharedDamageClockUsesTheConfirmedOwnerAndRespectsHpFloors(int hp, bool confirmsTime)
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        Tick(ledger, at, 100, hp);
        Estimate(ledger, at, 1, 100);
        ledger.PrepareFinalSnapshot();
        var events = new List<EffectiveDamageEvent>();
        ledger.CopyCommittedEvents(0, events);
        var tick = Assert.Single(events);
        Assert.Equal("10000002", tick.SourceId);
        Assert.Equal(confirmsTime, tick.ConfirmsSharedDamageTime);
    }

    [Theory]
    [InlineData(565, 323)]
    [InlineData(331, 29)]
    public void LethalTickCanRecoverTheLastConfirmedEffectFromItsRemoval(int amount, int hp)
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        Tick(ledger, at, 50, hp + 50);
        Estimate(ledger, at, 1, 45);
        at = at.AddMilliseconds(3025);
        Tick(ledger, at, amount, hp);
        RemoveEffect(ledger, at);
        ledger.PrepareFinalSnapshot();
        ledger.PrepareFinalSnapshot();
        var events = new List<EffectiveDamageEvent>();
        ledger.CopyCommittedEvents(0, events);
        Assert.Equal(new long[] { 50, hp }, events.Select(e => e.Amount));
        var last = events[1];
        Assert.Equal(at, last.Timestamp);
        Assert.True(last.IsPeriodic);
        Assert.Equal("Dot (*)", last.AbilityName);
        Assert.Equal("10000002", last.SourceId);
        Assert.Equal("40000001", last.TargetId);
        Assert.Equal(50 + hp, ledger.GetSnapshot().OwnerTotals["10000002"]);
    }

    [Fact]
    public void CurrentEstimateWinsOverDeathRemovalAndSameNameTargetsStaySeparate()
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        Tick(ledger, at, 25, 50);
        Estimate(ledger, at, 1, 25);
        at = at.AddSeconds(3);
        Tick(ledger, at, 40, 25);
        RemoveEffect(ledger, at);
        Estimate(ledger, at, 0, 40);
        ledger.ObserveRawLine(at, $"24|{at:O}|40000002|Target|DoT|0|28|25|500|0|0|||0|0|0|0|10000002|Healer|0");
        RemoveEffect(ledger, at, target: "40000002");
        var totals = ledger.GetSnapshot().OwnerTotals;
        Assert.Equal(25, totals["10000001"]);
        Assert.Equal(25, totals["10000002"]);
    }

    [Theory]
    [InlineData("nonlethal")]
    [InlineData("no-removal")]
    [InlineData("wrong-source")]
    [InlineData("wrong-target")]
    [InlineData("wrong-effect")]
    [InlineData("late-removal")]
    [InlineData("expired")]
    [InlineData("multiple")]
    [InlineData("multiple-removals")]
    [InlineData("new-encounter")]
    public void UnverifiedLastTicksRemainUnassigned(string scenario)
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        Tick(ledger, at, 50, 80);
        Estimate(ledger, at, 1, 30);
        if (scenario == "multiple") Estimate(ledger, at, 0, 20);
        if (scenario == "new-encounter")
        {
            ledger.FinishEncounter();
            ledger.StartEncounter(Party);
        }
        at = at.AddSeconds(scenario == "expired" ? 6 : 3);
        Tick(ledger, at, scenario == "nonlethal" ? 10 : 45, 30);
        if (scenario != "no-removal")
            RemoveEffect(ledger, scenario == "late-removal" ? at.AddMilliseconds(5) : at,
                scenario == "wrong-source" ? "10000001" : "10000002",
                scenario == "wrong-target" ? "40000002" : "40000001",
                scenario == "wrong-effect" ? "Slow" : "Dot");
        if (scenario == "multiple-removals") RemoveEffect(ledger, at, "10000001");
        Assert.Equal(scenario == "new-encounter" ? 0 : 50, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void ExpiringEstimatesAreAppliedBeforePruningOnEveryInputPath()
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        int[] amounts = [9, 22, 25, 22, 23, 22, 21];
        for (var i = 0; i < amounts.Length; i++)
        {
            Tick(ledger, at, amounts[i]);
            Estimate(ledger, at, 1, 9);
            if (i != 0) Estimate(ledger, at, 0, 14);
            at = at.AddSeconds(3);
            if (i % 3 == 0) Assert.True(ledger.Advance(at));
            if (i % 3 == 1) Estimate(ledger, at, 0, 0);
        }

        ledger.PrepareFinalSnapshot();
        var result = ledger.GetSnapshot();
        Assert.Equal(144, result.OwnerDamage);
        Assert.Equal(144, result.SourceDamage);
        Assert.Equal(2, result.OwnerTotals.Count);
        Assert.Equal(144, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void ServerTotalCapsSingleSourceEstimatesAndOverkill()
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        for (var i = 0; i < 4; i++)
        {
            Estimate(ledger, at, 0, 14);
            Tick(ledger, at, 13, 40);
            at = at.AddSeconds(3);
        }
        var events = new List<EffectiveDamageEvent>();
        ledger.PrepareFinalSnapshot();
        ledger.CopyCommittedEvents(0, events);
        Assert.Equal(new long[] { 13, 13, 13, 1 }, events.Select(e => e.Amount));
        Assert.Equal(40, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void FilteredSharesAndUnmatchedTicksAreNotCreditedToOtherPlayers()
    {
        var ledger = new EffectiveDamageLedger((source, _) => source == "10000001");
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        Tick(ledger, at, 22);
        Estimate(ledger, at, 0, 9);
        Estimate(ledger, at, 1, 9);
        Tick(ledger, at.AddSeconds(3), 22);
        Assert.Equal(11, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void OutsideSourceDoesNotInflatePartyDamage()
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var at = DateTimeOffset.UnixEpoch;
        Tick(ledger, at, 39);
        Estimate(ledger, at, 0, 14);
        ledger.ObserveNormalizedDamage(new(at, "10000003", "Other", "",
            "40000001", "Target", "Other (*)", 28, true, false, false), Party);
        var result = ledger.GetSnapshot();
        Assert.Equal(13, result.OwnerDamage);
        Assert.Single(result.OwnerTotals);
    }
}
