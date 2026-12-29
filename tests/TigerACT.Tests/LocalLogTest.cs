using System.Diagnostics;
using TigerACT.ActRuntime;

internal static class LocalLogTest
{
    internal static async Task RunAsync(string file, string root)
    {
        var timer = Stopwatch.StartNew();
        var allocated = GC.GetTotalAllocatedBytes(true);
        var session = await NetworkLogImporter.ImportFileAsync(file);
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        Console.WriteLine($"Local log: {session.TotalLines} lines, {session.Encounters.Count} pulls, {timer.ElapsedMilliseconds} ms, {bytes / Math.Max(1, session.TotalLines)} B/line");
        using var digest = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var expectedDamage = 0L;
        var summaries = 0;
        var checkedFights = 0;
        foreach (var entry in session.Encounters)
        {
            var members = entry.Snapshot.Combatants;
            digest.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(members));
            digest.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entry.Snapshot.DeathEvents));
            digest.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entry.Snapshot.ActionSummaries
                .OrderBy(s => s.CombatantId, StringComparer.Ordinal).ThenBy(s => s.Kind)
                .ThenBy(s => s.ActionName, StringComparer.Ordinal).ThenBy(s => s.CounterpartyName, StringComparer.Ordinal)));
            if (members.Any(c => c.TotalDamage < 0 || c.TotalHealing < 0 || !double.IsFinite(c.EncDps) ||
                                 !double.IsFinite(c.Dps) || !double.IsFinite(c.Rdps)))
                throw new Exception($"Invalid totals in pull {entry.Index}");
            var damage = members.Sum(c => c.TotalDamage);
            expectedDamage += damage;
            summaries += entry.Snapshot.ActionSummaries.Count;
            if (session.FileSizeBytes > 256L * 1024 * 1024 && checkedFights >= 12) continue;
            var output = Path.Combine(root, "export-" + Guid.NewGuid().ToString("N") + ".log");
            await NetworkLogImporter.ExportEncounterLogAsync(file, entry, output);
            var restored = await NetworkLogImporter.ImportFileAsync(output);
            var actual = restored.Encounters.SelectMany(e => e.Snapshot.Combatants).Sum(c => c.TotalDamage);
            if (restored.Encounters.Count != 1 || actual != damage)
                throw new InvalidDataException($"Round trip mismatch #{entry.Index}: {damage} vs {actual} in {restored.Encounters.Count} pulls");
            VerifyAccounting(entry.Snapshot, restored.Encounters[0].Snapshot, $"export #{entry.Index}");
            ActEncounterSnapshot? preview = null;
            using var replay = new LogReplayController((_, _, _, _) => { }, snapshot => preview = snapshot);
            replay.Start(output, restored.Encounters[0], new LogReplayOptions(
                Speed: 0, DispatchToOverlays: false, DispatchToExternalHosts: false, RebaseTimestamps: false));
            await replay.WaitForCompletionAsync();
            if (replay.Status.State != LogReplayState.Completed || preview is null)
                throw new InvalidDataException($"Missing replay result for pull #{entry.Index}.");
            VerifyAccounting(entry.Snapshot, preview, $"replay #{entry.Index}");
            checkedFights++;
        }
        Console.WriteLine($"PASS  {checkedFights} single-pull exports, {summaries} action summaries, aggregate damage {expectedDamage}, stats {Convert.ToHexString(digest.GetHashAndReset())[..16]}");
    }

    internal static void VerifyAccounting(ActEncounterSnapshot original, ActEncounterSnapshot restored, string step)
    {
        static IEnumerable<ActActionSummarySnapshot> Skills(ActEncounterSnapshot snapshot)
            => snapshot.ActionSummaries.Where(a => a.Kind is ActActionSummaryKind.OutgoingDamage or ActActionSummaryKind.OutgoingHealing)
                .OrderBy(a => a.CombatantId, StringComparer.Ordinal).ThenBy(a => a.Kind)
                .ThenBy(a => a.ActionName, StringComparer.Ordinal);

        if (original.StartTime != restored.StartTime || original.EndTime != restored.EndTime ||
            original.CombatDuration != restored.CombatDuration)
            throw new InvalidDataException($"Elapsed or damage time changed during {step}.");
        // A matching group total can hide a transfer between two players or skills.
        if (!Skills(original).SequenceEqual(Skills(restored)))
            throw new InvalidDataException($"Per-player damage or healing skills changed during {step}.");
        var rows = Skills(original).ToLookup(a => (a.CombatantId, a.Kind));
        foreach (var snapshot in new[] { original, restored })
        {
            var credited = 0;
            foreach (var actor in snapshot.Combatants)
            {
                var skills = rows[(actor.Id, ActActionSummaryKind.OutgoingDamage)];
                if (actor.TotalDamage != skills.Sum(a => a.TotalDamage) || actor.DamageHits != skills.Sum(a => a.Uses) ||
                    actor.CriticalHits != skills.Sum(a => a.Crits) || actor.DirectHits != skills.Sum(a => a.DirectHits) ||
                    actor.CriticalDirectHits != skills.Sum(a => a.CriticalDirectHits))
                    throw new InvalidDataException($"Damage and skill totals disagree during {step}.");
                if (skills.Any()) credited++;
                var heals = rows[(actor.Id, ActActionSummaryKind.OutgoingHealing)];
                if (actor.TotalHealing != heals.Sum(a => a.TotalHealing) || actor.HealHits != heals.Sum(a => a.Uses) ||
                    actor.CriticalHeals != heals.Sum(a => a.Crits) || actor.TotalOverheal != heals.Sum(a => a.TotalOverheal) ||
                    actor.TotalOverheal < 0 || actor.TotalOverheal > actor.TotalHealing)
                    throw new InvalidDataException($"Healing and skill totals disagree during {step}.");
                if (heals.Any()) credited++;
            }
            if (credited != rows.Count) throw new InvalidDataException($"Missing skill owner during {step}.");
        }
    }
}
