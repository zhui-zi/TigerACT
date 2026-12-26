using System.Text.Json;
using TigerACT.Protocol;

namespace TigerACT.Mcp;

internal sealed class HistoryQueries(string profileDirectory)
{
    public async Task<object> QueryAsync(string tool, JsonElement args, bool anonymize, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var list = tool is "list_encounters" or "get_progression";
        var limit = args.TryGetProperty("limit", out var take) ? take.GetInt32() : list ? 10 : 20;
        var offset = args.TryGetProperty("offset", out var skip) ? skip.GetInt32() : 0;
        uint? territory = args.TryGetProperty("territory_id", out var zone) ? zone.GetUInt32() : null;
        if (limit is < 1 or > 100 || offset < 0 || territory == 0)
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
        return await EncountersAsync(tool, id, player, territory, offset, limit, anonymize, token).ConfigureAwait(false);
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
        int offset, int limit, bool anonymize, CancellationToken token)
    {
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
                Fight[] pulls = entry is { SegmentRecords.Length: > 0, Combatants.Length: 0 }
                    && entry.ParsedPlayers is not { Length: > 0 } ? entry.SegmentRecords : [entry];
                foreach (var pull in pulls)
                {
                    token.ThrowIfCancellationRequested();
                    if (pull is null || pull.Id == Guid.Empty || pull.StartTime == default ||
                        pull.Combatants?.All(ValidPlayer) != true || pull.ParsedPlayers?.All(ValidPlayer) == false ||
                        pull.ActionSummaries is null || pull.DeathEvents is null)
                        throw new JsonException();
                    if (territory != null && (pull.TerritoryId ?? entry.TerritoryId) != territory) continue;
                    if (id != null && id != pull.Id) continue;
                    var summary = Summary(pull, entry.TerritoryId, anonymize);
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

    private static object Summary(Fight fight, uint? territory, bool anonymize)
    {
        var duration = fight.CombatDuration is { TotalSeconds: > 0 } combat
            ? combat : (fight.EndTime ?? fight.StartTime) - fight.StartTime;
        return new
        {
            encounter_id = fight.Id, territory_id = fight.TerritoryId ?? territory,
            zone = fight.ZoneName,
            enemy = fight.EnemyName == fight.ZoneName ? fight.ZoneName : Actor(fight.EnemyName, anonymize),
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
        var aliases = anonymize ? McpLiveProtocol.RosterAliases(roster.Values.Select(p => p.Name)) : null;
        string? Name(string? name) => name is null ? null : aliases?.GetValueOrDefault(name) ?? Actor(name, anonymize);
        if (tool == "get_encounter")
            return new
            {
                encounter = summary,
                combatants = fight.Combatants.Select(p => new
                {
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
                        source = Name(e.SourceName), action = e.ActionName, amount = e.Amount, overheal = e.Overheal,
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
            page_wipe_points = page.Where(p => !p.Cleared).GroupBy(p => new
            {
                territory_id = p.TerritoryId, phase = p.Phase, cast_near_first_death = p.WipeCast,
                boss = string.IsNullOrEmpty(p.WipeCast) ? p.Bosses.LastOrDefault() : null,
                hp_bucket_percent = string.IsNullOrEmpty(p.WipeCast)
                    ? (int?)Math.Round(Math.Clamp(p.BossHpFraction, 0, 1) * 10) * 10 : null,
            }).OrderByDescending(group => group.Count()).ThenByDescending(group => group.Key.phase).Take(3)
                .Select(group => new { point = group.Key, count = group.Count() }).ToArray(),
        };
    }

    // Read only the fields needed for queries. Never return persisted objects to a client.
    private sealed record Fight(Guid Id, DateTimeOffset StartTime, DateTimeOffset? EndTime, TimeSpan? CombatDuration,
        string ZoneName, string EnemyName, uint? TerritoryId, bool IsImported, Player[] Combatants,
        Player[]? ParsedPlayers, Death[] DeathEvents, Skill[] ActionSummaries, Fight[]? SegmentRecords);
    private sealed record Player(string Id, string Name, string Job, bool IsLocalPlayer, long TotalDamage,
        long TotalHealing, long TotalOverheal, long TotalDamageTaken, int Deaths, double Dps, double EncDps, double Rdps);
    private sealed record Death(DateTimeOffset Timestamp, string CombatantId, string CombatantName,
        string? LastDamageSource, string? LastDamageAction, long LastDamageAmount, Recap[]? RecapEvents);
    private sealed record Recap(DateTimeOffset Timestamp, int Kind, string SourceName, string ActionName,
        long Amount, long Overheal, bool IsCritical, bool IsDirect, long? TargetHpAfter, long? TargetMaxHp);
    private sealed record Skill(string CombatantId, string ActionName, int Kind, string CounterpartyName,
        int Uses, long TotalDamage, long TotalHealing, long TotalOverheal, int Crits, int DirectHits,
        int CriticalDirectHits, long MinAmount, long MaxAmount);
    private sealed record Attempt(uint TerritoryId, string DutyName, DateTimeOffset StartTime, DateTimeOffset EndTime,
        bool Cleared, string[] Bosses, double BossHpFraction, string? WipeCast, double? FirstDeathSeconds, int FflogsPhase)
    {
        public int Phase => FflogsPhase > 0 ? FflogsPhase : Math.Max(1, Bosses.Length);
    }
}
