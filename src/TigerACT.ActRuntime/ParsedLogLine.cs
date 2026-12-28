using System.Globalization;

namespace TigerACT.ActRuntime;

internal readonly record struct ParsedLogLine(DateTimeOffset Timestamp, string[] Fields)
{
    internal DecodedNetworkAction? Action { get; } = DecodedNetworkAction.Decode(Fields);

    public ParsedLogLine(DateTimeOffset timestamp, string raw) : this(timestamp, Split(raw)) { }

    // A zero status reports a pooled tick. Its source fields do not identify the attacker.
    internal static bool HasPeriodicSource(string status)
        => uint.TryParse(status, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) && id != 0;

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
            "00" or "03" or "21" or "22" or "24" or "25" or "26" or "30" or "34" or "37" or "261";
    }

    // The opening action reaches the log reader before ACT creates the encounter.
    internal void Buffer(Queue<ParsedLogLine> pending, TimeSpan lifetime)
    {
        while (pending.TryPeek(out var first) && Timestamp - first.Timestamp > lifetime) pending.Dequeue();
        pending.Enqueue(this);
    }
}
