using System.Reflection;
using Dalamud.Plugin.Services;
using TigerACT.Core.State;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Processes;
using TigerACT.Protocol;

// Game-side regressions for the order and completeness of trigger-relevant events that
// cross the Host IPC boundary. Each case reports independently for diagnosis.
internal static class TriggerEventOrderingSmokeTests
{
    internal static async Task<IReadOnlyList<string>> RunAsync(string testRoot)
    {
        var failures = new List<string>();
        async Task Case(string name, Func<Task> body)
        {
            try
            {
                await body();
                Console.WriteLine($"TRIGGER_ORDERING {name}: PASS");
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.Message}");
                Console.WriteLine($"TRIGGER_ORDERING {name}: FAIL {ex.Message}");
            }
        }

        await Case("zone-follows-earlier-logs", () => ZoneFollowsEarlierLogsAsync(testRoot));
        await Case("combat-follows-earlier-logs", () => CombatFollowsEarlierLogsAsync(testRoot));
        await Case("combat-cycle-is-not-coalesced", () => CombatCycleIsNotCoalescedAsync(testRoot));
        await Case("noisy-combat-keeps-both-edges", () => NoisyCombatKeepsBothEdgesAsync(testRoot));
        await Case("log-burst-survives-callback-wait", () => LogBurstSurvivesCallbackWaitAsync(testRoot));
        await Case("log-lines-name-the-next-entity-capture", () => LogLinesNameTheNextEntityCaptureAsync(testRoot));
        await Case("bad-capture-does-not-break-writer", () => InvalidCaptureAsync(testRoot));
        return failures;
    }

    private static async Task InvalidCaptureAsync(string root)
    {
        var running = CreateRunningSupervisor(root, "capture-recovery");
        using var stream = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var invalid = new HostFfxivCombatant(1, 0, 1, 1, 1, "Actor", 1, 1, 0, 0, 0, 0, 0, 0,
                false, 0, 0, 0, 0, float.NaN, 0, 0, 0, 0, 0, "", 0, 0, 0, 0, 0, 0, []);
            running.Queue.TryEnqueue(HostEnvelope.Create("old", 0, HostMessageTypes.LogBatch, HostMessagePriority.Data, 0));
            Require(running.Supervisor.PublishFfxivEntities(new(1, 1, DateTimeOffset.UtcNow, [invalid], 1)),
                "The producer rejected a capture before the writer could encode it.");
            running.Client.TryEnqueue(HostMessageTypes.LogBatch, HostMessagePriority.Data, 1);
            var writer = running.Client.WriteLoopAsync(stream, timeout.Token);
            // MemoryStream writes complete synchronously. The writer now awaits the next frame.
            timeout.Cancel();
            try { await writer; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            stream.Position = 0;
            var first = await HostFrameCodec.ReadAsync(stream, CancellationToken.None);
            Require(running.Client.DroppedDataMessages == 1 && running.Client.LastWrittenSequence == 1 &&
                first is { Type: HostMessageTypes.LogBatch, Sequence: 1 } && first.Payload.GetInt32() == 1 &&
                stream.Position == stream.Length, "A rejected capture lost, reordered or corrupted the next log.");
        }
        finally { await StopAsync(running); }
    }

    private static async Task ZoneFollowsEarlierLogsAsync(string root)
    {
        var running = CreateRunningSupervisor(root, "zone-order");
        try
        {
            running.Supervisor.PublishLog(DateTimeOffset.Now, "00|raw|LINE_BEFORE_ZONE|", "[00:00:00.000] 0 00:0000:LINE_BEFORE_ZONE", false);
            running.Supervisor.PublishZone(1238, "Zone After Line");
            var sent = await DrainAsync(running.Queue);
            var lineIndex = sent.FindIndex(envelope => envelope.Type == HostMessageTypes.LogBatch &&
                envelope.Payload.GetRawText().Contains("LINE_BEFORE_ZONE", StringComparison.Ordinal));
            var zoneIndex = sent.FindIndex(envelope => envelope.Type == HostMessageTypes.ZoneChanged);
            Require(lineIndex >= 0 && zoneIndex > lineIndex,
                $"a zone change overtook a log line produced before it; sent=[{Describe(sent)}]");
            Require(sent[zoneIndex].Deadline is null,
                "an ordered zone change can still expire and leave Triggernometry in the old zone");
        }
        finally
        {
            await StopAsync(running);
        }
    }

    private static async Task CombatFollowsEarlierLogsAsync(string root)
    {
        var running = CreateRunningSupervisor(root, "combat-order");
        try
        {
            running.Supervisor.PublishLog(DateTimeOffset.Now, "00|raw|LAST_HIT|", "[00:00:00.000] 0 00:0000:LAST_HIT", false);
            running.Supervisor.PublishEncounter(finished: false);
            var sent = await DrainAsync(running.Queue);
            var lineIndex = sent.FindIndex(envelope => envelope.Type == HostMessageTypes.LogBatch);
            var combatIndex = sent.FindIndex(envelope => envelope.Type == HostMessageTypes.CombatStarted);
            Require(lineIndex >= 0 && combatIndex > lineIndex,
                $"a combat transition overtook a log line produced before it; sent=[{Describe(sent)}]");
        }
        finally
        {
            await StopAsync(running);
        }
    }

    private static async Task CombatCycleIsNotCoalescedAsync(string root)
    {
        var running = CreateRunningSupervisor(root, "combat-cycle");
        try
        {
            // A wipe followed by an immediate re-pull while the Host reader is busy.
            running.Supervisor.PublishEncounter(finished: false);
            running.Supervisor.PublishEncounter(finished: true);
            running.Supervisor.PublishEncounter(finished: false);
            var combat = (await DrainAsync(running.Queue))
                .Where(envelope => envelope.Type is HostMessageTypes.CombatStarted or HostMessageTypes.CombatEnded)
                .Select(envelope => envelope.Type)
                .ToArray();
            Require(combat.SequenceEqual([HostMessageTypes.CombatStarted, HostMessageTypes.CombatEnded, HostMessageTypes.CombatStarted]),
                $"combat end/start was lost before reaching Triggernometry; sent=[{string.Join(",", combat)}]");
        }
        finally
        {
            await StopAsync(running);
        }
    }

    private static async Task NoisyCombatKeepsBothEdgesAsync(string root)
    {
        var running = CreateRunningSupervisor(root, "combat-noisy");
        try
        {
            for (var index = 0; index < HostProtocol.ControlQueueCapacity * 4; index++)
            {
                running.Supervisor.PublishEncounter(finished: index % 2 != 0);
            }

            var combat = (await DrainAsync(running.Queue))
                .Where(envelope => envelope.Type is HostMessageTypes.CombatStarted or HostMessageTypes.CombatEnded)
                .Select(envelope => envelope.Type)
                .ToArray();
            Require(combat.Length is > 0 and <= 3 &&
                    combat.Contains(HostMessageTypes.CombatStarted) &&
                    combat.Contains(HostMessageTypes.CombatEnded) &&
                    combat[^1] == HostMessageTypes.CombatEnded,
                $"noisy alternation was not bounded to its latest state with both edges; sent=[{string.Join(",", combat)}]");
        }
        finally
        {
            await StopAsync(running);
        }
    }

    private static async Task LogBurstSurvivesCallbackWaitAsync(string root)
    {
        var running = CreateRunningSupervisor(root, "log-burst");
        try
        {
            const int batches = 147;
            const int lines = batches * 128;
            for (var i = 0; i < lines; i++)
            {
                running.Supervisor.PublishLog(DateTimeOffset.Now, i.ToString(), "test", false);
                if ((i + 1) % 512 == 0) running.Supervisor.FlushLogs();
            }
            running.Supervisor.FlushLogs();
            await Task.Delay(TimeSpan.FromMilliseconds(2100));
            var sent = await DrainAsync(running.Queue);
            Require(sent.Count == batches, $"expected {batches} log batches, got {sent.Count}");
            var expected = 0;
            foreach (var batch in sent)
            {
                Require(batch.Type == HostMessageTypes.LogBatch &&
                        batch.Deadline <= batch.CreatedAt + HostProtocol.SuspectAfter,
                    "live logs exceeded the stale-event limit");
                foreach (var line in batch.Payload.EnumerateArray())
                    Require(line.GetProperty("Line").GetString() == (expected++).ToString(), "log order changed");
            }
            Require(expected == lines, $"expected {lines} lines, got {expected}");
        }
        finally
        {
            await StopAsync(running);
        }
    }

    private static async Task LogLinesNameTheNextEntityCaptureAsync(string root)
    {
        var clock = new HostEntityEpochClock();
        var running = CreateRunningSupervisor(root, "entity-epoch", clock);
        try
        {
            var applied = clock.BeginCapture();
            clock.MarkPublished(applied);
            running.Supervisor.PublishLog(DateTimeOffset.Now, "35|raw|TETHER|", "[00:00:00.000] 35 23:4001A001::10001234::0000:0000:002D:", false);
            var capture = clock.BeginCapture();
            running.Supervisor.PublishFfxivEntityDelta(new HostFfxivEntityDelta(
                1363, 0x10001234, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], [], capture));
            clock.MarkPublished(capture);
            // No Host is attached, so the flush timer is not running; an ordered state event
            // flushes the lines produced before it.
            running.Supervisor.PublishZone(1363, "Dancing Mad (Ultimate)");
            var sent = await DrainAsync(running.Queue);
            var batch = sent.FirstOrDefault(envelope => envelope.Type == HostMessageTypes.LogBatch)
                        ?? throw new InvalidOperationException($"no log batch was sent; sent=[{Describe(sent)}]");
            var required = batch.Payload.EnumerateArray().Single().GetProperty("EntityEpoch").GetInt64();
            var delta = sent.FirstOrDefault(envelope => envelope.Type == HostMessageTypes.FfxivEntityDelta)
                        ?? throw new InvalidOperationException($"an unchanged capture was not sent; sent=[{Describe(sent)}]");
            Require(required == applied + 1 && delta.Payload.GetProperty("Epoch").GetInt64() == required,
                $"the tether line waits for epoch {required}, but the capture after it was sent as {delta.Payload.GetProperty("Epoch").GetInt64()}");
        }
        finally
        {
            await StopAsync(running);
        }
    }

    private sealed record RunningSupervisor(ActHostSupervisor Supervisor, HostIpcClient Client, BoundedHostMessageQueue Queue);

    // The supervisor normally reaches Running only through a real Host handshake. Setting
    // the two lifecycle fields isolates its publication order without a Host process.
    private static RunningSupervisor CreateRunningSupervisor(string root, string name, HostEntityEpochClock? entityEpochClock = null)
    {
        var scope = Path.Combine(root, "trigger-ordering", name);
        var logger = new PluginLogger(DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>());
        var client = new HostIpcClient(logger);
        var supervisor = new ActHostSupervisor(
            Path.Combine(scope, "host"),
            Path.Combine(scope, "plugins"),
            Path.Combine(scope, "config"),
            client,
            logger,
            entityEpochClock: entityEpochClock);
        SetField(client, "sessionId", name);
        SetField(supervisor, "sessionId", name);
        SetField(client, "status", HostConnectionStatus.Connected);
        SetField(supervisor, "state", HostSupervisorState.Running);
        var queue = (BoundedHostMessageQueue)(typeof(HostIpcClient)
            .GetField("outbound", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(client)!);
        return new RunningSupervisor(supervisor, client, queue);
    }

    private static async Task StopAsync(RunningSupervisor running)
    {
        SetField(running.Supervisor, "state", HostSupervisorState.Stopped);
        SetField(running.Client, "status", HostConnectionStatus.Stopped);
        // The supervisor owns and disposes its IPC client.
        await running.Supervisor.DisposeAsync();
    }

    private static async Task<List<HostEnvelope>> DrainAsync(BoundedHostMessageQueue queue)
    {
        var sent = new List<HostEnvelope>();
        while (true)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            try
            {
                var frame = (await queue.DequeueAsync(timeout.Token)) with { Sequence = sent.Count + 1 };
                using var stream = new MemoryStream();
                await HostFrameCodec.WriteAsync(stream, frame, CancellationToken.None);
                stream.Position = 0;
                sent.Add(await HostFrameCodec.ReadAsync(stream, CancellationToken.None)
                    ?? throw new InvalidDataException("Missing IPC frame."));
            }
            catch (OperationCanceledException)
            {
                return sent;
            }
        }
    }

    private static string Describe(IEnumerable<HostEnvelope> envelopes)
        => string.Join(",", envelopes.Select(envelope => envelope.Type));

    private static void SetField(object target, string name, object value)
        => (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, name)).SetValue(target, value);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
