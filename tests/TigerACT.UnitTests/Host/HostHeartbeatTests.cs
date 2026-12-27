using TigerACT.Host;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class HostHeartbeatTests
{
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
