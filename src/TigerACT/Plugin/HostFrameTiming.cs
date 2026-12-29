using System.Diagnostics;

namespace TigerACT.Plugin;

internal struct HostFrameTiming(long start)
{
    private readonly long started = start;
    private long last = start;
    private string stage = "poll";
    private long longest;
    private string? slowest;

    internal void Enter(string next, long now)
    {
        if (now - last > longest)
        {
            longest = now - last;
            slowest = stage;
        }
        last = now;
        stage = next;
    }

    internal string? Finish(long now, ref long nextReport)
    {
        if (now < nextReport || now - started <= Stopwatch.Frequency / 20) return null;
        Enter("done", now);
        nextReport = now + 10 * Stopwatch.Frequency;
        return FormattableString.Invariant(
            $"Slow Host update {Stopwatch.GetElapsedTime(started, now).TotalMilliseconds:F1} ms, longest stage {slowest} {Stopwatch.GetElapsedTime(0, longest).TotalMilliseconds:F1} ms.");
    }
}
