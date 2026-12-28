using System.Globalization;

namespace TigerACT.ActRuntime;

internal readonly record struct NetworkDamageFallbackEvent(
    uint SourceId,
    string SourceName,
    string TargetName,
    string ActionName,
    long Damage,
    bool IsCritical,
    bool IsDirectHit,
    uint ActionId = 0);

internal static class NetworkDamageFallbackParser
{
    public static bool TryParse(string rawLine, out NetworkDamageFallbackEvent damageEvent)
        => TryParse(new ParsedLogLine(default, rawLine), out damageEvent);

    internal static bool TryParse(in ParsedLogLine line, out NetworkDamageFallbackEvent damageEvent)
    {
        var fields = line.Fields;
        damageEvent = default;
        if (fields.Length >= 20 && fields[0] == "24" && fields[4] == "DoT")
        {
            return TryParsePeriodicDamage(fields, out damageEvent);
        }

        if (line.Action is not { TotalDamage: > 0, SourceEntityId: { } sourceId } action)
            return false;

        damageEvent = new NetworkDamageFallbackEvent(
            sourceId,
            fields[3],
            fields[7],
            fields[5],
            action.TotalDamage,
            action.Critical,
            action.DirectHit,
            action.ActionId ?? 0);
        return true;
    }

    private static bool TryParsePeriodicDamage(
        IReadOnlyList<string> fields,
        out NetworkDamageFallbackEvent damageEvent)
    {
        damageEvent = default;
        if (!ParsedLogLine.HasPeriodicSource(fields[5]) ||
            !uint.TryParse(
                fields[17],
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out var sourceId) ||
            !long.TryParse(
                fields[6],
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out var damage) ||
            damage <= 0)
        {
            return false;
        }

        // Periodic-effect lines carry their original source at 17/18; fields 2/3 are
        // the target. This attribution is stable across client languages and regions.
        damageEvent = new NetworkDamageFallbackEvent(
            sourceId,
            fields[18],
            fields[3],
            "DoT",
            damage,
            false,
            false);
        return true;
    }
}
