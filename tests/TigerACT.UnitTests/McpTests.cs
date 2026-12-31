extern alias McpServer;

using System.Text.Json;
using McpServer::TigerACT.Mcp;

namespace TigerACT.UnitTests;

[Trait("Group", "mcp")]
public class McpTests
{
    [Fact]
    public void CatalogOffersElevenDistinctReadOnlyTools()
    {
        Assert.Equal(11, ToolCatalog.Tools.Select(t => t.Name).Distinct().Count());
        Assert.All(ToolCatalog.Tools, t => Assert.True(t.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public async Task TimelineUsesSavedDeathsUntilNetworkLogIsAvailable()
    {
        var root = Directory.CreateTempSubdirectory("TigerACT-Review-");
        try
        {
            var start = DateTimeOffset.Parse("2026-12-25T12:00:00+08:00");
            var end = start.AddSeconds(10);
            var id = Guid.NewGuid();
            var fight = new
            {
                Id = id, StartTime = start, EndTime = end, ZoneName = "Trial", EnemyName = "Boss",
                Combatants = Array.Empty<object>(), ActionSummaries = Array.Empty<object>(),
                DeathEvents = new[] { new { Timestamp = end, CombatantName = "Alice" } },
            };
            File.WriteAllText(Path.Combine(root.FullName, "encounters.json"), JsonSerializer.Serialize(new[] { fight }));
            var log = new LogQuery(root.FullName);
            var history = new HistoryQueries(root.FullName, log);
            async Task<JsonElement> Timeline() => JsonSerializer.SerializeToElement(await history.QueryAsync(
                "get_fight_timeline", JsonSerializer.SerializeToElement(new { encounter_id = id }), true, TestContext.Current.CancellationToken));

            var saved = await Timeline();
            Assert.Equal("death_events", saved.GetProperty("source").GetString());
            Assert.Equal(10, saved.GetProperty("events")[0].GetProperty("t_seconds").GetDouble());
            File.WriteAllLines(Path.Combine(root.FullName, "Network_30307_20261225.log"),
            [
                $"20|{start:O}|40000001|Boss|9001|Flare|10000001|Alice|2.50|",
                $"25|{end:O}|10000001|Alice|40000001|Boss|deadbeef",
            ]);
            var query = JsonSerializer.SerializeToElement(new { start_time = start, end_time = end, kinds = "cast" });
            var events = JsonSerializer.SerializeToElement(log.Query(query, true, TestContext.Current.CancellationToken)).GetProperty("events");
            Assert.Equal("Boss", Assert.Single(events.EnumerateArray()).GetProperty("source").GetString());
            Assert.DoesNotContain("Alice", events.GetRawText());
            var network = await Timeline();
            Assert.Equal("network", network.GetProperty("source").GetString());
            Assert.Equal(2, network.GetProperty("total").GetInt32());
        }
        finally { root.Delete(true); }
    }
}
