using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class NetworkActionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly ActPlayerIdentity Player = new("Player", "A", "MCH", true, false) { EntityId = 0x10000001 };
    private static readonly ActPlayerIdentity[] Party = [Player];

    private static ParsedLogLine Action(int second, string effects, string target = "4000000A",
        string packet = "AA01", int hp = 1000, string action = "1234", string type = "22",
        string source = "10000001|Player")
    {
        var fields = Enumerable.Repeat(string.Empty, 47).ToArray();
        $"{type}|time|{source}|{action}|Shot|{target}|Dummy|{effects}".Split('|').CopyTo(fields, 0);
        fields[24] = hp.ToString();
        fields[44] = packet;
        return new ParsedLogLine(Start.AddSeconds(second), fields);
    }

    private static ParsedLogLine Result(int second, string target = "4000000a", string packet = "aa01", int hp = 900)
        => new(Start.AddSeconds(second), $"37|time|{target}|Dummy|{packet}|{hp}");

    [Theory]
    [InlineData("00000000")]
    [InlineData("invalid!")]
    [InlineData("1000001")]
    public void ReusedActorWithoutAnOwnerStopsCreditingTheParty(string missingOwner)
    {
        var ledger = new EffectiveDamageLedger();
        var clock = new EncounterDurationTracker();
        var details = new EncounterDetailTracker();
        ledger.StartEncounter(Party);
        clock.StartEncounter(Start, Party);
        details.StartEncounter(Party);

        void ObservePet(int second, string owner, bool credited)
        {
            var spawn = new ParsedLogLine(Start.AddSeconds(second), $"03|time|4000000b|Pet|00|00|{owner}");
            var action = Action(second, "03|00640000|04|00320000", source: "4000000B|Pet");
            var result = Result(second + 1);
            ledger.Observe(spawn);
            clock.Observe(spawn, Party);
            details.Observe(spawn, Party);
            ledger.Observe(action);
            clock.Observe(action, Party);
            Assert.Equal(credited, details.Observe(action, Party));
            Assert.Equal(credited, ledger.Observe(result));
            Assert.Equal(credited, clock.Observe(result, Party));
        }

        ObservePet(1, "10000001", true);
        ObservePet(3, missingOwner, false);
        Assert.True(ledger.TryResolveDamage(Player, out var damage));
        Assert.Equal(100, damage);
        Assert.Equal(50, details.BuildSnapshot(EncounterMode.DutyAttempt).TotalsByCombatant[Player.CombatantId].TotalHealing);
    }

    [Theory]
    [InlineData(26, 900)]
    [InlineData(45, 777)]
    [InlineData(47, 777)]
    public void DeathRecapUsesTheResultOnlyWhenTheBufferedActionHasAPacketId(int fieldCount, long expectedHp)
    {
        var details = new EncounterDetailTracker();
        var hit = Action(1, "03|00640000", target: "10000001", packet: " aa01 ", source: "4000000B|Boss");
        details.Observe(new ParsedLogLine(hit.Timestamp, hit.Fields[..fieldCount]), Party);
        details.StartEncounter(Party);
        details.ObserveRawLine(Start.AddSeconds(2), "37|time|10000001|Player|AA01|777|1000", Party);
        details.ObserveRawLine(Start.AddSeconds(3), "25|time|10000001|Player|4000000B|Boss", Party);

        var death = Assert.Single(details.BuildSnapshot(EncounterMode.DutyAttempt).DeathEvents);
        Assert.Equal(expectedHp, Assert.Single(death.RecapEvents!).TargetHpAfter);
    }

    [Fact]
    public void OnePacketCanConfirmMultipleTargetsAndSeveralHitsPerTargetOutOfOrder()
    {
        var ledger = new EffectiveDamageLedger();
        var clock = new EncounterDurationTracker();
        var first = Action(1, "2003|00640000|04|00640000|4003|00320000");
        var second = Action(1, "6003|00C80000", target: "4000000B");
        foreach (var line in new[] { first, second })
        {
            Assert.False(ledger.Observe(line));
            Assert.False(clock.Observe(line, Party));
        }
        ledger.StartEncounter(Party);
        clock.StartEncounter(Start, Party);

        var invalidHp = new ParsedLogLine(Start.AddSeconds(2), "37|time|4000000a|Dummy|aa01|bad");
        Assert.False(ledger.Observe(invalidHp));
        Assert.False(clock.Observe(invalidHp, Party));
        Assert.False(ledger.Observe(Result(2, packet: "aa02")));
        Assert.False(clock.Observe(Result(2, target: "4000000c"), Party));
        foreach (var line in new[] { Result(3, "4000000b"), Result(4), Result(6) })
        {
            Assert.True(ledger.Observe(line));
            Assert.True(clock.Observe(line, Party));
        }

        Assert.False(ledger.Observe(Result(7)));
        Assert.False(clock.Observe(Result(7), Party));
        var events = new List<EffectiveDamageEvent>();
        Assert.Equal(3, ledger.CopyCommittedEvents(0, events));
        Assert.Equal(["4000000B", "4000000A", "4000000A"], events.Select(e => e.TargetId));
        Assert.Equal([200L, 100L, 50L], events.Select(e => e.Amount));
        Assert.Equal([(true, true), (true, false), (false, true)], events.Select(e => (e.Critical, e.DirectHit)));
        Assert.All(events, item => Assert.Equal(Start.AddSeconds(1), item.Timestamp));
        Assert.Equal(3, clock.ResolveActorActiveTimeSeconds("10000001"));
        Assert.Equal(3, clock.ResolveDamageMetricDurationSeconds(Start.AddSeconds(20), true));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 5)]
    public void UnconfirmedHitsAdvanceOnlyTheOptedInClock(bool confirmAction, int expectedSeconds)
    {
        var clock = new EncounterDurationTracker();
        var ledger = new EffectiveDamageLedger();
        clock.StartEncounter(Start, Party, confirmAction);
        ledger.StartEncounter(Party);
        foreach (var line in new[] { Action(1, "03|00640000", type: "21"), Action(6, "03|00640000") })
        {
            clock.Observe(line, Party);
            ledger.Observe(line);
        }

        Assert.Equal(expectedSeconds, clock.ResolveDamageMetricDurationSeconds(Start.AddSeconds(20), true));
        Assert.False(ledger.HasActionConfirmation);
        Assert.Equal(0, ledger.CopyCommittedEvents(0, []));
    }

    [Fact]
    public void OneHpFloorHasOneSharedBudgetButTimingStillUsesEachReportedHit()
    {
        var ledger = new EffectiveDamageLedger();
        var clock = new EncounterDurationTracker();
        ledger.StartEncounter(Party);
        clock.StartEncounter(Start, Party);
        var action = Action(1, "03|00640000|03|00640000|03|00640000", hp: 150);
        ledger.Observe(action);
        clock.Observe(action, Party);
        for (var second = 2; second <= 4; second++)
        {
            var result = Result(second, hp: 1);
            Assert.Equal(second < 4, ledger.Observe(result));
            Assert.True(clock.Observe(result, Party));
        }

        var events = new List<EffectiveDamageEvent>();
        ledger.CopyCommittedEvents(0, events);
        Assert.Equal([100L, 50L], events.Select(e => e.Amount));
        Assert.Equal(2, clock.ResolveActorActiveTimeSeconds("10000001"));
    }

    [Theory]
    [InlineData("9076", 0, 0)]
    [InlineData("1D3F", 0, 2)]
    [InlineData("1234", 2, 2)]
    public void GuaranteedDimensionsApplyOncePerPositiveHit(string actionId, int critSamples, int directSamples)
    {
        var estimator = new RaidDpsEstimator();
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        estimator.StartEncounter(Start, Party);
        var action = Action(1, "6003|00640000|6003|00000000|6003|00320000", action: actionId);
        estimator.Observe(action);
        ledger.Observe(action);
        ledger.Observe(Result(2));
        ledger.Observe(Result(3));
        var events = new List<EffectiveDamageEvent>();
        Assert.Equal(2, ledger.CopyCommittedEvents(0, events));
        foreach (var hit in events)
            estimator.ObserveEffectiveDamage(hit, Player);

        var samples = estimator.ResolveHitBaseline("10000001");
        Assert.Equal((critSamples, directSamples), (samples.CriticalSamples, samples.DirectHitSamples));
        estimator.ObserveEffectiveDamage(events[0], Player);
        var after = estimator.ResolveHitBaseline("10000001");
        Assert.Equal((critSamples + 1, directSamples + 1), (after.CriticalSamples, after.DirectHitSamples));
    }

    [Fact]
    public void BufferedActionsRetainAllEightOrderedHitsWithoutDecodingThemAgain()
    {
        var effects = string.Join('|', Enumerable.Range(1, 8).Select(i => $"03|{i:X4}0000"));
        var line = Action(1, effects);
        var buffered = new Queue<ParsedLogLine>();
        line.Buffer(buffered, TimeSpan.FromSeconds(2));
        var decoded = Assert.IsType<DecodedNetworkAction>(line.Action);
        var replay = buffered.Dequeue();
        Assert.Same(decoded, replay.Action);
        Assert.Equal(8, decoded.Hits.Length);
        for (var i = 0; i < 8; i++)
            Assert.Equal(i + 1, decoded.Hits[i].Amount);
        Assert.True(NetworkDamageFallbackParser.TryParse(replay, out var damage));
        Assert.Equal(36, damage.Damage);
        Assert.Null(Result(2).Action);
    }

    [Fact]
    public void FallbackAcceptsPartialPairsAndIgnoresFieldsBeyondTheEighthEffect()
    {
        const string prefix = "21|time|10000001|Player|A1|Shot|40000001|Dummy|";
        Assert.True(NetworkDamageFallbackParser.TryParse(prefix + "2003|00000000|4003|00014001|03", out var hit));
        Assert.Equal((65537L, true, true, 0xA1U), (hit.Damage, hit.IsCritical, hit.IsDirectHit, hit.ActionId));
        var empty = string.Concat(Enumerable.Repeat("00|00|", 7));
        Assert.True(NetworkDamageFallbackParser.TryParse(prefix + empty + "03|00050000|03|12340000", out hit));
        Assert.Equal(5, hit.Damage);
        Assert.False(NetworkDamageFallbackParser.TryParse(prefix + "04|00050000|bad|invalid", out _));
    }
}
