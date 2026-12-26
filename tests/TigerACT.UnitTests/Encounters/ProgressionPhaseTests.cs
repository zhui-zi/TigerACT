using TigerACT.Encounters;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class ProgressionPhaseTests
{
    private const uint Fru = 1238;
    private const uint Fatebreaker = 9707, Usurper = 12809, Oracle = 9832, Pandora = 13561, IceVeil = 9358, CrystalOfLight = 13555;
    private const uint Uwu = 777;
    private const uint Garuda = 1644, Chirada = 1645, Suparna = 1646, Ifrit = 1185, InfernalNail = 1186, Titan = 1801,
        Lahabrea = 2143, UltimaWeapon = 2137;
    private const uint Tea = 887;
    private const uint LivingLiquid = 9211, LiquidHand = 9212, JagdDoll = 9214, BruteJustice = 9216, CruiseChaser = 9218,
        AlexanderPrime = 9220, PerfectAlexander = 9042;
    private const uint Ucob = 733;
    private const uint Twintania = 1482, Nael = 2612, BahamutPrime = 3210;
    private const uint Dsr = 968;
    private const uint Adelphel = 3634, Grinnaux = 3639, Charibert = 3642, KingThordan = 3632, Nidhogg = 3458, LeftEye = 11317,
        RightEye = 11318, Hraesvelgr = 4954, DragonKing = 11319;
    private const uint Top = 1122;
    private const uint Omega = 7695, OmegaM = 7633, OmegaF = 7634, FinalOmega = 7636, DynamisOmegaM = 12257, AlphaOmega = 12256;
    private const uint DancingMad = 1363;
    private const uint Kefka = 7131, Chaos = 7691, Exdeath = 6052, NeoExdeath = 6055;
    private const uint Uncovered = 1257;

    [Fact]
    public void FuturesRewrittenKeepsIceVeilInPhaseTwo()
    {
        Replay(Fru,
        [
            ([Fatebreaker], 1),
            ([Usurper], 2),
            ([IceVeil, CrystalOfLight], 2),
            // Usurper of Frost also starts P4, but while it is P2's boss it must not skip ahead.
            ([Usurper], 2),
            ([Oracle], 3),
            ([Oracle], 3),
            ([Oracle, Usurper], 4),
            ([Oracle], 4),
            ([Pandora], 5),
        ]);
    }

    [Fact]
    public void WeaponsRefrainIgnoresAddsAndReturningPrimals()
    {
        Replay(Uwu,
        [
            ([Garuda], 1),
            ([Chirada, Suparna], 1),
            ([Garuda], 1),
            ([Ifrit], 2),
            ([InfernalNail], 2),
            ([Ifrit], 2),
            ([Titan], 3),
            ([Lahabrea], 4),
            ([UltimaWeapon], 5),
            // The primals Ultima calls back never return the pull to an earlier phase.
            ([UltimaWeapon, Garuda, Ifrit, Titan], 5),
        ]);
    }

    [Fact]
    public void EpicOfAlexanderGroupsSharedBossesAndIgnoresReturningAdds()
    {
        Replay(Tea,
        [
            ([LivingLiquid], 1),
            ([LivingLiquid, LiquidHand], 1),
            ([JagdDoll], 1),
            ([BruteJustice, CruiseChaser], 2),
            ([CruiseChaser], 2),
            ([BruteJustice], 2),
            ([AlexanderPrime], 3),
            ([BruteJustice, CruiseChaser], 3),
            ([AlexanderPrime], 3),
            ([PerfectAlexander], 4),
        ]);
    }

    [Fact]
    public void UnendingCoilRecognizesReturningBosses()
    {
        Replay(Ucob,
        [
            ([Twintania], 1),
            ([Nael], 2),
            ([BahamutPrime], 3),
            ([BahamutPrime], 3),
            ([Twintania, Nael], 4),
            ([Twintania], 4),
            ([BahamutPrime], 5),
        ]);
    }

    [Fact]
    public void DragonsongDoesNotSkipThordanDuringEyeEnrage()
    {
        Replay(Dsr,
        [
            ([Adelphel, Grinnaux], 1),
            ([Charibert], 1),
            ([KingThordan], 2),
            ([Nidhogg], 3),
            ([LeftEye, RightEye], 4),
            ([Nidhogg], 4),
            ([Charibert], 4),
            ([KingThordan], 5),
            ([Nidhogg, Hraesvelgr], 6),
            ([Hraesvelgr], 6),
            ([DragonKing], 7),
        ]);
    }

    [Fact]
    public void OmegaRebootAdvancesOnlyAfterTheHealthBarRefills()
    {
        ReplayWithHp(Top,
        [
            (Omega, 1, 1),
            (Omega, .03, 1),
            (OmegaM, 1, 2),
            (OmegaF, 1, 2),
            (OmegaM, .1, 2),
            // Omega-F still near full beside a low Omega-M is not a refill: P3 starts with Omega.
            (OmegaF, .9, 2),
            (FinalOmega, 1, 3),
            (FinalOmega, .6, 3),
            (FinalOmega, .02, 3),
            (FinalOmega, 1, 4),
            (FinalOmega, .3, 4),
            (DynamisOmegaM, 1, 5),
            (AlphaOmega, 1, 6),
        ]);
    }

    [Fact]
    public void DancingMadTracksKefkaRefillsAndReturns()
    {
        ReplayWithHp(DancingMad,
        [
            (Kefka, 1, 1),
            (Kefka, .04, 1),
            (Kefka, 1, 2),
            (Kefka, .2, 2),
            (Chaos, 1, 3),
            (Exdeath, 1, 3),
            (Chaos, .1, 3),
            (Kefka, 1, 4),
            (Chaos, 1, 4),
            (NeoExdeath, 1, 4),
            (Kefka, .05, 4),
            (Kefka, 1, 5),
            (Kefka, .5, 5),
        ]);
    }

    [Fact]
    public void UnknownFightKeepsItsCurrentPhase()
    {
        Assert.False(FflogsPhases.Covers(Uncovered));
        Assert.Equal(3, FflogsPhases.Next(Uncovered, 3, _ => true));
    }

    [Fact]
    public void SmallHealsDoNotStartANewKefkaPhase()
    {
        var lowest = 1d;
        var steady = 1;
        foreach (var hp in new[] { 1, .7, .75, .4, .45, .8 })
            steady = FflogsPhases.Next(DancingMad, steady, Kefka, hp, ref lowest);
        Assert.Equal(1, steady);
    }

    [Fact]
    public void WeaponsRefrainRestoresTitanWipesAndSkippedLahabrea()
    {
        var uwuNames = new Dictionary<uint, string>
        {
            [Garuda] = "迦楼罗", [Ifrit] = "伊弗利特", [Titan] = "泰坦", [Lahabrea] = "拉哈布雷亚", [UltimaWeapon] = "究极神兵",
        };
        var reported = new ProgressionPull(Uwu, "究极神兵绝境战", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(6), false,
            ["迦楼罗", "妙翅", "迦楼罗", "伊弗利特", "泰坦"], .7, null, 300);
        string? Name(uint id) => uwuNames.GetValueOrDefault(id);

        Assert.Equal(5, reported.Phase);
        Assert.Equal(3, FflogsPhases.Restore(reported, Name).Phase);
        var wipe = reported with { Bosses = ["迦楼罗", "妙翅", "迦楼罗"] };
        Assert.Equal(1, FflogsPhases.Restore(wipe, Name).Phase);
        var skipped = reported with { Bosses = ["迦楼罗", "伊弗利特", "泰坦", "究极神兵"] };
        Assert.Equal(5, FflogsPhases.Restore(skipped, Name).Phase);
    }

    [Fact]
    public void EpicOfAlexanderRestoresAlexanderPrimeAfterMultipleBossSwaps()
    {
        var teaNames = new Dictionary<uint, string>
        {
            [LivingLiquid] = "有生命活水", [LiquidHand] = "活水之手", [BruteJustice] = "残暴正义号", [CruiseChaser] = "巡航驱逐者",
            [AlexanderPrime] = "至尊亚历山大", [PerfectAlexander] = "完美亚历山大",
        };
        var teaReported = new ProgressionPull(Tea, "亚历山大绝境战", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(12), false,
            ["有生命活水", "活水之手", "残暴正义号", "巡航驱逐者", "残暴正义号", "至尊亚历山大", "巡航驱逐者", "至尊亚历山大"], .85, null, 700);

        Assert.Equal(8, teaReported.Phase);
        Assert.Equal(3, FflogsPhases.Restore(teaReported, id => teaNames.GetValueOrDefault(id)).Phase);
    }

    [Fact]
    public void DragonsongRestoresNidhoggAccordingToThePreviousPhase()
    {
        var dsrNames = new Dictionary<uint, string>
        {
            [Adelphel] = "圣骑士阿代尔斐尔", [KingThordan] = "骑神托尔丹", [Nidhogg] = "尼德霍格",
            [LeftEye] = "邪龙之左眼", [RightEye] = "邪龙之右眼", [Hraesvelgr] = "赫拉斯瓦尔格",
        };
        var dsrP4Enrage = new ProgressionPull(Dsr, "幻想龙诗绝境战", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(8), false,
            ["圣骑士阿代尔斐尔", "骑神托尔丹", "尼德霍格", "邪龙之右眼", "尼德霍格"], .1, null, 420);
        var dsrP6NidhoggOnly = dsrP4Enrage with { Bosses = ["圣骑士阿代尔斐尔", "骑神托尔丹", "尼德霍格", "邪龙之右眼", "骑神托尔丹", "尼德霍格"] };
        string? Name(uint id) => dsrNames.GetValueOrDefault(id);

        Assert.Equal(4, FflogsPhases.Restore(dsrP4Enrage, Name).Phase);
        Assert.Equal(6, FflogsPhases.Restore(dsrP6NidhoggOnly, Name).Phase);
    }

    [Fact]
    public void KefkaNamesAloneCannotRecoverTheLastRefill()
    {
        var kefkaNames = new Dictionary<uint, string> { [Kefka] = "凯夫卡", [Chaos] = "卡奥斯", [Exdeath] = "艾克斯迪司" };
        var dancingMad = new ProgressionPull(DancingMad, "妖星乱舞绝境战", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(15), false,
            ["凯夫卡", "卡奥斯", "艾克斯迪司", "卡奥斯", "凯夫卡"], .5, null, 800);

        Assert.Equal(4, FflogsPhases.Restore(dancingMad, id => kefkaNames.GetValueOrDefault(id)).Phase);
    }

    [Fact]
    public void FuturesRewrittenRestoresKnownNamesAndPreservesUnmatchedCounts()
    {
        var names = new Dictionary<uint, string>
        {
            [Fatebreaker] = "绝命战士", [Usurper] = "希瓦·米特隆", [Oracle] = "暗之巫女", [Pandora] = "潘多拉·米特隆", [IceVeil] = "永久冰晶",
        };
        string? Name(uint id) => names.GetValueOrDefault(id);
        var saved = new ProgressionPull(Fru, "光暗未来绝境战", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(17), false,
            ["绝命战士", "希瓦·米特隆", "永久冰晶", "暗之巫女", "希瓦·米特隆", "暗之巫女", "潘多拉·米特隆"], .2, null, 600);

        Assert.Equal(7, saved.Phase);
        Assert.Equal(5, FflogsPhases.Restore(saved, Name).Phase);
        var wipe = saved with { Bosses = ["绝命战士", "希瓦·米特隆", "永久冰晶"] };
        Assert.Equal(2, FflogsPhases.Restore(wipe, Name).Phase);
        var unmatched = saved with { Bosses = ["Fatebreaker", "Usurper of Frost", "Ice Veil", "Oracle of Darkness"] };
        Assert.Equal(4, FflogsPhases.Restore(unmatched, Name).Phase);
        Assert.Equal(7, FflogsPhases.Restore(saved with { TerritoryId = Uncovered }, Name).Phase);
    }

    private static void Replay(uint territory, (uint[] Seen, int Phase)[] pull)
    {
        var phase = 1;
        foreach (var (seen, expected) in pull)
        {
            foreach (var id in seen) phase = FflogsPhases.Next(territory, phase, candidate => candidate == id);
            Assert.Equal(expected, phase);
        }
    }

    private static void ReplayWithHp(uint territory, (uint Seen, double Hp, int Phase)[] pull)
    {
        var phase = 1;
        var lowestHp = 1d;
        foreach (var (seen, hp, expected) in pull)
        {
            phase = FflogsPhases.Next(territory, phase, seen, hp, ref lowestHp);
            Assert.Equal(expected, phase);
        }
    }
}
