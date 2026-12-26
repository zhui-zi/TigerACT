using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using TigerACT.Protocol;

namespace TigerACT.Host;

internal sealed class HostEventInbox(string sessionId, Action<string?, HostCommandResult> completeCommand)
{
    private readonly Channel<Frame> pending = Channel.CreateBounded<Frame>(new BoundedChannelOptions(256)
    {
        SingleWriter = true,
        SingleReader = true,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.Wait,
    });

    internal readonly record struct Frame(HostEnvelope Envelope, DateTimeOffset ReceivedAt, HostCommandResult? Reply);

    internal ChannelReader<Frame> Reader => pending.Reader;

    internal async Task ReceiveAsync(Stream input, CancellationToken token)
    {
        long previous = 0;
        try
        {
            while (await HostFrameCodec.ReadAsync(input, token).ConfigureAwait(false) is { } envelope)
            {
                var receivedAt = DateTimeOffset.Now;
                if (!string.Equals(envelope.SessionId, sessionId, StringComparison.Ordinal))
                    throw new InvalidDataException("IPC session identifier mismatch.");
                if (envelope.Sequence <= previous)
                    throw new InvalidDataException($"IPC sequence regressed from {previous} to {envelope.Sequence}.");
                previous = envelope.Sequence;

                // A synchronous extension callback can be waiting for this very reply.
                // Only signal its task here. Plugin events and acknowledgements stay ordered.
                HostCommandResult? reply = null;
                if (envelope.Type == HostMessageTypes.CommandResult && !(envelope.Deadline < receivedAt))
                {
                    reply = envelope.Payload.Deserialize<HostCommandResult>();
                    if (reply is not null) completeCommand(envelope.CorrelationId, reply);
                }
                await pending.Writer.WriteAsync(new(envelope, receivedAt, reply), token).ConfigureAwait(false);
            }
            pending.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            pending.Writer.TryComplete(ex);
        }
    }
}
