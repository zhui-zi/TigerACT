using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TigerACT.Mcp;
using TigerACT.McpTests;

var executable = args.Length == 0
    ? Path.Combine(AppContext.BaseDirectory, "TigerACT.Mcp.exe")
    : Path.Combine(args[0], "mcp", "TigerACT.Mcp.exe");
if (args.Length > 0)
{
    var directory = Path.GetDirectoryName(executable)!;
    Check(File.Exists(Path.Combine(directory, "ModelContextProtocol.Core.dll")), "Packaged MCP SDK");
    foreach (var dll in Directory.EnumerateFiles(directory, "*.dll"))
        Check(!File.Exists(Path.Combine(args[0], Path.GetFileName(dll))), "MCP dependency outside mcp/");
}
if (args.Length == 2)
{
    await TestServerAsync(executable, args[1], live: true);
    return;
}

HistoryTests.Run();
LogTests.Run();
Check(!QuerySettings.TryParse(["--profile", "relative"], out _), "Relative profile");
Check(!QuerySettings.TryParse(["--log-directory", @"\\server\share"], out _), "Remote logs");
var temp = Directory.CreateTempSubdirectory("TigerACT-Mcp-");
try { await TestServerAsync(executable, temp.FullName, live: false); }
finally { temp.Delete(true); }

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
}

