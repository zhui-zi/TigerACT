using TigerACT.Core.Models;

namespace TigerACT.Encounters;

public enum HistoryFilter
{
    All,
    Duty,
    OpenWorld,
}

internal sealed record HistoryRow(Encounter Entry, bool OpenWorld)
{
    internal IReadOnlyList<Encounter> Summaries { get; init; } = [];
    public bool IsOpenWorldRun => OpenWorld && Entry.SegmentRecords.Count > 0;
}

internal static class EncounterHistoryRules
{
    internal static readonly TimeSpan OpenWorldRunGap = TimeSpan.FromMinutes(30);

    // A duty folder only contains pulls. Field sessions can also have children but keep their own totals.
    internal static bool IsOpenWorld(Encounter entry) => !entry.IsImportedDuty && entry is
        { SegmentRecords.Count: 0 } or { Combatants.Count: > 0 } or { ParsedPlayers.Count: > 0 };

    internal static Encounter DisplayRecord(Encounter entry)
        => entry.SegmentRecords.Count > 0 && !IsOpenWorld(entry) ? entry.SegmentRecords[^1] : entry;

    internal static IReadOnlyList<Encounter> Retain(IEnumerable<Encounter> newestFirst, int limit)
    {
        if (limit < 1) return [];

        var duties = 0;
        var fights = 0;
        var result = new List<Encounter>();
        foreach (var item in newestFirst)
        {
            var count = IsOpenWorld(item) ? ++fights : ++duties;
            if (count > limit) continue;
            result.Add(item);
            if (duties >= limit && fights >= limit) break;
        }

        return result;
    }

    internal static IReadOnlyList<HistoryRow> BuildRows(IReadOnlyList<Encounter> newestFirst, HistoryFilter filter)
    {
        var rows = new List<HistoryRow>();
        var cursor = 0;
        while (cursor < newestFirst.Count)
        {
            var start = cursor++;
            var first = newestFirst[start];
            if (!IsOpenWorld(first))
            {
                if (filter != HistoryFilter.OpenWorld) rows.Add(new(first, false));
                continue;
            }

            // Find run boundaries in the unfiltered list so a hidden duty still separates outings.
            while (cursor < newestFirst.Count && BelongsToRun(newestFirst[cursor - 1], newestFirst[cursor]))
                cursor++;

            if (filter == HistoryFilter.Duty) continue;
            var entry = cursor == start + 1 ? first : Combine(newestFirst, start, cursor);
            var row = new HistoryRow(entry, true);
            if (entry.SegmentRecords.Count > 0)
                row = row with { Summaries = Enumerable.Range(start, cursor - start).Select(i => newestFirst[i])
                    .Where(e => e.SegmentRecords.Count > 0 && (e.ActionSummaries.Count > 0 || e.DeathEvents.Count > 0)).ToArray() };
            rows.Add(row);
        }

        return rows;
    }

    private static bool BelongsToRun(Encounter next, Encounter previous)
    {
        if (!IsOpenWorld(previous)) return false;
        if (next.StartTime < previous.StartTime ||
            next.StartTime - (previous.EndTime ?? previous.StartTime) > OpenWorldRunGap) return false;

        return (next.TerritoryId, previous.TerritoryId) switch
        {
            (> 0, > 0) => next.TerritoryId == previous.TerritoryId,
            _ => string.Equals(next.ZoneName, previous.ZoneName, StringComparison.OrdinalIgnoreCase),
        };
    }

    private static Encounter Combine(IReadOnlyList<Encounter> entries, int start, int end)
    {
        var segments = new List<Encounter>(end - start);
        for (var i = end - 1; i >= start; --i)
        {
            var record = entries[i];
            if (record.SegmentRecords.Count == 0) segments.Add(record);
            else segments.AddRange(record.SegmentRecords);
        }

        var first = segments[0];
        var lastTime = first.EndTime ?? first.StartTime;
        var duration = TimeSpan.Zero;
        var zone = string.Empty;
        uint? territory = null;
        foreach (var segment in segments)
        {
            duration += segment.EffectiveDuration;
            var finish = segment.EndTime ?? segment.StartTime;
            if (finish > lastTime) lastTime = finish;
            if (!string.IsNullOrWhiteSpace(segment.ZoneName)) zone = segment.ZoneName;
            if (segment.TerritoryId is > 0) territory = segment.TerritoryId;
        }

        // Preserve the stable display key used for expanded folders across new pulls.
        Span<byte> key = stackalloc byte[16];
        first.Id.TryWriteBytes(key);
        foreach (ref var part in key) part ^= 0x5A;
        var label = zone.Length == 0 ? segments[^1].EnemyName : zone;
        return new Encounter(new Guid(key), first.StartTime, lastTime, zone, label, [], [], [])
        {
            TerritoryId = territory,
            CombatDuration = duration,
            SegmentRecords = segments.ToArray(),
        };
    }
}
