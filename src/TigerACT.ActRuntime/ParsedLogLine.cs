using System.Globalization;

namespace TigerACT.ActRuntime;

internal readonly record struct ParsedLogLine(DateTimeOffset Timestamp, string[] Fields)
{
    internal DecodedNetworkAction? Action { get; } = DecodedNetworkAction.Decode(Fields);

    public ParsedLogLine(DateTimeOffset timestamp, string raw) : this(timestamp, Split(raw)) { }

    internal static long? ParseDecimalLong(string value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    internal static string FormatActorId(uint actorId)
        => actorId == 0 ? string.Empty : actorId.ToString("X8", CultureInfo.InvariantCulture);

    private static uint ParseHexId(string? value)
        => uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ? id : 0;

    internal static string NormalizeActorId(string? value) => FormatActorId(ParseHexId(value));

    // Spawn and owner fields require all eight digits. Other events can omit leading zeros.
    internal static uint FullActorIdOrZero(string value) => value is { Length: 8 } ? ParseHexId(value) : 0;

    internal static string? ParseFullActorId(string value)
    {
        var id = FullActorIdOrZero(value);
        return id == 0 ? null : FormatActorId(id);
    }

    // A zero status reports a pooled tick. Its source fields do not identify the attacker.
    internal static bool HasPeriodicSource(string status) => ParseHexId(status) != 0;

    // Passive recovery can appear in the next player HP sample without a healing result.
    // Accept only an observed increase of one full 2% step, never synthesize HP.
    internal static bool IsPlayerRegenStep(uint target, long before, long after, long maximum)
        => ActorOwnership.IsPlayer(target) && before > 0 && maximum >= 50 &&
           after > before && after <= maximum && after - before == maximum / 50;

    internal static string[] Split(string line)
    {
        if (string.IsNullOrEmpty(line)) return [];
        if (line[^1] is '\r' or '\n') line = line.TrimEnd('\r', '\n');
        return line.Split('|');
    }

    internal static bool TryHeader(string raw, out ReadOnlySpan<char> type, out DateTimeOffset timestamp)
    {
        type = default;
        timestamp = default;
        var line = raw.AsSpan();
        var separator = line.IndexOf('|');
        if (separator <= 0) return false;
        type = line[..separator].Trim();
        var time = line[(separator + 1)..];
        var end = time.IndexOf('|');
        return !type.IsEmpty && DateTimeOffset.TryParse(end < 0 ? time : time[..end], CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces, out timestamp);
    }

    internal bool TryGetPhaseAction(out uint action)
    {
        action = 0;
        return Fields.Length > 4 && Fields[0] is "20" or "21" &&
            uint.TryParse(Fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out action);
    }

    internal static bool IsCombatInput(string raw)
    {
        var separator = raw.IndexOf('|');
        return separator > 0 && raw.AsSpan(0, separator) is
            "00" or "03" or "21" or "22" or "24" or "25" or "26" or "30" or "34" or "37" or "38" or "261";
    }

    // The opening action reaches the log reader before ACT creates the encounter.
    internal void Buffer(Queue<ParsedLogLine> pending, TimeSpan lifetime, PeriodicEffectTracker? prePullEffects = null)
    {
        while (pending.TryPeek(out var first) && Timestamp - first.Timestamp > lifetime)
        {
            pending.Dequeue();
            // An application can outlive the buffered actions. Keep its state in wire order.
            prePullEffects?.Observe(first.Timestamp, first.Fields);
        }
        pending.Enqueue(this);
    }
}
