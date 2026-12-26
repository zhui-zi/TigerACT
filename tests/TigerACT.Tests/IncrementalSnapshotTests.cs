using System.Diagnostics;
using TigerACT.ActRuntime;

internal static class IncrementalSnapshotTests
{
    public static void Run()
    {
        const int skills = 1024, iterations = 250;
        var tracker = new EncounterDetailTracker();
        tracker.StartEncounter([]);
        for (int player = 0; player < 8; player++)
            for (int skill = 0; skill < skills / 8; skill++)
                tracker.ObserveFallbackDamage($"Player{player}", $"Skill{skill}", 100, false, false);

        var original = tracker.BuildSnapshot(EncounterMode.OpenWorld);
        var latest = original;
        var timer = Stopwatch.StartNew();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            tracker.ObserveFallbackDamage("Player2", "Skill7", 5, true, true);
            latest = tracker.BuildSnapshot(EncounterMode.OpenWorld);
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        timer.Stop();
        Console.WriteLine($"Skill snapshots: {skills} rows, {iterations} single-row updates, " +
            $"{bytes / iterations:N0} B/update, {timer.Elapsed.TotalMilliseconds:F2} ms total");
        var latestHit = latest.ActionSummaries.Single(s => s.CombatantId == "Player2" && s.ActionName == "Skill7");
        if (latestHit.TotalDamage != 100 + 5 * iterations || latestHit.CriticalDirectHits != iterations
            || latestHit.MinAmount != 5 || latestHit.MaxAmount != 100 || latestHit.Uses != 1 + iterations)
            throw new Exception("Skill totals changed");
        if (original.ActionSummaries.Count != skills || original.ActionSummaries.Any(s => s.TotalDamage != 100))
            throw new Exception("An already published snapshot was modified");
        if (!ReferenceEquals(latest, tracker.BuildSnapshot(EncounterMode.OpenWorld)) ||
            original.ActionSummaries.Zip(latest.ActionSummaries).Count(row => !ReferenceEquals(row.First, row.Second)) != 1)
            throw new Exception("Unchanged skill rows were rebuilt");
        if (bytes / iterations > 8192) throw new Exception("Too many bytes allocated per dirty skill");
        var filtered = tracker.BuildSnapshot(EncounterMode.OpenWorld, new HashSet<string> { "Player1" });
        if (filtered.ActionSummaries.Count != skills / 8 || filtered.ActionSummaries.Any(s => s.CombatantId != "Player1"))
            throw new Exception("Filtering affected unrelated skills");
        tracker.FinishEncounter();
        if (tracker.BuildSnapshot(EncounterMode.OpenWorld).ActionSummaries.Count != 0 ||
            latest.ActionSummaries.Count != skills) throw new Exception("Encounter boundaries leaked");
    }
}
