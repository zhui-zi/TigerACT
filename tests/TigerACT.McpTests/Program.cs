using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TigerACT.Mcp;
using TigerACT.McpTests;

var executable = args.Length == 0
    ? Path.Combine(AppContext.BaseDirectory, "TigerACT.Mcp.exe")
    : Path.Combine(args[0], "mcp", "TigerACT.Mcp.exe");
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
    Check(tools.Count == 8 && tools.All(t =>
        t.ProtocolTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false, OpenWorldHint: false } &&
        !t.ProtocolTool.InputSchema.GetProperty("additionalProperties").GetBoolean()), "Read-only catalog");
    async Task<JsonElement> Call(string name, Dictionary<string, object?>? arguments = null, bool fail = false)
    {
        var result = await client.CallToolAsync(name, arguments, cancellationToken: token);
        Check((result.IsError == true) == fail, name);
        var text = ((TextContentBlock)result.Content.Single()).Text;
        Check(!text.Contains(profile, StringComparison.OrdinalIgnoreCase) && !text.Contains("RealName"), "Private data");
        if (fail) return default;
        var data = result.StructuredContent!.Value;
        Check(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(text), data), "JSON content");
        return data;
    }
    var status = await Call("get_status");
    var current = await Call("get_current_encounter");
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
        Combatants = new[] { new { Id = "123", Name = "RealName", Job = "WAR", IsLocalPlayer = true } },
        DeathEvents = Array.Empty<object>(), ActionSummaries = Array.Empty<object>(),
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
    Console.WriteLine("PASS  MCP stdio, offline history, log queries, privacy and validation");
}
