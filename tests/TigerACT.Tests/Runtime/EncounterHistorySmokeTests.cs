using System.Reflection;
using Dalamud.Plugin.Services;
using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Encounters;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Storage;
using TigerACT.Parser;
using TigerACT.Plugin;
using static TigerACT.Tests.Fixtures.HistoryFixture;

internal static class EncounterHistorySmokeTests
{
    internal static async Task RunAsync(string testRoot)
    {
        AfterCombatResetRecords();
        await SnapshotsFollowHistoryAsync(testRoot);
        Console.WriteLine("Encounter history: after-combat reset records, duty folders and snapshot retention passed.");
    }

    // Player feedback f381f850: with the after-combat reset on, every open-world fight was listed
    // under duties and open world stayed empty, because those records list their fights like a duty folder.
    private static void AfterCombatResetRecords()
    {
        // Both records come from the classes that really save them, so a change to what either
        // one saves fails here instead of in a player's list.
        var session = ResetSession(40, fights: 2);
        Check(session.SegmentRecords.Count == 2 && EncounterHistoryRules.IsOpenWorld(session),
            "An open-world record saved under the after-combat reset was filed as a duty.");
        var duty = new DutyEncounterFolderAccumulator().Add(ResetSession(0));
        Check(duty.SegmentRecords.Count == 1 && !EncounterHistoryRules.IsOpenWorld(duty),
            "A duty folder was filed as an open-world fight.");

        var later = ResetSession(50);
        var plain = Fight(55);
        IReadOnlyList<Encounter> history = [plain, later, session, duty];
        var kept = EncounterHistoryRules.Retain(history, 1);
        Check(kept.Count == 2 && ReferenceEquals(kept[0], plain) && ReferenceEquals(kept[1], duty),
            "After-combat-reset records still use up the duty allowance.");

        var all = EncounterHistoryRules.BuildRows(history, HistoryFilter.All);
        Check(all.Count == 2 && all[0].IsOpenWorldRun && !all[1].OpenWorld && ReferenceEquals(all[1].Entry, duty),
            $"Expected one folder of open-world fights and one duty, got {all.Count} rows.");
        var listed = all[0].Entry.SegmentRecords;
        Check(listed.Select(static fight => fight.Id).SequenceEqual(
                  new[] { session.SegmentRecords[0].Id, session.SegmentRecords[1].Id, later.SegmentRecords[0].Id, plain.Id }) &&
              listed.All(static fight => fight.SegmentRecords.Count == 0),
            "The folder must list the fights themselves, oldest first, not the records that grouped them.");
        Check(EncounterHistoryRules.BuildRows(history, HistoryFilter.Duty).Single().Entry.Id == duty.Id &&
              EncounterHistoryRules.BuildRows(history, HistoryFilter.OpenWorld).Single().Entry.Id == all[0].Entry.Id,
            "The filters did not separate after-combat-reset records from duties.");

        // On its own the saved record is already a folder of its fights and is shown as it is.
        var lone = EncounterHistoryRules.BuildRows([session], HistoryFilter.OpenWorld).Single();
        Check(lone.IsOpenWorldRun && ReferenceEquals(lone.Entry, session),
            "A single after-combat-reset record was not shown as a folder of open-world fights.");
    }

    // What the after-combat reset saves outside a duty: the fights of one countdown as a single
    // record. Real fights always have a combatant; the totals are what tells the record from a
    // duty folder.
    private static Encounter ResetSession(int minute, int fights = 1)
    {
        var accumulator = new DutyEncounterAccumulator();
        var end = At;
        for (var index = 0; index < fights; index++)
        {
            var fight = Fight(minute + index) with
            {
                Combatants = [new Combatant("10000001", "Local Player", "Sam", true, 1000, 0, 0)],
            };
            end = fight.EndTime!.Value;
            accumulator.Update(fight, finished: true, end);
        }
        return accumulator.Complete(end)!;
    }

    private static async Task SnapshotsFollowHistoryAsync(string testRoot)
    {
        var root = Path.Combine(testRoot, "encounter-history-kinds");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var paths = new PluginPaths(root);
        Directory.CreateDirectory(paths.EncounterLogDirectory);
        // Files history has never heard of keep the old newest-N rule instead of being wiped.
        var foreign = Path.Combine(paths.EncounterLogDirectory, "notes.json");
        var orphan = Path.Combine(paths.EncounterLogDirectory, $"20200101-000000-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(foreign, "{}");
        await File.WriteAllTextAsync(orphan, "{}");

        var repository = new EncounterRepository(new JsonFileStore(), paths);
        var configuration = new PluginConfiguration { HistoryLimit = 2 };
        var log = DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>();
        var duties = new[] { Duty(0), Duty(1) };
        var service = new EncounterService(
            repository,
            new EncounterStateStore(),
            configuration,
            new PluginLogger(log),
            paths);
        await service.InitializeAsync(CancellationToken.None);
        foreach (var duty in duties) service.QueueFinishedEncounter(duty);
        for (var index = 0; index < 6; index++) service.QueueFinishedEncounter(Fight(10 + index));
        await service.DisposeAsync();

        var history = await repository.LoadRecentAsync(CancellationToken.None);
        Check(history.Count == 4 && history.Count(EncounterHistoryRules.IsOpenWorld) == 2 &&
              duties.All(duty => history.Any(entry => entry.Id == duty.Id)),
            "Six open-world fights after two duties should leave both duties and the two newest fights.");
        var files = Directory.GetFiles(paths.EncounterLogDirectory, "*.json").Select(Path.GetFileName).ToArray();
        Check(history.All(entry => files.Any(name => name!.EndsWith($"-{entry.Id:N}.json", StringComparison.Ordinal))),
            "A record still in history lost its snapshot file.");
        Check(files.Length == 6 && File.Exists(foreign) && File.Exists(orphan),
            $"Expected four snapshots of kept records plus two unknown files, found {files.Length}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
