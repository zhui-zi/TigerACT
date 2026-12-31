using System.Reflection;
using Dalamud.Plugin.Services;
using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Encounters;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Storage;
using TigerACT.Plugin;
using static TigerACT.Tests.Fixtures.HistoryFixture;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class HistoryPersistenceTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("TigerACT-history-");
    private readonly JsonFileStore json = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RetentionOnlyPrunesSnapshotFiles()
    {
        var paths = new PluginPaths(root.FullName);
        var repo = new EncounterRepository(json, paths);
        var expired = Fight(1);
        await repo.SaveRecentAsync([expired], Token);
        await repo.SaveSnapshotAsync(paths.EncounterLogDirectory, expired);
        var notes = Path.Combine(paths.EncounterLogDirectory, "notes.json");
        var copy = Path.Combine(paths.EncounterLogDirectory, $"backup-{expired.Id:N}.json");
        await File.WriteAllTextAsync(notes, "{}", Token);
        await File.WriteAllTextAsync(copy, "{}", Token);
        var orphan = Path.Combine(paths.EncounterLogDirectory, $"20260101-000000-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(orphan, "{}", Token);
        File.SetLastWriteTimeUtc(notes, DateTime.UnixEpoch);
        var service = CreateService(paths, limit: 1);
        await service.InitializeAsync(Token);
        service.QueueFinishedEncounter(Fight(2));
        await service.DisposeAsync();
        Assert.True(File.Exists(notes));
        Assert.True(File.Exists(copy));
        Assert.True(File.Exists(orphan));
        Assert.Empty(Directory.GetFiles(paths.EncounterLogDirectory, $"????????-??????-{expired.Id:N}.json"));
    }

    [Fact]
    public async Task RepeatedDutyWritesReplaceTheSameSnapshotAndFlushBeforeShutdown()
    {
        var paths = new PluginPaths(root.FullName);
        var index = new EncounterRepository(json, paths);
        var state = new EncounterStateStore();
        var logger = new PluginLogger(DispatchProxy.Create<IPluginLog, SilentLog>());
        var service = new EncounterService(index, state, new PluginConfiguration { HistoryLimit = 1 }, logger, paths);
        var first = Duty(1);
        var final = first with { SegmentRecords = [.. first.SegmentRecords, Fight(2)] };
        var last = Fight(4);

        await service.InitializeAsync(Token);
        service.QueueFinishedEncounter(first);
        service.QueueFinishedEncounter(Fight(3));
        service.QueueFinishedEncounter(final);
        service.QueueRetentionCleanup();
        service.QueueFinishedEncounter(last);
        await service.DisposeAsync();
        service.QueueFinishedEncounter(Fight(5));
        await service.DisposeAsync();

        var saved = await index.LoadRecentAsync(Token);
        Assert.Equal([last.Id, first.Id], saved.Select(item => item.Id));
        Assert.Equal(saved.Select(item => item.Id), state.GetSnapshot().Recent.Select(item => item.Id));
        Assert.Equal(2, saved[1].SegmentRecords.Count);
        var snapshots = Directory.GetFiles(paths.EncounterLogDirectory, "*.json");
        Assert.Equal(2, snapshots.Length);
        var file = Assert.Single(snapshots, name => name.EndsWith($"{first.Id:N}.json", StringComparison.Ordinal));
        var snapshot = await json.ReadAsync<Encounter>(file, Token);
        Assert.Equal(final.SegmentRecords.Select(item => item.Id), snapshot!.SegmentRecords.Select(item => item.Id));
    }

    [Fact]
    public async Task PullFinishedDuringUpgradeSurvivesLoadAndFlush()
    {
        var path = Path.Combine(root.FullName, "progression.json");
        var saved = new ProgressionPull(1238, "Duty", At, At.AddMinutes(1), false, ["Boss"], .4, null, null);
        await json.WriteAsync(path, new[] { saved }, Token);
        var incoming = saved with { StartTime = At.AddMinutes(2), EndTime = At.AddMinutes(3), FflogsPhase = 4 };
        ProgressionStore? store = null;
        store = new ProgressionStore(json, path, pull =>
        {
            store!.Add(incoming);
            return pull with { FflogsPhase = 2 };
        });

        await store.LoadAsync(Token);
        await store.FlushAsync();

        Assert.Equal([2, 4], store.Pulls.Select(item => item.Phase));
        var check = new ProgressionStore(json, path);
        var load = check.LoadAsync(Token);
        await check.FlushAsync();
        Assert.True(load.IsCompletedSuccessfully);
        await load;
        Assert.Equal([2, 4], check.Pulls.Select(item => item.Phase));
    }

    [Fact]
    public async Task AReloadBetweenTwoSavesCannotReadTheSecondPullTwice()
    {
        var path = Path.Combine(root.FullName, "progression.json");
        var store = new ProgressionStore(json, path);
        var first = new ProgressionPull(1122, "Duty", At, At.AddMinutes(1), false, ["Boss"], .7, null, null);
        var second = first with { StartTime = At.AddMinutes(3), EndTime = At.AddMinutes(4), Cleared = true };
        store.Add(first);
        var reload = store.LoadAsync(Token);
        store.Add(second);
        await reload;
        await store.FlushAsync();

        var records = await json.ReadAsync<ProgressionPull[]>(path, Token);
        Assert.Equal([false, true], store.Pulls.Select(item => item.Cleared));
        Assert.Equal([false, true], records!.Select(item => item.Cleared));
    }

    [Fact]
    public async Task RetentionUsesChronologicalOrderBeforeUpgradingAndAppending()
    {
        var path = Path.Combine(root.FullName, "progression.json");
        var rows = Enumerable.Range(0, ProgressionStore.MaximumPulls + 2).Reverse()
            .Select(index => new ProgressionPull(1, "Duty", At.AddMinutes(index), At.AddMinutes(index + 1),
                false, [], 1, null, null)).ToArray();
        await json.WriteAsync(path, rows, Token);
        var upgrades = 0;
        var store = new ProgressionStore(json, path, pull => { upgrades++; return pull; });

        await store.LoadAsync(Token);
        Assert.Equal(ProgressionStore.MaximumPulls, upgrades);
        Assert.Equal(At.AddMinutes(2), store.Pulls[0].StartTime);
        var before = store.Pulls;
        store.Add(rows[0] with { Cleared = true });
        await store.FlushAsync();
        Assert.Equal(ProgressionStore.MaximumPulls, store.Pulls.Count);
        Assert.Equal(At.AddMinutes(3), store.Pulls[0].StartTime);
        Assert.True(store.Pulls[^1].Cleared);
        Assert.False(before[^1].Cleared);
    }

    private EncounterService CreateService(PluginPaths paths, int limit = 20, EncounterStateStore? state = null)
        => new(new EncounterRepository(json, paths), state ?? new EncounterStateStore(),
            new PluginConfiguration { HistoryLimit = limit },
            new PluginLogger(DispatchProxy.Create<IPluginLog, SilentLog>()), paths);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldImportOnlyEvictsItsOwnKindAndKeepsCombatOrder(bool isDuty)
    {
        var paths = new PluginPaths(root.FullName);
        var repo = new EncounterRepository(json, paths);
        var state = new EncounterStateStore();
        var yesterday = (int)(DateTimeOffset.UtcNow.AddDays(-1) - At).TotalMinutes;
        var duty = Duty(yesterday + 4);
        var field = Fight(yesterday + 3);
        var oldDuty = Duty(yesterday + 2);
        var oldField = Fight(yesterday + 1);
        var import = Fight(yesterday - 120) with { IsImported = true, IsImportedDuty = isDuty };
        var service = CreateService(paths, 2, state);
        foreach (var item in new[] { duty, oldField, oldDuty, field, import })
            service.QueueFinishedEncounter(item);
        service.QueueFinishedEncounter(import with { EnemyName = "Updated" });
        service.QueueRetentionCleanup();
        await service.DisposeAsync();

        Guid[] expected = [duty.Id, field.Id, isDuty ? oldField.Id : oldDuty.Id, import.Id];
        Assert.Equal(expected, state.GetSnapshot().Recent.Select(item => item.Id));
        var saved = await repo.LoadRecentAsync(Token);
        Assert.Equal(expected, saved.Select(item => item.Id));
        Assert.Equal("Updated", saved[^1].EnemyName);
        Assert.Equal(import.StartTime, saved[^1].StartTime);
        Assert.Equal(DateTimeKind.Utc, saved[^1].ImportedAtUtc.Kind);
        Assert.Equal(default, saved[0].ImportedAtUtc);
        Assert.Equal(4, Directory.GetFiles(paths.EncounterLogDirectory, "*.json").Length);

        File.Delete(paths.HistoryFile);
        await using var restored = CreateService(paths, 2);
        await restored.InitializeAsync(Token);
        var recovered = await repo.LoadRecentAsync(Token);
        Assert.Equal(expected, recovered.Select(item => item.Id));
        Assert.Equal(saved[^1].ImportedAtUtc, recovered[^1].ImportedAtUtc);
    }

    [Fact]
    public async Task ConcurrentImportsKeepTheirSlotsThroughWriteFailureAndRestart()
    {
        var paths = new PluginPaths(root.FullName);
        var repo = new EncounterRepository(json, paths);
        var yesterday = (int)(DateTimeOffset.UtcNow.AddDays(-1) - At).TotalMinutes;
        var legacy = Fight(yesterday) with { IsImported = true };
        var previous = Fight(yesterday + 1);
        await repo.SaveRecentAsync([previous, legacy, Fight(yesterday - 1)], Token);
        Assert.DoesNotContain("ImportedAt", await File.ReadAllTextAsync(paths.HistoryFile, Token));
        var first = Fight(yesterday - 100) with { IsImported = true };
        var second = Fight(yesterday - 200) with { IsImported = true };
        var service = CreateService(paths, 3);
        await service.InitializeAsync(Token);
        using (File.Open(paths.HistoryFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Task.WhenAll(Task.Run(() => service.QueueFinishedEncounter(first), Token),
                Task.Run(() => service.QueueFinishedEncounter(second), Token));
            await service.DisposeAsync();
            Assert.True(service.StorageUnavailable);
        }

        await using var resumed = CreateService(paths, 3);
        await resumed.InitializeAsync(Token);
        Assert.Empty(await repo.PendingAsync(Token));
        Assert.Equal([previous.Id, first.Id, second.Id], (await repo.LoadRecentAsync(Token)).Select(item => item.Id));
        var latest = Fight(yesterday + 2);
        resumed.QueueFinishedEncounter(latest);
        resumed.QueueFinishedEncounter(Fight(yesterday - 5));
        await resumed.InitializeAsync(Token);
        Assert.Equal([latest.Id, first.Id, second.Id], (await repo.LoadRecentAsync(Token)).Select(item => item.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingOrDamagedIndexRestoresValidatedSnapshots(bool damaged)
    {
        var paths = new PluginPaths(root.FullName);
        var repo = new EncounterRepository(json, paths);
        var duty = Duty(1);
        var field = Fight(3);
        foreach (var entry in new[] { duty, field }) await repo.SaveSnapshotAsync(paths.EncounterLogDirectory, entry);
        await json.WriteAsync(Path.Combine(paths.EncounterLogDirectory, $"20260101-000000-{Guid.NewGuid():N}.json"), Fight(5), Token);
        var invalid = Fight(6);
        await json.WriteAsync(Path.Combine(paths.EncounterLogDirectory, $"20260101-000000-{invalid.Id:N}.json"),
            new { invalid.Id, invalid.StartTime, invalid.ZoneName, invalid.EnemyName, Combatants = new object?[] { null },
                invalid.DeathEvents, invalid.ActionSummaries }, Token);
        if (damaged) await File.WriteAllTextAsync(paths.HistoryFile, "[{", Token);

        await using var service = CreateService(paths);
        await service.InitializeAsync(Token);

        Assert.False(service.StorageUnavailable);
        Assert.Equal([field.Id, duty.Id], (await repo.LoadRecentAsync(Token)).Select(e => e.Id));
        var copies = root.GetFiles("encounters.json.*.bak");
        if (damaged) Assert.Equal("[{", await File.ReadAllTextAsync(Assert.Single(copies).FullName, Token));
        else Assert.Empty(copies);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedStartupCannotPruneOrOverwriteHistory(bool cancel)
    {
        var paths = new PluginPaths(root.FullName);
        var duty = Duty(0);
        var field = Fight(1);
        var last = Fight(2);
        var repo = new EncounterRepository(json, paths);
        await repo.SaveRecentAsync([field, duty], Token);
        await repo.SaveSnapshotAsync(paths.EncounterLogDirectory, duty);
        await repo.SaveSnapshotAsync(paths.EncounterLogDirectory, field);
        var service = CreateService(paths, 1);
        using (var held = File.Open(paths.HistoryFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await service.InitializeAsync(cancel ? new CancellationToken(true) : Token);
            Assert.True(service.StorageUnavailable);
            if (!cancel)
            {
                service.QueueRetentionCleanup();
                service.QueueFinishedEncounter(last);
                await service.DisposeAsync();
                Assert.Equal(2, Directory.GetFiles(paths.EncounterLogDirectory, "*.json").Length);
            }
        }

        if (cancel) service.QueueFinishedEncounter(last);
        else
        {
            Assert.Equal(2, (await repo.LoadRecentAsync(Token)).Count);
            service = CreateService(paths, 1);
            await service.InitializeAsync(Token);
        }
        await service.DisposeAsync();
        Assert.False(service.StorageUnavailable);
        Assert.Equal([last.Id, duty.Id], (await repo.LoadRecentAsync(Token)).Select(e => e.Id));
        Assert.Contains(Directory.GetFiles(paths.EncounterLogDirectory), file => file.EndsWith($"{duty.Id:N}.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CorruptIndexWithoutSnapshotsStaysIntactUntilRecovered()
    {
        var paths = new PluginPaths(root.FullName);
        var repo = new EncounterRepository(json, paths);
        await File.WriteAllTextAsync(paths.HistoryFile, "null", Token);
        var service = CreateService(paths);
        await service.InitializeAsync(Token);
        var entry = Fight(5);
        service.QueueFinishedEncounter(entry);
        await service.DisposeAsync();
        Assert.True(service.StorageUnavailable);
        Assert.Equal("null", await File.ReadAllTextAsync(paths.HistoryFile, Token));

        await repo.SaveRecentAsync([Fight(1)], Token);
        await using var next = CreateService(paths);
        await next.InitializeAsync(Token);
        var restored = await repo.LoadRecentAsync(Token);
        Assert.Equal(2, restored.Count);
        Assert.Equal(entry.Id, restored[0].Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedProgressionPreservesBothOldAndNewPulls(bool persistent)
    {
        var path = Path.Combine(root.FullName, "progression.json");
        var first = new ProgressionPull(12, "Duty", At, At.AddMinutes(1), false, ["Boss"], .7, null, null);
        var last = first with { StartTime = At.AddMinutes(5), EndTime = At.AddMinutes(6), Cleared = true };
        await json.WriteAsync(path, new[] { first }, Token);
        var store = new ProgressionStore(json, path);
        using (var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => store.LoadAsync(Token));
            if (persistent)
            {
                store.Add(last);
                await Assert.ThrowsAnyAsync<IOException>(store.FlushAsync);
            }
        }
        Assert.Single((await json.ReadAsync<ProgressionPull[]>(path, Token))!);
        if (!persistent) store.Add(last);
        else
        {
            store = new ProgressionStore(json, path);
            await store.LoadAsync(Token);
        }
        await store.FlushAsync();
        Assert.False(store.StorageUnavailable);
        Assert.Equal([false, true], store.Pulls.Select(p => p.Cleared));
        Assert.Equal([false, true], (await json.ReadAsync<ProgressionPull[]>(path, Token))!.Select(p => p.Cleared));
    }

    [Fact]
    public async Task LockedSnapshotDefersRebuildWithoutPublishingPartialHistory()
    {
        var paths = new PluginPaths(root.FullName);
        var repo = new EncounterRepository(json, paths);
        var first = Duty(1);
        var second = Fight(2);
        var next = Fight(3);
        await repo.SaveSnapshotAsync(paths.EncounterLogDirectory, first);
        await repo.SaveSnapshotAsync(paths.EncounterLogDirectory, second);
        await File.WriteAllTextAsync(paths.HistoryFile, "invalid", Token);
        var file = Directory.GetFiles(paths.EncounterLogDirectory, $"*-{first.Id:N}.json").Single();
        var service = CreateService(paths);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await service.InitializeAsync(Token);
            service.QueueFinishedEncounter(next);
            await service.DisposeAsync();
            Assert.True(service.StorageUnavailable);
            Assert.Equal("invalid", await File.ReadAllTextAsync(paths.HistoryFile, Token));
            Assert.Empty(root.GetFiles("encounters.json.*.bak"));
        }

        await using var retry = CreateService(paths);
        await retry.InitializeAsync(Token);
        Assert.False(retry.StorageUnavailable);
        Assert.Equal([next.Id, second.Id, first.Id], (await repo.LoadRecentAsync(Token)).Select(row => row.Id));
        Assert.Empty(await repo.PendingAsync(Token));
        Assert.Single(root.GetFiles("encounters.json.*.bak"));
    }

    [Fact]
    public async Task DamagedProgressionWaitsForRepairAndMergesPendingPullsOnce()
    {
        var path = Path.Combine(root.FullName, "progression.json");
        var first = new ProgressionPull(12, "Duty", At, At.AddMinutes(1), false, ["Boss"], .7, null, null);
        var next = first with { StartTime = At.AddMinutes(5), EndTime = At.AddMinutes(6), Cleared = true };
        await File.WriteAllTextAsync(path, "[null]", Token);
        var store = new ProgressionStore(json, path);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => store.LoadAsync(Token));
        Assert.True(store.StorageUnavailable);
        store.Add(next);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(store.FlushAsync);
        Assert.Equal("[null]", await File.ReadAllTextAsync(path, Token));

        await json.WriteAsync(path, new[] { first }, Token);
        var retry = new ProgressionStore(json, path);
        await retry.LoadAsync(Token);
        await retry.LoadAsync(Token);
        Assert.False(retry.StorageUnavailable);
        Assert.Equal([false, true], retry.Pulls.Select(p => p.Cleared));
        Assert.False(File.Exists(path + ".pending"));
    }

    public void Dispose() => root.Delete(true);

    public class SilentLog : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    [Fact]
    public async Task DeletesOnlySelectedHistoryAndProgressAcrossReload()
    {
        var paths = new PluginPaths(root.FullName);
        var removed = Fight(1);
        var retained = Fight(2);
        var state = new EncounterStateStore();
        await using var service = CreateService(paths, state: state);
        service.QueueFinishedEncounter(removed);
        service.QueueFinishedEncounter(retained);
        await service.DeleteEncounter(removed.Id);
        Assert.Equal(retained.Id, Assert.Single(state.GetSnapshot().Recent).Id);
        Assert.Empty(Directory.GetFiles(paths.EncounterLogDirectory, $"*-{removed.Id:N}.json"));
        Assert.Equal(retained.Id, Assert.Single(await new EncounterRepository(json, paths).LoadRecentAsync(Token)).Id);

        var file = Path.Combine(root.FullName, "progression.json");
        var store = new ProgressionStore(json, file);
        var pull = new ProgressionPull(733, "Duty", At, At.AddMinutes(1), false, ["Boss"], .2, null, null);
        store.Add(pull);
        store.Add(pull with { TerritoryId = 777 });
        await store.RemoveTerritory(733);
        var loaded = new ProgressionStore(json, file);
        await loaded.LoadAsync(Token);
        Assert.Equal(777u, Assert.Single(loaded.Pulls).TerritoryId);
    }

    [Fact]
    public void FullHpCloneCannotAdvanceRefill()
    {
        Dictionary<(uint, uint), double> minima = [];
        Assert.Equal(1, FflogsPhases.Next(1363, 1, 7131, 1, .1, minima));
        Assert.Equal(1, FflogsPhases.Next(1363, 1, 7131, 2, 1, minima));
        Assert.Equal(2, FflogsPhases.Next(1363, 1, 7131, 1, 1, minima));
    }
}
