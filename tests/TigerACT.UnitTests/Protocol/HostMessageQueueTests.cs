using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Processes;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Protocol;

[Trait("Group", "runtime")]
public sealed class HostMessageQueueTests
{
    private static HostEnvelope Event(long sequence, string type = HostMessageTypes.LogBatch)
        => HostEnvelope.Create("test", sequence, type, HostMessagePriority.Data, sequence);

    [Theory]
    [InlineData(4)]
    [InlineData(1024)]
    public async Task CollapsedCombatCyclesLeaveNoPendingReads(int transitions)
    {
        using var queue = new BoundedHostMessageQueue();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        for (var i = 1; i <= transitions; i++)
            queue.TryEnqueue(Event(i, i % 2 == 1 ? HostMessageTypes.CombatStarted : HostMessageTypes.CombatEnded));

        Assert.Equal(2, queue.DataCount);
        Assert.Equal(1, (await queue.DequeueAsync(timeout.Token)).Sequence);
        Assert.Equal(transitions, (await queue.DequeueAsync(timeout.Token)).Sequence);
        var pending = queue.DequeueAsync(timeout.Token).AsTask();
        Assert.False(pending.IsCompleted);
        queue.TryEnqueue(Event(transitions + 1));
        Assert.Equal(transitions + 1, (await pending).Sequence);
        Assert.Equal(0, queue.DataCount);
    }

    [Fact]
    public async Task CancelledWaitDoesNotConsumeTheNextSessionMessage()
    {
        using var queue = new BoundedHostMessageQueue();
        using var cancelled = new CancellationTokenSource();
        var first = queue.DequeueAsync(cancelled.Token).AsTask();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        queue.TryEnqueue(Event(1));
        queue.Clear();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var next = queue.DequeueAsync(timeout.Token).AsTask();
        queue.Clear();
        Assert.False(next.IsCompleted);
        queue.TryEnqueue(Event(2));
        Assert.Equal(2, (await next).Sequence);
    }

    [Fact]
    public async Task DisposeReleasesAWaitingReader()
    {
        using var queue = new BoundedHostMessageQueue();
        var pending = queue.DequeueAsync(TestContext.Current.CancellationToken).AsTask();
        queue.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending.WaitAsync(
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.Throws<ObjectDisposedException>(() => queue.TryEnqueue(Event(1)));
    }

    [Fact]
    public async Task ConcurrentProducersDoNotLoseWakeupsOrDuplicateMessages()
    {
        const int count = 512;
        using var queue = new BoundedHostMessageQueue();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var waiting = queue.DequeueAsync(timeout.Token);
        var producers = Enumerable.Range(0, 4).Select(producer => Task.Run(() =>
        {
            for (int i = producer; i < count; i += 4) Assert.True(queue.TryEnqueue(Event(i)));
        }, timeout.Token)).ToArray();
        var seen = new HashSet<long> { (await waiting).Sequence };
        for (var i = 1; i < count; i++) Assert.True(seen.Add((await queue.DequeueAsync(timeout.Token)).Sequence));
        await Task.WhenAll(producers);
        Assert.Equal(0, queue.DroppedDataMessages);
        Assert.Equal(0, queue.DataCount);
    }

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
    public async Task ContinuousEntityUpdatesDoNotStarveCombatBatches()
    {
        using var queue = new BoundedHostMessageQueue();
        var session = Guid.NewGuid().ToString("N");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 127; i++)
            queue.TryEnqueue(HostEnvelope.Create(session, i + 1, HostMessageTypes.LogBatch, HostMessagePriority.Data, i));
        int delivered = 0;
        for (int i = 0; i < 254; i++)
        {
            queue.TryEnqueue(HostEnvelope.Create(session, i + 128, HostMessageTypes.FfxivEntityDelta, HostMessagePriority.State, i));
            var frame = await queue.DequeueAsync(timeout.Token);
            if (frame.Type == HostMessageTypes.LogBatch) Assert.Equal(delivered++, frame.Payload.GetInt32());
            else Assert.Equal(i, frame.Payload.GetInt32());
        }
        Assert.Equal(127, delivered);
        Assert.Equal(0, queue.DroppedDataMessages);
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
