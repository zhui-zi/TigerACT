using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class PeriodicHealingTests
{
    private const string Tank = "10000001|Tank";
    private const string Mage = "10000002|Mage";
    private const string Sage = "10000003|Sage";
    private const string Dancer = "10000004|Dancer";

    private static DateTimeOffset At(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);
    private static string Pull(int time) => $"21|{At(time):O}|{Tank}|01|Strike|40000001|Boss|03|00640000";
    private static string Regen(int time) => $"26|{At(time):O}|9E|Regen|15.00|{Mage}|{Tank}|00";
    private static string Tick(int time, string status = "0", string source = Dancer) =>
        $"24|{At(time):O}|{Tank}|HoT|{status}|2BD|9583|10000|10000|10000|||0|0|0|0|{source}|0|10000|10000";

    private static IReadOnlyList<ImportedLogEncounter> Import(params string[] events) =>
        NetworkLogImporter.ImportLines([
            $"03|{At(0):O}|{Tank}|25|64|00000000",
            $"03|{At(0):O}|{Mage}|18|64|00000000",
            $"03|{At(0):O}|{Sage}|28|64|00000000",
            $"03|{At(0):O}|{Dancer}|26|64|00000000",
            $"11|{At(0):O}|4|10000001|10000002|10000003|10000004",
            .. events,
        ], resolveStatusName: id => id switch { 0x9E => "Regen", 0xB7A => "Kerachole", _ => null }).Encounters;

    [Fact]
    public void PrePullRegenCreditsCasterOnlyUntilThePullEnds()
    {
        var pulls = Import(Regen(1), Pull(5), Tick(6), $"33|{At(7):O}|80000001|40000003", Pull(8), Tick(9));
        Assert.Equal(2, pulls.Count);
        var first = pulls[0].Snapshot;
        var mage = Assert.Single(first.Combatants, p => p.Job == "WHM");
        Assert.Equal(701, mage.TotalHealing);
        Assert.Equal(284, mage.TotalOverheal);
        Assert.Equal(701, first.Combatants.Sum(p => p.TotalHealing));
        AssertIncomingOnly(pulls[1].Snapshot);
    }

    [Fact]
    public void DancerRegenRequiresAnActiveHealingStatus()
    {
        var fight = Assert.Single(Import(Pull(1),
            $"26|{At(1):O}|75E|The Ewer|15.00|{Mage}|{Tank}|00",
            $"26|{At(2):O}|A87|Improvisation|15.00|{Dancer}|{Tank}|00",
            Tick(3, "0000", Mage))).Snapshot;
        var heal = Assert.Single(fight.ActionSummaries, a => a.Kind == ActActionSummaryKind.OutgoingHealing);
        Assert.Equal("Improvisation", heal.ActionName);
        Assert.Equal(701, Assert.Single(fight.Combatants, p => p.Job == "DNC").TotalHealing);
    }

    [Fact]
    public void ShortActionWithoutHpRetainsTheHeal()
    {
        var fight = Assert.Single(Import(Pull(1),
            $"21|{At(2):O}|{Mage}|02|Cure|{Tank}|04|00640000")).Snapshot;
        var mage = Assert.Single(fight.Combatants, p => p.Job == "WHM");
        Assert.Equal(100, mage.TotalHealing);
        Assert.Equal(0, mage.TotalOverheal);
        Assert.Equal(100, Assert.Single(fight.Combatants, p => p.Job == "GNB").TotalHealingTaken);
    }

    [Fact]
    public void HealingDoesNotJoinSeparateFightsOrExtendDamageTime()
    {
        var pulls = Import(Pull(1), Pull(4), Regen(18), Tick(20), Pull(39));
        Assert.Equal(2, pulls.Count);
        Assert.Equal(TimeSpan.FromSeconds(3), pulls[0].Snapshot.CombatDuration);
        Assert.Equal(701, pulls[0].Snapshot.Combatants.Sum(c => c.TotalHealing));
        Assert.Equal(0, pulls[1].Snapshot.Combatants.Sum(c => c.TotalHealing));
    }

    [Fact]
    public void ClearWithoutCombatEndDoesNotAbsorbAnotherPullOrLateHeals()
    {
        var pulls = NetworkLogImporter.ImportLines([
            $"01|{At(0):O}|123|Duty",
            $"03|{At(0):O}|{Tank}|25|64|00000000",
            $"03|{At(0):O}|{Mage}|18|64|00000000",
            $"260|{At(1):O}|1|1", Pull(2), Regen(3),
            $"33|{At(4):O}|80000001|40000003", Tick(5), Pull(6), Tick(7),
            $"260|{At(8):O}|1|0", Regen(9), $"33|{At(10):O}|80000001|40000003",
            Tick(11), Tick(22),
        ], dutyDamageTerritories: new HashSet<uint> { 0x123 }).Encounters;
        Assert.Equal(2, pulls.Count);
        Assert.All(pulls, pull =>
        {
            Assert.Equal(ImportedLogOutcome.Cleared, pull.Outcome);
            Assert.Equal(701, pull.Snapshot.Combatants.Sum(p => p.TotalHealing));
        });
        Assert.Equal(At(4), pulls[0].Snapshot.EndTime);
        Assert.Equal(At(10), pulls[1].Snapshot.EndTime);
    }

    [Fact]
    public void CombinedTickSplitsByPotencyWithoutLosingHealingOrOverheal()
    {
        var fight = Assert.Single(Import(Pull(1), Regen(2),
            $"26|{At(2):O}|B7A|Kerachole|15.00|{Sage}|{Tank}|00", Tick(3))).Snapshot;
        var mage = Assert.Single(fight.Combatants, p => p.Job == "WHM");
        var sage = Assert.Single(fight.Combatants, p => p.Job == "SGE");
        Assert.InRange(mage.TotalHealing, 500L, 501L);
        Assert.InRange(mage.TotalOverheal, 202L, 203L);
        Assert.Equal(701, mage.TotalHealing + sage.TotalHealing);
        Assert.Equal(284, mage.TotalOverheal + sage.TotalOverheal);
        Assert.Equal(701, fight.Combatants.Sum(p => p.TotalHealing));
        Assert.Equal(701, fight.Combatants.Sum(p => p.TotalHealingTaken));
        foreach (var kind in new[] { ActActionSummaryKind.OutgoingHealing, ActActionSummaryKind.IncomingHealing })
        {
            var skills = fight.ActionSummaries.Where(a => a.Kind == kind).ToArray();
            Assert.Equal(701, skills.Sum(a => a.TotalHealing));
            Assert.Equal(284, skills.Sum(a => a.TotalOverheal));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("removed")]
    [InlineData("expired")]
    public void NoActiveRegenLeavesTheTickUnattributed(string state)
    {
        var pulls = state switch
        {
            "removed" => Import(Pull(1), Regen(2), $"30|{At(4):O}|9E|Regen|0|{Mage}|{Tank}|00", Tick(5)),
            "expired" => Import(Pull(1), Regen(2), Tick(20)),
            _ => Import(Pull(1), Tick(3)),
        };
        AssertIncomingOnly(Assert.Single(pulls).Snapshot);
    }

    [Fact]
    public void ExplicitTickKeepsItsSourceWhileAnotherRegenIsActive()
    {
        var fight = Assert.Single(Import(Pull(1), Regen(2), Tick(3, "B7A", Sage))).Snapshot;
        var sage = Assert.Single(fight.Combatants, p => p.Job == "SGE");
        var heal = Assert.Single(fight.ActionSummaries, a => a.Kind == ActActionSummaryKind.OutgoingHealing);
        Assert.Equal(sage.Id, heal.CombatantId);
        Assert.Equal("Kerachole", heal.ActionName);
        Assert.Equal(701, sage.TotalHealing);
    }

    private static void AssertIncomingOnly(ActEncounterSnapshot fight)
    {
        Assert.Equal(701, Assert.Single(fight.Combatants, p => p.Job == "GNB").TotalHealingTaken);
        Assert.Equal(0, fight.Combatants.Sum(p => p.TotalHealing));
        Assert.DoesNotContain(fight.ActionSummaries, a => a.Kind == ActActionSummaryKind.OutgoingHealing);
    }
}
