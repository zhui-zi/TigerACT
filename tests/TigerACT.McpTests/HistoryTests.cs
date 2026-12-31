using System.Text.Json;
using TigerACT.Mcp;

namespace TigerACT.McpTests;

internal static class HistoryTests
{
    public static void Run()
    {
        var profile = Directory.CreateTempSubdirectory("TigerACT-History-");
        try
        {
            var history = new HistoryQueries(profile.FullName);
            JsonElement Query(string tool, object? args = null, bool anonymize = true)
            {
                var response = history.QueryAsync(tool, JsonSerializer.SerializeToElement(args ?? new { }), anonymize)
                    .GetAwaiter().GetResult();
                var json = JsonSerializer.SerializeToElement(response);
                var text = json.GetRawText();
                Check(!text.Contains("private-field") && !text.Contains("private-id"), "Field allowlist");
                Check(!anonymize || !text.Contains("RealName"), "Actor privacy");
                return json;
            }

            Check(Query("list_encounters").GetProperty("total").GetInt32() == 0, "Missing history");
            Check(Query("get_progression").GetProperty("total").GetInt32() == 0, "Missing progression");
            var time = new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.FromHours(8));
            var latest = Guid.NewGuid();
            var old = Guid.NewGuid();
            var solo = Guid.NewGuid();
            var actor = new
            {
                Id = "private-id", Name = "RealName@Home", Job = "WAR", IsLocalPlayer = true,
                TotalDamage = 7300, Deaths = 1, Dps = 100, EncDps = 90, Rdps = 80,
            };
            var kill = new
            {
                Timestamp = time.AddSeconds(60), CombatantId = actor.Id, CombatantName = actor.Name,
                LastDamageSource = "RealName2", LastDamageAction = "Strike", LastDamageAmount = 50,
                RecapEvents = new[]
                {
                    new { Timestamp = time.AddSeconds(59), Kind = 1, SourceName = "RealName3", ActionName = "Heal",
                        Amount = 10, TargetHpAfter = 22, SourceId = "private-id2" },
                },
            };
            var skill = new
            {
                CombatantId = actor.Id, CounterpartyName = "RealName4", ActionName = "Cure",
                TotalHealing = 50, Kind = 0, Uses = 2,
            };
            object Fight(Guid id, int minutes, bool details, object[]? segments = null) => new
            {
                Id = id, StartTime = time.AddMinutes(minutes), EndTime = time.AddMinutes(minutes + 2),
                ZoneName = "Trial", EnemyName = "RealName5", CombatDuration = "00:01:13",
                ParsedPlayers = new[] { new { Id = "10000005", Name = "RealName5@Away", Job = "WAR" } },
                Combatants = new[] { actor }, SegmentRecords = segments ?? [],
                ActionSummaries = details ? new[] { skill } : [], DeathEvents = details ? new[] { kill } : [],
                ParserContext = "private-field",
            };
            var path = Path.Combine(profile.FullName, "encounters.json");
            var original = JsonSerializer.Serialize(new object[]
            {
                Fight(solo, -10, true, [Fight(Guid.NewGuid(), -10, false)]),
                new { Id = Guid.NewGuid(), TerritoryId = 777, Combatants = Array.Empty<object>(),
                    SegmentRecords = new[] { Fight(old, -5, false), Fight(latest, 0, true) } },
            });
            File.WriteAllText(path, original);
            var list = Query("list_encounters");
            var pulls = list.GetProperty("encounters");
            Check(pulls.GetArrayLength() == 3 && pulls[2].GetProperty("encounter_id").GetGuid() == solo,
                "Keep merged totals and expand duty folders");
            Check(pulls[0].GetProperty("encounter_id").GetGuid() == latest &&
                pulls[0].GetProperty("duration_seconds").GetDouble() == 73, "Order and combat duration");
            var page = Query("list_encounters", new { territory_id = 777, offset = 1, limit = 1 });
            Check(page.GetProperty("total").GetInt32() == 2 &&
                !page.GetProperty("encounters")[0].GetProperty("details_available").GetBoolean(), "Filtered summary page");

            var details = Query("get_encounter", new { encounter_id = latest });
            var alias = details.GetProperty("combatants")[0].GetProperty("player").GetString();
            Check(alias == DataPrivacy.Alias("RealName"), "Network name matches qualified roster alias");
            var namesakes = TigerACT.Protocol.McpLiveProtocol.RosterAliases(["RealName@Home", "RealName@Away"]);
            Check(namesakes.Values.Distinct().Count() == 2 && !namesakes.ContainsValue(alias!),
                "World-qualified namesakes cannot be attributed to one bare log name");
            var deaths = Query("get_death_recap", new { encounter_id = latest, player = "self" });
            var death = deaths.GetProperty("deaths")[0];
            Check(death.GetProperty("player").GetString() == alias &&
                death.GetProperty("events")[0].GetProperty("hp_after").GetInt32() == 22, "Self death recap");
            var summary = Query("get_death_recap", new { encounter_id = old });
            Check(summary.GetProperty("recorded_deaths").GetInt32() == 1 &&
                !summary.GetProperty("encounter").GetProperty("details_available").GetBoolean(), "Missing death details");
            var actions = Query("get_action_summary", new { encounter_id = latest, player = alias });
            Check(actions.GetProperty("actions")[0].GetProperty("kind").GetString() == "outgoing_healing",
                "Alias filter and legacy healing");
            var named = new { encounter_id = latest, player = actor.Name };
            Check(Query("get_action_summary", named).GetProperty("total").GetInt32() == 0, "Anonymous lookup");
            Check(Query("get_action_summary", named, false).GetProperty("actions")[0].GetProperty("player").GetString()
                == actor.Name, "Named lookup");
            Check(File.ReadAllText(path) == original, "Unmodified history");
            Reject(() => Query("get_encounter", new { encounter_id = Guid.NewGuid() }));
            Reject(() => Query("list_encounters", new { limit = 101 }));
            var cancelled = history.QueryAsync("list_encounters", JsonSerializer.SerializeToElement(new { }),
                true, new CancellationToken(canceled: true));
            Check(cancelled.IsCanceled, "Cancelled history query");
            File.WriteAllText(path, "[null]");
            try
            {
                Query("list_encounters");
                throw new InvalidOperationException("Expected a malformed history error.");
            }
            catch (JsonException) { }
            Check(File.ReadAllText(path) == "[null]", "Damaged history remains untouched");

            File.WriteAllText(Path.Combine(profile.FullName, "progression.json"), JsonSerializer.Serialize(
                Enumerable.Range(0, 3).Select(i => new
                {
                    TerritoryId = 777, DutyName = "Trial", Bosses = new[] { "Boss" }, FflogsPhase = 2,
                    StartTime = time.AddMinutes(i), EndTime = time.AddMinutes(i + 1), Cleared = i == 2,
                    BossHpFraction = i == 2 ? 0d : 0.25, WipeCast = i == 2 ? null : "Strike",
                })));
            var progression = Query("get_progression", new { territory_id = 777 });
            var single = Query("get_progression", new { territory_id = 777, limit = 1 });
            Check(single.GetProperty("all_wipe_points")[0].GetProperty("count").GetInt32() == 2 &&
                single.GetProperty("page_wipe_points").GetArrayLength() == 0 &&
                Math.Abs(single.GetProperty("average_progress").GetDouble() - 5.5 / 3) < 0.001, "Overall progress");
            var attempts = progression.GetProperty("pulls");
            Check(attempts[0].GetProperty("cleared").GetBoolean() && attempts[1].GetProperty("phase").GetInt32() == 2 &&
                attempts[1].GetProperty("cast_near_first_death").GetString() == "Strike" &&
                progression.GetProperty("page_wipe_points")[0].GetProperty("count").GetInt32() == 2, "Progression");
        }
        finally { profile.Delete(true); }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Expected an invalid history query.");
    }
}
