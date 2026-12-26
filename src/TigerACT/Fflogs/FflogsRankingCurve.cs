using System.Numerics;

namespace TigerACT.Fflogs;

internal sealed class FflogsRankingCurve(IReadOnlyList<FflogsCurvePoint> points)
{
    private const int RowsPerPage = 100;
    private const int PageLimit = 4096;

    internal static readonly IReadOnlyList<double> Percentiles = Enumerable.Range(0, 101)
        .Where(p => p <= 25 || p >= 95 || p % 5 == 0)
        .Select(p => (double)p)
        .ToArray();

    // Sort once per cache entry. Preserve ranking order within tied samples.
    private readonly FflogsCurvePoint[] ordered = points.OrderBy(p => p.Amount).ToArray();

    internal double Evaluate(double amount)
    {
        if (ordered.Length == 0 || amount <= 0) return 0;
        if (amount <= ordered[0].Amount) return ordered[0].Percentile;
        if (amount >= ordered[^1].Amount) return ordered[^1].Percentile;
        if (ordered.Length == 1) return 100;

        var left = 0;
        var right = ordered.Length - 1;
        while (right - left > 1)
        {
            var pivot = (left + right) / 2;
            if (amount > ordered[pivot].Amount) left = pivot;
            else right = pivot;
        }

        var start = ordered[left];
        var end = ordered[right];
        var span = end.Amount - start.Amount;
        if (Math.Abs(span) < 0.001) return end.Percentile;
        var fraction = (amount - start.Amount) / span;
        return Math.Clamp(start.Percentile + (end.Percentile - start.Percentile) * fraction, 0, 100);
    }

    internal static Vector4 Color(double percentile)
    {
        var (r, g, b) = (int)Math.Round(percentile) switch
        {
            < 25 => (102, 102, 102),
            < 50 => (30, 255, 0),
            < 75 => (0, 112, 255),
            < 95 => (163, 53, 238),
            < 99 => (255, 128, 0),
            99 => (226, 104, 168),
            _ => (229, 204, 128),
        };
        return new(r / 255f, g / 255f, b / 255f, 1f);
    }

    internal static async Task<FflogsCurveCacheEntry> SampleAsync(
        RankingTarget target, Func<int, Task<FflogsRankingPage>> fetch)
    {
        var pages = new Dictionary<int, FflogsRankingPage>();
        async ValueTask<FflogsRankingPage> Read(int number)
        {
            if (!pages.TryGetValue(number, out var page))
                pages[number] = page = await fetch(number).ConfigureAwait(false);
            return page;
        }

        var first = await Read(1).ConfigureAwait(false);
        if (first.Amounts.Count == 0)
            throw new InvalidDataException("No rankings for this job.");

        var total = await CountRowsAsync(Read).ConfigureAwait(false);
        var samples = new List<FflogsCurvePoint>(Percentiles.Count);
        foreach (var percentile in Percentiles)
        {
            // FF Logs returns the highest amount first. Keep the rank rounding used by v2 caches.
            var index = Math.Max(0, (int)Math.Ceiling(total * ((100 - percentile) / 100)) - 1);
            var (page, offset) = Math.DivRem(index, RowsPerPage);
            var values = (await Read(page + 1).ConfigureAwait(false)).Amounts;
            if (values.Count != 0)
                samples.Add(new(percentile, values[Math.Min(values.Count - 1, offset)]));
        }

        return new(target.EncounterId, first.EncounterName, target.SpecName, DateTimeOffset.UtcNow, samples,
            target.Difficulty, target.Scope.CacheRegion, target.Scope.Partition,
            CurrentFflogsEncounterTable.RankingMetric, FflogsEstimateService.CurrentCurveFormatVersion);
    }

    private static async Task<int> CountRowsAsync(Func<int, ValueTask<FflogsRankingPage>> read)
    {
        // Bracket the first terminal page, then narrow to it without downloading intervening pages.
        var knownFull = 0;
        var terminal = 1;
        while ((await read(terminal).ConfigureAwait(false)).HasMorePages)
        {
            if (terminal == PageLimit) throw new InvalidDataException("Ranking page limit exceeded.");
            knownFull = terminal;
            terminal *= 2;
        }

        while (terminal - knownFull > 1)
        {
            var probe = (knownFull + terminal) / 2;
            var page = await read(probe).ConfigureAwait(false);
            if (page.HasMorePages) knownFull = probe;
            else terminal = probe;
        }

        for (; terminal > 0; --terminal)
        {
            var rows = (await read(terminal).ConfigureAwait(false)).Amounts.Count;
            if (rows > 0) return RowsPerPage * (terminal - 1) + rows;
        }
        throw new InvalidDataException("No ranking entries.");
    }
}
