namespace TigerACT.ActRuntime;

internal readonly record struct CombatFrame(
    EncounterModeSnapshot State,
    IReadOnlyList<ActPlayerIdentity> Identities,
    bool PartyContinues,
    DateTimeOffset? Time);

// Repeated frames replace each other. Combat edges and roster changes stay ordered.
internal sealed class CombatFrameWorker(Action<CombatFrame> process, Action<Exception> report)
    : IThreadPoolWorkItem, IDisposable
{
    private readonly Lock gate = new();
    private readonly Queue<CombatFrame> transitions = new();
    private CombatFrame? pending;
    private bool running;
    private bool stopped;
    private TaskCompletionSource? draining;

    internal void Post(CombatFrame frame)
    {
        lock (gate)
        {
            if (stopped) return;
            if (pending is { } previous && (previous.State != frame.State ||
                previous.PartyContinues != frame.PartyContinues ||
                !ReferenceEquals(previous.Identities, frame.Identities)))
                transitions.Enqueue(previous);
            pending = frame;
            if (running) return;
            running = true;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        while (true)
        {
            CombatFrame frame;
            lock (gate)
            {
                if (!transitions.TryDequeue(out frame))
                {
                    if (pending is not { } last)
                    {
                        running = false;
                        draining?.TrySetResult();
                        return;
                    }
                    frame = last;
                    pending = null;
                }
            }

            try { process(frame); }
            catch (Exception ex)
            {
                try { report(ex); }
                catch (Exception loggingError) { System.Diagnostics.Trace.TraceError("{0}", loggingError); }
            }
        }
    }

    public void Dispose()
    {
        Task wait;
        lock (gate)
        {
            stopped = true;
            if (!running) return;
            wait = (draining ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        wait.GetAwaiter().GetResult();
    }
}
