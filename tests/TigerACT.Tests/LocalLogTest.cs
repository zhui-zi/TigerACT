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
            checkedFights++;
        }
        Console.WriteLine($"PASS  {checkedFights} single-pull exports, {summaries} action summaries, aggregate damage {expectedDamage}, stats {Convert.ToHexString(digest.GetHashAndReset())[..16]}");
    }
}
