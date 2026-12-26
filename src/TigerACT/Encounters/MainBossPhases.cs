namespace TigerACT.Encounters;

// Fallback for fights without an explicit FF Logs phase table.
internal sealed class MainBossPhases
{
    private const double MemberThreshold = 10;
    private static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinimumPhase = TimeSpan.FromSeconds(30);

    private readonly List<string> names = [];
    private readonly Dictionary<uint, double> overlapSeconds = [];
    private DateTimeOffset lastObservation;
    private DateTimeOffset started;
    private (string Name, DateTimeOffset Since)? pending;

    internal IReadOnlyList<string> Bosses => names;

    internal void Reset(DateTimeOffset now)
    {
        names.Clear();
        overlapSeconds.Clear();
        lastObservation = started = now;
        pending = null;
    }

    internal bool See(DateTimeOffset now, uint mainId, string mainName, HashSet<uint> present)
    {
        var elapsed = now - lastObservation;
        lastObservation = now;
        if (names.Count == 0) return StartPhase(now, mainId, mainName);

        TrackOverlap(present, Math.Clamp(elapsed.TotalSeconds, 0, 1));
        if (names[^1] == mainName || IsMember(mainId))
        {
            overlapSeconds[mainId] = MemberThreshold;
            names[^1] = mainName;
            pending = null;
            return true;
        }

        if (pending is not { } candidate || candidate.Name != mainName)
        {
            pending = (mainName, now);
            return false;
        }

        return now - candidate.Since >= Confirmation
            && now - started >= MinimumPhase
            && StartPhase(now, mainId, mainName);
    }

    private bool IsMember(uint id) => overlapSeconds.TryGetValue(id, out var time) && time >= MemberThreshold;

    private void TrackOverlap(HashSet<uint> present, double seconds)
    {
        // Only samples shared with a confirmed member contribute to a companion's time.
        foreach (var member in present)
        {
            if (!IsMember(member)) continue;
            foreach (var other in present)
            {
                overlapSeconds.TryGetValue(other, out var prior);
                if (prior < MemberThreshold) overlapSeconds[other] = prior + seconds;
            }
            return;
        }
    }

    private bool StartPhase(DateTimeOffset now, uint id, string name)
    {
        started = now;
        pending = null;
        names.Add(name);
        overlapSeconds.Clear();
        overlapSeconds.Add(id, MemberThreshold);
        return true;
    }
}
