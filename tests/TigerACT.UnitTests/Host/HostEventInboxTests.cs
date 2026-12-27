using System.IO.Pipes;
using TigerACT.Host;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class HostEventInboxTests
{
    [Fact]
    public async Task CancellationUnblocksAFullInbox()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        using var stream = new MemoryStream();
        for (int i = 1; i <= 512; i++)
            await HostFrameCodec.WriteAsync(stream, HostEnvelope.Create("session", i, HostMessageTypes.LogBatch,
                HostMessagePriority.Data, Array.Empty<HostLogEvent>()), stop.Token);
        stream.Position = 0;
        var inbox = new HostEventInbox("session", (_, _) => { });
        var receive = inbox.ReceiveAsync(stream, stop.Token);
        Assert.False(receive.IsCompleted);
        Assert.True(stream.Position < stream.Length);
        stop.Cancel();
        await receive.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var sequence = 0;
        while (inbox.Reader.TryRead(out var frame)) Assert.Equal(++sequence, frame.Envelope.Sequence);
        Assert.InRange(sequence, 1, 511);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inbox.Reader.Completion);
    }

    [Fact]
    public async Task WaitingCallbackGetsItsReplyWhileCombatEventsRemainOrdered()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var session = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inbox = new HostEventInbox(session, (id, _) => reply.TrySetResult(id));
        await using var input = new NamedPipeServerStream(session, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var output = new NamedPipeClientStream(".", session, PipeDirection.Out, PipeOptions.Asynchronous);
        await Task.WhenAll(input.WaitForConnectionAsync(token), output.ConnectAsync(token));
        var receive = inbox.ReceiveAsync(input, token);
        long sequence = 0;
        ValueTask Write<T>(string type, T payload, DateTimeOffset? deadline = null, string? id = null)
            => HostFrameCodec.WriteAsync(output, HostEnvelope.Create(session, ++sequence, type,
                type == HostMessageTypes.CommandResult ? HostMessagePriority.Control : HostMessagePriority.Data,
                payload, id, deadline), token);

        await Write(HostMessageTypes.CombatStarted, new { });
        Assert.Equal(HostMessageTypes.CombatStarted, (await inbox.Reader.ReadAsync(token)).Envelope.Type);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        const int batches = 147;
        for (var i = 0; i < batches; i++)
            await Write(HostMessageTypes.LogBatch, new[] { new HostLogEvent(DateTimeOffset.UtcNow, $"line-{i}", false) }, deadline);
        await Write(HostMessageTypes.CombatEnded, new { });
        var completion = new HostCommandResult(true, "completed", null);
        await Write(HostMessageTypes.CommandResult, completion, DateTimeOffset.UnixEpoch, "expired");
        await Write(HostMessageTypes.CommandResult, completion, deadline, "current");
        Assert.Equal("current", await reply.Task.WaitAsync(token));
        for (var i = 0; i < batches; i++)
        {
            var frame = await inbox.Reader.ReadAsync(token);
            Assert.Equal(HostMessageTypes.LogBatch, frame.Envelope.Type);
            Assert.Equal(i + 2, frame.Envelope.Sequence);
            Assert.True(frame.ReceivedAt <= deadline);
        }
        Assert.Equal(HostMessageTypes.CombatEnded, (await inbox.Reader.ReadAsync(token)).Envelope.Type);
        Assert.Null((await inbox.Reader.ReadAsync(token)).Reply);
        Assert.Equal(completion, (await inbox.Reader.ReadAsync(token)).Reply);
        output.Close();
        await receive.WaitAsync(token);
        await inbox.Reader.Completion.WaitAsync(token);
    }

    [Theory]
    [InlineData("wrong", 2)]
    [InlineData("current", 1)]
    public async Task InvalidFramesCannotCompleteACommand(string session, int sequence)
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        await HostFrameCodec.WriteAsync(stream, HostEnvelope.Create("current", 1, HostMessageTypes.CombatStarted,
            HostMessagePriority.Data, new { }), token);
        await HostFrameCodec.WriteAsync(stream, HostEnvelope.Create(session, sequence, HostMessageTypes.CommandResult,
            HostMessagePriority.Control, new HostCommandResult(true, "completed", null)), token);
        stream.Position = 0;
        var delivered = false;
        var inbox = new HostEventInbox("current", (_, _) => delivered = true);
        await inbox.ReceiveAsync(stream, token);
        Assert.Equal(1, (await inbox.Reader.ReadAsync(token)).Envelope.Sequence);
        await Assert.ThrowsAsync<InvalidDataException>(() => inbox.Reader.Completion);
        Assert.False(delivered);
    }
}
