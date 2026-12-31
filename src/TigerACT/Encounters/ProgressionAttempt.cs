namespace TigerACT.Encounters;

// One duty pull, represented entirely by sampled values.
internal sealed class ProgressionAttempt
{
    internal enum Step { Wait, Sample, Discard }

    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DutyEventTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CastWindow = TimeSpan.FromSeconds(12);
    private readonly DateTimeOffset start;
    private readonly string duty;
    private readonly MainBossPhases bosses = new();
    private readonly HashSet<uint> present = [];
    private DateTimeOffset next;
    private DateTimeOffset? paused;
    private int phase;
    private readonly Dictionary<(uint, uint), double> minima = [];
    private double remainingHp = 1;
    private (DateTimeOffset At, string Name)? cast;
    private (double Seconds, string? Cast)? death;

    internal ProgressionAttempt(uint territory, string dutyName, DateTimeOffset now)
    {
        Territory = territory;
        duty = dutyName;
        start = next = now;
        bosses.Reset(now);
        phase = FflogsPhases.Covers(territory) ? 1 : 0;
    }

    internal uint Territory { get; }
    internal bool AwaitingDeath => death is null;

    internal Step Advance(DateTimeOffset now, bool inCombat)
    {
        if (!inCombat)
        {
            paused ??= now;
            return now - paused.Value > DutyEventTimeout ? Step.Discard : Step.Wait;
        }

        paused = null;
        if (now < next) return Step.Wait;

        next = now + SampleInterval;
        present.Clear();
        return Step.Sample;
    }

    internal void ObserveEnemy(uint id, double hp, uint entityId = 0)
    {
        present.Add(id);
        // Named phases can begin on a smaller target alongside the current boss.
        if (phase > 0) phase = FflogsPhases.Next(Territory, phase, id, entityId, hp, minima);
    }

    internal void ObserveCast(DateTimeOffset now, string action) => cast = (now, action);

    internal void ObserveBoss(DateTimeOffset now, uint id, string name, double hp, string? action)
    {
        if (bosses.See(now, id, name, present)) remainingHp = hp;
        if (!string.IsNullOrEmpty(action)) cast = (now, action);
    }

    internal void RecordDeath(DateTimeOffset now)
    {
        if (death is not null) return;
        var cause = cast is { } last && now - last.At <= CastWindow ? last.Name : null;
        death = ((now - start).TotalSeconds, cause);
    }

    internal ProgressionPull? Finish(DateTimeOffset now, bool cleared)
    {
        if (bosses.Bosses.Count == 0) return null;
        return new ProgressionPull(Territory, duty, start, now, cleared, bosses.Bosses.ToArray(),
            cleared ? 0 : remainingHp, cleared ? null : death?.Cast, death?.Seconds, phase);
    }
}
