using System.Text;
using TigerACT.ActRuntime;
using TigerACT.Parser;
using TigerACT.Protocol;

internal static class LogReplayAndExportSmokeTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 5, 14, 0, 0, TimeSpan.FromHours(8));

    internal static async Task RunAsync(string testRoot)
    {
        VerifyOwnership();
        await VerifySharedDamageAsync();
        await VerifyDutyDamageAsync();
        await DutyAccountingTests.RunAsync(testRoot);
        await VerifyIdentityAndInterruptionAsync(testRoot);
        await VerifyLogImporterAndSinglePullExportAsync(testRoot);
        await VerifyLogReplayControllerAsync(testRoot);
        Console.WriteLine("PASS  Log import, pet and limit break attribution, single-pull export, and replay");
    }

    private static async Task VerifySharedDamageAsync()
    {
        var t = BaseTime;
        string Actor(string id, string name, string job)
            => $"03|{t:O}|{id}|{name}|{job}|64|00000000|01|Home|0|0|100000|100000|10000|10000|0|0|0|0|0|0|0|0|deadbeef";
        string Apply(string source, string name)
            => $"26|{t.AddSeconds(3):O}|4CC|Higanbana|60.00|{source}|{name}|40001001|Target|00|100000|100000|deadbeef";
        string Tick(int at, string status, string damage)
            => $"24|{t.AddSeconds(at):O}|40001001|Target|DoT|{status}|{damage}|90000|100000|0|0|||0|0|0|0|10000003|Other|0|100000|100000|10000|10000|||0|0|0|0|deadbeef";
        string[] lines =
        [
            $"01|{t:O}|04D6|Test|deadbeef", $"02|{t:O}|10000001|Alice|deadbeef",
            Actor("10000001", "Alice", "22"), Actor("10000002", "Bob", "22"),
            Actor("10000003", "Other", "13"), Actor("40001001", "Target", "00"),
            $"11|{t:O}|3|10000001|10000002|10000003|deadbeef",
            BuildActionLine("21", t.AddSeconds(1), "10000001", "Alice", "1D3F", "Hit",
                "40001001", "Target", "03", "00640000", 99000, 100000, "00000101"),
            Tick(2, "0", "123"), Apply("10000001", "Alice"), Apply("10000002", "Bob"),
            Tick(6, "0", "64"), Tick(6, "2ED", "D"), Tick(9, "0", "64"),
        ];
        var pull = NetworkLogImporter.ImportLines(lines).Encounters.Single();
        var players = pull.Snapshot.Combatants;
        Check(players.Single(p => p.Name == "Other") is { TotalDamage: 13, DamageHits: 1 },
            "An unattributed or concurrent tick leaked into the tagged ground effect.");
        Check(players.Single(p => p.Name == "Alice") is { TotalDamage: 200, DamageHits: 3 } &&
              players.Single(p => p.Name == "Bob") is { TotalDamage: 100, DamageHits: 2 },
            "Equal active effects must split the two server ticks evenly.");
        ActEncounterSnapshot? preview = null;
        using var replay = new LogReplayController((_, _, _, _) => { }, snapshot => preview = snapshot, () => { });
        replay.StartFromLines(lines, pull, new LogReplayOptions(Speed: 0, DispatchToOverlays: false,
            DispatchToExternalHosts: false, UpdateLiveMeter: true, RebaseTimestamps: false, StopOnLiveCombat: true));
        await replay.WaitForCompletionAsync();
        Check(replay.Status.State == LogReplayState.Completed && preview is not null &&
              preview.ActionSummaries.OrderBy(row => (row.CombatantId, row.ActionName))
                  .SequenceEqual(pull.Snapshot.ActionSummaries.OrderBy(row => (row.CombatantId, row.ActionName))),
            "Replay recalculated the imported tick estimates.");
    }

    private static async Task VerifyDutyDamageAsync()
    {
        var t = BaseTime;
        var duties = new HashSet<uint> { 0x4D6 };
        static bool IsLimitBreak(uint id, string _) => id == 0x5000;
        string Hit(double seconds, string packet, string action)
            => BuildActionLine("21", t.AddSeconds(seconds), "10000001", "Alice", action, "Hit",
                "40001001", "Target", "03", "00640000", 150, 150, packet);
        string Result(double seconds, string packet, int hp)
            => $"37|{t.AddSeconds(seconds):O}|40001001|Target|{packet}|{hp}|150|10000|10000|0||0|0|0|0|0";
        string[] lines =
        [
            $"01|{t:O}|0081|Town|deadbeef",
            Hit(1, "00000101", "07"),
            $"01|{t.AddSeconds(1.2):O}|04D6|Duty|deadbeef",
            $"02|{t.AddSeconds(1.2):O}|10000001|Alice|deadbeef",
            $"03|{t.AddSeconds(1.2):O}|10000001|Alice|15|64|00000000|01|Home|0|0|100000|100000|10000|10000|0|0|0|0|0|0|0|0|deadbeef",
            $"11|{t.AddSeconds(1.2):O}|1|10000001|deadbeef",
            Result(1.5, "00000101", 50),
            Hit(3, "00000102", "5000"), Result(3.1, "00000102", 0),
            Hit(4, "00000103", "07"), Result(4.2, "00000104", 0),
        ];
        var pull = NetworkLogImporter.ImportLines(lines, isLimitBreakAction: IsLimitBreak,
            dutyDamageTerritories: duties).Encounters.Single();
        var players = pull.Snapshot.Combatants;
        Check(pull.Snapshot.TerritoryId == 0x4D6 && pull.StartLineNumber == 1 &&
              players.Single(p => p.IsLocalPlayer) is { Job: "WAR", TotalDamage: 100, DamageHits: 1 } &&
              players.Single(p => p.Name == ChineseCombatChatContext.LimitBreakActorName).TotalDamage == 50,
            "Late zone header, unconfirmed action or lethal Limit Break was miscounted.");
        ActEncounterSnapshot? preview = null;
        using var replay = new LogReplayController((_, _, _, _) => { }, s => preview = s, isLimitBreakAction: IsLimitBreak);
        replay.StartFromLines(lines, pull, new LogReplayOptions(0, false, false, true, false, true));
        await replay.WaitForCompletionAsync();
        Check(preview is not null && preview.ActionSummaries.SequenceEqual(pull.Snapshot.ActionSummaries) &&
              preview.Combatants.Sum(c => c.TotalDamage) == 150, "Preview lost duty confirmation or ownership.");

        var missing = NetworkLogImporter.ImportLines(lines.Where(l => !l.StartsWith("37|", StringComparison.Ordinal)),
            dutyDamageTerritories: duties).Encounters;
        Check(missing.Count == 2 && missing[0].Snapshot.TerritoryId == 0x81 &&
              missing.Sum(p => p.Snapshot.Combatants.Sum(c => c.TotalDamage)) == 300,
            "Unconfirmed zone transition or missing EffectResult changed raw totals.");
        var field = NetworkLogImporter.ImportLines(lines, dutyDamageTerritories: new HashSet<uint> { 0x123 }).Encounters;
        Check(field.Count == 2 && field.Sum(p => p.Snapshot.Combatants.Sum(c => c.TotalDamage)) == 300,
            "A field encounter used the duty ledger.");

        var repeatZone = $"01|{t.AddSeconds(2.3):O}|04D6|Duty|deadbeef";
        string[] uninterrupted =
        [
            .. lines[2..6], Hit(2, "00000101", "07"), $"260|{t.AddSeconds(2.1):O}|1|0|1|0|deadbeef",
            repeatZone, Hit(3, "00000102", "07"), Result(3.4, "00000102", 50),
        ];
        var continued = NetworkLogImporter.ImportLines(uninterrupted, dutyDamageTerritories: duties).Encounters.Single();
        Check(continued.UseConfirmedDamage && continued.StartLineNumber == 4 &&
              continued.Snapshot.Combatants.Single().TotalDamage == 100,
            "A repeated duty header split off an unconfirmed opening hit.");
        string[] interrupted = [.. uninterrupted[..6], $"260|{t.AddSeconds(2.2):O}|0|0|0|0|deadbeef", .. uninterrupted[6..]];
        Check(NetworkLogImporter.ImportLines(interrupted, dutyDamageTerritories: duties).Encounters.Count == 2,
            "A combat end was ignored across a repeated duty header.");

        string Heal(double seconds)
            => BuildActionLine("21", t.AddSeconds(seconds), "10000001", "Alice", "0087", "Cure",
                "10000001", "Alice", "04", "00640000", 150, 150, "00000105");
        string[] healing =
        [
            .. lines[2..6], Heal(2), Heal(6), $"260|{t.AddSeconds(6.4):O}|1|0|1|0|deadbeef",
            Heal(9), Hit(16, "00000106", "07"), Result(16.3, "00000106", 50),
        ];
        var healed = NetworkLogImporter.ImportLines(healing, dutyDamageTerritories: duties).Encounters.Single();
        Check(healed.StartLineNumber == 5 && healed.Snapshot.Combatants.Single() is
            { TotalDamage: 100, TotalHealing: 200, TotalHealingTaken: 200, TotalOverheal: 200 },
            "Duty opening heals were dropped or included an earlier out-of-combat cast.");
        replay.StartFromLines(healing, healed, new LogReplayOptions(0, false, false, true, false, true));
        await replay.WaitForCompletionAsync();
        Check(preview?.Combatants.Single().TotalHealing == 200, "Preview lost opening heals.");
    }

    private static async Task VerifyLogImporterAndSinglePullExportAsync(string testRoot)
    {
        var logPath = Path.Combine(testRoot, "Network_30307_20261205.log");
        var lines = BuildSyntheticTwoPullLog();
        await File.WriteAllLinesAsync(logPath, lines, Encoding.UTF8);

        var session = await NetworkLogImporter.ImportFileAsync(logPath);
        Check(session.TotalLines == lines.Count, $"Expected {lines.Count} lines, got {session.TotalLines}.");
        Check(session.Encounters.Count == 2, $"Expected 2 parsed encounters, got {session.Encounters.Count}.");

        var pull1 = session.Encounters[0];
        var pull2 = session.Encounters[1];
        Check(pull1.Outcome == ImportedLogOutcome.Wipe, $"Pull 1 outcome expected Wipe, got {pull1.Outcome}.");
        Check(pull2.Outcome == ImportedLogOutcome.Cleared, $"Pull 2 outcome expected Cleared, got {pull2.Outcome}.");
        Check(pull1.Snapshot.TerritoryId == 0x04D6, $"Unexpected territory ID: {pull1.Snapshot.TerritoryId:X}.");
        Check(pull1.Snapshot.EnemyName == "Fatebreaker", $"Unexpected pull 1 enemy: {pull1.Snapshot.EnemyName}.");
        Check(pull1.Snapshot.Combatants.Count >= 2, "Expected both SAM and WHM combatants in pull 1.");

        var mapped1 = ActEncounterMapper.Map(pull1.Snapshot);
        var sam = mapped1.Combatants.First(static c => c.Name == "Alice");
        var whm = mapped1.Combatants.First(static c => c.Name == "Bob");
        Check(sam.Job == "SAM" && sam.IsLocalPlayer, $"Expected local SAM Alice, got job={sam.Job}, local={sam.IsLocalPlayer}.");
        Check(sam.TotalDamage == 95_000, $"Expected Alice total damage 95000 (80000 hit + 15000 DoT), got {sam.TotalDamage}.");
        Check(sam.Deaths == 1, $"Expected Alice deaths=1, got {sam.Deaths}.");
        Check(whm.Job == "WHM" && whm.TotalHealing >= 50_000, $"Expected Bob WHM healing >= 50000, got {whm.TotalHealing}.");
        Check(mapped1.ActionSummaries.Count > 0, "Imported encounter should populate skill drill-down ActionSummaries.");
        Check(mapped1.DeathEvents.Count == 1 && mapped1.DeathEvents[0].RecapEvents is { Count: > 0 },
            "Imported encounter should populate death recap events.");

        // Export Pull 2 to a standalone trimmed .log and verify it re-imports cleanly as 1 Cleared encounter.
        var trimmedPath = Path.Combine(testRoot, "Trimmed_Pull2.log");
        await NetworkLogImporter.ExportEncounterLogAsync(logPath, pull2, trimmedPath);
        var reimported = await NetworkLogImporter.ImportFileAsync(trimmedPath);
        Check(reimported.Encounters.Count == 1, $"Trimmed single-pull log should re-import as 1 encounter, got {reimported.Encounters.Count}.");
        Check(reimported.Encounters[0].Outcome == ImportedLogOutcome.Cleared, "Re-imported trimmed pull should preserve Cleared outcome.");
        Check(reimported.Encounters[0].Snapshot.Combatants.Sum(static c => c.TotalDamage) ==
              pull2.Snapshot.Combatants.Sum(static c => c.TotalDamage),
            "Re-imported trimmed pull total damage should match original Pull 2.");
    }

    private static async Task VerifyLogReplayControllerAsync(string testRoot)
    {
        var logPath = Path.Combine(testRoot, "ReplaySource.log");
        var lines = BuildSyntheticTwoPullLog();
        await File.WriteAllLinesAsync(logPath, lines, Encoding.UTF8);
        var session = await NetworkLogImporter.ImportFileAsync(logPath);
        var pull1 = session.Encounters[0];

        var dispatched = new List<(DateTimeOffset Time, string Line, bool Overlay, bool Host)>();
        var previews = new List<ActEncounterSnapshot>();
        var clearedCount = 0;
        var overlayDispatchEnded = 0;

        using var controller = new LogReplayController(
            (time, line, toOverlay, toHost) => dispatched.Add((time, line, toOverlay, toHost)),
            snapshot => previews.Add(snapshot),
            () => clearedCount++,
            onOverlayDispatchEnded: () => overlayDispatchEnded++);

        // Instant replay into overlays only (external hosts disabled).
        controller.Start(logPath, pull1, new LogReplayOptions(
            Speed: 0,
            DispatchToOverlays: true,
            DispatchToExternalHosts: false,
            UpdateLiveMeter: true,
            RebaseTimestamps: true,
            StopOnLiveCombat: true));
        await controller.WaitForCompletionAsync();

        Check(controller.Status.State == LogReplayState.Completed, $"Expected Completed state, got {controller.Status.State}.");
        Check(dispatched.Count >= pull1.ContextHeaderLines.Count + pull1.LineCount,
            $"Expected context + fight lines dispatched, got {dispatched.Count}.");
        Check(dispatched.All(static item => item.Overlay && !item.Host),
            "Replay dispatch flags must match LogReplayOptions.");
        Check(previews.Count > 0, "Replay with UpdateLiveMeter=true should emit live meter preview snapshots.");
        Check(overlayDispatchEnded == 1,
            $"A replay that fed overlays must hand them the live zone and player back once (got {overlayDispatchEnded}).");

        Check(SelfHostedActRuntime.CanDispatchReplayToOverlayPlugin,
            "Replay reaches OverlayPlugin through FormActMain's two log-event delegates; they must be readable.");
        // Verify timestamp rebasing produced recent timestamps rather than the synthetic log's timestamp.
        var lastLine = dispatched[^1].Line;
        Check(NetworkLogImporter.TryParseLogLineHeader(lastLine, out _, out var rebasedTime, out _),
            "Rebased replayed line must remain a valid ACT log line.");
        Check(Math.Abs((DateTimeOffset.Now - rebasedTime).TotalMinutes) < 2,
            $"Expected rebased timestamp near now, got {rebasedTime:O}.");

        // Verify NotifyLiveCombatStarted stops an active paced replay and clears preview.
        controller.Start(logPath, pull1, new LogReplayOptions(Speed: 0.25, StopOnLiveCombat: true));
        await Task.Delay(60);
        controller.NotifyLiveCombatStarted();
        Check(controller.Status.State == LogReplayState.Stopped, "Live combat start must stop active replay when StopOnLiveCombat=true.");
        Check(clearedCount >= 1, "Stopping replay on live combat should invoke onReplayCleared.");
    }

    private static async Task VerifyIdentityAndInterruptionAsync(string root)
    {
        var lines = BuildSyntheticTwoPullLog().Select(line => line.Replace("Bob", "Alice", StringComparison.Ordinal)
            .Replace("Alice|18|64|00000000|00|Carbuncle", "Alice|18|64|00000000|00|Tonberry", StringComparison.Ordinal)).ToList();
        var pull = NetworkLogImporter.ImportLines(lines).Encounters[0];
        var record = ActEncounterMapper.Map(pull.Snapshot);
        Check(record.TerritoryId == 1238 && record.Combatants.Count == 2, "Lost imported territory or a same-name player.");
        var sam = record.Combatants.Single(c => c.Name == "Alice@Carbuncle");
        var whm = record.Combatants.Single(c => c.Name == "Alice@Tonberry");
        Check(sam.TotalDamage == 95000 && sam.TotalHealing == 0 && whm.TotalDamage == 0 && whm.TotalHealing == 50000,
            "Cross-world damage or healing merged.");
        Check(record.ActionSummaries.Any(a => a.CombatantId == sam.Id) &&
            record.ActionSummaries.Any(a => a.CombatantId == whm.Id), "Same-name skill rows merged.");

        var late = lines.ToList();
        var headers = late.GetRange(2, 2);
        late.RemoveRange(2, 2);
        late.InsertRange(8, headers);
        var latePull = NetworkLogImporter.ImportLines(late).Encounters[0];
        VerifyLateIdentity(latePull.Snapshot);
        ActEncounterSnapshot? lastPreview = null;
        using (var player = new LogReplayController((_, _, _, _) => { }, view => lastPreview = view))
        {
            player.StartFromLines(late, latePull, new LogReplayOptions(Speed: 0));
            await player.WaitForCompletionAsync();
            VerifyLateIdentity(lastPreview ?? throw new Exception("No final replay snapshot."));
        }

        static void VerifyLateIdentity(ActEncounterSnapshot snapshot)
        {
            var sam = snapshot.Combatants.Single(c => c.Name == "Alice@Carbuncle");
            var whm = snapshot.Combatants.Single(c => c.Name == "Alice@Tonberry");
            Check(sam.TotalDamageTaken == 180000 && sam.TotalDamage == 95000 && sam.Job == "SAM" &&
                whm.TotalHealing == 50000 && whm.Job == "WHM", "Late player headers split combat totals.");
            var death = snapshot.DeathEvents.Single();
            Check(death.CombatantId == sam.Id && death.RecapEvents!.Any(row => row.SourceId == whm.Id) &&
                snapshot.ActionSummaries.All(row => row.CombatantId == sam.Id || row.CombatantId == whm.Id),
                "Late player headers split death recaps or skills.");
        }

        var pet = lines.Select(line => line.StartsWith("25|", StringComparison.Ordinal)
            ? line.Replace("10000001|Alice", "40002000|Pet", StringComparison.Ordinal) : line).ToList();
        pet.Insert(4, lines[2].Replace("10000001|Alice|22|64|00000000", "40002000|Pet|00|64|10000001", StringComparison.Ordinal));
        var mapped = ActEncounterMapper.Map(NetworkLogImporter.ImportLines(pet).Encounters[0].Snapshot);
        Check(mapped.TotalDeaths == 0 && mapped.DeathEvents.Count == 0, "A pet death was counted as a player death.");

        var marker = $"251|{BaseTime:O}|{FflogsCaptureGuard.FormatLogMarkerMessage("Fallback", null, false)}|hash";
        var source = Path.Combine(root, "capture.log");
        var target = Path.Combine(root, "selection.log");
        foreach (var input in new[] { lines.Append(marker), lines.Prepend(marker) })
        {
            await File.WriteAllLinesAsync(source, input);
            var selected = (await NetworkLogImporter.ImportFileAsync(source)).Encounters[0];
            await NetworkLogImporter.ExportEncounterLogAsync(source, selected, target);
            Check(FflogsCaptureGuard.ContainsNonOpcodeCaptureMarker(target), "Single-fight export lost the capture restriction.");
            File.Delete(target);
        }

        var hostEnded = 0;
        ActEncounterSnapshot? preview = null;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var replay = new LogReplayController((_, line, _, _) =>
        {
            if (!line.StartsWith("24|", StringComparison.Ordinal)) return;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        }, view => preview = view, onHostDispatchEnded: () => hostEnded++);
        replay.StartFromLines(lines, pull, new LogReplayOptions(Speed: 0, DispatchToExternalHosts: true));
        Check(entered.Wait(TimeSpan.FromSeconds(5)), "Replay did not reach its first damage tick.");
        replay.NotifyLiveCombatStarted();
        release.Set();
        await replay.WaitForCompletionAsync();
        Check(hostEnded == 1 && !replay.IsDispatchingToHosts, "Live takeover did not retire the replay session.");
        Check(!replay.IsRunning && replay.Status.State == LogReplayState.Stopped, "A late line reactivated the stopped replay.");
        Check(preview is not null && ActEncounterMapper.Map(preview).Duration == preview.CombatDuration,
            "A historical preview used wall time.");
    }

    private static void VerifyOwnership()
    {
        var lines = BuildSyntheticTwoPullLog().Take(8).ToList();
        var t = BaseTime.AddSeconds(6);
        for (var i = 0; i < 300; i++)
            lines.Insert(4, $"03|{BaseTime:O}|{0x40002000+i:X8}|Pet|00|64|10000001|0|deadbeef");
        lines.Add(BuildActionLine("21", t, "4000212B", "Pet", "1234", "Pet hit", "40001001", "Enemy",
            "00000003", "03E80000", 1000000, 1000000, "00000110"));
        lines.Add(BuildActionLine("21", t, "10000001", "Alice", "5000", "LB", "40001001", "Enemy",
            "00000003", "4E200000", 1000000, 1000000, "00000111"));
        lines.Add(BuildActionLine("21", t, "10000002", "Bob", "5001", "Heal LB", "10000001", "Alice",
            "00200004", "4E200000", 10000, 100000, "00000112"));
        var pull = NetworkLogImporter.ImportLines(lines, isLimitBreakAction: (id, _) => id is 0x5000 or 0x5001)
            .Encounters.Single();
        var players = pull.Snapshot.Combatants;
        Check(players.Single(c => c.IsLocalPlayer).TotalDamage == 96_000, "Pet, direct or periodic attribution.");
        Check(players.Single(c => c.Name == ChineseCombatChatContext.LimitBreakActorName) is
            { TotalDamage: 20_000, IsLocalPlayer: false }, "Limit break leaked into personal damage.");
        Check(players.Sum(c => c.TotalHealing) == 0, "Limit break leaked into personal healing.");
        Check(pull.ContextHeaderLines.Count < 12, "Unrelated pet headers were retained.");
    }

    private static List<string> BuildSyntheticTwoPullLog()
    {
        var t = BaseTime;
        return
        [
            $"01|{t:O}|04D6|Futures Rewritten (Ultimate)|deadbeef",
            $"02|{t:O}|10000001|Alice|deadbeef",
            $"03|{t:O}|10000001|Alice|22|64|00000000|00|Carbuncle|0|0|100000|100000|10000|10000|0|0|0|0|deadbeef",
            $"03|{t:O}|10000002|Bob|18|64|00000000|00|Carbuncle|0|0|90000|90000|10000|10000|0|0|0|0|deadbeef",
            $"11|{t:O}|2|10000001|10000002|deadbeef",
            // Pull 1 start
            $"33|{t.AddSeconds(1):O}|800375BF|40000001|00|00|00|00|deadbeef",
            // Alice SAM hits Fatebreaker for 80,000 (0x3880 + 1*65536 => 38804001) crit+DH (param0=0x60 => 00006003)
            BuildActionLine("21", t.AddSeconds(2), "10000001", "Alice", "1D3F", "Midare Setsugekka", "40001001", "Fatebreaker", "00006003", "38804001", 9_000_000, 10_000_000, "00000101"),
            // Alice DoT tick for 15,000 (0x3A98)
            $"24|{t.AddSeconds(5):O}|40001001|Fatebreaker|DoT|4CC|3A98|8985000|10000000|0|0|||0|0|0|0|10000001|Alice|0|100000|100000|deadbeef",
            // Boss hits Alice for 60,000 (0xEA60)
            BuildActionLine("21", t.AddSeconds(7), "40001001", "Fatebreaker", "9001", "Burnished Glory", "10000001", "Alice", "00000003", "EA600000", 100_000, 100_000, "00000102"),
            // Bob WHM heals Alice for 50,000 (0xC350) when Alice HP is 40,000/100,000
            BuildActionLine("21", t.AddSeconds(8), "10000002", "Bob", "0087", "Cure II", "10000001", "Alice", "00200004", "C3500000", 40_000, 100_000, "00000103"),
            // Boss fatal hit + Alice death
            BuildActionLine("21", t.AddSeconds(10), "40001001", "Fatebreaker", "9002", "Powder Mark", "10000001", "Alice", "00002003", "D4C04001", 90_000, 100_000, "00000104"),
            $"25|{t.AddSeconds(10.2):O}|10000001|Alice|40001001|Fatebreaker|deadbeef",
            // Pull 1 wipe
            $"33|{t.AddSeconds(12):O}|800375BF|40000005|00|00|00|00|deadbeef",
            // Pull 2 start + clear
            $"33|{t.AddSeconds(20):O}|800375BF|40000001|00|00|00|00|deadbeef",
            BuildActionLine("21", t.AddSeconds(21), "10000001", "Alice", "1D3F", "Midare Setsugekka", "40001001", "Fatebreaker", "00006003", "38804001", 9_000_000, 10_000_000, "00000201"),
            BuildActionLine("21", t.AddSeconds(25), "10000002", "Bob", "4095", "Glare III", "40001001", "Fatebreaker", "00000003", "75300000", 8_970_000, 10_000_000, "00000202"),
            $"33|{t.AddSeconds(28):O}|800375BF|40000003|00|00|00|00|deadbeef",
        ];
    }

    private static string BuildActionLine(
        string type,
        DateTimeOffset time,
        string sourceId,
        string sourceName,
        string actionIdHex,
        string actionName,
        string targetId,
        string targetName,
        string flagsHex,
        string valueHex,
        long targetHp,
        long targetMaxHp,
        string packetId)
        => $"{type}|{time:O}|{sourceId}|{sourceName}|{actionIdHex}|{actionName}|{targetId}|{targetName}|" +
           $"{flagsHex}|{valueHex}|0|0|0|0|0|0|0|0|0|0|0|0|0|0|" +
           $"{targetHp}|{targetMaxHp}|10000|10000|||0|0|0|0|100000|100000|10000|10000|||0|0|0|0|{packetId}|0|1|deadbeef";

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
