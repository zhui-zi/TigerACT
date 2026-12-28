using System.Reflection;
using System.Runtime.CompilerServices;
using Advanced_Combat_Tracker;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.Plugin;
using Newtonsoft.Json;
using TigerACT.Core.State;
using TigerACT.Encounters;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Storage;
using TigerACT.Parser;
using SwingType = FFXIV_ACT_Plugin.Parse.SwingType;

internal static class EncounterResetSmokeTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 21, 12, 0, 0, TimeSpan.Zero);
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run()
    {
        RuntimeBoundaries();
        Console.WriteLine("Statistics reset: independent ACT statistics, extension lifecycle and finalization lock order passed.");
    }

    private static void RuntimeBoundaries()
    {
        var previous = ActGlobals.oFormActMain;
        ActGlobals.Init();
        var form = (FormActMain)RuntimeHelpers.GetUninitializedObject(typeof(FormActMain)); GC.SuppressFinalize(form);
        ActGlobals.oFormActMain = form;
        typeof(FormActMain).GetField("inCombat", Flags)!.SetValue(form, true);
        Advanced_Combat_Tracker.Resources.NotActMainFormatter.SetupEnvironment();
        var inCombat = true;
        var partyContinues = false;
        ActPlayerIdentity[] roster = [new("Self", "", "PLD", true, false)];
        try
        {
            using var runtime = new SelfHostedActRuntime(null!, DispatchProxy.Create<IPluginLog, MeterRuntimeLogProxy>(), null!,
                () => true, () => "Self", () => roster, () => null, null!, DispatchProxy.Create<IFramework, NoOpPluginLogProxy>(), null!,
                () => new(134, 0, EncounterMode.DutyAttempt, inCombat, false, false), null!, null!, null!, _ => null,
                () => partyContinues, _ => new(), () => new Dictionary<string, HtmlOverlayWindowSettings>(), () => { },
                () => false, (_, _) => false, getEncounterResetOptions: () => new(EncounterResetMode.AfterCombat, 5));
            var snapshots = new List<(ActEncounterSnapshot Data, bool Finished)>();
            var pluginEvents = new List<bool>(); var resets = 0;
            runtime.EncounterChanged += (data, finished) => snapshots.Add((data, finished));
            runtime.PluginCombatStateChanged += pluginEvents.Add;
            runtime.StatisticsReset += _ => resets++;
            runtime.UpdateFrameworkState(At);
            var original = new EncounterData("Self", "Boss room", null!);
            original.StartTimes.Add(At.LocalDateTime); original.Active = true;
            void Hit(int seconds, long damage, int swingType = 2)
            {
                var swing = new MasterSwing(swingType, false, damage, At.AddSeconds(seconds).LocalDateTime, seconds, "Hit", "Self", "damage", "Boss");
                original.AddCombatAction(swing);
                typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatAction", Flags)!.Invoke(runtime, [false, new CombatActionEventArgs(swing)]);
                Check(ReferenceEquals(swing.ParentEncounter, original), "Statistics changed the shared ACT action's owner.");
            }
            Hit(0, 100); Hit(2, 200); runtime.UpdateFrameworkState(At.AddSeconds(2));
            var firstId = snapshots[^1].Data.Id;
            inCombat = false; runtime.UpdateFrameworkState(At.AddSeconds(3));
            partyContinues = true; runtime.UpdateFrameworkState(At.AddSeconds(10));
            Check(resets == 0, "Local death reset the surviving party's statistics.");
            partyContinues = false; runtime.UpdateFrameworkState(At.AddSeconds(11));
            var eventsBeforeReset = pluginEvents.Count;
            runtime.UpdateFrameworkState(At.AddSeconds(16));
            Check(resets == 1 && snapshots[^1].Finished && snapshots[^1].Data.Combatants.Single().TotalDamage == 300,
                "Timeout failed to finish the first statistics segment.");
            Check(pluginEvents.Count == eventsBeforeReset && form.InCombat && original.Active,
                "A statistics timeout changed shared ACT combat state or sent an extension combat event.");
            inCombat = true; runtime.UpdateFrameworkState(At.AddSeconds(17));
            Hit(18, 50); Hit(20, 25);
            var next = snapshots[^1].Data.Combatants.Single();
            Check(snapshots[^1].Data.Id != firstId && next.TotalDamage == 75 && next.HighestDamage == 50 && next.DamageHits == 2,
                $"The new segment reused prior totals, hit maxima or counts: {JsonConvert.SerializeObject(next)}.");
            Check(original.Items["SELF"].Damage == 375 && pluginEvents.All(finished => !finished), "Reset mutated original ACT data or ended an extension encounter.");
            var encounterLock = typeof(SelfHostedActRuntime).GetField("encounterSync", Flags)!.GetValue(runtime)!;
            Exception? endFailure = null;
            var ending = new Thread(() =>
            {
                try { typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatEnd", Flags)!.Invoke(runtime, [original]); }
                catch (Exception ex) { endFailure = ex; }
            }) { IsBackground = true };
            bool lockOrderCorrect;
            lock (form.AfterCombatActionDataLock)
            {
                ending.Start();
                Check(SpinWait.SpinUntil(() => (ending.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(2)),
                    "ACT end did not reach the held action-data lock.");
                // A snapshot already owns ActionDataLock; its next encounter lock
                // must stay available while the end callback waits on that snapshot.
                lockOrderCorrect = Monitor.TryEnter(encounterLock, TimeSpan.FromMilliseconds(200));
                if (lockOrderCorrect) Monitor.Exit(encounterLock);
            }
            Check(ending.Join(TimeSpan.FromSeconds(2)), "The real ACT end deadlocked with a snapshot reader.");
            if (endFailure is not null) throw endFailure;
            Check(lockOrderCorrect, "Private ACT finalization inverted the snapshot lock order.");
            Check(pluginEvents.Count(finished => finished) == 1 && snapshots[^1].Finished && snapshots[^1].Data.Combatants.Single().TotalDamage == 75,
                "The real ACT end was lost or duplicated after a statistics reset.");

            roster = [roster[0] with { EntityId = 0x10000001 }];
            runtime.UpdateFrameworkState(At.AddSeconds(30));
            VerifyLimitBreakFallback(runtime, roster[0], snapshots);
            VerifyHealingSnapshots(runtime, snapshots);
            VerifyHitCounts(runtime, snapshots);
            VerifyConfirmedHits(runtime, snapshots);
            var parserRoster = roster;
            roster =
            [
                roster[0] with { Job = "DNC" },
                new("Alex", "A", "SMN", false, false) { EntityId = 0x10000002 },
                new("Alex", "B", "BLM", false, false) { EntityId = 0x10000003 },
            ];
            VerifySameNameRaidDamage(runtime, snapshots, roster);
            VerifyParserSwings(parserRoster);
        }
        finally { ActGlobals.oFormActMain = previous; }
    }

    private static void VerifySameNameRaidDamage(SelfHostedActRuntime runtime,
        List<(ActEncounterSnapshot Data, bool Finished)> snapshots, ActPlayerIdentity[] party)
    {
        var start = At.AddSeconds(145);
        runtime.UpdateFrameworkState(start);
        var fight = new EncounterData("Self", "Boss room", null!) { Active = true };
        fight.StartTimes.Add(start.LocalDateTime);
        void Log(int offset, int type, string body)
        {
            var at = start.AddSeconds(offset);
            var line = new LogLineEventArgs($"{type}|{at:O}|{body}", type, at.LocalDateTime, "Boss room", true);
            typeof(SelfHostedActRuntime).GetMethod("OnBeforeLogLineRead", Flags)!.Invoke(runtime, [false, line]);
        }

        void Hit(int second, ActPlayerIdentity player, int damage)
        {
            var swing = new MasterSwing(2, false, damage, start.AddSeconds(second).LocalDateTime, second,
                "Hit", player.DisplayName, "damage", "Boss");
            fight.AddCombatAction(swing);
            typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatAction", Flags)!
                .Invoke(runtime, [false, new CombatActionEventArgs(swing)]);
            var fields = Enumerable.Repeat(string.Empty, 44).ToArray();
            $"{player.EntityId:X8}|{player.Name}|AB|Hit|40000010|Boss|03|{damage:X4}0000".Split('|').CopyTo(fields, 0);
            fields[22] = "100000";
            fields[42] = $"12{second:X2}";
            Log(second, 21, string.Join('|', fields));
            Log(second, 37, $"40000010|Boss|{fields[42]}|80000");
        }

        Hit(0, party[2], 10000);
        Hit(1, party[0], 1000);
        Log(2, 26, "839|Standard Finish|30|10000001|Self|10000002|Alex|00");
        Hit(10, party[1], 10500);
        typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatEnd", Flags)!.Invoke(runtime, [fight]);
        var result = snapshots[^1].Data;
        foreach (var rows in new[] { result.Combatants, result.ParsedPlayers! })
        {
            var players = rows.ToDictionary(row => row.Name);
            Check(players.Count == 3 && players["Alex@A"].TotalDamage == 10500 &&
                  players["Alex@B"].TotalDamage == 10000 && players["Self"].TotalDamage == 1000,
                "Same-name combatants lost damage before rDPS attribution.");
            Check(Math.Abs(players["Alex@A"].Rdps - 1000) < 0.01 &&
                  Math.Abs(players["Alex@B"].Rdps - 1000) < 0.01 &&
                  Math.Abs(players["Self"].Rdps - 150) < 0.01,
                $"Cross-world rDPS attribution mismatch: {JsonConvert.SerializeObject(rows)}.");
        }
    }

    private static void VerifyParserSwings(ActPlayerIdentity[] roster)
    {
        var previousBlockIsHit = ActGlobals.blockIsHit;
        try
        {
            FFXIV_ACT_Plugin.ACT_UIMods.UpdateACTTables(false);
            var self = roster[0];
            var details = new EncounterDetailTracker();
            var ledger = new EffectiveDamageLedger();
            details.StartEncounter(roster);
            ledger.StartEncounter(roster);
            var fight = new EncounterData("Self", "Field", null!) { Active = true };
            fight.StartTimes.Add(At.LocalDateTime);
            void Swing(SwingType type, int amount, bool heal = false)
            {
                var swing = new MasterSwing((int)type, false, amount, At.LocalDateTime, (int)type,
                    type.ToString(), "Self", heal ? "healing" : "damage", heal ? "Self" : "Target");
                fight.AddCombatAction(swing);
                details.ObserveCombatAction(swing, roster, self, heal ? self : null);
                ledger.ObserveCombatAction(swing, roster, self, heal ? self : null);
            }

            ledger.ObserveRawLine(At, $"24|{At:O}|40000001|Target|DoT|0|1E|900|1000|0|0|||0|0|0|0|10000001|Self|0");
            Swing(SwingType.Autoattack, 70);
            ActGlobals.blockIsHit = true;
            Swing(SwingType.Autoattack, 0);
            ActGlobals.blockIsHit = false;
            Swing(SwingType.Autoattack, 0);
            Swing(SwingType.Autoattack, -1);
            Swing(SwingType.Damage, 200);
            Swing(SwingType.DoT, 30);
            Swing(SwingType.Action, 100);
            Swing(SwingType.Healing, 40, true);
            Swing(SwingType.HoT, 20, true);
            Swing(SwingType.Status, 100, true);
            var rows = details.BuildSnapshot(EncounterMode.OpenWorld).ActionSummaries;
            var damage = rows.Where(row => row.Kind == ActActionSummaryKind.OutgoingDamage).ToArray();
            Check(damage.Length == 3 && damage.Sum(row => row.TotalDamage) == 300 &&
                  fight.Items["SELF"].Damage == 300, "ACT field damage and skill totals diverged.");
            Check(damage.Single(row => row.ActionName == "Autoattack") is
                { Uses: 2, MinAmount: 0, MaxAmount: 70 }, "Blocked hits and misses were counted incorrectly.");
            Check(rows.Where(row => row.Kind == ActActionSummaryKind.OutgoingHealing).Sum(row => row.TotalHealing) == 60,
                "Non-healing parser events entered the healing breakdown.");
            var events = new List<EffectiveDamageEvent>();
            ledger.PrepareFinalSnapshot();
            ledger.CopyCommittedEvents(0, events);
            Check(events is [{ IsPeriodic: true, Amount: 30, AbilityName: "DoT" }],
                "Direct attacks or non-damage actions changed the shared tick.");
        }
        finally
        {
            ActGlobals.blockIsHit = previousBlockIsHit;
            Advanced_Combat_Tracker.Resources.NotActMainFormatter.SetupEnvironment();
        }
    }

    private static void VerifyHitCounts(SelfHostedActRuntime runtime,
        List<(ActEncounterSnapshot Data, bool Finished)> snapshots)
    {
        var start = At.AddSeconds(90);
        runtime.UpdateFrameworkState(start);
        var fight = new EncounterData("Self", "Boss room", null!) { Active = true };
        fight.StartTimes.Add(start.LocalDateTime);
        for (var i = 0; i < 14; i++)
        {
            var swing = new MasterSwing(2, i < 4, 50, start.AddSeconds(i).LocalDateTime, i,
                "Hit", "Self", "damage", "Boss");
            swing.Tags["DirectHit"] = i < 3;
            fight.AddCombatAction(swing);
            var outgoing = fight.Items["SELF"].Items[CombatantData.DamageTypeDataOutgoingDamage];
            // Simulate an aggregate read before the parser publishes the swing list.
            foreach (var aggregate in outgoing.Items.Values)
            {
                var swings = aggregate.Items.ToArray();
                aggregate.Items.Clear();
                _ = aggregate.Hits;
                _ = aggregate.CritHits;
                aggregate.Items.AddRange(swings);
            }
            typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatAction", Flags)!
                .Invoke(runtime, [false, new CombatActionEventArgs(swing)]);
        }
        typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatEnd", Flags)!.Invoke(runtime, [fight]);
        var result = snapshots[^1].Data;
        foreach (var member in result.Combatants.Concat(result.ParsedPlayers!))
            Check(member is { DamageHits: 14, CriticalHits: 4, DirectHits: 3, CriticalDirectHits: 3 },
                "Hit rates must use the same swing list in party and parser snapshots.");
        Check(snapshots[^1].Finished && result.Combatants.Count == 1 && result.ParsedPlayers!.Count == 1,
            "The final hit snapshot is missing.");
    }

    private static void VerifyConfirmedHits(SelfHostedActRuntime runtime,
        List<(ActEncounterSnapshot Data, bool Finished)> snapshots)
    {
        var start = At.AddSeconds(125);
        runtime.UpdateFrameworkState(start);
        var fight = new EncounterData("Self", "Boss room", null!) { Active = true };
        fight.StartTimes.Add(start.LocalDateTime);
        var ledger = (EffectiveDamageLedger)typeof(SelfHostedActRuntime).GetField("effectiveDamageLedger", Flags)!.GetValue(runtime)!;
        for (var i = 0; i < 2; i++)
        {
            var at = start.AddSeconds(i);
            var name = i == 0 ? "Confirmed" : "Pending";
            var swing = new MasterSwing(2, i == 0, i == 0 ? 100 : 500, at.LocalDateTime, i, name, "Self", "damage", "Boss");
            fight.AddCombatAction(swing);
            typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatAction", Flags)!
                .Invoke(runtime, [false, new CombatActionEventArgs(swing)]);
            var fields = Enumerable.Repeat(string.Empty, 46).ToArray();
            $"21|time|10000001|Self|AB|{name}|40000010|Boss|6003|{(i == 0 ? 100 : 500):X4}0000".Split('|').CopyTo(fields, 0);
            fields[24] = "65";
            fields[44] = $"123{i}";
            ledger.Observe(new ParsedLogLine(at, fields));
            if (i == 0) ledger.ObserveRawLine(at, "37|time|40000010|Boss|1230|0");
        }
        typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatEnd", Flags)!.Invoke(runtime, [fight]);
        var result = snapshots[^1].Data;
        foreach (var member in result.Combatants.Concat(result.ParsedPlayers!))
            Check(member is { TotalDamage: 65, DamageHits: 1, CriticalHits: 1, DirectHits: 1, CriticalDirectHits: 1,
                HighestDamage: 65, HighestDamageAction: "Confirmed" }, "Unconfirmed or excess damage affected duty hit statistics.");
        Check(result.ActionSummaries.Single(s => s.Kind == ActActionSummaryKind.OutgoingDamage) is
            { TotalDamage: 65, Uses: 1, Crits: 1, DirectHits: 1, CriticalDirectHits: 1, MaxAmount: 65 },
            "Confirmed duty hit statistics diverged from skill details.");
    }

    private static void VerifyHealingSnapshots(SelfHostedActRuntime runtime,
        List<(ActEncounterSnapshot Data, bool Finished)> snapshots)
    {
        foreach (var raw in new[] { false, true })
        {
            var start = At.AddSeconds(raw ? 60 : 40);
            runtime.UpdateFrameworkState(start);
            var fight = new EncounterData("Self", "Boss room", null!) { Active = true };
            fight.StartTimes.Add(start.LocalDateTime);
            void Swing(int offset, int type, long amount, string target)
            {
                var swing = new MasterSwing(type, false, amount, start.AddSeconds(offset).LocalDateTime,
                    offset, "Skill", "Self", type == 3 ? "healing" : "damage", target);
                fight.AddCombatAction(swing);
                typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatAction", Flags)!
                    .Invoke(runtime, [false, new CombatActionEventArgs(swing)]);
            }

            Swing(0, 2, 100, "Boss");
            if (raw)
            {
                var at = start.AddSeconds(1);
                var tick = $"24|{at:O}|10000001|Self|HoT|9E|1F4|800|1000|0|0|||0|0|0|0|10000001|Self|0";
                typeof(SelfHostedActRuntime).GetMethod("OnBeforeLogLineRead", Flags)!
                    .Invoke(runtime, [false, new LogLineEventArgs(tick, 24, at.LocalDateTime, "Boss room", true)]);
            }
            Swing(1, 3, 900, "Self");
            Swing(2, 2, 100, "Boss");
            Check(fight.Items["SELF"].Healed == 900, "ACT healing fixture mismatch.");
            var live = snapshots[^1];
            typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatEnd", Flags)!.Invoke(runtime, [fight]);
            Check(!live.Finished && snapshots[^1].Finished, "Missing live or final healing snapshot.");
            foreach (var data in new[] { live.Data, snapshots[^1].Data })
            {
                var expected = raw ? 500 : 900;
                var member = data.Combatants.Single();
                Check(member.TotalHealing == expected && member.TotalHealingTaken == expected &&
                      member.TotalOverheal == (raw ? 300 : 0) && member.HealHits == 1 &&
                      data.ParsedPlayers!.Single().TotalHealing == expected &&
                      data.ActionSummaries.Single(s => s.Kind == ActActionSummaryKind.OutgoingHealing).TotalHealing == expected,
                    "Live or final healing totals diverged from their skill breakdown.");
            }
        }
    }

    private static void VerifyLimitBreakFallback(SelfHostedActRuntime runtime, ActPlayerIdentity player,
        List<(ActEncounterSnapshot Data, bool Finished)> snapshots)
    {
        var encounter = new EncounterData("Self", "Boss room", null!) { Active = true };
        encounter.StartTimes.Add(At.AddSeconds(30).LocalDateTime);
        void Hit(int second, string actor, long damage)
        {
            var swing = new MasterSwing(2, false, damage, At.AddSeconds(second).LocalDateTime, second,
                actor == "Self" ? "Hit" : "Braver", actor, "damage", "Boss");
            encounter.AddCombatAction(swing);
            typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatAction", Flags)!.Invoke(runtime, [false, new CombatActionEventArgs(swing)]);
        }

        Hit(30, "Self", 50);
        // Without the action table, the packet ledger attributes the same hit to the caster.
        var ledger = (EffectiveDamageLedger)typeof(SelfHostedActRuntime).GetField("effectiveDamageLedger", Flags)!.GetValue(runtime)!;
        var fields = Enumerable.Repeat(string.Empty, 46).ToArray();
        "21|time|10000001|Self|AB|Braver|40000010|Boss|03|00640000".Split('|').CopyTo(fields, 0);
        fields[24] = "1000";
        fields[44] = "1234";
        ledger.Observe(new ParsedLogLine(At.AddSeconds(31), fields));
        ledger.ObserveRawLine(At.AddSeconds(31), "37|time|40000010|Boss|1234|900");
        Check(ledger.TryResolveDamage(player, out var personal) && personal == 100, "Missing caster damage in the fixture.");
        Hit(31, "Limit Break", 100);
        encounter.SetAllies(encounter.Items.Values.Where(c => c.Name != "Boss").ToList());
        typeof(SelfHostedActRuntime).GetMethod("OnAfterCombatEnd", Flags)!.Invoke(runtime, [encounter]);
        var result = snapshots[^1].Data;
        Check(snapshots[^1].Finished && result.Combatants.Single(c => c.Name == "Limit Break").TotalDamage == 100 &&
              result.Combatants.Single(c => c.Name == "Self").TotalDamage == 50 && result.ParsedPlayers!.Sum(c => c.TotalDamage) == 150,
            "Party and parser totals must count the ACT Limit Break only once.");
        Check(result.ActionSummaries.Sum(s => s.TotalDamage) == 150, "Limit Break attribution diverged in skill details.");
    }

    internal static async Task AdapterAsync(string testRoot)
    {
        foreach (var mode in Enum.GetValues<EncounterMode>())
        {
            var log = DispatchProxy.Create<IPluginLog, MeterRuntimeLogProxy>();
            var framework = DispatchProxy.Create<IFramework, NoOpPluginLogProxy>();
            var state = new EncounterModeSnapshot(134, 0, mode, true, false, false);
            var config = new PluginConfiguration { EncounterResetMode = EncounterResetMode.AfterCombat, EncounterResetSeconds = 60 };
            var paths = new PluginPaths(Path.Combine(testRoot, "reset-adapter-" + mode, "TigerACT"));
            var store = new EncounterStateStore(); var logger = new PluginLogger(log);
            await using var history = new EncounterService(new EncounterRepository(new JsonFileStore(), paths), store, config, logger, paths);
            var runtime = new SelfHostedActRuntime(null!, log, null!, () => true, () => "Self", () => [], () => null,
                null!, framework, null!, () => state, null!, null!, null!, _ => null, () => false, _ => new(),
                () => new Dictionary<string, HtmlOverlayWindowSettings>(), () => { }, () => false, (_, _) => false);
            await using var adapter = new IinactAdapter(runtime, logger, store, history, () => paths.CombatLogDirectory,
                framework, () => state, () => true, () => true, getEncounterResetOptions: () => new(config.EncounterResetMode, config.EncounterResetSeconds));
            ActEncounterSnapshot Snapshot(Guid id, int at, long damage, bool finished) => new(id, At.AddSeconds(at), finished ? At.AddSeconds(at + 5) : null,
                "Room", "Boss", [new("Self", "Self", "PLD", true, damage, 0, 0)])
                { EncounterMode = mode, CombatDuration = TimeSpan.FromSeconds(5), TerritoryId = 134 };
            void Publish(ActEncounterSnapshot snapshot, bool finished) => typeof(SelfHostedActRuntime).GetMethod("DispatchEncounter", Flags)!.Invoke(runtime, [snapshot, finished, false]);
            void Reset(int at) => ((Action<DateTimeOffset>)typeof(SelfHostedActRuntime).GetField("StatisticsReset", Flags)!.GetValue(runtime)!).Invoke(At.AddSeconds(at));
            var first = Guid.NewGuid(); var second = Guid.NewGuid();
            Publish(Snapshot(first, 0, 100, true), true); Publish(Snapshot(second, 20, 200, true), true);
            Check(store.GetDisplayEncounter()!.TotalDamage == 300, $"{mode}: a short combat gap reset before the selected timeout.");
            Reset(90);
            Check(store.GetDisplayEncounter() is null && store.GetDisplayEncounter(true) is null, $"{mode}: expired statistics remained visible.");
            Publish(Snapshot(Guid.NewGuid(), 100, 50, false), false);
            Publish(Snapshot(first, 0, 100, true), true);
            Check(store.GetDisplayEncounter()!.TotalDamage == 50, $"{mode}: a late old callback restored previous totals.");
            Reset(170);
            await history.DisposeAsync();
            var recent = store.GetSnapshot().Recent;
            Check(mode == EncounterMode.OpenWorld ? recent.Count == 2 && recent.Sum(item => item.TotalDamage) == 350
                : recent.Count == 1 && recent[0].SegmentRecords.Count == 2 && recent[0].SegmentRecords.Sum(item => item.TotalDamage) == 350,
                $"{mode}: reset discarded history or merged separate results.");
        }
        Console.WriteLine("Statistics adapter: all three encounter modes, short-gap accumulation, timeout clearing, late snapshots and per-reset history passed.");
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
}
