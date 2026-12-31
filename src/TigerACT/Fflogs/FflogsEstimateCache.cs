using System.Text.Json;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Storage;

namespace TigerACT.Fflogs;

internal readonly record struct RankingTarget(FflogsRankingScope Scope, int EncounterId, int Difficulty, string SpecName)
{
    public bool Equals(RankingTarget other)
        => EncounterId == other.EncounterId && Difficulty == other.Difficulty && Scope == other.Scope &&
            StringComparer.OrdinalIgnoreCase.Equals(SpecName, other.SpecName);

    public override int GetHashCode()
        => HashCode.Combine(Scope, EncounterId, Difficulty, StringComparer.OrdinalIgnoreCase.GetHashCode(SpecName ?? ""));
}

internal sealed class FflogsEstimateCache : IDisposable
{
    private sealed record Entry(FflogsCurveCacheEntry Data, FflogsRankingCurve Curve);

    private readonly Dictionary<RankingTarget, Entry> entries = [];
    private readonly Lock sync = new();
    private readonly SemaphoreSlim writer = new(1);
    private readonly string path;
    private readonly PluginLogger log;
    private IReadOnlyList<FflogsEncounterCatalogEntry> catalog = [];
    private DateTimeOffset updated;
    private (FflogsRankingScope Scope, FflogsReferenceSnapshot Data)? description;

    internal FflogsEstimateCache(string path, PluginLogger log)
    {
        this.path = path;
        this.log = log;
        try
        {
            if (!File.Exists(path)) return;
            var saved = JsonSerializer.Deserialize<FflogsCacheDocument>(File.ReadAllText(path));
            if (saved is null) return;

            var current = (saved.Encounters ?? [])
                .Where(e => !e.Frozen && e.Id > 0)
                .ToArray();
            if (current.Length != 0) ReplaceCatalog(current, saved.CatalogFetchedAt);

            foreach (var data in saved.Curves ?? [])
            {
                if (data.FormatVersion != FflogsEstimateService.CurrentCurveFormatVersion ||
                    data.Metric?.ToLowerInvariant() is not ("dps" or "rdps") ||
                    !Supports(data.EncounterId, data.Difficulty) ||
                    !TryScope(data, out var scope) ||
                    data.Points is null)
                    continue;

                Store(new(scope with { Metric = data.Metric.ToLowerInvariant() }, data.EncounterId, data.Difficulty, data.SpecName), data);
            }
        }
        catch (Exception e)
        {
            log.Warning($"FFLogs estimate cache could not be loaded: {e.Message}");
        }
    }

    internal IReadOnlyList<FflogsEncounterCatalogEntry> Catalog { get { lock (sync) return catalog; } }

    internal bool Supports(int id, int difficulty) =>
        CurrentFflogsEncounterTable.IsSupportedRanking(id, difficulty) ||
        difficulty > 0 && Catalog.Any(e => e.Id == id && e.Difficulty == difficulty);

    private bool TryScope(FflogsCurveCacheEntry data, out FflogsRankingScope scope)
    {
        var row = Catalog.FirstOrDefault(e => e.Id == data.EncounterId);
        if (row == null || row.Partition == null && CurrentFflogsEncounterTable.IsSupportedEncounter(data.EncounterId))
            return CurrentFflogsEncounterTable.TryGetRankingScope(data.Region, data.Partition, out scope);
        scope = CurrentFflogsEncounterTable.GetRankingScope(data.Region == "CN") with { Partition = row.Partition };
        return data.Region == scope.CacheRegion && data.Partition == row.Partition;
    }

    internal bool NeedsCatalog
    {
        get { lock (sync) return catalog.Count == 0 || Expired(updated, 24); }
    }

    internal bool ContainsEncounter(int encounterId)
    {
        lock (sync) return catalog.Any(row => row.Id == encounterId && !row.Frozen);
    }

    internal void ReplaceCatalog(IReadOnlyList<FflogsEncounterCatalogEntry> rows, DateTimeOffset timestamp)
    {
        lock (sync) (catalog, updated) = (rows, timestamp);
    }

    internal FflogsReferenceSnapshot Describe(FflogsRankingScope scope)
    {
        var count = 0;
        DateTimeOffset? newest = null;
        lock (sync)
        {
            if (description is { } cached && cached.Scope == scope) return cached.Data;
            foreach (var (key, entry) in entries)
            {
                if (key.Scope != scope) continue;
                count++;
                if (newest is null || entry.Data.FetchedAt > newest) newest = entry.Data.FetchedAt;
            }
            var result = new FflogsReferenceSnapshot(scope.DisplayRegion, scope.Partition,
                scope.Label, newest, count);
            description = (scope, result);
            return result;
        }
    }

    internal void Store(RankingTarget target, FflogsCurveCacheEntry data)
    {
        var entry = new Entry(data, new(data.Points));
        lock (sync)
        {
            entries[target] = entry;
            description = null;
        }
    }

    internal FflogsEstimate? Find(RankingTarget target, double dps, int cacheHours)
    {
        Entry? entry;
        lock (sync) entries.TryGetValue(target, out entry);
        if (entry is null) return null;

        var data = entry.Data;
        var score = entry.Curve.Evaluate(dps);
        return new(score, FflogsRankingCurve.Color(score), data.EncounterName, data.FetchedAt,
            target.Scope.Label, Expired(data.FetchedAt, cacheHours));
    }

    private static bool Expired(DateTimeOffset time, int hours)
        => time == default || time.AddHours(Math.Clamp(hours, 1, 168)) <= DateTimeOffset.UtcNow;

    private FflogsCacheDocument Snapshot()
    {
        lock (sync) return new(updated, catalog, entries.Values.Select(entry => entry.Data).ToArray());
    }

    internal async Task SaveAsync(CancellationToken token)
    {
        try
        {
            await writer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await JsonFileStore.WriteAtomicAsync(path, Snapshot(), null, token,
                    FflogsEstimateService.CreateCacheTemporaryPath(path)).ConfigureAwait(false);
            }
            finally
            {
                writer.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            log.Warning($"FFLogs estimate cache could not be saved: {e.Message}");
        }
    }

    public void Dispose() => writer.Dispose();
}
