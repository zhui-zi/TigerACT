using System.Text.Json;
using TigerACT.Protocol;

namespace TigerACT.Mcp;

internal sealed partial class HistoryQueries(string profileDirectory, LogQuery? logs = null)
{
    public async Task<object> QueryAsync(string tool, JsonElement args, bool anonymize, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var list = tool is "list_encounters" or "get_progression";
        var timeline = tool == "get_fight_timeline";
        var review = timeline || tool is "get_mitigation_coverage" or "get_raid_buff_alignment";
        var limit = args.TryGetProperty("limit", out var take) ? take.GetInt32() : list ? 10 : timeline ? 100 : review ? 50 : 20;
        var offset = args.TryGetProperty("offset", out var skip) ? skip.GetInt32() : 0;
        uint? territory = args.TryGetProperty("territory_id", out var zone) ? zone.GetUInt32() : null;
        if (limit < 1 || limit > (timeline ? 200 : 100) || offset < 0 || territory == 0)
            throw new ArgumentException("Invalid page or territory.");

        if (tool == "get_progression")
            return await ProgressionAsync(territory, offset, limit, token).ConfigureAwait(false);

        Guid? id = null;
        if (!list)
        {
            if (!args.TryGetProperty("encounter_id", out var key) || !key.TryGetGuid(out var value) || value == Guid.Empty)
                throw new ArgumentException("Expected an encounter_id from list_encounters.");
            id = value;
        }
        var player = args.TryGetProperty("player", out var filter) ? filter.GetString() : null;
        return await EncountersAsync(tool, id, player, territory, offset, limit, anonymize, args, token).ConfigureAwait(false);
    }

