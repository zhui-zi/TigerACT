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
    [InlineData("499", "DDD", true)]
    [InlineData("499", "DDE", true)]
    [InlineData("499", "1234", false)]
    [InlineData("353", "1234", true)]
    [InlineData("353", "5678", false)]
    [InlineData("0", "2222", true)]
    public void GuaranteesRequireMatchingActionOrSheetMetadata(string status, string actionId, bool guaranteed)
    {
        var estimator = new RaidDpsEstimator(id => id == 0x1234, new HashSet<uint> { 0x2222 });
        estimator.StartEncounter(Start, Party);
        estimator.ObserveNetworkLine(Start, $"26|0|{status}|Buff|10|10000001|Player|10000001|Player|00");
        estimator.Observe(Action(1, "6003|00640000", action: actionId));
        estimator.ObserveEffectiveDamage(new EffectiveDamageEvent(Start.AddSeconds(1), "10000001", "Player", "",
            "4000000A", "Dummy", "Shot", 100, true, true, false), Player);
        var sample = estimator.ResolveHitBaseline("10000001");
        Assert.Equal(guaranteed ? 0 : 1, sample.CriticalSamples);
        Assert.Equal(guaranteed ? 0 : 1, sample.DirectHitSamples);
    }

    [Fact]
    public void NetworkAndObservedDeathShareOneCombatantKey()
    {
        var player = Player with { LogActorId = "10000001" };
        var tracker = new EncounterDetailTracker();
        tracker.StartEncounter([player]);
        tracker.ObserveRawLine(Start, "25|0|10000001|Player|4000000A|Dummy", [player]);
        tracker.ObserveObservedDeath(Start.AddSeconds(1), player);
        var death = Assert.Single(tracker.BuildSnapshot(EncounterMode.DutyAttempt).DeathEvents);
        Assert.Equal(player.LogActorId, death.CombatantId);
    }

    [Fact]
    public async Task ExportReplacesFileAndPreservesPrepullFinish()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var path = Path.Combine(root.FullName, "fixture.log");
            var destination = Path.Combine(root.FullName, "pull.log");
            var action = Action(1, "03|00690000");
            action.Fields[1] = action.Timestamp.ToString("O");
            string[] lines =
            [
                $"03|{Start:O}|10000001|Player|1F|64|00000000",
                $"03|{Start:O}|10000002|Dance|26|64|00000000",
                $"26|{Start:O}|839|Standard Finish|30|10000002|Dance|10000001|Player|00",
                string.Join('|', action.Fields),
            ];
            await File.WriteAllLinesAsync(path, lines, token);
            var encounter = Assert.Single(NetworkLogImporter.ImportLines(lines).Encounters);
            Assert.Contains(lines[2], encounter.ContextHeaderLines);
            var attacker = encounter.Snapshot.Combatants.Single(c => c.TotalDamage > 0);
            Assert.Equal(100, attacker.Rdps, 6);
            Assert.Equal(100, attacker.Adps, 6);
            Assert.Equal(100, attacker.Ndps, 6);
            Assert.Equal(5, attacker.RaidBuffReceivedDamage, 6);
            Assert.Equal("10000002", Assert.Single(attacker.RaidBuffBreakdown!).Actor);
            await File.WriteAllTextAsync(destination, "old", token);
            await NetworkLogImporter.ExportEncounterLogAsync(path, encounter, destination, token);
            var exported = await File.ReadAllLinesAsync(destination, token);
            Assert.DoesNotContain("old", exported);
            Assert.All(lines, line => Assert.Contains(line, exported));
        }
        finally { root.Delete(true); }
    }
    [Fact]
    public void ScopeCannotChangeMissingHpInsideAnAction()
    {
        var target = Player with { Name = "Dummy", IsLocalPlayer = false, EntityId = 0x10000003 };
        var line = Action(1, "03|00640000|04|00960000", target: "10000003");
        line.Fields[25] = "1000";
        foreach (var roster in new[] { Party, new[] { Player, target } })
        {
            var details = new EncounterDetailTracker();
            details.StartEncounter(roster);
            details.Observe(line, roster);
            var stats = details.BuildSnapshot(EncounterMode.DutyAttempt).TotalsByCombatant[Player.CombatantId];
            Assert.Equal((150L, 50L), (stats.TotalHealing, stats.TotalOverheal));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CounterAndAttackUseDifferentOwnersHpAndConfirmations(bool counterFirst)
    {
        var target = Player with { Name = "Dummy", IsLocalPlayer = false, EntityId = 0x10000003 };
        ActPlayerIdentity[] both = [Player, target];
        var line = Action(1, "03|00640000|4E1C|70000|104|003C2000|712003|003CA000|04|0050A000", target: "10000003");
        line.Fields[25] = line.Fields[34] = line.Fields[35] = "1000";
        Assert.True(NetworkDamageFallbackParser.TryParse(line, out var hit));
        Assert.Equal((Player.EntityId, 100L, false), (hit.SourceId, hit.Damage, hit.IsCritical));
        Assert.True(NetworkDamageFallbackParser.TryParseCounter(line, out var counter));
        Assert.Equal((target.EntityId, 60L, true), (counter.SourceId, counter.Damage, counter.IsCritical));
        var ledger = new EffectiveDamageLedger((_, _) => true);
        var clock = new EncounterDurationTracker();
        ledger.StartEncounter(both);
        clock.StartEncounter(Start, [target]);
        ledger.Observe(line);
        clock.Observe(line, [target]);
        var attackResult = Result(2, "10000003", hp: 960);
        var counterResult = Result(2, "10000001", hp: 940);
        foreach (var result in counterFirst ? new[] { counterResult, attackResult } : new[] { attackResult, counterResult })
        {
            Assert.True(ledger.Observe(result));
            Assert.Equal(result == counterResult, clock.Observe(result, [target]));
        }
        Assert.False(ledger.Observe(attackResult));
        Assert.False(ledger.Observe(counterResult));
        Assert.True(ledger.TryResolveDamage(Player, out var dealt));
        Assert.True(ledger.TryResolveDamage(target, out var returned));
        Assert.Equal((100L, 60L), (dealt, returned));

        foreach (var roster in new[] { Party, new[] { target }, both })
        {
            var details = new EncounterDetailTracker();
            details.StartEncounter(roster);
            details.Observe(line, roster);
            var snapshot = details.BuildSnapshot(EncounterMode.DutyAttempt);
            foreach (var player in roster)
            {
                var s = snapshot.TotalsByCombatant[player.CombatantId];
                Assert.Equal(player == Player ? (60L, 80L, 80L, 20L) : (100L, 60L, 60L, 0L),
                    (s.TotalDamageTaken, s.TotalHealing, s.TotalHealingTaken, s.TotalOverheal));
            }
            Assert.Equal(roster.Length, snapshot.TotalsByCombatant.Count);
        }
    }

    [Fact]
    public void CounterRequiresItsOwnConfirmationAndCapsAtCasterHp()
    {
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        var line = Action(1, "03|00640000|1C|70000|710003|003CA000", "10000001", source: "4000000A|Boss");
        line.Fields[34] = "25";
        ledger.Observe(line);
        Assert.False(ledger.Observe(Result(2, "10000001")));
        Assert.Equal(0, ledger.GetSnapshot().OwnerDamage);
        Assert.True(ledger.Observe(Result(2, hp: 0)));
        Assert.Equal(25, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void FriendlyHitsDoNotIncreaseDamageAndOpposingPlayersStillCount()
    {
        var ally = Player with { Name = "Ally", IsLocalPlayer = false, EntityId = 0x10000002 };
        var opponent = ally with { Name = "Opponent", EntityId = 0x10000003 };
        ActPlayerIdentity[] roster = [Player, ally];
        var ledger = new EffectiveDamageLedger((source, target) => ParserScopePolicy.IsHostileTarget(source, target, roster));
        ledger.StartEncounter([Player, ally, opponent]);
        ledger.Observe(Action(1, "03|04540000", "10000002"));
        roster = [Player];
        ledger.Observe(Result(2, "10000002"));
        ledger.Observe(Action(3, "03|04240000", "10000001"));
        ledger.Observe(Result(4, "10000001"));
        ledger.Observe(Action(5, "03|00640000", "10000003"));
        ledger.Observe(Result(6, "10000003"));
        Assert.Equal(100, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void ConfirmationKeepsTheAttackersOriginalScopeAcrossRosterChanges()
    {
        var included = true;
        var ledger = new EffectiveDamageLedger((_, _) => included);
        var clock = new EncounterDurationTracker((_, _) => included);
        ledger.StartEncounter(Party);
        clock.StartEncounter(Start, Party);
        foreach (var (second, damage, visible) in new[] { (1, 106, true), (4, 113, true), (7, 115, false) })
        {
            included = visible;
            var action = Action(second, $"03|{damage:X4}0000");
            ledger.Observe(action);
            clock.Observe(action, Party);
            included = second != 4;
            ledger.Observe(Result(second + 1));
            clock.Observe(Result(second + 1), Party);
        }
        Assert.Equal(219, ledger.GetSnapshot().OwnerDamage);
        Assert.Equal(3, clock.ResolveActorActiveTimeSeconds("10000001"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReturningMemberRecoversHitsDuringARosterGapOnlyOnce(bool returnsBeforeConfirmation)
    {
        var healer = Player with { Name = "Healer", IsLocalPlayer = false, EntityId = 0x10000002 };
        ActPlayerIdentity[] full = [Player, healer];
        var roster = full;
        var ledger = new EffectiveDamageLedger((source, target) =>
            ParserScopePolicy.IncludesEvent(ParserScope.Auto, source, target, roster), waitForPlayerIdentity: true);
        ledger.StartEncounter(full);
        var second = 1;
        foreach (var amount in new[] { 106, 113, 115, 108 })
        {
            roster = amount == 113 ? Party : full;
            ledger.Observe(Action(second, $"03|{amount:X4}0000", source: "10000002|Healer"), roster);
            if (returnsBeforeConfirmation) roster = full;
            ledger.Observe(Result(second + 1), roster);
            second += 3;
        }
        ledger.PrepareFinalSnapshot([.. full]);
        Assert.Equal(442, ledger.GetSnapshot().OwnerTotals["10000002"]);
        var events = new List<EffectiveDamageEvent>();
        Assert.Equal(4, ledger.CopyCommittedEvents(0, events));
        Assert.Equal(113, Assert.Single(events, e => e.LateOwner).Amount);
    }

    [Theory]
    [InlineData(ParserScope.Auto, 100)]
    [InlineData(ParserScope.Self, 0)]
    [InlineData(ParserScope.All, 100)]
    public void FirstRosterObservationResolvesPendingCreditOnce(ParserScope scope, int expected)
    {
        var joining = Player with { Name = "Joining", EntityId = 0x10000002, IsLocalPlayer = false };
        var roster = Party;
        var ledger = new EffectiveDamageLedger((source, target) =>
            ParserScopePolicy.IncludesEvent(scope, source, target, roster), waitForPlayerIdentity: true);
        ledger.StartEncounter(roster);
        ledger.Observe(Action(1, "03|00640000", source: "10000002|"));
        ledger.Observe(Result(2));
        ledger.Observe(Action(3, "03|012C0000", source: "10000003|Joining"));
        ledger.Observe(Result(4));
        Assert.Equal(0, ledger.GetSnapshot().OwnerDamage);
        roster = [Player, joining];
        ledger.PrepareFinalSnapshot(roster);
        ledger.PrepareFinalSnapshot([.. roster]);
        Assert.Equal(expected, ledger.GetSnapshot().OwnerDamage);
        ledger.FinishEncounter();
        ledger.StartEncounter([.. roster, joining with { EntityId = 0x10000003 }]);
        Assert.Equal(0, ledger.GetSnapshot().OwnerDamage);
    }

    [Theory]
    [InlineData(47, "10000001", "", 0)]
    [InlineData(48, "1", "10000001", 0)]
    [InlineData(55, "1", "10000001", 100)]
    [InlineData(55, "1", "E0000000", 0)]
    [InlineData(55, "1", "1000001", 0)]
    public void OnlyTheExtendedOwnerFieldIdentifiesAPet(int length, string count, string owner, long expected)
    {
        var action = Action(1, "03|00640000", source: "4000000B|Pet");
        var fields = action.Fields;
        Array.Resize(ref fields, length);
        fields[46] = count;
        if (length > 47) fields[47] = owner;
        var ledger = new EffectiveDamageLedger();
        ledger.StartEncounter(Party);
        ledger.Observe(new ParsedLogLine(action.Timestamp, fields));
        ledger.Observe(Result(2));
        Assert.Equal(expected, ledger.GetSnapshot().OwnerDamage);
    }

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

    [Theory]
    [InlineData(24532, 1, 24532)]
    [InlineData(24531, 1, 23482)]
    [InlineData(24532, 2, 23482)]
    [InlineData(24532, 3, 23482)]
    public void LethalPlayerHitsRespectAnObservedRegenStepButNeverOverrideANewerResult(
        int atCast, int hpUpdateSecond, int expected)
    {
        var ledger = new EffectiveDamageLedger((_, _) => true);
        ledger.StartEncounter(Party);
        const string target = "10000002";
        var shot = Action(2, "03|99200000", target, hp: atCast);
        shot.Fields[25] = "52500";
        var hp = Result(hpUpdateSecond, target, "HEAL", 23482);
        if (hpUpdateSecond <= 2) ledger.Observe(hp);
        ledger.Observe(new ParsedLogLine(shot.Timestamp, shot.Fields));
        if (hpUpdateSecond > 2) ledger.Observe(hp);
        ledger.Observe(Result(4, target, hp: 0));
        Assert.Equal(expected, ledger.GetSnapshot().OwnerDamage);
    }

    [Fact]
    public void OneHpFloorSharesTheSameBudgetForDamageAndTiming()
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
            Assert.Equal(second < 4, clock.Observe(result, Party));
        }

        var events = new List<EffectiveDamageEvent>();
        ledger.CopyCommittedEvents(0, events);
        Assert.Equal([100L, 50L], events.Select(e => e.Amount));
        Assert.Equal(1, clock.ResolveActorActiveTimeSeconds("10000001"));
    }

    [Theory]
    [InlineData("4051", 0, 0)]
    [InlineData("404F", 0, 0)]
    [InlineData("6499", 0, 0)]
    [InlineData("905F", 0, 0)]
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
        Assert.Equal(8, decoded.DamageHitCount);
        Assert.Equal(8, decoded.Effects.Length);
        for (var i = 0; i < 8; i++)
            Assert.Equal(i + 1, decoded.Effects[i].Amount);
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

    [Fact]
    public void RecapFreezesVictimAndAttackerDefensesAtImpact()
    {
        var tracker = new EncounterDetailTracker();
        tracker.StartEncounter(Party);
        tracker.ObserveRawLine(Start, "26|0|AB|Rampart|10|10000001|Player|10000001|Player", Party);
        tracker.ObserveRawLine(Start, "26|0|AC|Reprisal|10|10000001|Player|4000000A|Boss", Party);
        tracker.ObserveRawLine(Start, "26|0|AD|Addle|1|10000001|Player|4000000A|Boss", Party);
        tracker.Observe(Action(2, "0003|00640000", "10000001", source: "4000000A|Boss"), Party);
        tracker.ObserveRawLine(Start.AddSeconds(3), "30|0|AB|Rampart|0|10000001|Player|10000001|Player", Party);
        tracker.Observe(Action(4, "0003|00640000", "10000001", source: "4000000A|Boss"), Party);
        tracker.ObserveObservedDeath(Start.AddSeconds(5), Player);
        var death = Assert.Single(tracker.BuildSnapshot(EncounterMode.DutyAttempt).DeathEvents);
        Assert.Equal(["Rampart", "Reprisal"], death.RecapEvents![0].ActiveMitigations);
        Assert.Equal(["Reprisal"], death.RecapEvents[1].ActiveMitigations);
    }
}
