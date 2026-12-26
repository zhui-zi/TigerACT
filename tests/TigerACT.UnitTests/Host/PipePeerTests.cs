using System.IO.Pipes;
using System.Reflection;
using Dalamud.Plugin.Services;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Logging;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "plugins")]
public sealed class PipePeerTests
{
    [Fact]
    public async Task WrongProcessGetsNoHelloAndTheNextSessionCanConnect()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var log = new PluginLogger(DispatchProxy.Create<IPluginLog, SilentLog>());
        await using var client = new HostIpcClient(log);

        foreach (var expected in new[] { Environment.ProcessId + 1, Environment.ProcessId })
        {
            var session = Guid.NewGuid().ToString("N");
            var name = $"TigerACT-test-{session}";
            await using var input = Server(name + "-g2h", PipeDirection.In);
            await using var output = Server(name + "-h2g", PipeDirection.Out);
            var connected = Task.WhenAll(input.WaitForConnectionAsync(token), output.WaitForConnectionAsync(token));
            var start = client.ConnectAsync(name, session, expected, token);
            await connected;
            if (expected != Environment.ProcessId)
            {
                await Assert.ThrowsAsync<IOException>(() => start);
                Assert.Equal(HostConnectionStatus.Stopped, client.Status);
                Assert.Equal(0, await input.ReadAsync(new byte[1], token));
                continue;
            }

            await start;
            Assert.Equal(HostMessageTypes.Hello, (await HostFrameCodec.ReadAsync(input, token))?.Type);
            Assert.Equal(HostMessageTypes.Permissions, (await HostFrameCodec.ReadAsync(input, token))?.Type);
            var stop = client.StopAsync(token);
            Assert.Equal(HostMessageTypes.Shutdown, (await HostFrameCodec.ReadAsync(input, token))?.Type);
            await HostFrameCodec.WriteAsync(output, HostEnvelope.Create(session, 1, HostMessageTypes.ShutdownAck,
                HostMessagePriority.Control, new { }), token);
            await stop;
        }
    }

    private static NamedPipeServerStream Server(string name, PipeDirection direction)
        => new(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    public class SilentLog : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }
}