static async Task TestServerAsync(string executable, string profile, bool live)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = deadline.Token;
    var transport = new StdioClientTransport(new()
    {
        Command = executable,
        Arguments = ["--profile", profile],
    });
    await using var client = await McpClient.CreateAsync(transport, cancellationToken: token);
    var tools = await client.ListToolsAsync(cancellationToken: token);
    Check(tools.Count == 11 && tools.All(t =>
        t.ProtocolTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false, OpenWorldHint: false } &&
        !t.ProtocolTool.InputSchema.GetProperty("additionalProperties").GetBoolean()), "Read-only catalog");
    async Task<JsonElement> Call(string name, Dictionary<string, object?>? arguments = null, bool fail = false)
    {
        var result = await client.CallToolAsync(name, arguments, cancellationToken: token);
        Check((result.IsError == true) == fail, name);
        var text = ((TextContentBlock)result.Content.Single()).Text;
        Check(!text.Contains(profile, StringComparison.OrdinalIgnoreCase) && !text.Contains("RealName"), "Private data");
        Check(JsonSerializer.SerializeToUtf8Bytes(result, ModelContextProtocol.McpJsonUtilities.DefaultOptions)
            .Length <= 256 * 1024, "Tool response budget");
        if (fail) return default;
        var data = result.StructuredContent!.Value;
        Check(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(text), data), "JSON content");
        return data;
    }
    var liveResults = await Task.WhenAll(Call("get_status"), Call("get_current_encounter"));
    var status = liveResults[0];
    var current = liveResults[1];
    Check(status.GetProperty("live_connected").GetBoolean() == live &&
          current.GetProperty("live_connected").GetBoolean() == live &&
          status.GetProperty("anonymized").GetBoolean(), "Connection state");
    if (live)
    {
        Check(!status.GetProperty("parser_running").GetBoolean() && !current.GetProperty("active").GetBoolean(),
            "Disabled parser");
        Console.WriteLine("PASS  Packaged MCP to isolated plugin");
        return;
    }
    Check(!current.TryGetProperty("active", out _) && !Directory.EnumerateFileSystemEntries(profile).Any(),
        "Offline status and read-only profile");
    var time = DateTimeOffset.UnixEpoch;
    var id = Guid.NewGuid();
    var path = Path.Combine(profile, "encounters.json");
    var content = JsonSerializer.Serialize(new[] { new
    {
        Id = id, StartTime = time.AddSeconds(1), ZoneName = "Trial", EnemyName = "Boss",
        EndTime = time.AddMinutes(3), IsImportedDuty = true,
        ParsedPlayers = new[] { new { Id = "10000002", Name = "RealName2", Job = "DRG" } },
        Combatants = new[] { new
        {
            Id = "10000001", Name = "RealName", Job = "WAR", IsLocalPlayer = true,
            TotalHealing = 140, TotalOverheal = 40, EHps = 10, Adps = 45, Ndps = 43, DamageHits = 12,
            RaidBuffBreakdown = new[] { new { Actor = "RealName", StatusId = 1, Damage = 12, Given = false } },
        } },
        DeathEvents = new[] { new
        {
            Timestamp = time.AddSeconds(12), CombatantId = "10000001", CombatantName = "RealName",
            LastDamageSource = "Boss", LastDamageAction = "Strike", LastDamageAmount = 100,
            RecapEvents = new[] { new { Timestamp = time.AddSeconds(11), Kind = 0, SourceName = "Boss",
                ActionName = "Strike", Amount = 100, ActiveMitigations = new[] { "Rampart" } } },
        } },
        ActionSummaries = Array.Empty<object>(),
    } });
    File.WriteAllText(path, content);
    var list = await Call("list_encounters", new() { ["limit"] = 1 });
    Check(list.GetProperty("encounters")[0].GetProperty("encounter_id").GetGuid() == id, "Pull ID");
    foreach (var tool in new[] { "get_encounter", "get_death_recap", "get_action_summary" })
        await Call(tool, new() { ["encounter_id"] = id });
    await Call("get_progression");
    await Call("query_log", new() { ["start_time"] = time, ["end_time"] = time.AddMinutes(1) });
    await Call("query_log", new() { ["start_time"] = time, ["end_time"] = time.AddHours(2) }, fail: true);
    await Call("get_status", new() { ["show_names"] = true }, fail: true);
    await Call("list_encounters", new() { ["path"] = path }, fail: true);
    await Call("list_encounters", new() { ["limit"] = 101 }, fail: true);
    await Call("get_encounter", fail: true);
    await Call("clear", fail: true);
    Check(File.ReadAllText(path) == content && Directory.EnumerateFileSystemEntries(profile).Count() == 1, "No writes");
    Dictionary<string, object?> Pull() => new() { ["encounter_id"] = id };
    var duty = await Call("list_encounters", new() { ["filter"] = "duty", ["query"] = "oss" });
    Check(duty.GetProperty("encounters")[0].GetProperty("enemy").GetString() == "Boss" &&
        (await Call("list_encounters", new() { ["filter"] = "open_world" })).GetProperty("total").GetInt32() == 0,
        "Imported duty and boss search");
    var player = (await Call("get_encounter", Pull())).GetProperty("combatants")[0];
    Check(player.GetProperty("adps").GetDouble() == 45 && player.GetProperty("effective_healing").GetInt32() == 100 &&
        player.GetProperty("raid_buff_breakdown")[0].GetProperty("actor").GetString() == DataPrivacy.Alias("RealName"),
        "Persisted metrics");
    var recap = (await Call("get_death_recap", Pull())).GetProperty("deaths")[0].GetProperty("events")[0];
    Check(recap.GetProperty("active_mitigations")[0].GetString() == "Rampart" &&
        recap.GetProperty("source").GetString() == "Boss", "Persisted defenses");
    const string timeline = "get_fight_timeline", mitigation = "get_mitigation_coverage", buffs = "get_raid_buff_alignment";
    foreach (var tool in new[] { timeline, mitigation, buffs })
    {
        await Call(tool, fail: true);
        await Call(tool, new() { ["encounter_id"] = "bad" }, true);
        await Call(tool, new() { ["encounter_id"] = id, ["path"] = path }, true);
        await Call(tool, new() { ["encounter_id"] = id, ["limit"] = tool == timeline ? 201 : 101 }, true);
    }
    await Call(timeline, new() { ["encounter_id"] = id, ["include_statuses"] = "true" }, true);
    await Call(mitigation, new() { ["encounter_id"] = id, ["min_damage"] = -1 }, true);
    await Call("list_encounters", new() { ["filter"] = "other" }, true);
    Check((await Call(timeline, Pull())).GetProperty("events")[0].GetProperty("t_seconds").GetDouble() == 11 &&
        (await Call(mitigation, Pull())).GetProperty("covered_hits").GetInt32() == 1 &&
        (await Call(buffs, Pull())).GetProperty("windows").GetArrayLength() == 0, "Missing logs");
    var logs = Directory.CreateDirectory(Path.Combine(profile, "logs", "ffxiv"));
    var network = Path.Combine(logs.FullName, "Network_test.log");
    File.WriteAllLines(network, new[]
    {
        $"02|{time.AddSeconds(1):O}|10000001|RealName|",
        $"20|{time.AddSeconds(2):O}|40000001|Boss|1|Strike|10000001|RealName|2.5|",
        $"23|{time.AddSeconds(3):O}|40000001|Boss|1|Strike|",
        $"26|{time.AddSeconds(4):O}|A|Rampart|10|10000001|RealName|10000001|RealName|02",
        $"26|{time.AddSeconds(4):O}|B|Reprisal|5|10000001|RealName|40000001|Boss|00",
        $"26|{time.AddSeconds(5):O}|756|Divination|20|10000001|RealName|10000001|RealName|00",
        $"26|{time.AddSeconds(5):O}|756|Divination|20|10000001|RealName|10000002|RealName2|00",
        $"26|{time.AddSeconds(7):O}|312|Battle Litany|20|10000002|RealName2|10000001|RealName|00",
        $"22|{time.AddSeconds(8):O}|40000001|Boss|1|Strike|10000002|RealName2|03|00640000|",
        $"21|{time.AddSeconds(8):O}|40000001|Boss|1|Strike|10000001|RealName|6003|00640000|03|000AA000|0|0|0|0|0|0|0|0|0|0|0|0|25|100|",
        $"30|{time.AddSeconds(9):O}|A|Rampart|0|10000001|RealName|10000001|RealName|00",
        $"21|{time.AddSeconds(10):O}|40000001|Boss|1|Strike|10000001|RealName|03|00640000|",
        $"24|{time.AddSeconds(11):O}|10000001|RealName|DoT|0|64|0|100|0|0|||0|0|0|0|||",
        $"25|{time.AddSeconds(12):O}|10000001|RealName|||",
        $"27|{time.AddSeconds(13):O}|10000001|RealName|0|0|00AB|",
        $"33|{time.AddSeconds(14):O}|80000001|40000010|",
        $"34|{time.AddSeconds(15):O}|40000001|Boss|40000001|Boss|00|",
        $"35|{time.AddSeconds(16):O}|40000001|Boss|10000001|RealName|0|0|000C|",
        $"40|{time.AddSeconds(17):O}|80000001|00020001|04|",
        $"257|{time.AddSeconds(18):O}|80000001|00020002|05|",
        $"26|{time.AddSeconds(128):O}|756|Divination|20|10000001|RealName|10000001|RealName|00",
    });
    Dictionary<string, object?> Range(string kinds) => new()
        { ["start_time"] = time, ["end_time"] = time.AddMinutes(3), ["kinds"] = kinds };
    await Call("query_log", Range("cast,invalid"), true);
    var self = Range("periodic,death,ability");
    self["player"] = "self";
    var rows = (await Call("query_log", self)).GetProperty("events");
    Check(rows.GetArrayLength() == 4 && rows[0].GetProperty("kind").GetString() == "death" &&
        rows[1].GetProperty("status_id").GetString() == "0" && rows[1].GetProperty("damage").GetInt32() == 100 &&
        rows[3].GetProperty("hp_after").GetInt32() == 25 && rows[3].GetProperty("counter_damage").GetInt32() == 10 &&
        rows[3].GetProperty("critical").GetBoolean() && rows[3].GetProperty("direct_hit").GetBoolean(), "Self events");
    Check((await Call("query_log", Range("cancel_cast"))).GetProperty("events")[0].GetProperty("action").GetString()
        == "Strike", "Cast cancel");
    var phases = (await Call(timeline, Pull())).GetProperty("events");
    Check(phases.GetArrayLength() == 8 && phases[0].GetProperty("cast_seconds").GetDouble() == 2.5 &&
        phases[0].GetProperty("source").GetString() == "Boss" && phases[2].GetProperty("marker_id").GetString() == "00AB" &&
        phases[3].GetProperty("command").GetString() == "40000010" && !phases[4].GetProperty("targetable").GetBoolean() &&
        phases[5].GetProperty("tether_id").GetString() == "000C" && phases[6].GetProperty("location").GetString() == "04" &&
        phases[7].GetProperty("flags").GetString() == "00020002", "Mechanic timeline");
    var page = await Call(timeline, new() { ["encounter_id"] = id, ["include_statuses"] = true, ["offset"] = 1, ["limit"] = 1 });
    Check(page.GetProperty("events")[0].GetProperty("stacks").GetInt32() == 2, "Status page");
    var coverage = await Call(mitigation, new() { ["encounter_id"] = id, ["action"] = "tri", ["min_damage"] = 100 });
    Check(Math.Abs(coverage.GetProperty("coverage_percent").GetDouble() - 200d / 3) < 0.001 &&
        coverage.GetProperty("events")[0].GetProperty("targets").GetInt32() == 2 &&
        coverage.GetProperty("events")[0].GetProperty("damage").GetInt32() == 200 &&
        coverage.GetProperty("events")[0].GetProperty("active_mitigations").GetArrayLength() == 2, "Removal and expiry");
    var windows = (await Call(buffs, Pull())).GetProperty("windows");
    Check(windows[0].GetProperty("spread_seconds").GetDouble() == 2 &&
        windows[0].GetProperty("buffs")[0].GetProperty("recipients").GetInt32() == 2 &&
        windows[1].GetProperty("buffs")[0].GetProperty("drift_seconds").GetDouble() == 3, "Burst drift");
    var label = new string('战', 128);
    File.WriteAllLines(network, Enumerable.Repeat(
        $"20|{time.AddSeconds(10):O}|40000001|{label}|1|{label}|40000002|{label}|2.5|", 200));
    await Call(timeline, new() { ["encounter_id"] = id, ["limit"] = 200 }, true);
    File.WriteAllLines(network, Enumerable.Range(1, 2500).Select(i =>
        $"26|{time.AddSeconds(10):O}|756|Divination|20|{0x10000000 + i:X8}|RealName|10000001|RealName|00"));
    await Call(buffs, Pull(), true);
    File.WriteAllText(path, content.Replace("Rampart", new string('x', 256 * 1024)));
    await Call("get_death_recap", Pull(), true);
    await Call(mitigation, Pull(), true);
    Console.WriteLine("PASS  MCP stdio, offline history, log queries, privacy and validation");
}
