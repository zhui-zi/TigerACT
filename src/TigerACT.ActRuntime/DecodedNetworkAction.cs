using System.Globalization;
using System.Runtime.CompilerServices;

namespace TigerACT.ActRuntime;

internal readonly record struct ActionTargetKey(string PacketId, string TargetId)
{
    // All targets of an area action share one packet ID. Both fields identify the result queue.
    internal static ActionTargetKey Create(string? packetId, string targetId)
        => new(packetId?.Trim().ToUpperInvariant() ?? string.Empty, NormalizeId(targetId));

    internal static string NormalizeId(string id)
        => uint.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) && value != 0
            ? value.ToString("X8", CultureInfo.InvariantCulture)
            : string.Empty;
}

internal readonly record struct NetworkDamageHit(long Amount, bool Critical, bool DirectHit);

// One immutable decode travels with the parsed line, including when buffered before pull.
internal sealed class DecodedNetworkAction
{
    private const int FirstEffect = 8;
    private const int EffectCount = 8;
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
    internal string? OwnerId { get; }
    internal ActionTargetKey? Target { get; }
    internal long? TargetCurrentHp { get; }
    internal long TotalDamage { get; }
    internal bool Critical { get; }
    internal bool DirectHit { get; }
    internal bool HasCriticalDamage { get; }

    internal static DecodedNetworkAction? Decode(string[] fields)
        => fields.Length >= FirstEffect + 2 && fields[0] is "21" or "22" ? new(fields) : null;

    private DecodedNetworkAction(string[] fields)
    {
        if (uint.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var actionId))
            ActionId = actionId;
        if (uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var sourceId))
            SourceEntityId = sourceId;
        SourceId = sourceId == 0 ? string.Empty : sourceId.ToString("X8", CultureInfo.InvariantCulture);

        // Short lines can still feed the raw fallback, but cannot be matched to a type 37 result.
        if (fields.Length >= 46)
        {
            Target = ActionTargetKey.Create(fields[44], fields[6]);
            if (long.TryParse(fields[24], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp))
                TargetCurrentHp = hp;
            if (fields.Length > 46 && fields[46] is { Length: 8 } &&
                ActionTargetKey.NormalizeId(fields[46]) is { Length: > 0 } owner)
                OwnerId = owner;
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
