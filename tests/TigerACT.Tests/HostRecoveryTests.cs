using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;
using TigerACT.Infrastructure.Processes;
using TigerACT.Protocol;

internal static class HostRecoveryTests
{
    internal static async Task RunAsync(ActHostSupervisor supervisor, ChannelReader<HostTtsRequest> speech,
        string executable, CancellationToken token)
    {
        var sessions = new HashSet<string> { supervisor.Snapshot.SessionId };
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await CrashTestHostAsync(executable, token);
            var target = attempt < 4 ? HostSupervisorState.Running : HostSupervisorState.CircuitOpen;
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var snapshot = supervisor.Snapshot;
                if (snapshot.State == target &&
                    (target == HostSupervisorState.CircuitOpen || !sessions.Contains(snapshot.SessionId))) break;
                if (timer.Elapsed > TimeSpan.FromSeconds(20))
                    throw new TimeoutException($"Crash {attempt}: expected {target}, got {snapshot.State} ({snapshot.HealthDetail}).");
                await Task.Delay(50, token);
            }

            if (attempt < 4) await VerifyNewSessionAsync();
            Console.WriteLine($"Crash {attempt}: {target}");
        }

        if (supervisor.Snapshot.ProcessRunning || await supervisor.StartAutomaticallyAsync(token))
            throw new InvalidOperationException("Automatic startup bypassed the crash limit.");
        await supervisor.StartAsync(token);
        await VerifyNewSessionAsync();
        await supervisor.StopAsync(token, userRequested: true);
        if (await supervisor.StartAutomaticallyAsync(token) ||
            supervisor.Snapshot is not { State: HostSupervisorState.Stopped, ProcessRunning: false })
            throw new InvalidOperationException("A user stop must leave the host stopped.");

        async Task VerifyNewSessionAsync()
        {
            await supervisor.WaitForPluginStartupAsync(token);
            var snapshot = supervisor.Snapshot;
            if (!snapshot.ProcessRunning || string.IsNullOrEmpty(snapshot.SessionId) || !sessions.Add(snapshot.SessionId))
                throw new InvalidOperationException("Expected a fresh host session.");
            await CheckSpeechAsync(supervisor, speech, token);
        }
    }

    internal static async Task CheckSpeechAsync(ActHostSupervisor supervisor, ChannelReader<HostTtsRequest> speech,
        CancellationToken token)
    {
        if (speech.TryRead(out _)) throw new InvalidOperationException("Unexpected speech before trigger.");
        const string trigger = "[00:00:01.000] 00:0038::TIGERACT_MANUAL_TRIGGER";
        supervisor.PublishLog(DateTimeOffset.Now, trigger, trigger, isImport: false);
        var request = await speech.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
        if (request.Text != "manual-companion-ok")
            throw new InvalidOperationException($"Unexpected sample extension response: {request.Text}");
    }

    private static async Task CrashTestHostAsync(string executable, CancellationToken token)
    {
        // The executable lives under this run's private temporary profile.
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try
        {
            var host = candidates.Single(p =>
            {
                try { return string.Equals(p.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return false; }
            });
            host.Kill();
            await host.WaitForExitAsync(token);
        }
        finally
        {
            foreach (var process in candidates) process.Dispose();
        }
    }
}
