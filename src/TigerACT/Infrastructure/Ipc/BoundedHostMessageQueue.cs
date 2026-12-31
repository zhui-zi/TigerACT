using TigerACT.Protocol;

namespace TigerACT.Infrastructure.Ipc;

internal sealed class BoundedHostMessageQueue(Action<string>? expired = null) : IDisposable
{
    private readonly object syncRoot = new();
    private readonly Queue<HostEnvelope> control = new();
    private readonly LinkedList<HostEnvelope> data = new();
    private readonly Dictionary<string, HostEnvelope> state = new(StringComparer.Ordinal);
    private readonly Queue<HostEnvelope> silverDasherData = new();
    private readonly Dictionary<string, HostEnvelope> silverDasherState = new(StringComparer.Ordinal);
    // Only an empty queue needs a wakeup. Coalescing data cannot leave stale permits.
    private TaskCompletionSource? readable;
    private bool stateSent;
    private long droppedDataMessages;
    private long droppedSilverDasherMessages;
    private bool disposed;

    public int ControlCount
    {
        get
        {
            lock (syncRoot)
            {
                return control.Count;
            }
        }
    }

    public int DataCount
    {
        get
        {
            lock (syncRoot)
            {
                return data.Count + state.Count;
            }
        }
    }

    public long DroppedDataMessages => Interlocked.Read(ref droppedDataMessages);

    public int SilverDasherCount
    {
        get
        {
            lock (syncRoot)
            {
                return silverDasherData.Count + silverDasherState.Count;
            }
        }
    }

    public long DroppedSilverDasherMessages
        => Interlocked.Read(ref droppedSilverDasherMessages);

    public bool TryEnqueue(HostEnvelope envelope)
    {
        lock (syncRoot)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsOrderedState(envelope.Type))
            {
                EnqueueOrderedStateLocked(envelope);
            }
            else switch (envelope.Priority)
            {
                case HostMessagePriority.Control:
                case HostMessagePriority.Critical:
                    if (control.Count >= HostProtocol.ControlQueueCapacity)
                    {
                        return false;
                    }

                    control.Enqueue(envelope);
                    break;
                case HostMessagePriority.State:
                    if (envelope.Type == HostMessageTypes.FfxivEntities)
                        state.Remove(HostMessageTypes.FfxivEntityDelta);
                    state[envelope.Type] = envelope;
                    break;
                case HostMessagePriority.SilverDasherState:
                    silverDasherState[envelope.Type] = envelope;
                    break;
                case HostMessagePriority.SilverDasherData:
                    if (silverDasherData.Count >= HostProtocol.SilverDasherQueueCapacity)
                    {
                        silverDasherData.Dequeue();
                        Interlocked.Increment(ref droppedSilverDasherMessages);
                    }

                    silverDasherData.Enqueue(envelope);
                    break;
                default:
                    if (data.Count >= HostProtocol.DataQueueCapacity)
                    {
                        DropOldestDataLocked();
                    }

                    data.AddLast(envelope);
                    break;
            }

            WakeReadersLocked();
            return true;
        }
    }

    private void WakeReadersLocked()
    {
        readable?.TrySetResult();
        readable = null;
    }

    internal void RecordDropped() => Interlocked.Increment(ref droppedDataMessages);

    /// <summary>Counts a message discarded because its deadline passed before it was written.</summary>
    public void RecordExpired(HostEnvelope envelope)
    {
        RecordDropped();
        expired?.Invoke(envelope.Type);
    }

    public async ValueTask<HostEnvelope> DequeueAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? wait = null;
            HostEnvelope envelope;
            lock (syncRoot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!TryTakeLocked(out envelope))
                {
                    readable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = readable.Task;
                }
            }

            if (wait is null)
            {
                if (envelope.Deadline is not { } deadline || deadline >= DateTimeOffset.UtcNow)
                    return envelope;
                // Logging an expired frame must never hold up a framework-thread producer.
                RecordExpired(envelope);
                continue;
            }

            // Cancellation belongs to this read, not to the next session's reader.
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryTakeLocked(out HostEnvelope envelope)
    {
        if (control.TryDequeue(out envelope!))
        {
            return true;
        }

        // A continuously refreshed entity snapshot must not starve the ordered log lane.
        if (state.Count > 0 && (!stateSent || data.Count == 0))
        {
            var key = state.First().Key;
            if (key == HostMessageTypes.FfxivEntityDelta && state.ContainsKey(HostMessageTypes.FfxivEntities))
                key = HostMessageTypes.FfxivEntities;
            state.Remove(key, out envelope!);
            stateSent = true;
            return true;
        }

        if (data.First is { } next)
        {
            data.RemoveFirst();
            stateSent = false;
            envelope = next.Value;
            return true;
        }

        if (silverDasherState.Count > 0)
        {
            var pair = silverDasherState.First();
            silverDasherState.Remove(pair.Key);
            envelope = pair.Value;
            return true;
        }

        return silverDasherData.TryDequeue(out envelope!);
    }

    // Triggernometry tags every log line with the zone and combat state current when the
    // Host processes it, so these transitions travel in the log lane at their exact place.
    private static bool IsOrderedState(string type)
        => type is HostMessageTypes.ZoneChanged or HostMessageTypes.FieldInstance or HostMessageTypes.CombatStarted or HostMessageTypes.CombatEnded;

    private static bool IsCombatState(string type)
        => type is HostMessageTypes.CombatStarted or HostMessageTypes.CombatEnded;

    private void EnqueueOrderedStateLocked(HostEnvelope envelope)
    {
        if (IsCombatState(envelope.Type) && data.Last is { } tail && IsCombatState(tail.Value.Type))
        {
            if (tail.Value.Type == envelope.Type)
            {
                tail.Value = envelope;
                return;
            }

            // Back-to-back transitions with no logs between them come from noisy open-world
            // combat detection. Collapse whole start/end cycles, but keep the first and the
            // newest edge so TN still sees the end-then-start that resets per-pull state.
            if (tail.Previous is { } middle && IsCombatState(middle.Value.Type) &&
                middle.Previous is { } first && IsCombatState(first.Value.Type))
            {
                data.Remove(middle);
                data.Remove(tail);
            }
        }

        if (data.Count >= HostProtocol.DataQueueCapacity) DropOldestDataLocked();
        data.AddLast(envelope);
    }

    private void DropOldestDataLocked()
    {
        // Ordered zone/combat state costs a few bytes and must never be shed for log volume.
        var node = data.First;
        while (node is not null && IsOrderedState(node.Value.Type))
        {
            node = node.Next;
        }

        data.Remove(node ?? data.First!);
        Interlocked.Increment(ref droppedDataMessages);
    }

    public void Clear()
    {
        lock (syncRoot)
        {
            control.Clear();
            data.Clear();
            state.Clear();
            stateSent = false;
            silverDasherData.Clear();
            silverDasherState.Clear();
        }
    }

    public void Dispose()
    {
        lock (syncRoot)
        {
            disposed = true;
            WakeReadersLocked();
        }
    }
}
