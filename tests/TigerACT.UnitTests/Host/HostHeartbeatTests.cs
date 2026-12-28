using TigerACT.Host;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class HostHeartbeatTests
{
    [Fact]
    public void ExceptionsAndDiagnosticMessagesShareTheSameRepeatLimit()
    {
        var error = new InvalidOperationException(nameof(ExceptionsAndDiagnosticMessagesShareTheSameRepeatLimit));
        for (var count = 1; count <= 17; count++)
        {
            var reported = count % 2 == 0
                ? HostPluginBridge.ReportException("test", "startup", error)
                : HostPluginBridge.ReportDiagnosticMessage("test", "startup", error.GetType().FullName!,
                    error.Message, "", "", "", "", DateTimeOffset.UnixEpoch);
            Assert.Equal(count is 1 or 2 or 3 or 4 or 8 or 16, reported);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OptionalDiagnosticsCanFailWithoutInterruptingProgress(bool failHealth)
    {
        var heartbeat = Program.BuildHeartbeat(42, 2,
            () => failHealth ? throw new OutOfMemoryException() : [],
            () => throw new OutOfMemoryException());
        Assert.Equal(42, heartbeat.LastReceivedSequence);
        Assert.Equal(2, heartbeat.ControlQueueLength);
        Assert.True(heartbeat.WorkingSetBytes > 0);
        Assert.True(heartbeat.PrivateBytes > 0);
        Assert.True(heartbeat.ThreadCount > 0);
        Assert.Empty(heartbeat.Plugins);
        Assert.Empty(heartbeat.Stages);

        var stage = new HostPluginStage("test", "load", "ok", "", DateTimeOffset.UtcNow);
        var recovered = Program.BuildHeartbeat(43, 0, () => [], () => [stage]);
        Assert.Equal(43, recovered.LastReceivedSequence);
        Assert.Equal(stage, Assert.Single(recovered.Stages));
    }
}
