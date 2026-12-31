using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Storage;
using TigerACT.Plugin;

namespace TigerACT.Encounters;

public sealed class EncounterService(
    EncounterRepository repository,
    EncounterStateStore stateStore,
    PluginConfiguration configuration,
    PluginLogger logger,
    PluginPaths paths) : IAsyncDisposable
{
    private enum Operation { Load, Save, Prune }

    private readonly object gate = new();
    private Task tail = Task.CompletedTask;
    private bool closed;
    private bool loaded;
    private volatile bool storageUnavailable;
    internal bool StorageUnavailable => storageUnavailable;
    private IReadOnlyList<Encounter> history = [];

    public Task InitializeAsync(CancellationToken cancellationToken)
        => Enqueue(Operation.Load, null, cancellationToken);

    public void QueueFinishedEncounter(Encounter encounter)
    {
        ArgumentNullException.ThrowIfNull(encounter);
        _ = Enqueue(Operation.Save, encounter, CancellationToken.None);
    }

    public Task DeleteEncounter(Guid id)
        => Enqueue(Operation.Prune, null, CancellationToken.None, id);

    public void QueueRetentionCleanup()
        => _ = Enqueue(Operation.Prune, null, CancellationToken.None);

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            closed = true;
            return new ValueTask(tail);
        }
    }

    private Task Enqueue(Operation operation, Encounter? replacement, CancellationToken token, Guid? deleted = null)
    {
        lock (gate)
        {
            if (!closed)
            {
                if (replacement is { IsImported: true })
                    replacement = replacement with { ImportedAtUtc = DateTime.UtcNow };
                return tail = ExecuteAsync(tail, operation, replacement, token, deleted);
            }
            if (operation == Operation.Save)
                logger.Warning("Encounter save was submitted after shutdown began and was ignored.");
            return tail;
        }
    }

    private async Task ExecuteAsync(Task previous, Operation operation, Encounter? replacement, CancellationToken token, Guid? deleted = null)
    {
        try
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            token.ThrowIfCancellationRequested();
            var reload = !loaded || operation == Operation.Load;
            var (source, rebuilt) = reload
                ? await repository.RestoreAsync(token).ConfigureAwait(false)
                : (history, false);
            var pending = reload ? await repository.PendingAsync(token).ConfigureAwait(false) : [];
            var limit = Math.Clamp(configuration.HistoryLimit, 1, PluginConfiguration.MaximumHistoryLimit);
            // The newest version of a duty replaces the previous pull list under the same ID.
            IEnumerable<Encounter> additions = replacement is null ? pending : pending.Prepend(replacement);
            // Imports take a slot when saved, but the history and its run boundaries use combat time.
            var candidates = additions.Concat(source).Where(item => item.Id != deleted).DistinctBy(item => item.Id)
                .OrderByDescending(item => item.ImportedAtUtc == default ? item.StartTime.UtcDateTime : item.ImportedAtUtc);
            var retained = EncounterHistoryRules.Retain(candidates, limit);
            if (retained.Any(item => item.ImportedAtUtc != default))
                retained = retained.OrderByDescending(item => item.StartTime).ToArray();
            var changed = rebuilt || replacement is not null || pending.Length > 0 || retained.Count != source.Count;
            if (changed)
            {
                await repository.SaveRecentAsync(retained, token).ConfigureAwait(false);
                foreach (var item in additions.DistinctBy(entry => entry.Id))
                    if (retained.Contains(item))
                        await repository.SaveSnapshotAsync(paths.EncounterLogDirectory, item).ConfigureAwait(false);
                if (pending.Length > 0) repository.ClearPending();
            }

            history = retained;
            loaded = true;
            storageUnavailable = false;
            if (changed || reload) stateStore.UpdateRecent(history);
            if (rebuilt) logger.Warning($"Recovered {retained.Count} encounter records from snapshots.");
            token.ThrowIfCancellationRequested();
            PruneSnapshots(source, limit, deleted);
        }
        catch (Exception error)
        {
            loaded = false;
            storageUnavailable = true;
            if (replacement is not null)
            {
                try { await repository.DeferAsync(replacement).ConfigureAwait(false); }
                catch (Exception ex) { logger.Error(ex, "Could not stage pending encounter."); }
            }
            logger.Error(error, operation switch
            {
                Operation.Load => "Failed to load encounter history.",
                Operation.Save => "Failed to save encounter history.",
                _ => "Failed to apply encounter and network log retention.",
            });
        }
    }

    private void PruneSnapshots(IReadOnlyList<Encounter> previous, int limit, Guid? deleted)
    {
        var directory = new DirectoryInfo(paths.EncounterLogDirectory);
        if (!directory.Exists) return;

        FileInfo[] snapshots;
        try
        {
            snapshots = directory.GetFiles("*.json");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.Warning($"Could not enumerate encounter snapshot files for retention: {error.Message}");
            return;
        }

        var active = history.Select(record => record.Id).ToHashSet();
        var known = previous.Select(record => record.Id).ToHashSet();
        var untracked = new List<FileInfo>();
        foreach (var file in snapshots)
        {
            if (!EncounterRepository.TryReadSnapshotId(file.Name, out var id)) continue;
            if (id == deleted) RemoveSnapshot(file);
            else if (!active.Contains(id) && !known.Contains(id))
                untracked.Add(file);
            else if (!active.Contains(id))
                RemoveSnapshot(file);
        }

        // Files outside the index have a separate newest-first allowance.
        foreach (var file in untracked.OrderByDescending(item => item.LastWriteTimeUtc)
                     .ThenByDescending(item => item.Name, StringComparer.OrdinalIgnoreCase).Skip(limit))
            RemoveSnapshot(file);
    }

    private void RemoveSnapshot(FileInfo file)
    {
        try
        {
            // Skip snapshots still held open by another process.
            file.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
            file.Delete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.Warning($"Could not delete old encounter snapshot '{file.FullName}': {error.Message}");
        }
    }
}
