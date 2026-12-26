using System.Text.Json;
using TigerACT.Encounters;
using TigerACT.Infrastructure.Storage;

internal static class ProgressionPhaseSmokeTests
{
    private const uint Fru = 1238;
    private const uint Fatebreaker = 9707, Usurper = 12809, Oracle = 9832, Pandora = 13561, IceVeil = 9358;

    internal static async Task RunAsync(string testRoot)
    {
        var names = new Dictionary<uint, string>
        {
            [Fatebreaker] = "绝命战士", [Usurper] = "希瓦·米特隆", [Oracle] = "暗之巫女", [Pandora] = "潘多拉·米特隆", [IceVeil] = "永久冰晶",
        };
        string? Name(uint id) => names.GetValueOrDefault(id);
        var saved = new ProgressionPull(Fru, "光暗未来绝境战", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(17), false,
            ["绝命战士", "希瓦·米特隆", "永久冰晶", "暗之巫女", "希瓦·米特隆", "暗之巫女", "潘多拉·米特隆"], .2, null, 600);

        // The store upgrades old files as they load, keeps the phase once saved, and an old file's
        // computed "Phase" value is never read back as FFLogs' phase.
        var directory = Path.Combine(testRoot, "progression-phases");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "progression.json");
        var json = new JsonFileStore();
        await json.WriteAsync(path, new[] { saved }, CancellationToken.None);
        Check(File.ReadAllText(path).Contains("\"Phase\": 7", StringComparison.Ordinal), "Fixture no longer looks like a file written by 1.0.0.1.");
        var store = new ProgressionStore(json, path, pull => FflogsPhases.Restore(pull, Name));
        await store.LoadAsync(CancellationToken.None);
        Check(store.Pulls.Single().Phase == 5 && DutyProgress.Summarize(store.Pulls).Single().MaxPhase == 5,
            "Loading saved Futures Rewritten pulls did not renumber them to FFLogs' phases.");
        store.Add(saved with { StartTime = saved.StartTime.AddHours(1), FflogsPhase = 3 });
        await store.FlushAsync();
        var reloaded = new ProgressionStore(json, path);
        await reloaded.LoadAsync(CancellationToken.None);
        Check(reloaded.Pulls.Select(pull => pull.Phase).SequenceEqual([5, 3]), "FFLogs phases were not kept in the saved file.");
        using (var document = JsonDocument.Parse(File.ReadAllText(path)))
            Check(document.RootElement.EnumerateArray().All(item => item.GetProperty("FflogsPhase").GetInt32() > 0), "FFLogs phase was not written.");

        Console.WriteLine("Progression store: legacy phase migration, summary, flush and reload passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
