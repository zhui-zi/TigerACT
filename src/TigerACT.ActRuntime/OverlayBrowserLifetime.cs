namespace TigerACT.ActRuntime;

internal enum BrowserRecoveryDecision
{
    Ignore,
    Recreate,
    LimitReached,
}

// The window thread starts and finishes initialization. Shutdown can be requested from any thread.
internal sealed class OverlayBrowserLifetime
{
    private const int MaximumRecoveries = 3;
    private readonly object syncRoot = new();
    private volatile bool closing;
    private bool recovering;
    private int attempts;
    private Task initialization = Task.CompletedTask;
    private bool releaseScheduled;

    internal bool IsClosing => closing;

    internal Task Initialization => Volatile.Read(ref initialization);

    internal Task TrackInitialization(Task current)
    {
        var previous = Initialization;
        Volatile.Write(ref initialization, previous.IsCompleted ? current : Task.WhenAll(previous, current));
        return current;
    }

    internal BrowserRecoveryDecision RequestRecovery()
    {
        lock (syncRoot)
        {
            if (closing || recovering)
                return BrowserRecoveryDecision.Ignore;
            if (attempts >= MaximumRecoveries)
                return BrowserRecoveryDecision.LimitReached;

            attempts++;
            recovering = true;
            return BrowserRecoveryDecision.Recreate;
        }
    }

    internal void FinishRecovery()
    {
        lock (syncRoot)
            recovering = false;
    }

    internal void NavigationSucceeded()
    {
        lock (syncRoot)
            attempts = 0;
    }

    internal bool TryManualRetry()
    {
        lock (syncRoot)
        {
            if (closing || recovering)
                return false;

            attempts = 0;
            return true;
        }
    }

    internal bool BeginShutdown()
    {
        lock (syncRoot)
        {
            if (closing)
                return false;

            closing = true;
            return true;
        }
    }

    // Never unload WebView2Loader while a control is still completing EnsureCoreWebView2Async.
    internal void ReleaseWhenIdle(Action release)
    {
        lock (syncRoot)
        {
            if (releaseScheduled)
                return;

            closing = true;
            releaseScheduled = true;
        }

        var pending = Initialization;
        if (pending.IsCompleted)
            release();
        else
            _ = pending.ContinueWith(static (_, state) => ((Action)state!).Invoke(), release,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
