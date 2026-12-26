using System.Globalization;

namespace TigerACT.ActRuntime;

// Status-zero ticks combine all active regens on the recipient. Their source field
// can be an unrelated actor, including the recipient's dance partner.
internal sealed class PeriodicHealingTracker
{
    internal readonly record struct Regen(
        uint StatusId, string Name, string SourceId, string SourceName, int Potency,
        DateTimeOffset Applied, DateTimeOffset Expires, string? Header);

    private readonly Dictionary<string, List<Regen>> byTarget = new(StringComparer.OrdinalIgnoreCase);

    // Only effects contributing to the combined tick belong here. Ground heals,
    // shields and individually tagged procs have independent network events.
    private static int Potency(uint status) => status switch
    {
        0x96 or 0x344 => 150,
        0x9E or 0x343 or 0xA74 => 250,
        0xED => 25,
        0x13B or 0x752 => 80,
        0x3BC or 0x49C or 0x74C or 0x757 or 0x83C or 0xA39 or 0xA51 or 0xA87 or 0xB7A or 0xF2D => 100,
        0x72B or 0xF3C => 300,
        0x9BF or 0xA79 or 0xA91 or 0xF0E or 0xF33 or 0xF40 => 200,
        0xA26 or 0xE35 => 50,
        0xA3C => 130,
        0xF28 or 0xF36 => 175,
        _ => 0,
    };

    internal void Clear() => byTarget.Clear();

    internal void Observe(DateTimeOffset time, string[] fields, string? header = null)
    {
        if (fields.Length < 3) return;
        if (fields[0] == "25")
        {
            byTarget.Remove(NetworkLogImporter.NormalizeActorId(fields[2]));
            return;
        }
        if (fields.Length < 9 || fields[0] is not ("26" or "30") ||
            !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var status))
            return;
        var potency = Potency(status);
        if (potency == 0) return;

        var target = NetworkLogImporter.NormalizeActorId(fields[7]);
        var source = NetworkLogImporter.NormalizeActorId(fields[5]);
        if (target.Length == 0 || source.Length == 0) return;
        if (!byTarget.TryGetValue(target, out var active))
        {
            if (fields[0] == "30") return;
            byTarget.Add(target, active = []);
        }
        for (var i = active.Count - 1; i >= 0; i--)
        {
            var effect = active[i];
            if (effect.Expires < time || effect.StatusId == status && effect.SourceId == source)
                active.RemoveAt(i);
        }
        if (fields[0] == "26" &&
            double.TryParse(fields[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) &&
            duration is > 0 and <= 9999 && duration < (DateTimeOffset.MaxValue - time).TotalSeconds)
        {
            active.Add(new(status, fields[3].Trim(), source, fields[6].Trim(), potency,
                time, time.AddSeconds(duration), header));
        }
        if (active.Count == 0) byTarget.Remove(target);
    }

    internal IReadOnlyList<Regen> Active(string target, DateTimeOffset time)
    {
        if (!byTarget.TryGetValue(target, out var active)) return [];
        for (var i = active.Count - 1; i >= 0; i--)
            if (active[i].Expires < time) active.RemoveAt(i);
        if (active.Count == 0) byTarget.Remove(target);
        return active;
    }

    internal IEnumerable<string> Headers(DateTimeOffset time)
    {
        foreach (var active in byTarget.Values)
            foreach (var effect in active)
                if (effect.Applied <= time && effect.Expires >= time && effect.Header != null)
                    yield return effect.Header;
    }
}