    private FileStream? Open(string name)
    {
        try
        {
            return new FileStream(Path.Combine(profileDirectory, name), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private async Task<object> EncountersAsync(string tool, Guid? id, string? player, uint? territory,
        int offset, int limit, bool anonymize, JsonElement args, CancellationToken token)
    {
        var filter = args.TryGetProperty("filter", out var category) ? category.GetString() : "all";
        var query = args.TryGetProperty("query", out var search) ? search.GetString() : null;
        using var file = Open("encounters.json");
        var rows = new List<(DateTimeOffset Start, object Summary)>();
        if (file != null)
        {
            // Retain summaries only. A single duty can contain several MB of skill and recap data.
            var entries = JsonSerializer.DeserializeAsyncEnumerable<Fight>(file, cancellationToken: token);
            await foreach (var entry in entries.ConfigureAwait(false))
            {
                if (entry is null) throw new JsonException();
                // Duty folders contain pulls. A populated parent already merges its ACT fragments.
                var duty = entry.IsImportedDuty || entry is { SegmentRecords.Length: > 0, Combatants.Length: 0 }
                    && entry.ParsedPlayers is not { Length: > 0 };
                if (filter == "open_world" && duty || filter == "duty" && !duty) continue;
                // Older clients can still hold the ID of a populated imported parent.
                var parentRequested = id == entry.Id && entry.Combatants is { Length: > 0 };
                Fight[] pulls = duty && !parentRequested && entry.SegmentRecords is { Length: > 0 }
                    ? entry.SegmentRecords : [entry];
                foreach (var pull in pulls)
                {
                    token.ThrowIfCancellationRequested();
                    if (pull is null || pull.Id == Guid.Empty || pull.StartTime == default ||
                        pull.Combatants?.All(ValidPlayer) != true || pull.ParsedPlayers?.All(ValidPlayer) == false ||
                        pull.ActionSummaries is null || pull.DeathEvents is null)
                        throw new JsonException();
                    if (territory != null && (pull.TerritoryId ?? entry.TerritoryId) != territory) continue;
                    if (id != null && id != pull.Id) continue;
                    if (tool is "get_fight_timeline" or "get_mitigation_coverage" or "get_raid_buff_alignment")
                        return await Task.Run(() => Review(tool, pull, args, offset, limit, anonymize, token), token)
                            .ConfigureAwait(false);
                    var enemy = Enemy(pull, anonymize);
                    if (query != null && pull.ZoneName?.Contains(query, StringComparison.OrdinalIgnoreCase) != true &&
                        enemy?.Contains(query, StringComparison.OrdinalIgnoreCase) != true) continue;
                    var summary = Summary(pull, entry.TerritoryId, enemy, duty);
                    if (id != null) return Details(tool, pull, summary, player, offset, limit, anonymize);
                    rows.Add((pull.StartTime, summary));
                }
            }
        }
        if (id != null) throw new ArgumentException("Encounter not found. Refresh list_encounters.");
        return new
        {
            total = rows.Count, offset,
            encounters = rows.OrderByDescending(row => row.Start).Skip(offset).Take(limit).Select(row => row.Summary).ToArray(),
        };
    }

    private static bool ValidPlayer(Player? player) => player is { Id: not null, Name: not null, Job: not null };

    private static string? Actor(string? name, bool anonymize)
        => anonymize && !string.IsNullOrWhiteSpace(name) ? DataPrivacy.Alias(name) : name;

    private static bool Npc(string? id) => id?.Length == 8 && LogQuery.Id(id) >> 24 == 0x40;

    private static string? Enemy(Fight fight, bool anonymous)
    {
        var name = fight.EnemyName;
        if (!anonymous || string.IsNullOrEmpty(name)) return name;
        bool Matches(string? actor) => actor?.Split('@')[0].Equals(name, StringComparison.OrdinalIgnoreCase) == true;
        var knownPlayer = fight.Combatants.Concat(fight.ParsedPlayers ?? []).Any(p => !Npc(p.Id) && Matches(p.Name))
            || fight.DeathEvents.Any(d => Matches(d.CombatantName) || d.RecapEvents?.Any(e =>
                e.SourceId != null && LogQuery.Id(e.SourceId) >> 24 == 0x10 && Matches(e.SourceName)) == true);
        return knownPlayer || DataPrivacy.PrivateLabel(name) ? DataPrivacy.Alias(name) : name;
    }

    private static object Summary(Fight fight, uint? territory, string? enemy, bool duty)
    {
        var duration = fight.CombatDuration is { TotalSeconds: > 0 } combat
            ? combat : (fight.EndTime ?? fight.StartTime) - fight.StartTime;
        return new
        {
            encounter_id = fight.Id, territory_id = fight.TerritoryId ?? territory,
            zone = fight.ZoneName,
            enemy, duty,
            start_time = fight.StartTime, end_time = fight.EndTime,
            duration_seconds = Math.Max(0, duration.TotalSeconds),
            total_damage = fight.Combatants.Sum(p => p.TotalDamage),
            total_healing = fight.Combatants.Sum(p => p.TotalHealing),
            total_deaths = fight.Combatants.Sum(p => p.Deaths),
            details_available = fight.ActionSummaries.Length > 0 || fight.DeathEvents.Length > 0,
            imported = fight.IsImported,
        };
    }

    private static object Details(string tool, Fight fight, object summary, string? player, int offset, int limit, bool anonymize)
    {
        var roster = fight.Combatants.Concat(fight.ParsedPlayers ?? [])
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var aliases = anonymize ? McpLiveProtocol.RosterAliases(roster.Values.Where(p => !Npc(p.Id)).Select(p => p.Name)) : null;
        var enemy = Enemy(fight, anonymize);
        string? Name(string? name, string? id = null)
        {
            if (!anonymize || string.IsNullOrEmpty(name)) return name;
            if (aliases!.TryGetValue(name, out var alias)) return alias;
            if ((Npc(id) || id == null && (name == enemy || roster.Values.Any(p => Npc(p.Id) && p.Name == name)))
                && !DataPrivacy.PrivateLabel(name)) return name;
            return DataPrivacy.Alias(name);
        }
        if (tool == "get_encounter")
            return new
            {
                encounter = summary,
                combatants = fight.Combatants.Select(p => new
                {
                    adps = p.Adps,
                    ndps = p.Ndps,
                    ext_dps = p.ExtDps,
                    effective_healing = p.EffectiveHealing,
                    effective_hps = p.EHps,
                    active_uptime_percent = p.ActiveUptimePercent,
                    raid_buff_given = p.RaidBuffGivenDamage,
                    raid_buff_received = p.RaidBuffReceivedDamage,
                    damage_hits = p.DamageHits,
                    critical_hits = p.CriticalHits,
                    direct_hits = p.DirectHits,
                    critical_direct_hits = p.CriticalDirectHits,
                    highest_damage_action = p.HighestDamageAction,
                    highest_damage = p.HighestDamage,
                    party_group = p.PartyGroup,
                    fflogs_percentile = p.FflogsPercentile,
                    fflogs_metric = p.FflogsMetric,
                    raid_buff_breakdown_truncated = p.RaidBuffBreakdown?.Length > 16,
                    raid_buff_breakdown = (p.RaidBuffBreakdown ?? []).OrderByDescending(b => b.Damage).Take(16)
                        .Select(b => new { status_id = b.StatusId, actor = Name(b.Actor), given = b.Given, damage = b.Damage }),
                    player = Name(p.Name), is_local_player = p.IsLocalPlayer, job = p.Job,
                    damage = p.TotalDamage, healing = p.TotalHealing, overheal = p.TotalOverheal,
                    damage_taken = p.TotalDamageTaken, deaths = p.Deaths, dps = p.Dps, enc_dps = p.EncDps, rdps = p.Rdps,
                }).ToArray(),
            };

        bool Matches(string id, string? fallback = null)
        {
            if (player is null) return true;
            var actor = roster.GetValueOrDefault(id);
            if (player.Equals("self", StringComparison.OrdinalIgnoreCase)) return actor?.IsLocalPlayer == true;
            return player.Equals(Name(actor?.Name ?? fallback), StringComparison.OrdinalIgnoreCase);
        }

        if (tool == "get_death_recap")
        {
            if (fight.DeathEvents.Any(d => d?.CombatantId is null || d.RecapEvents?.Any(e => e is null) == true))
                throw new JsonException();
            var deaths = fight.DeathEvents.Where(d => Matches(d.CombatantId, d.CombatantName))
                .OrderByDescending(d => d.Timestamp).ToArray();
            return new
            {
                encounter = summary, total = deaths.Length, offset,
                recorded_deaths = fight.Combatants.Where(p => Matches(p.Id)).Sum(p => p.Deaths),
                deaths = deaths.Skip(offset).Take(limit).Select(d => new
                {
                    player = Name(roster.GetValueOrDefault(d.CombatantId)?.Name ?? d.CombatantName),
                    timestamp = d.Timestamp, last_damage_source = Name(d.LastDamageSource),
                    last_damage_action = d.LastDamageAction, last_damage_amount = d.LastDamageAmount,
                    events = d.RecapEvents?.Select(e => new
                    {
                        timestamp = e.Timestamp, kind = e.Kind == 1 ? "healing" : "damage",
                        source = Name(e.SourceName, e.SourceId), active_mitigations = e.ActiveMitigations ?? [],
                        action = e.ActionName, amount = e.Amount, overheal = e.Overheal,
                        critical = e.IsCritical, direct = e.IsDirect, hp_after = e.TargetHpAfter, max_hp = e.TargetMaxHp,
                    }).ToArray(),
                }).ToArray(),
            };
        }

        if (tool != "get_action_summary") throw new ArgumentException("Unknown history tool.");
        if (fight.ActionSummaries.Any(a => a?.CombatantId is null)) throw new JsonException();
        var actions = fight.ActionSummaries.Where(a => Matches(a.CombatantId))
            .OrderByDescending(a => Math.Max(a.TotalDamage, a.TotalHealing)).ToArray();
        return new
        {
            encounter = summary, total = actions.Length, offset,
            actions = actions.Skip(offset).Take(limit).Select(a => new
            {
                player = Name(roster.GetValueOrDefault(a.CombatantId)?.Name),
                action = a.ActionName, counterparty = Name(a.CounterpartyName),
                kind = a.Kind switch
                {
                    0 when a.TotalDamage == 0 && a.TotalHealing > 0 => "outgoing_healing",
                    0 => "outgoing_damage", 1 => "outgoing_healing",
                    2 => "incoming_damage", 3 => "incoming_healing", _ => "unknown",
                },
                uses = a.Uses, damage = a.TotalDamage, healing = a.TotalHealing, overheal = a.TotalOverheal,
                crits = a.Crits, direct_hits = a.DirectHits, critical_direct_hits = a.CriticalDirectHits,
                min_amount = a.MinAmount, max_amount = a.MaxAmount,
            }).ToArray(),
        };
    }

    private async Task<object> ProgressionAsync(uint? territory, int offset, int limit, CancellationToken token)
    {
        using var file = Open("progression.json");
        Attempt[] attempts = file is null ? [] :
            await JsonSerializer.DeserializeAsync<Attempt[]>(file, cancellationToken: token).ConfigureAwait(false)
            ?? throw new JsonException();
        if (attempts.Any(p => p is null || p.StartTime == default || p.DutyName is null || p.Bosses is null))
            throw new JsonException();
        var matches = attempts.Where(p => territory == null || p.TerritoryId == territory)
            .OrderByDescending(p => p.StartTime).ToArray();
        var maxPhase = matches.Select(p => p.Phase).DefaultIfEmpty(1).Max();
        var page = matches.Skip(offset).Take(limit).ToArray();
        return new
        {
            total = matches.Length, offset,
            pulls = page.Select(p => new
            {
                territory_id = p.TerritoryId, duty = p.DutyName, start_time = p.StartTime, end_time = p.EndTime,
                cleared = p.Cleared, phase = p.Phase, boss = p.Bosses.LastOrDefault(),
                boss_hp_fraction = p.BossHpFraction, first_death_seconds = p.FirstDeathSeconds,
                cast_near_first_death = p.WipeCast,
            }).ToArray(),
            page_wipe_points = Wipes(page, 3),
            all_wipe_points = Wipes(matches, int.MaxValue),
            average_progress = matches.Length == 0 ? 0 : matches.Average(p => p.Cleared
                ? maxPhase : p.Phase - Math.Clamp(p.BossHpFraction, 0, 1)),
        };

        static object Wipes(Attempt[] page, int take) =>
            page.Where(p => !p.Cleared).GroupBy(p => new
            {
                territory_id = p.TerritoryId, phase = p.Phase, cast_near_first_death = p.WipeCast,
                boss = string.IsNullOrEmpty(p.WipeCast) ? p.Bosses.LastOrDefault() : null,
                hp_bucket_percent = string.IsNullOrEmpty(p.WipeCast)
                    ? (int?)Math.Round(Math.Clamp(p.BossHpFraction, 0, 1) * 10) * 10 : null,
            }).OrderByDescending(group => group.Count()).ThenByDescending(group => group.Key.phase).Take(take)
                .Select(group => new { point = group.Key, count = group.Count() }).ToArray();
    }

    // Read only the fields needed for queries. Never return persisted objects to a client.
    private sealed record Fight(Guid Id, DateTimeOffset StartTime, DateTimeOffset? EndTime, TimeSpan? CombatDuration,
        string ZoneName, string EnemyName, uint? TerritoryId, bool IsImported, Player[] Combatants,
        Player[]? ParsedPlayers, Death[] DeathEvents, Skill[] ActionSummaries, Fight[]? SegmentRecords, bool IsImportedDuty);
    private sealed record Player(string Id, string Name, string Job, bool IsLocalPlayer, long TotalDamage,
        long TotalHealing, long TotalOverheal, long TotalDamageTaken, int Deaths, double Dps, double EncDps, double Rdps,
        double Adps,
        double Ndps,
        double ExtDps,
        double EHps,
        double ActiveUptimePercent,
        double RaidBuffGivenDamage,
        double RaidBuffReceivedDamage,
        int DamageHits,
        int CriticalHits,
        int DirectHits,
        int CriticalDirectHits,
        string? HighestDamageAction,
        long HighestDamage,
        int PartyGroup,
        double? FflogsPercentile,
        string? FflogsMetric,
        Transfer[]? RaidBuffBreakdown)
    {
        public long EffectiveHealing => Math.Max(0, TotalHealing - Math.Max(0, TotalOverheal));
    }
    private sealed record Transfer(uint StatusId, string Actor, bool Given, double Damage);
    private sealed record Death(DateTimeOffset Timestamp, string CombatantId, string CombatantName,
        string? LastDamageSource, string? LastDamageAction, long LastDamageAmount, Recap[]? RecapEvents);
    private sealed record Recap(DateTimeOffset Timestamp, int Kind, string SourceName, string ActionName,
        long Amount, long Overheal, bool IsCritical, bool IsDirect, long? TargetHpAfter, long? TargetMaxHp, string? SourceId, string[]? ActiveMitigations);
    private sealed record Skill(string CombatantId, string ActionName, int Kind, string CounterpartyName,
        int Uses, long TotalDamage, long TotalHealing, long TotalOverheal, int Crits, int DirectHits,
        int CriticalDirectHits, long MinAmount, long MaxAmount);
    private sealed record Attempt(uint TerritoryId, string DutyName, DateTimeOffset StartTime, DateTimeOffset EndTime,
        bool Cleared, string[] Bosses, double BossHpFraction, string? WipeCast, double? FirstDeathSeconds, int FflogsPhase)
    {
        public int Phase => FflogsPhase > 0 ? FflogsPhase : Math.Max(1, Bosses.Length);
    }
}
