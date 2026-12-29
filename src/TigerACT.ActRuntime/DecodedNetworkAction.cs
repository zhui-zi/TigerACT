using System.Globalization;
using System.Runtime.CompilerServices;
using static TigerACT.ActRuntime.ParsedLogLine;

namespace TigerACT.ActRuntime;

internal readonly record struct ActionTargetKey(string PacketId, string TargetId)
{
    // All targets of an area action share one packet ID. Both fields identify the result queue.
    internal static ActionTargetKey Create(string? packetId, string targetId)
        => new(packetId?.Trim().ToUpperInvariant() ?? string.Empty, NormalizeActorId(targetId));

    internal static ActionTargetKey? FromResult(IReadOnlyList<string> fields, out long hp)
    {
        hp = 0;
        return fields.Count >= 6 && long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out hp)
            ? Create(fields[4], fields[2])
            : null;
    }
}

// A type 37 result consumes one hit in packet order, independently for each target.
internal sealed class PendingActionQueue<T> where T : class
{
    private readonly Dictionary<ActionTargetKey, Queue<T>> queues = [];

    internal IEnumerable<T> Hits => queues.Values.SelectMany(static queue => queue);

    internal void Clear() => queues.Clear();

    internal Queue<T> ForTarget(ActionTargetKey key)
    {
        if (queues.TryGetValue(key, out var queue)) return queue;
        queue = new Queue<T>();
        queues.Add(key, queue);
        return queue;
    }

    internal T? Confirm(IReadOnlyList<string> fields, out long hp)
    {
        if (ActionTargetKey.FromResult(fields, out hp) is not { } key ||
            !queues.TryGetValue(key, out var queue) || !queue.TryDequeue(out var hit))
            return null;

        if (queue.Count == 0) queues.Remove(key);
        return hit;
    }
}

internal readonly record struct NetworkDamageHit(long Amount, bool Critical, bool DirectHit);

// One immutable decode travels with the parsed line, including when buffered before pull.
internal sealed class DecodedNetworkAction
{
    private const int FirstEffect = 8;
    private const int EffectCount = 8;
    internal const int OwnerField = 47;
    private readonly HitBuffer hits;
    private readonly int hitCount;

    [InlineArray(EffectCount)]
    private struct HitBuffer
    {
        private NetworkDamageHit first;
    }

    internal ReadOnlySpan<NetworkDamageHit> Hits => hits[..hitCount];
    internal uint? ActionId { get; }
    internal uint? SourceEntityId { get; }
    internal string SourceId { get; }
    internal string? InlineOwnerId { get; }
    internal ActionTargetKey? Target { get; }
    internal long? TargetCurrentHp { get; }
    internal long TotalDamage { get; }
    internal bool Critical { get; }
    internal bool DirectHit { get; }
    internal bool HasCriticalDamage { get; }

    internal static DecodedNetworkAction? Decode(string[] fields)
        => fields.Length >= FirstEffect + 2 && fields[0] is "21" or "22" ? new(fields) : null;

    internal string ResolveOwnerId(ActorOwnership owners) => owners.ResolveActionOwner(SourceId, InlineOwnerId);

    internal static string? ReadInlineOwner(string[] fields)
    {
        // Index 46 is the target count. Older logs end at 47 with a checksum.
        if (fields.Length < OwnerField + 2 || ActorOwnership.IsPlayer(FullActorIdOrZero(fields[2]))) return null;
        var owner = FullActorIdOrZero(fields[OwnerField]);
        return ActorOwnership.IsPlayer(owner) ? FormatActorId(owner) : null;
    }

    private DecodedNetworkAction(string[] fields)
    {
        if (uint.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var actionId))
            ActionId = actionId;
        if (uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var sourceId))
            SourceEntityId = sourceId;
        SourceId = FormatActorId(sourceId);
        if (fields.Length > 25) TargetCurrentHp = ParseDecimalLong(fields[24]);

        // Short lines can still feed the raw fallback, but cannot be matched to a type 37 result.
        if (fields.Length >= 46)
        {
            Target = ActionTargetKey.Create(fields[44], fields[6]);
            InlineOwnerId = ReadInlineOwner(fields);
        }

        var end = Math.Min(FirstEffect + 2 * EffectCount, fields.Length);
        for (var index = FirstEffect; index + 1 < end; index += 2)
        {
            if (fields[index] is null or "" or "0" or "00000000" || fields[index + 1] is null ||
                !FfxivActionEffectDecoder.TryDecodeDamage(fields[index], fields[index + 1],
                    out var amount, out var critical, out var directHit))
                continue;

            // The raw fallback reports flags from all damage slots. Only positive hits
            // consume confirmations and guaranteed-hit samples.
            Critical |= critical;
            DirectHit |= directHit;
            if (amount <= 0)
                continue;

            hits[hitCount++] = new NetworkDamageHit(amount, critical, directHit);
            TotalDamage += amount;
            HasCriticalDamage |= critical;
        }
    }
}
