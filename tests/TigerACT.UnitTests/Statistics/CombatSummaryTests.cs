using System.Text.Json;
using TigerACT.Core.Models;
using TigerACT.Meter;
using TigerACT.Plugin;
using TigerACT.UI;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class CombatSummaryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public void SampleIncludesDamageHealingAndDeathRecap()
    {
        var sample = SampleEncounterFactory.Create(Start);
        var kinds = sample.ActionSummaries.Select(s => s.EffectiveKind).ToHashSet();

        Assert.Contains(ActionSummaryKind.OutgoingDamage, kinds);
        Assert.Contains(ActionSummaryKind.OutgoingHealing, kinds);
        Assert.Contains(ActionSummaryKind.IncomingDamage, kinds);
        Assert.Contains(ActionSummaryKind.IncomingHealing, kinds);
        Assert.Equal(3, Assert.Single(sample.DeathEvents).RecapEvents?.Count);
    }

    [Fact]
    public void JsonRoundTripPreservesActionsAndDeathRecap()
    {
        var sample = SampleEncounterFactory.Create(Start);
        var restored = JsonSerializer.Deserialize<Encounter>(JsonSerializer.Serialize(sample), JsonOptions);

        Assert.NotNull(restored);
        Assert.Equal(sample.ActionSummaries.Count, restored.ActionSummaries.Count);
        Assert.Equal(sample.DeathEvents.Count, restored.DeathEvents.Count);
        Assert.Equal(3, Assert.Single(restored.DeathEvents).RecapEvents?.Count);
    }

    [Fact]
    public void LegacyActionWithoutKindInfersOutgoingHealing()
    {
        const string json = """{"CombatantId":"p2","ActionName":"Cure","TotalDamage":0,"TotalHealing":12000,"Uses":3,"Crits":1,"DirectHits":0}""";
        var action = JsonSerializer.Deserialize<ActionSummary>(json, JsonOptions);

        Assert.NotNull(action);
        Assert.Equal(ActionSummaryKind.OutgoingHealing, action.EffectiveKind);
        Assert.Equal(12_000L, action.EffectiveHealing);
    }

    [Fact]
    public void LegacyDeathWithoutRecapRetainsDamageSource()
    {
        const string json = """{"Timestamp":"2026-12-05T12:01:00+00:00","CombatantId":"p3","CombatantName":"Party Member B","LastDamageSource":"Boss"}""";
        var death = JsonSerializer.Deserialize<DeathEvent>(json, JsonOptions);

        Assert.NotNull(death);
        Assert.Equal("Boss", death.LastDamageSource);
        Assert.Null(death.RecapEvents);
    }

    [Theory]
    [InlineData("Bob@Carbuncle", "Bob@Carbuncle", "玩家 1")]
    [InlineData(null, "Omega-M", "Omega-M")]
    public void AnonymousModeMasksPartyMembersAndPreservesEnemyNames(string? id, string name, string expected)
    {
        var config = new PluginConfiguration { UiLanguage = "zh-CN" };
        config.Meter.PlayerIdentityMode = PlayerIdentityMode.Anonymous;
        IReadOnlyList<Combatant> party =
        [
            new Combatant("Alice@Carbuncle", "Alice@Carbuncle", "SAM", true, 1000, 0, 0),
            new Combatant("Bob@Carbuncle", "Bob@Carbuncle", "WHM", false, 500, 2000, 0),
        ];

        Assert.Equal(expected, PlayerIdentityFormatter.FormatPartyOrRawName(id, name, party, config.Meter, new UiText()));
    }
}
