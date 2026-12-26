using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Processes;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Protocol;

[Trait("Group", "runtime")]
public sealed class HostMessageQueueTests
{
    [Fact]
    public async Task DataOverflowPreservesExactlyOneZoneChange()
    {
        using var queue = new BoundedHostMessageQueue();
        var session = Guid.NewGuid().ToString("N");
        queue.TryEnqueue(HostEnvelope.Create(session, 1, HostMessageTypes.ZoneChanged, HostMessagePriority.Data,
            new HostZoneEvent(1238, "Kept", DateTimeOffset.UnixEpoch)));
        for (var index = 0; index < HostProtocol.DataQueueCapacity + 16; index++)
            queue.TryEnqueue(HostEnvelope.Create(session, index + 2, HostMessageTypes.LogBatch, HostMessagePriority.Data, new { index }));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var zones = 0;
        while (queue.DataCount > 0)
            if ((await queue.DequeueAsync(timeout.Token)).Type == HostMessageTypes.ZoneChanged) zones++;
        Assert.Equal(1, zones);
    }

    [Fact]
    public async Task ExpiredMessagesAreDroppedAndCounted()
    {
        using var queue = new BoundedHostMessageQueue();
        var session = Guid.NewGuid().ToString("N");
        queue.TryEnqueue(HostEnvelope.Create(session, 1, HostMessageTypes.LogBatch, HostMessagePriority.Data,
            new { value = "expired" }, deadline: DateTimeOffset.UnixEpoch));
        queue.TryEnqueue(HostEnvelope.Create(session, 2, HostMessageTypes.LogBatch, HostMessagePriority.Data,
            new { value = "fresh" }));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var first = await queue.DequeueAsync(timeout.Token);
        Assert.Equal("fresh", first.Payload.GetProperty("value").GetString());
        Assert.Equal(1, queue.DroppedDataMessages);
    }

    [Fact]
    public void LinesDuringCaptureRequireTheFollowingSnapshot()
    {
        var clock = new HostEntityEpochClock();
        Assert.False(clock.IsCaptureAwaited);
        var first = clock.BeginCapture();
        clock.MarkPublished(first);
        var line = clock.RequireNextCapture();
        Assert.Equal(first + 1, line);
        Assert.Equal(line, clock.RequireNextCapture());
        Assert.True(clock.IsCaptureAwaited);

        var second = clock.BeginCapture();
        Assert.Equal(line, second);
        Assert.Equal(second + 1, clock.RequireNextCapture());
        clock.MarkPublished(second);
        Assert.True(clock.IsCaptureAwaited);
        clock.MarkPublished(clock.BeginCapture());
        Assert.False(clock.IsCaptureAwaited);
    }
}
