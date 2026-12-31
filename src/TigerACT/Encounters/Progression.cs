using TigerACT.Infrastructure.Storage;

namespace TigerACT.Encounters;

public sealed record ProgressionPull(
    uint TerritoryId,
    string DutyName,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    bool Cleared,
    IReadOnlyList<string> Bosses,
    double BossHpFraction,
    string? WipeCast,
    double? FirstDeathSeconds,
    int FflogsPhase = 0)
{
    public int Phase => FflogsPhase > 0 ? FflogsPhase : Math.Max(1, Bosses.Count);
    public string? LastBoss => Bosses.Count == 0 ? null : Bosses[^1];
    public double PhaseFraction => Cleared ? 1 : Math.Clamp(1 - BossHpFraction, 0, 1);
    public double Progress => Phase - 1 + PhaseFraction;

    internal static ProgressionPull[] Chronological(ProgressionPull[] pulls)
    {
        for (var i = 1; i < pulls.Length; i++)
            if (pulls[i].StartTime < pulls[i - 1].StartTime)
                return pulls.OrderBy(pull => pull.StartTime).ToArray();
        return pulls;
    }
}

internal sealed record WipePoint(int Phase, string? Cast, string? Boss, int HpBucket, int Count);

internal sealed record DutyProgress(
    uint TerritoryId,
    string Name,
    IReadOnlyList<ProgressionPull> Pulls,
    int MaxPhase,
    bool Cleared,
    int BestIndex,
    IReadOnlyList<WipePoint> WipePoints)
{
    internal string Trend { get; } = BuildTrend(Pulls, MaxPhase);

    private static string BuildTrend(IReadOnlyList<ProgressionPull> rows, int maxPhase)
    {
        var count = Math.Min(5, Math.Max(1, rows.Count / 2));
        var recent = AverageProgress(rows.TakeLast(count), maxPhase) / Math.Max(1, maxPhase);
        if (rows.Count == 1) return $"平均进度 {recent:P1}";
        var previous = AverageProgress(rows.Skip(rows.Count - count * 2).Take(count), maxPhase) / Math.Max(1, maxPhase);
        return $"近 {count} 场平均进度 {recent:P1}，较前 {count} 场 {recent - previous:+0.0%;-0.0%;0%}";
    }

    public ProgressionPull Best => Pulls[BestIndex];
    public DateTimeOffset LastPull => Pulls[^1].EndTime;

    internal static IReadOnlyList<DutyProgress> Summarize(IReadOnlyList<ProgressionPull> pulls)
    {
        var summaries = new List<DutyProgress>();
        foreach (var group in pulls.GroupBy(pull => pull.TerritoryId))
        {
            var attempts = ProgressionPull.Chronological(group.ToArray());
            var best = 0;
            var bestProgress = attempts[0].Progress;
            var highestPhase = 1;
            var cleared = false;
            var counts = new Dictionary<(int Phase, string? Cast, string? Boss, int Hp), int>();
            for (var index = 0; index < attempts.Length; index++)
            {
                var attempt = attempts[index];
                highestPhase = Math.Max(highestPhase, attempt.Phase);
                // Later pulls win ties at equal progress.
                var progress = attempt.Progress;
                if (progress >= bestProgress)
                {
                    best = index;
                    bestProgress = progress;
                }
                if (attempt.Cleared)
                {
                    cleared = true;
                    continue;
                }

                (int, string?, string?, int) key = string.IsNullOrEmpty(attempt.WipeCast)
                    ? (attempt.Phase, null, attempt.LastBoss, HpBucket(attempt.BossHpFraction))
                    : (attempt.Phase, attempt.WipeCast, null, 0);
                counts.TryGetValue(key, out var count);
                counts[key] = count + 1;
            }

            var common = counts.OrderByDescending(pair => pair.Value)
                .ThenByDescending(pair => pair.Key.Phase)
                .Take(3)
                .Select(pair => new WipePoint(pair.Key.Phase, pair.Key.Cast, pair.Key.Boss, pair.Key.Hp, pair.Value))
                .ToArray();
            summaries.Add(new(group.Key, attempts[^1].DutyName, attempts, highestPhase, cleared, best, common));
        }

        return summaries.OrderByDescending(summary => summary.LastPull).ToArray();
    }

    internal static int HpBucket(double fraction) => (int)Math.Round(Math.Clamp(fraction, 0, 1) * 10) * 10;

    internal double AverageProgress(IEnumerable<ProgressionPull> pulls) => AverageProgress(pulls, MaxPhase);

    private static double AverageProgress(IEnumerable<ProgressionPull> pulls, int maxPhase)
    {
        var sum = 0d;
        var count = 0;
        foreach (var pull in pulls)
        {
            sum += pull.Cleared ? maxPhase : pull.Progress;
            count++;
        }

        return count == 0 ? 0 : sum / count;
    }
}

