using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class RaidDpsIdentityTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private const string First = "10000001";
    private const string Second = "10000002";
    private const string Dancer = "10000003";
    private static readonly ActPlayerIdentity AlexA = new("Alex", "A", "SMN", true, false) { EntityId = 0x10000001 };
    private static readonly ActPlayerIdentity AlexB = new("Alex", "B", "BLM", false, false) { EntityId = 0x10000002 };
    private static readonly ActPlayerIdentity Dance = new("Dance", "C", "DNC", false, false) { EntityId = 0x10000003 };

    private static EffectiveDamageEvent Hit(int second, string actor, string name, long damage,
        string owner = "", string target = "40000001", bool periodic = false)
        => new(Start.AddSeconds(second), actor, name, owner, target, "Dummy", "Hit", damage,
            Critical: false, DirectHit: false, IsPeriodic: periodic);

    private static void Apply(RaidDpsEstimator estimator, string sourceId, string source,
        string targetId, string target, string status = "839", int second = 3)
        => estimator.ObserveNetworkLine(Start.AddSeconds(second),
            $"26|0|{status}|Hit|30.0|{sourceId}|{source}|{targetId}|{target}|00");

    [Theory]
    [InlineData("太阳神之衡", "24", 10300)]
    [InlineData("战争神之枪", "24", 10600)]
    [InlineData("太阳神之衡", "15", 10600)]
    [InlineData("战争神之枪", "15", 10300)]
    public void ChineseCardsUseTargetRoleIncludingBlueMage(string name, string job, int damage)
    {
        var estimator = new RaidDpsEstimator();
        estimator.ObserveNetworkLine(Start, $"03|0|{First}|Alex|{job}|64|00000000");
        estimator.StartEncounter(Start, [AlexA, Dance]);
        estimator.ObserveNetworkLine(Start.AddSeconds(1), $"26|0|FFFF|{name}|15|{Dancer}|Dance|{First}|Alex|00");
        estimator.ObserveEffectiveDamage(Hit(2, First, "Alex", damage), AlexA);
        Assert.Equal(10000, estimator.ResolveRate(AlexA, damage, 1), 6);
        Assert.Equal(damage - 10000, estimator.ResolveTransfers(AlexA).ReceivedSingleTargetDamage, 6);
    }
    [Fact]
    public void ClientHookAndDummyDoNotTransferPeriodicDamageWithoutDirectConfirmation()
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, Dance]);
        Apply(estimator, Dancer, "Dance", First, "Alex", "312");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10000, periodic: true), AlexA);
        Assert.Equal(0, estimator.ResolveLiveRate(Dance, 0, 10, false));
        Assert.Equal(2000, estimator.ResolveLiveRate(AlexA, 20000, 10, false));
        Assert.True(estimator.ResolveLiveRate(Dance, 0, 10, true) > 0);
    }
    [Theory]
    [InlineData("312", 0.04958677686)]
    [InlineData("08D", 0.04494382022)]
    [InlineData("8A8", 0.01032702238)]
    [InlineData("8AA", 0.00700934579)]
    public void DotTransfersOnlyTheExpectedBonusToZeroDamageSupport(string status, double fraction)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, Dance]);
        Apply(estimator, Dancer, "Dance", First, "Alex", status);
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 100000, periodic: true), AlexA);
        Assert.Equal(fraction, estimator.ResolveRate(Dance, 0, 1) / 100000, 8);
        Assert.Equal(1 - fraction, estimator.ResolveRate(AlexA, 100000, 1) / 100000, 8);
    }

    [Theory]
    [InlineData("01", 10200)]
    [InlineData("02", 10400)]
    [InlineData("03", 10600)]
    [InlineData("00", 10400)]
    public void FinaleUsesCodaAndLatestCaster(string param, long damage)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, AlexB, Dance]);
        Apply(estimator, Second, "Other", First, "Alex", "B94");
        estimator.ObserveNetworkLine(Start.AddSeconds(4), $"26|0|B94|Finale|20|{Dancer}|Dance|{First}|Alex|{param}");
        estimator.ObserveEffectiveDamage(Hit(5, First, "Alex", damage), AlexA);
        Assert.Equal(10000, estimator.ResolveRate(AlexA, damage, 1), 6);
        Assert.Equal(0, estimator.ResolveRate(AlexB, 0, 1));
        Assert.Equal(damage - 10000, estimator.ResolveRate(Dance, 0, 1), 6);
    }

    [Theory]
    [InlineData("312")]
    [InlineData("08D")]
    [InlineData("721")]
    [InlineData("4C5")]
    public void OwnRateBuffDoesNotTrainBaseline(string status)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA]);
        Apply(estimator, First, "Alex", status == "4C5" ? "40000001" : First, "Actor", status);
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 1000), AlexA);
        Assert.Equal(0, estimator.ResolveHitBaseline(First).CriticalSamples);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DotUsesDebuffOnlyWhileActiveAtTickTime(bool application)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, Dance]);
        if (application) Apply(estimator, First, "Alex", "40000001", "Dummy", "1234");
        Apply(estimator, Dancer, "Dance", "40000001", "Dummy", "F09", 4);
        estimator.ObserveNetworkLine(Start.AddSeconds(6), $"30|0|F09|Hit|0|{Dancer}|Dance|40000001|Dummy");
        foreach (var time in new[] { 5, 7 })
            estimator.ObserveEffectiveDamage(Hit(time, First, "Alex", 10500, periodic: true), AlexA);
        Assert.Equal(500, estimator.ResolveRate(Dance, 0, 1), 6);
    }
    [Theory]
    [InlineData("Bao@B", "Dance@C")]
    [InlineData("Alex@B", "Dance@C")]
    [InlineData("Bao@B", "Alex@C")]
    public void OnlyTheBuffedPlayerTransfersDamage(string other, string dancer)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start);
        estimator.ObserveEffectiveDamage(Hit(1, Second, other, 10000), other);
        estimator.ObserveEffectiveDamage(Hit(2, Dancer, dancer, 1000), dancer);
        Apply(estimator, Dancer, dancer, First, "Alex@A");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex@A", 10500), "Alex@A");

        Assert.Equal(1000, estimator.ResolveRate("Alex@A", 10500, 10), 6);
        Assert.Equal(1000, estimator.ResolveRate(other, 10000, 10), 6);
        Assert.Equal(150, estimator.ResolveRate(dancer, 1000, 10), 6);
    }

    [Fact]
    public void DebuffOnOneEnemyDoesNotApplyToAnotherEnemyWithTheSameName()
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start);
        Apply(estimator, Dancer, "Dance", "40000001", "Dummy", "F09");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), "Alex");
        estimator.ObserveEffectiveDamage(Hit(5, First, "Alex", 10500, target: "40000002"), "Alex");

        Assert.Equal(2050, estimator.ResolveRate("Alex", 21000, 10), 6);
        Assert.Equal(150, estimator.ResolveRate("Dance", 1000, 10), 6);
    }

    [Theory]
    [InlineData("10000001", "Alex", 1000)]
    [InlineData("10000001", "", 1000)]
    [InlineData("00000000", "Alex@A", 1000)]
    [InlineData("00000000", "Alex (A)", 1000)]
    [InlineData("E0000000", "Alex", 1050)]
    [InlineData("", "Alex@B", 1050)]
    public void LiveRosterUsesIdsThenQualifiedNamesWithoutGuessing(string recipientId, string name, double expected)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, AlexB, Dance]);
        estimator.ObserveEffectiveDamage(Hit(2, Second, "Alex", 10000) with { Critical = true }, AlexB);
        Apply(estimator, Dancer, "Dance", recipientId, name);
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), AlexA);

        Assert.Equal(expected, estimator.ResolveRate(AlexA, 10500, 10), 6);
        Assert.Equal(1000, estimator.ResolveRate(AlexB, 10000, 10), 6);
        Assert.Equal(1150 - expected, estimator.ResolveRate(Dance, 1000, 10), 6);
        Assert.Equal(0, estimator.ResolveHitBaseline(First).CriticalHits);
        Assert.Equal(1, estimator.ResolveHitBaseline(Second).CriticalHits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemovalMatchesTheSameIdentityEvenWhenOnePacketLacksIds(bool idsOnApply)
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, AlexB, Dance]);
        Apply(estimator, idsOnApply ? Dancer : "", "Dance", idsOnApply ? First : "", "Alex@A");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), AlexA);
        var removal = idsOnApply ? "|Dance||Alex@A" : $"{Dancer}|Dance|{First}|Alex";
        estimator.ObserveNetworkLine(Start.AddSeconds(5), $"30|0|839|Hit|0|{removal}");
        estimator.ObserveEffectiveDamage(Hit(6, First, "Alex", 10500), AlexA);
        Assert.Equal(2050, estimator.ResolveRate(AlexA, 21000, 10), 6);
        Assert.Equal(150, estimator.ResolveRate(Dance, 1000, 10), 6);
    }

    [Fact]
    public void PrePullStatusUsesTheRosterWhenItBecomesAvailable()
    {
        var estimator = new RaidDpsEstimator();
        Apply(estimator, "", "Dance", "", "Alex@A", second: -1);
        estimator.StartEncounter(Start, [AlexA, AlexB, Dance]);
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), AlexA);
        estimator.ObserveNetworkLine(Start.AddSeconds(5), $"30|0|839|Hit|0|{Dancer}|Dance|{First}|Alex");
        estimator.ObserveEffectiveDamage(Hit(6, First, "Alex", 10500), AlexA);
        Assert.Equal(2050, estimator.ResolveRate(AlexA, 21000, 10), 6);
        Assert.Equal(150, estimator.ResolveRate(Dance, 1000, 10), 6);
    }

    [Fact]
    public void RosterUpdatesCanFillMissingIdsWithoutLosingEarlierTransfers()
    {
        var estimator = new RaidDpsEstimator();
        var unknown = Dance with { EntityId = 0 };
        estimator.StartEncounter(Start, [AlexA, AlexB, unknown]);
        Apply(estimator, "", "Dance@C", "", "Alex@A");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), AlexA);
        Assert.Equal(150, estimator.ResolveRate(unknown, 1000, 10), 6);
        estimator.ObserveRoster([AlexA, AlexB, Dance]);
        estimator.ObserveEffectiveDamage(Hit(5, First, "Alex", 10500), AlexA);
        estimator.ObserveNetworkLine(Start.AddSeconds(6), $"30|0|839|Hit|0|{Dancer}|Dance|{First}|Alex");
        estimator.ObserveEffectiveDamage(Hit(7, First, "Alex", 10500), AlexA);
        Assert.Equal(3050, estimator.ResolveRate(AlexA, 31500, 10), 6);
        Assert.Equal(200, estimator.ResolveRate(Dance, 1000, 10), 6);
        Assert.Equal(200, estimator.ResolveRate("Dance@C", 1000, 10), 6);
    }

    [Fact]
    public void AnAmbiguousRosterCannotAssignEarlierBareNameSamplesByListOrder()
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start);
        estimator.ObserveEffectiveDamage(Hit(1, "", "Alex", 100) with { Critical = true }, "Alex");
        Assert.Equal(1, estimator.ResolveHitBaseline("Alex").CriticalHits);
        estimator.ObserveRoster([AlexB, AlexA]);
        Assert.Equal(0, estimator.ResolveHitBaseline(First).CriticalHits);
        Assert.Equal(0, estimator.ResolveHitBaseline(Second).CriticalHits);
    }

    [Fact]
    public void AmbiguousNamesDoNotLeakIntoTheNextPull()
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, AlexB]);
        estimator.FinishEncounter();
        estimator.StartEncounter(Start.AddSeconds(1), [AlexA, Dance]);
        Apply(estimator, "", "Dance", "", "Alex");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), AlexA);
        Assert.Equal(1000, estimator.ResolveRate(AlexA, 10500, 10), 6);
        Assert.Equal(150, estimator.ResolveRate(Dance, 1000, 10), 6);
    }

    [Fact]
    public void PetCreditUsesItsOwnerIdAndTheOriginalPeriodicSnapshot()
    {
        var estimator = new RaidDpsEstimator();
        estimator.ObserveNetworkLine(Start, "03|0|40000002|Pet|00|00|10000001");
        estimator.StartEncounter(Start, [AlexA, AlexB, Dance]);
        Assert.Same(AlexA, estimator.ResolvePetOwner("Pet", [AlexB, AlexA]));
        Apply(estimator, Dancer, "Dance", First, "Alex");
        Apply(estimator, "40000002", "Pet", "40000001", "Dummy", "123", 4);
        estimator.ObserveNetworkLine(Start.AddSeconds(5), "30|0|839|Hit|0|10000003|Dance|10000001|Alex");
        estimator.ObserveEffectiveDamage(Hit(6, "40000002", "Pet", 10500, First, periodic: true), AlexA);
        estimator.ObserveEffectiveDamage(Hit(7, First, "Alex", 10000), AlexA);
        Assert.Equal(2000, estimator.ResolveRate(AlexA, 20500, 10), 6);
        Assert.Equal(1000, estimator.ResolveRate(AlexB, 10000, 10), 6);
        Assert.Equal(150, estimator.ResolveRate(Dance, 1000, 10), 6);

        estimator.ObserveNetworkLine(Start.AddSeconds(8), "03|0|40000003|Pet|00|00|10000002");
        Assert.Null(estimator.ResolvePetOwner("Pet", [AlexA, AlexB]));
        estimator.Reset();
        Assert.Null(estimator.ResolvePetOwner("Pet", [AlexA, AlexB]));
    }

    [Fact]
    public void MixedPercentageAndRateBuffsConserveTotalDamageForImportedIds()
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start);
        Apply(estimator, Dancer, Dancer, First, First);
        Apply(estimator, Second, Second, First, First, "721");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 21000) with { Critical = true, DirectHit = true }, First);

        var first = estimator.ResolveRate(First, 21000, 10);
        var second = estimator.ResolveRate(Second, 10000, 10);
        var dancer = estimator.ResolveRate(Dancer, 1000, 10);
        Assert.True(first < 2000 && second > 1000 && dancer > 100);
        Assert.Equal(3200, first + second + dancer, 6);
    }

    [Fact]
    public void TransfersSeparatePartnerAndPartyAndConserveDamage()
    {
        var estimator = new RaidDpsEstimator();
        estimator.StartEncounter(Start, [AlexA, AlexB, Dance]);
        Apply(estimator, Dancer, "Dance", First, "Alex");
        estimator.ObserveEffectiveDamage(Hit(4, First, "Alex", 10500), AlexA);
        Apply(estimator, Second, "Other", First, "Alex", "756", 40);
        estimator.ObserveEffectiveDamage(Hit(41, First, "Alex", 10600), AlexA);

        var totals = estimator.ResolveTransfers(AlexA);
        Assert.Equal(500, totals.ReceivedSingleTargetDamage, 6);
        Assert.Equal(600, totals.ReceivedRaidWideDamage, 6);
        Assert.Equal(500, estimator.ResolveTransfers(Dance).GivenDamage, 6);
        Assert.Equal(600, estimator.ResolveTransfers(AlexB).GivenDamage, 6);
        Assert.Contains(totals.Items, b => !b.Given && b.Actor == Dancer && b.StatusId == 0x839);
        var row = totals.Apply(new(First, "Alex", "SMN", true, 21100, 6000, 0, TotalOverheal: 1500), 50, 37, 60);
        Assert.Equal(412, row.Adps, 6);
        Assert.Equal(400, row.Ndps, 6);
        Assert.Equal(74, row.ActiveUptimePercent);
        Assert.Equal(75, row.EHps);
        estimator.Reset();
        Assert.Empty(estimator.ResolveTransfers(AlexA).Items);
    }
}
