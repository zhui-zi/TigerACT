using TigerACT.Core.Models;

namespace TigerACT.Core.State;

public sealed class EncounterStateStore
{
    private readonly Lock gate = new();
    private volatile EncounterSnapshot snapshot = EncounterSnapshot.Empty;
    private Encounter? party;
    private Encounter? parsed;

    public EncounterSnapshot GetSnapshot() => snapshot;

    public Encounter? GetDisplayEncounter(bool parserView = false)
    {
        lock (gate)
        {
            var current = snapshot.Current;
            if (parserView) return parsed ?? current;
            if (party is not null) return party;

            // A nearby fight outside the party must not start the party timer.
            return current?.ParsedPlayers is { } players &&
                   players.Any(Active) && !current.Combatants.Any(Active) ? null : current;
        }
    }

    public void Replace(Encounter? current, IReadOnlyList<Encounter> recent)
        => Publish(current, recent.ToArray());

    public void UpdateCurrent(Encounter? current) => Publish(current, null);

    public void UpdateRecent(IReadOnlyList<Encounter> recent)
    {
        var copy = recent.ToArray();
        lock (gate)
            snapshot = new(snapshot.Current, copy, DateTimeOffset.UtcNow);
    }

    public void ResetCurrent()
    {
        lock (gate)
        {
            party = parsed = null;
            snapshot = new(null, snapshot.Recent, DateTimeOffset.UtcNow);
        }
    }

    private void Publish(Encounter? current, Encounter[]? recent)
    {
        // Compute each view once per combat update, independently of UI frame rate.
        var showParty = current is not null && (current.TotalDamage > 0 || current.TotalHealing > 0);
        var showParsed = current is not null && (current.ParsedPlayers ?? current.Combatants).Any(HasOutput);
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            party = showParty ? current : Finish(party, current, now);
            parsed = showParsed ? current : Finish(parsed, current, now);
            snapshot = new(current, recent ?? snapshot.Recent, now);
        }
    }

    private static Encounter? Finish(Encounter? last, Encounter? next, DateTimeOffset now)
    {
        if (last is null || !last.IsActive) return last;
        var end = next?.Id == last.Id ? next.EndTime ?? now : now;
        return last with { EndTime = end < last.StartTime ? last.StartTime : end };
    }

    private static bool HasOutput(Combatant row) => row.TotalDamage > 0 || row.TotalHealing > 0;
    private static bool Active(Combatant row) => row.Deaths > 0 || HasOutput(row);
}
