using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class PartySnapshotTests
{
    [Theory]
    [InlineData("", "Home")]
    [InlineData("Home", "")]
    [InlineData("Home", "Home")]
    public void PartialWorldDataDoesNotAddAPartySlot(string localWorld, string memberWorld)
    {
        var local = new ActPlayerIdentity("Caster", localWorld, "BLM", true, false)
            { ContentId = 1, EntityId = 0x10000001, WorldId = 10, JobId = 25 };
        var member = local with { World = memberWorld, EntityId = 0, Job = "", JobId = 0,
            PartyGroup = 2, CurrentHp = 3500, MaxHp = 4000 };
        var other = local with { World = "Other", EntityId = 0x10000002, ContentId = 2, IsLocalPlayer = false };
        var roster = Plugin.Plugin.CompletePartyRoster(local, [other, member]);
        Assert.Equal(2, roster.Length);
        Assert.Same(other, roster[1]);
        Assert.Equal(local with { World = "Home", CurrentHp = 3500, MaxHp = 4000, PartyGroup = 2 },
            roster[0]);
    }

    [Fact]
    public void UnloadedPlayerStateOnlyMatchesAnUnambiguousPartySlot()
    {
        var local = new ActPlayerIdentity("Caster", "", "", true, false);
        var member = new ActPlayerIdentity("Caster", "Home", "BLM", false, false)
            { ContentId = 5, EntityId = 0x10000005, WorldId = 10 };
        var other = member with { World = "Other", EntityId = 0x10000002, ContentId = 2, WorldId = 9 };
        var roster = Plugin.Plugin.CompletePartyRoster(local,
        [
            member with { Name = "Tank", EntityId = 0x10000001, ContentId = 1 },
            member with { Name = "Healer", EntityId = 0x10000002, ContentId = 2 },
            member with { Name = "Dancer", EntityId = 0x10000003, ContentId = 3 },
            member,
        ]);
        Assert.Equal(4, roster.Length);
        Assert.Equal(member with { IsLocalPlayer = true }, Assert.Single(roster, row => row.IsLocalPlayer));
        var ambiguous = Plugin.Plugin.CompletePartyRoster(local, [member, other]);
        Assert.Equal(2, ambiguous.Length);
        Assert.DoesNotContain(ambiguous, row => row.IsLocalPlayer);
        Assert.Equal(2, Plugin.Plugin.CompletePartyRoster(local with { ContentId = 3 }, [member]).Length);
        Assert.Equal(2, Plugin.Plugin.CompletePartyRoster(local with { World = "Other" }, [member]).Length);
        Assert.Same(local, Assert.Single(Plugin.Plugin.CompletePartyRoster(local, [])));
    }

    [Theory]
    [InlineData(300, 300, false)]
    [InlineData(0, 450, false)]
    [InlineData(300, 300, true)]
    [InlineData(0, 450, true)]
    public void MissingAllyUsesParsedTotalsBeforeRawDamage(long parsedDamage, long expectedDamage, bool partial)
    {
        var at = DateTimeOffset.UnixEpoch;
        var self = new ActCombatantSnapshot("Me", "Me", "BLM", true, 120, 0, 0);
        var healer = new ActCombatantSnapshot("Heal@Home", "Heal@Home", "SGE", false, parsedDamage, 700, 1,
            TotalDamageTaken: 150, TotalHealingTaken: 90, TotalOverheal: 30, HealHits: 3);
        var outside = healer with { Id = "Heal@Other", Name = "Heal@Other", TotalDamage = 900 };
        var primary = new ActEncounterSnapshot(Guid.NewGuid(), at, at.AddMinutes(1), "Zone", "Enemy", [self])
            { ParsedPlayers = [self, healer, outside] };
        if (partial)
            primary = primary with
            {
                Combatants = [self, healer with
                {
                    TotalDamage = parsedDamage > 0 ? 320 : 0, TotalHealing = 50, TotalDamageTaken = 1,
                    TotalHealingTaken = 0, HealHits = 1, TotalOverheal = 0, Deaths = 0, PartyGroup = 2,
                }],
            };
        var raw = new ActCombatantSnapshot(healer.Id, healer.Name, "SGE", false, 450, 0, 0);
        var fallback = primary with { Combatants = [self, raw], ParsedPlayers = [self, raw] };
        var result = SelfHostedActRuntime.MergeFallbackDamage(primary, fallback)!;
        Assert.Equal(2, result.Combatants.Count);
        Assert.Equal(3, result.ParsedPlayers!.Count);
        var partyHealer = Assert.Single(result.Combatants, row => row.Id == healer.Id);
        Assert.Equal(healer with { TotalDamage = expectedDamage, PartyGroup = partial ? 2 : 0 }, partyHealer);
        Assert.Equal(partyHealer with { PartyGroup = 0 }, Assert.Single(result.ParsedPlayers, row => row.Id == healer.Id));
        Assert.Contains(outside, result.ParsedPlayers);
    }
}
