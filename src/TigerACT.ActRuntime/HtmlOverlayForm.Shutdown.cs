using Dalamud.Plugin.Services;
using System.Diagnostics;
using System.Windows.Forms;

namespace TigerACT.ActRuntime;

internal sealed partial class HtmlOverlayForm
{
    private void FinalizeShutdown()
    {
        try
        {
            ReleaseLoader();
            initializationGate.Dispose();
            lifecycleCancellation.Dispose();
            ready.Dispose();
        }
        catch (Exception ex)
        {
            log.Warning(ex, $"Failed to release all HTML overlay resources for {title}.");
        }
        finally
        {
            shutdownCompletion.TrySetResult(true);
        }
    }

    private bool BeginShutdown()
    {
        if (!browserLifetime.BeginShutdown())
            return false;

        lock (autoHideTimerLock)
        {
            autoHideTimer?.Dispose();
            autoHideTimer = null;
        }

        browserState = BrowserState.Disposing;
        browserStateDetail = "正在关闭";
        lifecycleCancellation.Cancel();
        return true;
    }

    private async Task CloseOnWindowThreadAsync(Form owner)
    {
        try
        {
            await browserLifetime.Initialization;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException and not ObjectDisposedException)
                log.Warning(ex, $"Initialization ended unexpectedly while closing {title}.");
        }

        try
        {
            inputProxy?.Close();
            editChrome?.Close();
            owner.Close();
        }
        catch (Exception ex)
        {
            if (ex is not InvalidOperationException and not ObjectDisposedException)
                log.Warning(ex, $"Could not finish closing {title} on its UI thread.");
        }
    }

    public void Dispose()
    {
        if (!BeginShutdown())
            return;

        if (form is { } owner)
        {
            try
            {
                owner.BeginInvoke(async () => await CloseOnWindowThreadAsync(owner));
            }
            catch (InvalidOperationException)
            {
                // The window has already started its own teardown.
            }
        }
        else if (uiThread is null)
        {
            browserLifetime.ReleaseWhenIdle(FinalizeShutdown);
        }

        // Let a close requested by a window callback return to its own message loop.
        if (ReferenceEquals(Thread.CurrentThread, uiThread))
            return;

        var uiThreadStopped = uiThread is null || uiThread.Join(TimeSpan.FromSeconds(5));
        var pendingInitialization = browserLifetime.Initialization;
        if (!uiThreadStopped || !shutdownCompletion.Task.IsCompleted)
        {
            log.Warning(
                $"{title} did not finish its WebView2 shutdown within 5 seconds; " +
                (pendingInitialization is { IsCompleted: false }
                    ? "initialization is still completing; "
                    : string.Empty) +
                "its loader and session lock will be released after the UI thread exits safely.");
        }
    }

    public static void WaitForBrowserProcessesExit(
        IEnumerable<int> processIds,
        TimeSpan timeout,
        IPluginLog log)
    {
        var pending = processIds
            .Where(static processId => processId > 0)
            .Distinct()
            .ToArray();
        var timer = Stopwatch.StartNew();
        foreach (var processId in pending)
        {
            var remaining = timeout - timer.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            try
            {
                using var process = Process.GetProcessById(processId);
                if (!process.HasExited)
                {
                    process.WaitForExit((int)Math.Max(1, remaining.TotalMilliseconds));
                }
            }
            catch (ArgumentException)
            {
                // The browser exited before Process.GetProcessById observed it.
            }
            catch (InvalidOperationException)
            {
                // The process exited while its state was being queried.
            }
        }

        var survivors = pending.Where(IsProcessRunning).ToArray();
        if (survivors.Length > 0)
        {
            log.Warning(
                $"WebView2 browser shutdown exceeded {timeout.TotalSeconds:0.#} seconds; " +
                $"still running: {string.Join(", ", survivors)}.");
        }
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
