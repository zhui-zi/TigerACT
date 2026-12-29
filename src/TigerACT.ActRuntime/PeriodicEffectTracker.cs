using System.Globalization;
using FFXIV_ACT_Plugin.Resource;
using FFXIV_ACT_Plugin.Resource.Definitions;

namespace TigerACT.ActRuntime;

internal readonly record struct PeriodicDamageShare(
    string SourceId, string Action, long Weight, bool Critical = false, bool DirectHit = false, string SourceName = "");

// A status-zero tick combines effects on the target. The source field can be unrelated.
internal sealed class PeriodicEffectTracker(Func<uint, int> resolvePotency)
{
    internal readonly record struct Effect(
        uint StatusId, string Name, string SourceId, string SourceName, int Potency,
        DateTimeOffset Applied, DateTimeOffset Expires, string? Header);

    private readonly Dictionary<string, List<Effect>> byTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingTick> pending = new(StringComparer.OrdinalIgnoreCase);
    internal static readonly TimeSpan SnapshotGrace = TimeSpan.FromMilliseconds(5);

    internal readonly record struct PendingTick(DateTimeOffset Time, string[] Fields, long ExpectedHp, int Line);

    internal static PeriodicEffectTracker Healing() => new(HealingPotency);

    internal static PeriodicEffectTracker Damage(IDefinitionRepository definitions)
        => new(status => definitions.GetStatusEffectById(status)?.TimeProc is
            { Type: TimeProc.TickType.DoT, Potency: > 0 and <= int.MaxValue } tick ? (int)tick.Potency : PvpDamagePotency(status));

    // Base tick weights from ActionTransient for PvP statuses absent from ACT.
    // The server's pooled amount already includes buffs and mitigation.
    private static int PvpDamagePotency(uint status) => status switch
    {
        0xC07 or 0xC11 or 0xC24 => 3000,
        0x7E3 or 0xC9F or 0x1010 or 0x10DF => 4000,
        0xC9B => 4500,
        0xBDE or 0xC70 or 0xC92 => 5000,
        0xC30 => 9000,
        _ => 0,
    };

    // Only effects contributing to the combined tick belong here. Ground heals,
    // shields and individually tagged procs have independent network events.
    private static int HealingPotency(uint status) => status switch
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

    internal void Clear()
    {
        byTarget.Clear();
        pending.Clear();
    }

    internal void ClearPending() => pending.Clear();

    internal bool AwaitingSnapshot(DateTimeOffset time)
    {
        if (pending.Count == 0) return false;
        foreach (var (id, tick) in pending)
            if (time - tick.Time > SnapshotGrace) pending.Remove(id);
        return pending.Count > 0;
    }

    // On entering range the first tick can precede the target's status list.
    internal void AwaitSnapshot(DateTimeOffset time, string[] fields, long? before, int line = -1)
    {
        if (fields.Length < 19 || ParsedLogLine.ParseFullActorId(fields[2]) is not { } target ||
            before is not > 0 ||
            !long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            return;
        AwaitingSnapshot(time);
        pending[target] = new(time, fields, Math.Max(0, before.Value - amount), line);
    }

    internal void ObserveConcurrentHeal(DateTimeOffset time, string[] fields)
    {
        if (pending.Count == 0 || fields.Length < 9 || fields[4] != "HoT" ||
            !pending.TryGetValue(fields[2], out var tick) || tick.Time != time || tick.ExpectedHp <= 0 ||
            ParsedLogLine.ParseDecimalLong(fields[8]) is not { } max || max < tick.ExpectedHp ||
            !long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            return;
        pending[fields[2]] = tick with { ExpectedHp = tick.ExpectedHp + Math.Min(amount, max - tick.ExpectedHp) };
    }

    internal (PendingTick Tick, List<PeriodicDamageShare> Shares)? RecoverSnapshot(
        DateTimeOffset time, string[] fields, Func<uint, string?>? resolveStatusName)
    {
        if (fields.Length < 7 || !AwaitingSnapshot(time) || !pending.Remove(fields[2], out var tick) ||
            time < tick.Time || ParsedLogLine.ParseDecimalLong(fields[5]) is not { } hp ||
            ParsedLogLine.ParseDecimalLong(fields[6]) is not { } max || max <= 0 || hp > max ||
            tick.Fields[8].Length > 0 && max != ParsedLogLine.ParseDecimalLong(tick.Fields[8]))
            return null;
        if (hp != tick.ExpectedHp &&
            !ParsedLogLine.IsPlayerRegenStep(ParsedLogLine.FullActorIdOrZero(fields[2]), tick.ExpectedHp, hp, max))
            return null;

        // The low 16 bits identify the status. The next two fields are duration bits and caster ID.
        List<PeriodicDamageShare>? shares = null;
        HashSet<(uint Status, uint Source)> seen = [];
        for (var i = 18; i + 2 < fields.Length; i += 3)
        {
            if (!uint.TryParse(fields[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var packed)) continue;
            var status = packed & 0xFFFF;
            var weight = resolvePotency(status);
            if (weight <= 0) continue;
            var source = ParsedLogLine.FullActorIdOrZero(fields[i + 2]);
            if (source is 0 or 0xE0000000 ||
                !uint.TryParse(fields[i + 1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var duration) ||
                BitConverter.UInt32BitsToSingle(duration) is not (> 0 and <= 9999))
                return null;
            if (!seen.Add((status, source))) continue;
            var name = resolveStatusName?.Invoke(status);
            (shares ??= []).Add(new(ParsedLogLine.FormatActorId(source),
                string.IsNullOrWhiteSpace(name) ? "DoT" : name.Trim() + " (*)", weight));
        }
        return shares is null ? null : (tick, shares);
    }

    internal void Observe(DateTimeOffset time, string[] fields, string? header = null)
    {
        if (fields.Length < 3) return;
        if (fields[0] == "25")
        {
            byTarget.Remove(ParsedLogLine.NormalizeActorId(fields[2]));
            return;
        }
        if (fields.Length < 9 || fields[0] is not ("26" or "30") ||
            !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var status))
            return;
        var potency = resolvePotency(status);
        if (potency <= 0) return;

        var target = ParsedLogLine.NormalizeActorId(fields[7]);
        var source = ParsedLogLine.NormalizeActorId(fields[5]);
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

    internal IReadOnlyList<Effect> Active(string target, DateTimeOffset time)
    {
        if (!byTarget.TryGetValue(target, out var active)) return [];
        for (var i = active.Count - 1; i >= 0; i--)
            if (active[i].Expires < time) active.RemoveAt(i);
        if (active.Count == 0) byTarget.Remove(target);
        return active;
    }

    internal List<PeriodicDamageShare>? DamageShares(string target, DateTimeOffset time)
    {
        List<PeriodicDamageShare>? shares = null;
        foreach (var effect in Active(target, time))
        {
            if (effect.Applied > time) continue;
            var action = string.IsNullOrEmpty(effect.Name) ? "DoT" : effect.Name + " (*)";
            (shares ??= []).Add(new(effect.SourceId, action, effect.Potency, SourceName: effect.SourceName));
        }
        return shares;
    }

    internal IEnumerable<string> Headers(DateTimeOffset time)
    {
        foreach (var active in byTarget.Values)
            foreach (var effect in active)
                if (effect.Applied <= time && effect.Expires >= time && effect.Header != null)
                    yield return effect.Header;
    }
}
