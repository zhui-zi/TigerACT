using System.Text.Json;
using static TigerACT.ActRuntime.DefenseCatalog;
using static TigerACT.Mcp.LogQuery;

namespace TigerACT.Mcp;

internal sealed partial class HistoryQueries
{
    private object Review(string tool, Fight fight, JsonElement args, int offset, int limit, bool anonymous,
        CancellationToken token)
    {
        var start = fight.StartTime;
        var end = fight.EndTime ?? start + (fight.CombatDuration ?? TimeSpan.Zero);
        var roster = fight.Combatants.Concat(fight.ParsedPlayers ?? []).Where(p => !Npc(p.Id)).ToArray();
        var ids = roster.Select(p => Id(p.Id)).Where(id => id >> 24 == 0x10).ToHashSet();
        var party = roster.Select(p => p.Name.Split('@')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Member(LogQuery.Actor actor) => actor.Player && (party.Count == 0 || ids.Contains(actor.Id) ||
            party.Contains(actor.Name?.Split('@')[0] ?? ""));
        var statuses = args.TryGetProperty("include_statuses", out var include) && include.GetBoolean();
        string[] kinds = tool switch
        {
            "get_mitigation_coverage" => ["status_gain", "status_loss", "ability", "death"],
            "get_raid_buff_alignment" => ["status_gain"],
            _ when statuses => ["cast", "targetable", "head_marker", "tether", "director", "map_effect",
                "death", "status_gain", "status_loss"],
            _ => ["cast", "targetable", "head_marker", "tether", "director", "map_effect", "death"],
        };
        bool Accept(Event row) => row.Kind switch
        {
            "cast" => row.Source.Npc,
            "death" => Member(row.Target),
            "ability" => row.Source.Npc && Member(row.Target) && row.Damage > row.Counter,
            "status_gain" or "status_loss" when tool == "get_mitigation_coverage" =>
                Member(row.Target) || row.Target.Npc,
            "status_gain" when tool == "get_raid_buff_alignment" => Member(row.Source) &&
                (Member(row.Target) || row.Target.Npc) && Buff(row) != null,
            _ => true,
        };
        var (events, truncated) = (logs ?? new LogQuery(Path.Combine(profileDirectory, "logs", "ffxiv")))
            .Review(start, end, kinds, Accept, token);
        token.ThrowIfCancellationRequested();
        if (tool == "get_raid_buff_alignment") return Alignment(fight, events, truncated, anonymous, limit);
        if (tool == "get_mitigation_coverage") return Coverage(fight, events, truncated, args, limit, anonymous);

        var fallback = events.Length == 0;
        var timeline = fallback
            ? fight.DeathEvents.OrderBy(d => d.Timestamp).Select(d => new Event("death", default,
                new(0x10000000, d.CombatantName)) { Time = d.Timestamp }).ToArray()
            : events;
        return new
        {
            encounter_id = fight.Id, start_time = start, source = fallback ? "death_events" : "network",
            scan_truncated = truncated, total = timeline.Length, offset, has_more = timeline.Length - offset > limit,
            events = timeline.Skip(offset).Take(limit).Select(row =>
            {
                var data = row.Project(anonymous);
                data["t_seconds"] = (row.Time - start).TotalSeconds;
                return data;
            }),
        };
    }

    private sealed record Hit(DateTimeOffset Time, string Action, string Source, string Target,
        long Damage, bool Lethal, string[] Active);

    private static IEnumerable<Hit> Incoming(Event[] events, bool anonymous)
    {
        var active = new Dictionary<(uint Target, uint Source, uint Status), (DateTimeOffset End, string Name, bool Enemy)>();
        // A death packet can follow the final hit even when the ability omitted HP.
        var lethal = new HashSet<Event>();
        var last = new Dictionary<uint, Event>();
        foreach (var row in events)
        {
            if (row.Kind == "ability") last[row.Target.Id] = row;
            if (row.Kind == "death" && last.Remove(row.Target.Id, out var hit) &&
                (row.Time - hit.Time).TotalSeconds <= 1 && (row.Source.Id == 0 || row.Source.Id == hit.Source.Id))
                lethal.Add(hit);
        }
        var prune = DateTimeOffset.MinValue;
        foreach (var row in events)
        {
            if (row.Time >= prune || row.Kind == "death")
            {
                foreach (var (key, effect) in active)
                    if (effect.End <= row.Time || row.Kind == "death" && key.Target == row.Target.Id)
                        active.Remove(key);
                prune = row.Time.AddSeconds(5);
            }
            if (row.Status != null)
            {
                var key = (row.Target.Id, row.Source.Id, Id(row.Status));
                active.Remove(key);
                var enemy = OffensiveDebuffs.Contains(row.Action);
                if (row.Kind == "status_gain" && row.Seconds is > 0 and < 86400 &&
                    (enemy || DefensiveStatuses.Contains(row.Action)))
                    active[key] = (row.Time.AddSeconds(row.Seconds.Value), row.Action, enemy);
            }
            if (row.Kind != "ability") continue;
            var names = active.Where(pair => pair.Value.End > row.Time &&
                pair.Key.Target == (pair.Value.Enemy ? row.Source.Id : row.Target.Id))
                .Select(pair => pair.Value.Name).Distinct().ToArray();
            yield return new(row.Time, row.Action, row.Source.Display(anonymous) ?? "",
                row.Target.Display(anonymous) ?? "", row.Damage - row.Counter, row.Hp == 0 || lethal.Contains(row), names);
        }
    }

    private static IEnumerable<Hit> PersistedHits(Fight fight, bool anonymous)
    {
        var enemy = Enemy(fight, anonymous);
        string Source(string? name) => name == enemy ? name ?? "" : Actor(name, anonymous) ?? "";
        foreach (var death in fight.DeathEvents)
        {
            var target = Actor(death.CombatantName, anonymous) ?? "";
            var damage = (death.RecapEvents ?? []).Where(e => e.Kind == 0 && e.Amount > 0).ToArray();
            foreach (var hit in damage)
                yield return new(hit.Timestamp, hit.ActionName, Source(hit.SourceName), target, hit.Amount,
                    hit.TargetHpAfter == 0 || hit == damage[^1] && hit.ActionName == death.LastDamageAction,
                    hit.ActiveMitigations ?? []);
            if (damage.Length == 0 && death.LastDamageAmount > 0)
                yield return new(death.Timestamp, death.LastDamageAction ?? "", Source(death.LastDamageSource),
                    target, death.LastDamageAmount, true, []);
        }
    }

    private static object Coverage(Fight fight, Event[] events, bool truncated, JsonElement args, int limit, bool anonymous)
    {
        var fallback = !events.Any(e => e.Kind == "ability");
        var action = args.TryGetProperty("action", out var filter) ? filter.GetString()! : "";
        var minimum = args.TryGetProperty("min_damage", out var min) ? min.GetInt32() : 0;
        var hits = (fallback ? PersistedHits(fight, anonymous) : Incoming(events, anonymous))
            .Where(h => h.Damage >= minimum && h.Action.Contains(action, StringComparison.OrdinalIgnoreCase))
            .OrderBy(h => h.Time).ToArray();
        var bursts = new List<List<Hit>>();
        var latest = new Dictionary<(string, string), List<Hit>>();
        foreach (var hit in hits)
        {
            var key = (hit.Source, hit.Action);
            if (!latest.TryGetValue(key, out var burst) || (hit.Time - burst[0].Time).TotalSeconds > 1)
            {
                latest[key] = burst = [];
                bursts.Add(burst);
            }
            burst.Add(hit);
        }
        var covered = hits.Count(h => h.Active.Length > 0);
        return new
        {
            encounter_id = fight.Id, source = fallback ? "death_events" : "network", scan_truncated = truncated,
            total = bursts.Count, has_more = bursts.Count > limit, total_hits = hits.Length, covered_hits = covered,
            coverage_percent = hits.Length == 0 ? 0 : 100d * covered / hits.Length,
            events = bursts.Take(limit).Select(group => new
            {
                t_seconds = (group[0].Time - fight.StartTime).TotalSeconds, source = group[0].Source,
                action = group[0].Action, damage = group.Sum(h => h.Damage), max_damage = group.Max(h => h.Damage),
                targets = group.Select(h => h.Target).Distinct().Count(), hits = group.Count,
                lethal_hits = group.Count(h => h.Lethal), covered_hits = group.Count(h => h.Active.Length != 0),
                active_mitigations = group.SelectMany(h => h.Active).Distinct().ToArray(),
                mitigation_hits = group.SelectMany(h => h.Active.Distinct()).GroupBy(name => name)
                    .Select(g => new { mitigation = g.Key, hits = g.Count() }),
                uncovered = group.Where(h => h.Active.Length == 0).Select(h => h.Target).Distinct().ToArray(),
            }),
        };
    }

    private static string? Buff(Event row) => Id(row.Status!) switch
    {
        0x756 => "Divination", 0x4A1 => "Brotherhood", 0x312 => "Battle Litany", 0x8D => "Battle Voice",
        0x4C5 => "Chain Stratagem", 0x71E => "Technical Finish", 0x511 => "Embolden", 0xA8F => "Searing Light",
        0xA27 => "Arcane Circle", 0xE65 => "Starry Muse", 0xF09 => "Dokumori", 0xB94 => "Radiant Finale",
        0x721 => "Devilment", 0xF2F => "The Balance", 0xF31 => "The Spear",
        _ => row.Action switch
        {
            "Divination" or "Brotherhood" or "Battle Litany" or "Battle Voice" or "Chain Stratagem" or
            "Technical Finish" or "Embolden" or "Searing Light" or "Arcane Circle" or "Starry Muse" or
            "Dokumori" or "Radiant Finale" or "Devilment" or "The Balance" or "The Spear" or "The Arrow" or
            "The Bole" or "The Spire" or "The Ewer" => row.Action,
            "占卜" => "Divination", "义结金兰：攻击" => "Brotherhood", "战斗连祷" => "Battle Litany",
            "战斗之声" => "Battle Voice", "连环计" => "Chain Stratagem", "技巧舞步结束" => "Technical Finish",
            "鼓励" => "Embolden", "灼热之光" => "Searing Light", "神秘环" => "Arcane Circle",
            "星空构想" => "Starry Muse", "介毒之术" => "Dokumori", "光明神的最终乐章" => "Radiant Finale",
            "进攻之探戈" => "Devilment", "太阳神之衡" => "The Balance", "战争神之枪" => "The Spear",
            "放浪神之箭" => "The Arrow", "世界树之干" => "The Bole", "建筑神之塔" => "The Spire",
            "河流神之瓶" => "The Ewer", _ => null,
        },
    };

    private static object Alignment(Fight fight, Event[] events, bool truncated, bool anonymous, int limit)
    {
        double Seconds(Event row) => (row.Time - fight.StartTime).TotalSeconds;
        var first = new Dictionary<(uint, string), double>();
        var windows = events.GroupBy(e => (int)Math.Floor((Seconds(e) + 30) / 60)).ToArray();
        return new
        {
            encounter_id = fight.Id, source = events.Length == 0 ? "no_buff_data" : "network", scan_truncated = truncated,
            total = windows.Length, has_more = windows.Length > limit,
            windows = windows.Take(limit).Select(window =>
            {
                var buffs = window.GroupBy(e => (e.Source.Id, Name: Buff(e)!)).Select(group =>
                {
                    var row = group.First();
                    var at = Seconds(row);
                    var card = group.Key.Name.StartsWith("The ", StringComparison.Ordinal);
                    var cadence = card ? 60 : 120;
                    var key = (group.Key.Id, card ? "card" : group.Key.Name);
                    first.TryAdd(key, at);
                    var elapsed = at - first[key];
                    return new
                    {
                        buff = group.Key.Name, source = row.Source.Display(anonymous), t_seconds = at,
                        cadence_seconds = cadence, drift_seconds = elapsed - Math.Round(elapsed / cadence) * cadence,
                        recipients = group.Where(e => e.Target.Player).Select(e => e.Target.Id).Distinct().Count(),
                    };
                }).ToArray();
                return new
                {
                    window = window.Key == 0 ? "opener" : $"{window.Key}m", t_seconds = buffs.Min(b => b.t_seconds),
                    spread_seconds = buffs.Max(b => b.t_seconds) - buffs.Min(b => b.t_seconds), buffs,
                };
            }).ToArray(),
        };
    }
}
