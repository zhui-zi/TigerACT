using System.Globalization;
using System.Text.Json;
using TigerACT.Core.Models;
using TigerACT.Infrastructure.Storage;

namespace TigerACT.Encounters;

public sealed class EncounterRepository(JsonFileStore jsonStore, PluginPaths paths)
{
    private string PendingPath => paths.HistoryFile + ".pending";

    public async Task<IReadOnlyList<Encounter>> LoadRecentAsync(CancellationToken cancellationToken)
        => await ReadRecordsAsync(paths.HistoryFile, cancellationToken).ConfigureAwait(false) ?? [];

    private async Task<Encounter[]?> ReadRecordsAsync(string file, CancellationToken token)
    {
        var records = await jsonStore.ReadAsync<Encounter[]>(file, token).ConfigureAwait(false);
        if (records is not null && !records.All(Valid)) throw new JsonException("Invalid encounter history.");
        return records;
    }

    private static bool Valid(Encounter? item) =>
        item is { ZoneName: not null, EnemyName: not null } && item.Id != Guid.Empty && item.StartTime != default &&
        item.Combatants?.All(ValidPlayer) == true && item.ParsedPlayers?.All(ValidPlayer) != false &&
        item.DeathEvents?.All(death => death is not null && death.RecapEvents?.All(row => row is not null) != false) == true &&
        item.ActionSummaries?.All(row => row is not null) == true && item.SegmentRecords?.All(Valid) == true;

    private static bool ValidPlayer(Combatant? player) => player is { Id: not null, Name: not null, Job: not null };

    internal async Task<(Encounter[] Records, bool Rebuilt)> RestoreAsync(CancellationToken token)
    {
        JsonException? damage = null;
        try
        {
            if (await ReadRecordsAsync(paths.HistoryFile, token).ConfigureAwait(false) is { } index)
                return (index, false);
        }
        catch (JsonException error) { damage = error; }

        var recovered = new Dictionary<Guid, Encounter>();
        FileInfo[] snapshots;
        try { snapshots = new DirectoryInfo(paths.EncounterLogDirectory).GetFiles("*.json"); }
        catch (DirectoryNotFoundException) { snapshots = []; }
        foreach (var file in snapshots.OrderByDescending(file => file.LastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadId(file.Name, out var id) || recovered.ContainsKey(id)) continue;
            try
            {
                var record = await jsonStore.ReadAsync<Encounter>(file.FullName, token).ConfigureAwait(false);
                if (Valid(record) && record!.Id == id) recovered.Add(id, record);
            }
            catch (JsonException) { }
        }

        if (damage is not null)
        {
            if (recovered.Count == 0) throw new JsonException("No recoverable encounter snapshots.", damage);
            token.ThrowIfCancellationRequested();
            File.Copy(paths.HistoryFile, $"{paths.HistoryFile}.{Guid.NewGuid():N}.bak");
        }
        return (recovered.Values.OrderByDescending(item => item.StartTime).ToArray(), recovered.Count > 0);
    }

    internal static bool TryReadSnapshotId(string fileName, out Guid id)
    {
        id = default;
        var separator = fileName.LastIndexOf('-');
        return separator > 0 && DateTime.TryParseExact(fileName.AsSpan(0, separator), "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
            TryReadId(fileName, out id);
    }

    private static bool TryReadId(string fileName, out Guid id)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName.AsSpan());
        var separator = stem.LastIndexOf('-');
        id = default;
        return separator >= 0 && Guid.TryParseExact(stem[(separator + 1)..], "N", out id);
    }

    internal async Task<Encounter[]> PendingAsync(CancellationToken token)
        => await ReadRecordsAsync(PendingPath, token).ConfigureAwait(false) ?? [];

    internal async Task DeferAsync(Encounter encounter)
    {
        var pending = await PendingAsync(CancellationToken.None).ConfigureAwait(false);
        var records = pending.Prepend(encounter).DistinctBy(item => item.Id).ToArray();
        await jsonStore.WriteAsync(PendingPath, records, CancellationToken.None).ConfigureAwait(false);
    }

    internal void ClearPending() => File.Delete(PendingPath);

    public Task SaveRecentAsync(IReadOnlyList<Encounter> encounters, CancellationToken cancellationToken)
        => jsonStore.WriteAsync(paths.HistoryFile, encounters, cancellationToken);

    internal Task SaveSnapshotAsync(string directory, Encounter encounter)
    {
        var name = FormattableString.Invariant($"{encounter.StartTime.LocalDateTime:yyyyMMdd-HHmmss}-{encounter.Id:N}.json");
        return jsonStore.WriteAsync(Path.Combine(directory, name), encounter, CancellationToken.None);
    }
}
