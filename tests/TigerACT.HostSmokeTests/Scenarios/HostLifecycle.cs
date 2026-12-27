using System.Diagnostics;
using System.Text.Json;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    async Task ValidateSequenceRegressionTerminatesHostAsync()
    {
        var (host, pipe, session) = await StartConnectedHostAsync();
        await using (pipe)
        using (host)
        {
            _ = await ReadWithTimeoutAsync(pipe);
            var hello = HostEnvelope.Create(
                session,
                1,
                HostMessageTypes.Hello,
                HostMessagePriority.Control,
                new HostHello("test", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
            await HostFrameCodec.WriteAsync(pipe.Writer, hello, CancellationToken.None);
            await ReadUntilAsync(pipe, HostMessageTypes.HelloAck);
            await HostFrameCodec.WriteAsync(pipe.Writer, hello, CancellationToken.None);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var (output, error) = ReadProcessLog(host);
            Assert(
                host.ExitCode != 0 &&
                error.Contains("IPC sequence regressed", StringComparison.Ordinal),
                "Host accepted a regressed IPC sequence." +
                $"{Environment.NewLine}{output}{Environment.NewLine}{error}");
        }
    }

    async Task ValidateExpiredMessageIsDroppedAsync()
    {
        var (host, pipe, session) = await StartConnectedHostAsync();
        await using (pipe)
        using (host)
        {
            _ = await ReadWithTimeoutAsync(pipe);
            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    1,
                    HostMessageTypes.Hello,
                    HostMessagePriority.Control,
                    new HostHello("test", "1", Environment.ProcessId, [HostProtocol.CurrentVersion])),
                CancellationToken.None);
            await ReadUntilAsync(pipe, HostMessageTypes.HelloAck);
            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    2,
                    HostMessageTypes.CommandRequest,
                    HostMessagePriority.Control,
                    new HostCommandRequest(
                        "untrusted.test",
                        "powershell",
                        new Dictionary<string, string>()),
                    "expired-command",
                    DateTimeOffset.UtcNow.AddSeconds(-1)),
                CancellationToken.None);
            var heartbeatEnvelope = await ReadUntilAsync(pipe, HostMessageTypes.Heartbeat);
            var heartbeat = heartbeatEnvelope.Payload.Deserialize<HostHeartbeat>()
                            ?? throw new InvalidDataException("Host returned no heartbeat.");
            Assert(
                heartbeat.LastReceivedSequence == 2,
                "Host did not acknowledge receipt of the expired frame.");
            Assert(
                heartbeat.WorkingSetBytes > 0 &&
                heartbeat.ThreadCount > 0 &&
                heartbeat.PrivateBytes > 0 &&
                heartbeat.AvailablePhysicalMemoryBytes > 0,
                "Host heartbeat did not publish process counters and system memory headroom.");
            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    3,
                    HostMessageTypes.Shutdown,
                    HostMessagePriority.Control,
                    new HostHealth("stopping", "test", DateTimeOffset.UtcNow),
                    "expired-test-shutdown"),
                CancellationToken.None);
            await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var (output, error) = ReadProcessLog(host);
            Assert(
                !output.Contains("command result correlation=expired-command", StringComparison.Ordinal) &&
                error.Contains("Expired game-side IPC message dropped", StringComparison.Ordinal),
                "Host executed or failed to report an expired command frame." +
                $"{Environment.NewLine}{output}{Environment.NewLine}{error}");
        }
    }

    async Task ValidateHandshakeCommandBoundaryAndShutdownAsync()
    {
        var (host, pipe, session) = await StartConnectedHostAsync();
        await using (pipe)
        using (host)
        {
            var first = await ReadWithTimeoutAsync(pipe);
            Assert(first.Type == HostMessageTypes.Hello, "Host did not send hello first.");

            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    1,
                    HostMessageTypes.Hello,
                    HostMessagePriority.Control,
                    new HostHello("test", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]),
                    "hello-test"),
                CancellationToken.None);
            await ReadUntilAsync(pipe, HostMessageTypes.HelloAck);
            await ReadUntilAsync(pipe, HostMessageTypes.Heartbeat);

            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    2,
                    HostMessageTypes.CommandRequest,
                    HostMessagePriority.Control,
                    new HostCommandRequest(
                        "untrusted.test",
                        "powershell",
                        new Dictionary<string, string> { ["script"] = "should-not-run" }),
                    "command-test"),
                CancellationToken.None);
            var denial = await ReadUntilAsync(pipe, HostMessageTypes.CommandResult);
            var result = denial.Payload.Deserialize<HostCommandResult>()
                         ?? throw new InvalidDataException("Host returned no command result.");
            Assert(!result.Success && result.Status == "denied",
                "Host did not deny an arbitrary command request.");

            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    3,
                    HostMessageTypes.Shutdown,
                    HostMessagePriority.Control,
                    new HostHealth("stopping", "test", DateTimeOffset.UtcNow),
                    "shutdown-test"),
                CancellationToken.None);
            await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert(host.ExitCode == 0, $"Host clean shutdown exit code was {host.ExitCode}.");
        }
    }

    async Task ValidateHostCrashBreaksOnlyPipeAsync()
    {
        var (host, pipe, _) = await StartConnectedHostAsync();
        await using (pipe)
        using (host)
        {
            _ = await ReadWithTimeoutAsync(pipe);
            host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                var closed = await HostFrameCodec.ReadAsync(pipe.Reader, CancellationToken.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert(closed is null, "Killed Host left a readable IPC frame.");
            }
            catch (IOException)
            {
                // A broken pipe is the expected alternate result.
            }
        }
    }

    async Task ValidateDedicatedHostCrashDoesNotAffectSharedHostAsync()
    {
        var (sharedHost, sharedPipe, sharedSession) = await StartConnectedHostAsync();
        var (dedicatedHost, dedicatedPipe, dedicatedSession) = await StartConnectedHostAsync();
        await using (sharedPipe)
        await using (dedicatedPipe)
        using (sharedHost)
        using (dedicatedHost)
        {
            _ = await ReadWithTimeoutAsync(sharedPipe);
            await HostFrameCodec.WriteAsync(
                sharedPipe.Writer,
                HostEnvelope.Create(
                    sharedSession,
                    1,
                    HostMessageTypes.Hello,
                    HostMessagePriority.Control,
                    new HostHello(
                        "shared-host-smoke",
                        "1",
                        Environment.ProcessId,
                        [HostProtocol.CurrentVersion])),
                CancellationToken.None);
            await ReadUntilAsync(sharedPipe, HostMessageTypes.HelloAck);

            _ = await ReadWithTimeoutAsync(dedicatedPipe);
            await HostFrameCodec.WriteAsync(
                dedicatedPipe.Writer,
                HostEnvelope.Create(
                    dedicatedSession,
                    1,
                    HostMessageTypes.Hello,
                    HostMessagePriority.Control,
                    new HostHello(
                        "isolated-host-smoke",
                        "1",
                        Environment.ProcessId,
                        [HostProtocol.CurrentVersion])),
                CancellationToken.None);
            await ReadUntilAsync(dedicatedPipe, HostMessageTypes.HelloAck);

            dedicatedHost.Kill(entireProcessTree: true);
            await dedicatedHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));

            await HostFrameCodec.WriteAsync(
                sharedPipe.Writer,
                HostEnvelope.Create(
                    sharedSession,
                    2,
                    HostMessageTypes.CommandRequest,
                    HostMessagePriority.Control,
                    new HostCommandRequest(
                        "untrusted.host-crash-smoke",
                        "powershell",
                        new Dictionary<string, string>()),
                    "shared-after-host-crash"),
                CancellationToken.None);
            var response = await ReadUntilAsync(sharedPipe, HostMessageTypes.CommandResult);
            var result = response.Payload.Deserialize<HostCommandResult>()
                         ?? throw new InvalidDataException(
                             "Shared Host returned no command result after the dedicated Host crash.");
            Assert(
                !result.Success && result.Status == "denied",
                "The shared Host stopped responding after the dedicated Host crashed.");

            await HostFrameCodec.WriteAsync(
                sharedPipe.Writer,
                HostEnvelope.Create(
                    sharedSession,
                    3,
                    HostMessageTypes.Shutdown,
                    HostMessagePriority.Control,
                    new HostHealth(
                        "stopping",
                        "dual-host crash isolation smoke",
                        DateTimeOffset.UtcNow)),
                CancellationToken.None);
            await ReadUntilAsync(sharedPipe, HostMessageTypes.ShutdownAck);
            await sharedHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert(
                sharedHost.ExitCode == 0,
                $"Shared Host exit code after dedicated host crash was {sharedHost.ExitCode}.");
        }
    }

    async Task ValidateAbruptClientDisconnectAsync()
    {
        var (host, pipe, _) = await StartConnectedHostAsync();
        using (host)
        {
            await pipe.DisposeAsync();
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var (output, error) = ReadProcessLog(host);
            Assert(
                host.ExitCode == 0,
                $"Host disconnect exit code was {host.ExitCode}.{Environment.NewLine}" +
                $"stdout:{Environment.NewLine}{output}{Environment.NewLine}" +
                $"stderr:{Environment.NewLine}{error}");
        }
    }

    async Task ValidateBlockedReaderRemainsOutOfProcessAsync()
    {
        var (host, pipe, session) = await StartConnectedHostAsync(faultInjection: true);
        await using (pipe)
        using (host)
        {
            var isolationStopwatch = Stopwatch.StartNew();
            _ = await ReadWithTimeoutAsync(pipe);
            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    1,
                    HostMessageTypes.Hello,
                    HostMessagePriority.Control,
                    new HostHello("test", "1", Environment.ProcessId, [HostProtocol.CurrentVersion])),
                CancellationToken.None);
            await ReadUntilAsync(pipe, HostMessageTypes.HelloAck);
            await HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    2,
                    HostMessageTypes.FaultInject,
                    HostMessagePriority.Control,
                    new HostFaultInjection("block-reader", 30_000)),
                CancellationToken.None);
            var blockedDataWrite = HostFrameCodec.WriteAsync(
                pipe.Writer,
                HostEnvelope.Create(
                    session,
                    3,
                    HostMessageTypes.LogBatch,
                    HostMessagePriority.Data,
                    Array.Empty<HostLogEvent>()),
                CancellationToken.None).AsTask();

            HostHeartbeat? stalled = null;
            for (var index = 0; index < 5; index++)
            {
                var heartbeat = await ReadUntilAsync(pipe, HostMessageTypes.Heartbeat);
                stalled = heartbeat.Payload.Deserialize<HostHeartbeat>();
                if (stalled?.LastReceivedSequence == 2)
                {
                    break;
                }
            }

            var exposedStall = stalled?.LastReceivedSequence == 2;
            var bridgeProgressed =
                isolationStopwatch.Elapsed < TimeSpan.FromSeconds(10);
            host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                await blockedDataWrite.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                // Killing the fault-injected Host is expected to break a pending data write.
            }
            var (output, error) = ReadProcessLog(host);
            Assert(
                exposedStall,
                "Fault-injected Host reader did not expose stalled processing progress. " +
                $"ack={stalled?.LastReceivedSequence}.{Environment.NewLine}{output}{Environment.NewLine}{error}");
            Assert(
                bridgeProgressed,
                "Blocked Host prevented the independent bridge test from making progress. " +
                $"elapsed={isolationStopwatch.Elapsed}.{Environment.NewLine}{output}{Environment.NewLine}{error}");
        }
    }
}
