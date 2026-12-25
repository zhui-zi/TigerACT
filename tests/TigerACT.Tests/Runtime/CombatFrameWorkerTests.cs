using TigerACT.ActRuntime;

internal static class CombatFrameWorkerTests
{
    internal static void Run()
    {
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var results = new List<CombatFrame>();
        var failures = new List<Exception>();
        var caller = Environment.CurrentManagedThreadId;
        var workerThread = -1;
        using var worker = new CombatFrameWorker(frame =>
        {
            workerThread = Environment.CurrentManagedThreadId;
            results.Add(frame);
            if (results.Count == 1)
            {
                entered.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }
            if (results.Count == 2) throw new InvalidOperationException("Test callback");
        }, failures.Add);

        IReadOnlyList<ActPlayerIdentity> roster = Array.Empty<ActPlayerIdentity>();
        var frame = new CombatFrame(new EncounterModeSnapshot(1, 1, EncounterMode.DutyAttempt, false, false, false),
            roster, false, DateTimeOffset.UnixEpoch);
        worker.Post(frame);
        if (!entered.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        for (var i = 1; i <= 100; i++) worker.Post(frame with { Time = DateTimeOffset.UnixEpoch.AddMilliseconds(i) });
        var combat = frame with { State = frame.State with { InCombat = true } };
        var changed = combat with { Identities = new List<ActPlayerIdentity>() };
        worker.Post(combat);
        worker.Post(changed);
        worker.Post(frame with { PartyContinues = true });
        worker.Post(frame);
        resume.Set();
        worker.Dispose();
        worker.Post(combat);
        if (workerThread == caller || results.Count != 6 || results[1].Time != DateTimeOffset.UnixEpoch.AddMilliseconds(100)
            || results[2] != combat || results[3] != changed || !results[4].PartyContinues || results[5] != frame ||
            failures is not [InvalidOperationException { Message: "Test callback" }])
            throw new InvalidOperationException("Combat frames were lost, reordered or processed after shutdown.");
        Console.WriteLine("PASS  Background frame coalescing, ordered transitions, callback recovery and shutdown drain");
    }
}
