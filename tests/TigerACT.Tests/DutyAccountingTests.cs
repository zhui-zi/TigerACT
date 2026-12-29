using TigerACT.ActRuntime;

internal static class DutyAccountingTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 14, 0, 0, TimeSpan.FromHours(8));
    private static readonly HashSet<uint> Duties = [0x4D6];
    private static readonly ActPlayerIdentity Player = new("Alice", "", "BLM", true, false) { EntityId = 0x10000001 };
    private static readonly ActPlayerIdentity Other = new("Bob", "", "SMN", false, false) { EntityId = 0x10000002 };
    private sealed record Scenario(string Name, string[] Lines, long Damage, long Healing, long OtherDamage = 0);

    internal static async Task RunAsync(string root)
    {
        using var periodic = new ImportedPeriodicDamage();
        var failures = new List<string>();
        foreach (var (name, lines, damage, healing, otherDamage) in Cases())
        {
            var path = Path.Combine(root, name + ".log");
            await File.WriteAllLinesAsync(path, lines);
            var pull = (await NetworkLogImporter.ImportFileAsync(path, dutyDamageTerritories: Duties)).Encounters.Single();
            Check("import", pull.Snapshot);
            ActEncounterSnapshot? preview = null;
            using var replay = new LogReplayController((_, _, _, _) => { }, snapshot => preview = snapshot);
            replay.StartFromLines(lines, pull, new LogReplayOptions(0, false, false, true, false, true));
            await replay.WaitForCompletionAsync();
            Check("replay", preview ?? throw new Exception($"No preview for {name}."));
            var exported = Path.Combine(root, name + "-exported.log");
            await NetworkLogImporter.ExportEncounterLogAsync(path, pull, exported);
            Check("export", (await NetworkLogImporter.ImportFileAsync(exported, dutyDamageTerritories: Duties)).Encounters.Single().Snapshot);

            periodic.Reset();
            var totals = FeedLiveTrackers(lines, periodic.Effects, pull.Snapshot, name);
            if (totals != (damage, healing, otherDamage))
                failures.Add($"{name}/live trackers: {totals} expected {(damage, healing, otherDamage)}");

            void Check(string step, ActEncounterSnapshot result)
            {
                if (step != "import") LocalLogTest.VerifyAccounting(pull.Snapshot, result, $"{name}/{step}");
                if (name.StartsWith("boundary-", StringComparison.Ordinal) &&
                    (pull.EndLineNumber != lines.Length - 2 || result.EndTime != Start.AddSeconds(7) ||
                     result.CombatDuration != TimeSpan.FromSeconds(6) || result.TerritoryId != 0x4D6))
                    failures.Add($"{name}/{step} lost the closing time or replayed the next zone.");
                if (name == "healing-after-clear" &&
                    (pull.Outcome != ImportedLogOutcome.Cleared || result.CombatDuration != TimeSpan.FromSeconds(2) ||
                     result.StartTime != Start.AddSeconds(1) || result.EndTime != Start.AddSeconds(8.2)))
                    failures.Add($"{step} mixed elapsed and damage time: {result.StartTime:O} to {result.EndTime:O}, {result.CombatDuration}.");
                if (name == "alliance-list")
                {
                    var snapshot = TigerACT.Parser.ActEncounterMapper.Map(result);
                    long Visible(ParserScope scope) => TigerACT.Meter.MeterService.SelectParsedPlayers(snapshot, scope)
                        .Sum(c => c.TotalDamage);
                    if (result.ParserContext is not { AutoScope: ParserScope.Alliance, PartyMemberIds.Count: 24 } ||
                        Visible(ParserScope.Auto) != 150 || Visible(ParserScope.Party) != 100)
                        failures.Add($"{name}/{step}: alliance and local party membership diverged.");
                }
                var actor = result.Combatants.Single(c => c.IsLocalPlayer);
                var outgoing = result.ActionSummaries.Where(a => a.Kind == ActActionSummaryKind.OutgoingDamage);
                var other = result.Combatants.SingleOrDefault(c => c.Id == "10000002")?.TotalDamage ?? 0;
                if ((actor.TotalDamage, actor.TotalHealing, other) != (damage, healing, otherDamage) ||
                    result.Combatants.Sum(c => c.TotalDamage) != damage + otherDamage ||
                    outgoing.Sum(a => a.TotalDamage) != damage + otherDamage)
                    failures.Add($"{name}/{step}: {(actor.TotalDamage, actor.TotalHealing, other)} expected {(damage, healing, otherDamage)}");
            }
        }
        if (failures.Count > 0) throw new Exception(string.Join(Environment.NewLine, failures));
    }

    private static (long, long, long) FeedLiveTrackers(string[] lines, PeriodicEffectTracker effects,
        ActEncounterSnapshot imported, string scenario)
    {
        ActPlayerIdentity[] observed = [Player];
        ActPlayerIdentity[] party = [Player];
        var damage = new EffectiveDamageLedger((source, target) => ParserScopePolicy.IsHostileTarget(source, target, party));
        damage.SetPeriodicEffects(effects);
        var details = new EncounterDetailTracker();
        var started = false;
        var inCombat = false;
        foreach (var raw in lines)
        {
            if (!NetworkLogImporter.TryParseLogLineHeader(raw, out var type, out var at, out var fields)) continue;
            if (type == "260")
            {
                if (fields[2] == "0" && fields[3] == "0") break;
                inCombat = fields[2] == "1";
            }
            if (type == "33" && (!inCombat || fields[3] != "40000003")) break;
            if (type == "03" && fields[2] == "10000002") observed = [Player, Other];
            if (type == "11") party = fields[3..^1].Contains("10000002") ? observed : [Player];
            if (type == "38" && !damage.NeedsStatusList(at))
            {
                damage.ObserveStatusHp(at, raw);
                continue;
            }
            var line = new ParsedLogLine(at, fields);
            damage.Observe(line, observed);
            details.Observe(line, observed);
            if (started || line.Action is not ({ DamageHitCount: > 0 } or { HasCounter: true })) continue;
            damage.StartEncounter(observed);
            details.StartEncounter(observed);
            started = true;
        }
        damage.PrepareFinalSnapshot();
        var events = new List<EffectiveDamageEvent>();
        damage.CopyCommittedEvents(0, events);
        var skills = events.GroupBy(e => (Owner: e.OwnerId.Length == 0 ? e.SourceId : e.OwnerId, e.AbilityName))
            .ToDictionary(g => g.Key, g => (g.Sum(e => e.Amount), g.Count(), g.Count(e => e.Critical),
                g.Count(e => e.DirectHit), g.Count(e => e.Critical && e.DirectHit), g.Max(e => e.Amount)));
        foreach (var row in imported.ActionSummaries.Where(row => row.Kind == ActActionSummaryKind.OutgoingDamage))
            if (!skills.Remove((row.CombatantId, row.ActionName), out var actual) ||
                actual != (row.TotalDamage, row.Uses, row.Crits, row.DirectHits, row.CriticalDirectHits, row.MaxAmount))
                throw new InvalidDataException($"Live damage for {row.ActionName} differs from {scenario} import.");
        if (skills.Count > 0) throw new InvalidDataException($"Extra live skills in {scenario}.");
        damage.TryResolveDamage(Player, out var total);
        damage.TryResolveDamage(Other, out var other);
        var stats = details.BuildSnapshot(EncounterMode.DutyAttempt).TotalsByCombatant;
        return (total, stats.GetValueOrDefault(Player.CombatantId).TotalHealing, other);
    }

    private static IEnumerable<Scenario> Cases()
    {
        var t = Start;
        string[] header =
        [
            $"01|{t:O}|04D6|Duty|deadbeef", $"02|{t:O}|10000001|Alice|deadbeef",
            $"03|{t:O}|10000001|Alice|19|64|00000000|01|Home|0|0|1000|1000|10000|10000|0|0|0|0|0|0|0|0|deadbeef",
            $"11|{t:O}|1|10000001|deadbeef",
            $"03|{t:O}|40000010|Target|00|64|00000000|00||101|201|1000|1000|0|0|0|0|0|0|0|0|0|0|deadbeef",
        ];
        string Spawn(string job) => $"03|{t:O}|40000011|Helper|{job}|64|10000001|00||102|202|1000|1000|0|0|0|0|0|0|0|0|0|0|deadbeef";
        string Result(int second, int hp) =>
            $"37|{t.AddSeconds(second + 0.1):O}|40000010|Target|{second:X8}|{hp}|1000|10000|10000|0||0|0|0|0|0";
        string Hit(int second, int amount, int hp, bool helper = false, bool inline = true)
        {
            var caster = helper ? "40000011|Helper" : "10000001|Alice";
            var owner = helper && inline ? "10000001|Alice" : "00000000|";
            var heal = helper ? "8004|00320000" : "0|0";
            return $"{(helper ? "22" : "21")}|{t.AddSeconds(second):O}|{caster}|8D|Fire|40000010|Target|" +
                $"03|{amount:X4}0000|{heal}|0|0|0|0|0|0|0|0|0|0|0|0|" +
                $"{hp}|1000|10000|10000|||0|0|0|0|1000|1000|10000|10000|||0|0|0|0|{second:X8}|0|1|{owner}|1|8D|8D|0.60|0|deadbeef";
        }

        var reflected = Hit(1, 100, 1000).Replace("10000001|Alice|8D|Fire|40000010|Target",
                "40000010|Target|8D|Fire|10000001|Alice")
            .Replace("03|00640000|0|0|0|0|0|0|", "03|00640000|4E1C|70000|104|003C2000|710003|003CA000|");
        yield return new("confirmed-counter", [.. header, reflected,
            Result(1, 960).Replace("40000010|Target", "10000001|Alice"), Result(1, 940),
            Hit(2, 70, 940), Result(2, 870)], 130, 60);
        string Combat(double second, int value) => $"260|{t.AddSeconds(second):O}|{value}|0|1|0|deadbeef";
        string Heal(double second) => $"21|{t.AddSeconds(second):O}|10000001|Alice|87|Cure|10000001|Alice|04|00640000";
        string Regen(double second) =>
            $"24|{t.AddSeconds(second):O}|10000001|Alice|HoT|9E|32|900|1000|10000|10000|||0|0|0|0|10000001|Alice|0|1000|10000";
        yield return new("boundary-zone", [.. header, Hit(1, 100, 200), Result(1, 100), Heal(3),
            $"01|{t.AddSeconds(7):O}|0081|Town|deadbeef"], 100, 100);
        yield return new("boundary-director", [.. header, Hit(1, 100, 200), Result(1, 100), Heal(3),
            $"33|{t.AddSeconds(7):O}|80000001|40000001|00|0|0|0|deadbeef"], 100, 100);
        yield return new("healing-before-hit", [.. header, Heal(0.5), Heal(1.6), Hit(3, 100, 200),
            Combat(3.05, 1), Result(3, 100)], 100, 100);
        var petRegen = $"26|{t:O}|9E|Regen|15.00|10000001|Alice|40000011|Helper|00";
        var petTick = $"24|{t.AddSeconds(2):O}|40000011|Helper|HoT|0|32|900|1000|10000|10000|||0|0|0|0|E0000000||0|0|0";
        yield return new("healing-pet-regen", [.. header, Spawn("00"), petRegen, Heal(1.6), petTick,
            Hit(3, 100, 200), Result(3, 100)], 100, 150);
        yield return new("healing-removed-before-hit", [.. header, Spawn("00"), petRegen, petTick,
            $"30|{t.AddSeconds(2.1):O}|9E|Regen|0|10000001|Alice|40000011|Helper|00",
            Hit(3, 100, 200), Result(3, 100)], 100, 50);
        yield return new("healing-repeat-zone", [.. header, Hit(1, 100, 200), Combat(1.05, 1), Result(1, 100),
            $"01|{t.AddSeconds(5):O}|4D6|Duty|deadbeef", Regen(6), Regen(9), Combat(10, 0), Regen(12)], 100, 100);
        yield return new("healing-after-clear", [.. header, Hit(1, 100, 200), Combat(1.05, 1), Result(1, 100),
            $"33|{t.AddSeconds(3):O}|80000001|40000003|00|0|0|0|deadbeef", Heal(4), Regen(5), Regen(8),
            Combat(8.2, 0), Regen(11)], 100, 200);
        yield return new("healing-wipe", [.. header, Hit(1, 100, 200), Combat(1.05, 1), Result(1, 100),
            Regen(2), $"33|{t.AddSeconds(3):O}|80000001|40000005|00|0|0|0|deadbeef", Heal(4), Combat(6, 0)], 100, 50);

        yield return new("owner-companion", [.. header, Spawn("23"), Hit(1, 100, 200), Result(1, 100),
            Hit(2, 80, 100, true), Result(2, 20), Hit(3, 120, 100), Result(3, 0)], 120, 0);
        yield return new("owner-prepull", [.. header, Spawn("00"), Hit(1, 100, 200), Result(1, 100),
            Hit(2, 80, 100, true, false), Result(2, 20)], 180, 50);
        yield return new("owner-inline", [.. header, Hit(1, 100, 200), Result(1, 100),
            Hit(2, 80, 100, true), Result(2, 20)], 180, 50);

        string OtherSpawn(double second) => $"03|{t.AddSeconds(second):O}|10000002|Bob|1B|64|00000000|01|Home|0|0|1000|1000|10000|10000|0|0|0|0|0|0|0|0|deadbeef";
        yield return new("owner-outside-party", [.. header, OtherSpawn(0), Hit(1, 100, 200), Result(1, 100),
            Spawn("00").Replace("10000001", "10000002").Replace($"{t:O}", $"{t.AddSeconds(1.5):O}"),
            Hit(2, 80, 100, true, false), Result(2, 20), OtherSpawn(3)], 100, 0, 80);
        yield return new("owner-only-inline", [.. header, Hit(1, 100, 200), Result(1, 100),
            Hit(2, 80, 100, true).Replace("10000001|Alice", "10000002|Bob"), Result(2, 20)], 100, 0, 80);

        string HitPlayer(string line) => line.Replace("40000010|Target", "10000002|Bob");
        yield return new("friendly-hit", [.. header, OtherSpawn(0), $"11|{t:O}|2|10000001|10000002|deadbeef",
            Hit(1, 100, 200), Result(1, 100), HitPlayer(Hit(2, 80, 100)),
            $"11|{t.AddSeconds(2.05):O}|1|10000001|deadbeef", HitPlayer(Result(2, 20))], 100, 0);
        yield return new("opposing-player", [.. header, OtherSpawn(0), Hit(1, 100, 200), Result(1, 100),
            HitPlayer(Hit(2, 80, 100)), HitPlayer(Result(2, 20))], 180, 0);
        var alliance = new[] { 1 }.Concat(Enumerable.Range(4, 7)).Append(2).Concat(Enumerable.Range(11, 15));
        yield return new("alliance-list", [.. header, OtherSpawn(0),
            $"11|{t:O}|8|{string.Join('|', alliance.Select(id => (0x10000000 + id).ToString("X8")))}|deadbeef00000000",
            Hit(1, 100, 300), Result(1, 200), HitPlayer(Hit(2, 80, 100)), HitPlayer(Result(2, 20)),
            Hit(3, 50, 200).Replace("10000001|Alice", "10000002|Bob"), Result(3, 150),
            $"11|{t.AddSeconds(4):O}|1|10000001|deadbeef"], 100, 0, 50);

        string Apply() => $"26|{t.AddSeconds(1.1):O}|A2|震雷|18.00|10000001|Alice|40000010|Target|00|1000|1000|deadbeef";
        string Tick(int hp) => $"24|{t.AddSeconds(2):O}|40000010|Target|DoT|0|16|{hp}|1000|0|0|||0|0|0|0|10000001|Alice|0|1000|1000|10000|10000|||0|0|0|0|deadbeef";
        yield return new("periodic-gap", [.. header, Hit(1, 100, 200), Result(1, 100), Apply(), Tick(100),
            Hit(5, 10, 78), Result(5, 68)], 132, 0);
        yield return new("periodic-lethal", [.. header, Hit(1, 100, 119), Result(1, 19), Apply(), Tick(19),
            $"30|{t.AddSeconds(2):O}|A2|震雷|0.00|10000001|Alice|40000010|Target|00|0|0|deadbeef"], 119, 0);
        var pool = $"24|{t.AddSeconds(2):O}|10000003|Enemy|DoT|0|47|200|1000|0|0|||0|0|0|0|10000003|Enemy|0|0|0|0|0|deadbeef";
        yield return new("opposing-player-pool", [.. header, OtherSpawn(0), Hit(1, 100, 200), Result(1, 100),
            $"26|{t.AddSeconds(1.1):O}|C11|蛊毒法|12.00|10000001|Alice|10000003|Enemy|00|1000|1000|deadbeef",
            $"26|{t.AddSeconds(1.1):O}|C12|蛊毒|12.00|10000001|Alice|10000003|Enemy|00|1000|1000|deadbeef",
            $"26|{t.AddSeconds(1.2):O}|C70|劫火灭却之术|12.00|10000002|Bob|10000003|Enemy|00|1000|1000|deadbeef",
            pool], 126, 0, 45);
        yield return new("late-caster-name", [.. header, Hit(1, 100, 200), Result(1, 100),
            $"26|{t.AddSeconds(1.2):O}|C70|劫火灭却之术|12.00|10000002||10000003|Enemy|00|1000|1000|deadbeef",
            pool, OtherSpawn(6)], 100, 0, 71);
        var statuses = $"38|{t.AddMilliseconds(2002):O}|10000003|Enemy|0064641F|129|1000|0|0|||0|0|0|0|0|0|0|" +
            "0C11|40900000|10000001|0C12|40900000|10000001|0C70|40800000|10000002|0C70|40800000|10000002|deadbeef";
        yield return new("pool-status-list", [.. header, Hit(1, 100, 200), Result(1, 100), pool, statuses, statuses,
            OtherSpawn(6)], 126, 0, 45);
        yield return new("pool-uncertain-hp", [.. header, Hit(1, 100, 200), Result(1, 100), pool,
            statuses.Replace("|129|", "|188|"), OtherSpawn(6)], 100, 0);
        yield return new("pool-with-healing", [.. header, Hit(1, 100, 200), Result(1, 100),
            $"37|{t.AddSeconds(1.9):O}|10000003|Enemy|00000ABC|300|1000", pool,
            pool.Replace("DoT|0|47", "HoT|0|32"), statuses.Replace("|129|", "|279|"), OtherSpawn(6)], 126, 0, 45);
        yield return new("pool-missing-hp", [.. header, Hit(1, 100, 200), Result(1, 100),
            $"38|{t.AddSeconds(1.9):O}|10000003|Enemy|0064641F|200|1000|0|0",
            pool.Replace("|200|1000|", "|||"), statuses, OtherSpawn(6)], 126, 0, 45);
        foreach (var command in new[] { "40000003", "40000005" })
            yield return new("late-tick-" + command, [.. header, Hit(1, 100, 101), Result(1, 1), Apply(),
                $"33|{t.AddSeconds(1.3):O}|80000001|{command}|00|0|0|0|deadbeef", Tick(1),
                $"260|{t.AddSeconds(3):O}|0|0|deadbeef"], 100, 0);
    }
}
