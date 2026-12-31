using System.Text;
using System.Text.Json;
using TigerACT.Mcp;

namespace TigerACT.McpTests;

internal static class LogTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("TigerACT-McpLog-");
        try
        {
            var query = new LogQuery(root.FullName);
            var start = new DateTimeOffset(2026, 12, 25, 17, 0, 0, TimeSpan.FromHours(8));
            var end = start.AddSeconds(6);
            JsonElement Read(object args, bool anonymize = true)
                => JsonSerializer.SerializeToElement(query.Query(JsonSerializer.SerializeToElement(args), anonymize));
            var interval = new { start_time = start, end_time = end };
            Check(Read(interval).GetProperty("events").GetArrayLength() == 0, "Empty directory.");
            try
            {
                query.Query(JsonSerializer.SerializeToElement(interval), true, new CancellationToken(true));
                throw new InvalidOperationException("Cancelled log read succeeded.");
            }
            catch (OperationCanceledException) { }

            var archive = Path.Combine(root.FullName, "Network_30307_20261225_session-20261225-170004000.log");
            var current = Path.Combine(root.FullName, "Network_30307_20261225.log");
            var death = $"25|{end:O}|10000001|Alice|40000001|Boss|deadbeef";
            File.WriteAllLines(archive, new[]
            {
                $"20|{start:O}|40000001|Boss|9001|Flare|10000001|Alice|2.50|",
                $"00|{start:O}|000A|Alice|private chat|deadbeef",
                $"21|{start.AddSeconds(1):O}|40000001|Boss|9001|Flare|10000001|Alice|00006003|38804001|04|00328000|1C|70000|710003|0064A000|",
                $"22|{start.AddSeconds(2):O}|10000002|Bob|87|Cure II|10000001|Alice|00200004|C3500000|",
                $"26|{start.AddSeconds(3):O}|9E|Regen|15.00|10000002|Bob|10000001|Alice|00",
                $"21|{start:O}|bad_id|Alice|90|Invalid|10000001|Alice|03|00640000|",
                $"24|{start.AddSeconds(4):O}|10000001|Alice|HoT|9E|2710|100000|100000|10000|10000|||0|0|0|0|40000010|Pet (Bob)|0|",
            }, Encoding.UTF8);
            File.WriteAllText(current, $"30|{start.AddSeconds(5):O}|9E|Regen|0.00|10000002|Bob|10000001|Alice|00\n" + death);
            File.WriteAllText(Path.Combine(root.FullName, "unrelated.log"), death);
            File.WriteAllText(Path.Combine(root.CreateSubdirectory("nested").FullName, "Network_test.log"), death);

            var result = Read(interval);
            var rows = result.GetProperty("events");
            Check(rows.GetArrayLength() == 7 && rows[0].GetProperty("kind").GetString() == "death" &&
                rows[6].GetProperty("kind").GetString() == "cast", "Combat allowlist, bounds and order.");
            Check(rows[2].GetProperty("status_name").GetString() == "Regen" &&
                rows[2].GetProperty("status_id").GetString() == "9E", "Periodic status label");
            Check(Read(new { start_time = start, end_time = end, player = "self" })
                .GetProperty("events").GetArrayLength() == 0, "Self needs primary player");
            Check(rows[2].GetProperty("healing").GetInt64() == 10_000 &&
                rows[4].GetProperty("healing").GetInt64() == 50_000 &&
                rows[5].GetProperty("damage").GetInt64() == 80_100 &&
                rows[5].GetProperty("counter_damage").GetInt64() == 100 &&
                rows[5].GetProperty("self_healing").GetInt64() == 50, "Network effects must keep both directions separate.");
            foreach (var token in new[] { "Alice", "Bob", "private chat", "deadbeef", "10000001", "Network_", "Invalid" })
                Check(!result.GetRawText().Contains(token, StringComparison.Ordinal), "Unexpected log metadata or name.");

            var alice = DataPrivacy.Alias("Alice");
            var limited = Read(new { start_time = start.ToUniversalTime(), end_time = end, player = alice, action = "fla", limit = 1 });
            Check(limited.GetProperty("events").GetArrayLength() == 1 && limited.GetProperty("has_more").GetBoolean() &&
                limited.GetProperty("events")[0].GetProperty("target").GetString() == alice, "Alias, skill and limit.");
            var names = new { start_time = start.AddSeconds(1), end_time = end, player = "Bob" };
            Check(Read(names).GetProperty("events").GetArrayLength() == 0 &&
                Read(names, false).GetProperty("events").GetArrayLength() == 3, "Player filter privacy.");
            Reject(() => Read(new { start_time = end, end_time = start }));
            Reject(() => Read(new { start_time = start, end_time = start.AddMinutes(61) }));
            Reject(() => Read(new { start_time = "2026-12-25T17:00:00", end_time = end }));

            File.WriteAllText(current, $"25|{end:O}|10000001|DEADC0DE|40000001|CafeBabe|");
            var hexName = Read(new { start_time = end, end_time = end });
            Check(hexName.GetProperty("events")[0].GetProperty("source").GetString() == "CafeBabe" &&
                hexName.GetProperty("events")[0].GetProperty("target").GetString() == DataPrivacy.Alias("DEADC0DE"),
                "Hex-looking actor labels");
            using (var writer = new StreamWriter(current))
                for (var i = 0; i < 20_000; i++)
                    writer.WriteLine($"21|{start.AddSeconds(i):O}|40000001|Boss|9001|火炎|10000001|Alice|03|00640000|");
            var earlier = Read(new { start_time = start.AddSeconds(2000), end_time = start.AddSeconds(2004) });
            Check(earlier.GetProperty("events").GetArrayLength() == 5 &&
                !earlier.GetProperty("scan_truncated").GetBoolean(), "Time window in a long session.");

            File.WriteAllText(current, death + "\n" + new string('x', 300_000) + "\n" + death);
            var bounded = Read(new { start_time = end, end_time = end });
            Check(bounded.GetProperty("scan_truncated").GetBoolean() &&
                bounded.GetProperty("events").GetArrayLength() == 2, "Oversized line isolation.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Reject(Action invoke)
    {
        try { invoke(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Invalid log range accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