public sealed class ProgressionStore(
    JsonFileStore jsonStore,
    string path,
    Func<ProgressionPull, ProgressionPull>? upgrade = null)
{
    internal const int MaximumPulls = 3000;
    private const ConfigureAwaitOptions RunAfter = ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.SuppressThrowing;
    private readonly object gate = new();
    private Task tail = Task.CompletedTask;
    private ProgressionPull[] pulls = [];
    // Only the serialized file operations access this snapshot. UI updates may run ahead of it.
    private ProgressionPull[]? queued;
    private volatile bool storageUnavailable;
    internal bool StorageUnavailable => storageUnavailable;
    private string PendingPath => path + ".pending";
    private long additions;
    private int version;

    public IReadOnlyList<ProgressionPull> Pulls => Volatile.Read(ref pulls);
    public int Version => Volatile.Read(ref version);

    public Task LoadAsync(CancellationToken cancellationToken)
    {
        lock (gate) return tail = RestoreAsync(tail, additions, cancellationToken);
    }

    public void Add(ProgressionPull pull)
    {
        lock (gate)
        {
            additions++;
            Publish(Append(pulls, pull));
            tail = WriteAsync(tail, pull, additions);
        }
    }

    public Task RemoveTerritory(uint territoryId)
    {
        lock (gate) return tail = RemoveAsync(tail, territoryId, additions);
    }

    private async Task RemoveAsync(Task previous, uint territoryId, long sequence)
    {
        await previous.ConfigureAwait(RunAfter);
        try
        {
            if (queued is null) await ReadHistoryAsync(sequence, CancellationToken.None).ConfigureAwait(false);
            var retained = queued!.Where(p => p.TerritoryId != territoryId).ToArray();
            await jsonStore.WriteAsync(path, retained, CancellationToken.None).ConfigureAwait(false);
            lock (gate)
            {
                queued = retained;
                var extra = (int)Math.Min(additions - sequence, pulls.Length);
                Publish(extra == 0 ? retained : retained.Concat(pulls.TakeLast(extra)).TakeLast(MaximumPulls).ToArray());
            }
        }
        catch
        {
            storageUnavailable = true;
            queued = null;
            throw;
        }
    }

    public Task FlushAsync()
    {
        lock (gate) return tail;
    }

    private static ProgressionPull[] Append(ProgressionPull[] source, ProgressionPull next)
    {
        var keep = Math.Min(source.Length, MaximumPulls - 1);
        var result = new ProgressionPull[keep + 1];
        source.AsSpan(source.Length - keep).CopyTo(result);
        result[^1] = next;
        return result;
    }

    private void Publish(ProgressionPull[] snapshot)
    {
        Volatile.Write(ref pulls, snapshot);
        Interlocked.Increment(ref version);
    }

    private async Task RestoreAsync(Task previous, long atStart, CancellationToken token)
    {
        await previous.ConfigureAwait(RunAfter);
        try { await ReadHistoryAsync(atStart, token).ConfigureAwait(false); }
        catch
        {
            storageUnavailable = true;
            throw;
        }
    }

    private async Task ReadHistoryAsync(long atStart, CancellationToken token)
    {
        queued = null;
        var saved = await ReadPullsAsync(path, token).ConfigureAwait(false);
        var pending = await ReadPullsAsync(PendingPath, token).ConfigureAwait(false);
        if (pending.Length > 0)
            saved = saved.Concat(pending).DistinctBy(p => (p.TerritoryId, p.StartTime, p.EndTime)).ToArray();

        var restored = ProgressionPull.Chronological(saved);
        if (restored.Length > MaximumPulls) restored = restored[^MaximumPulls..];
        if (upgrade is not null)
            for (var i = 0; i < restored.Length; i++) restored[i] = upgrade(restored[i]);

        if (pending.Length > 0)
        {
            await jsonStore.WriteAsync(path, restored, token).ConfigureAwait(false);
            File.Delete(PendingPath);
        }
        queued = restored;
        storageUnavailable = false;
        lock (gate)
        {
            // A pull can finish while the initial read is still in flight.
            var extra = (int)Math.Min(additions - atStart, pulls.Length);
            Publish(extra == 0 ? restored : restored.Concat(pulls.TakeLast(extra)).TakeLast(MaximumPulls).ToArray());
        }
    }

    private async Task<ProgressionPull[]> ReadPullsAsync(string file, CancellationToken token)
    {
        var data = await jsonStore.ReadAsync<ProgressionPull[]>(file, token).ConfigureAwait(false) ?? [];
        if (data.Any(p => p is null || p.StartTime == default || p.DutyName is null ||
            p.Bosses?.All(name => name is not null) != true))
            throw new System.Text.Json.JsonException("Invalid progression data.");
        return data;
    }

    private async Task WriteAsync(Task previous, ProgressionPull pull, long sequence)
    {
        await previous.ConfigureAwait(RunAfter);
        try
        {
            if (queued is null) await ReadHistoryAsync(sequence - 1, CancellationToken.None).ConfigureAwait(false);
            // Reuse the published snapshot unless a later pull has already arrived.
            lock (gate) queued = sequence == additions ? pulls : Append(queued!, pull);
            await jsonStore.WriteAsync(path, queued, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            queued = null;
            storageUnavailable = true;
            var pending = await ReadPullsAsync(PendingPath, CancellationToken.None).ConfigureAwait(false);
            await jsonStore.WriteAsync(PendingPath, Append(pending, pull), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
