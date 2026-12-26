using TigerACT.Encounters;
using static TigerACT.Tests.Fixtures.HistoryFixture;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class ProgressionAttemptTests
{
    [Fact]
    public void FirstDeathKeepsItsCastAndAClearOmitsWipeDetails()
    {
        var pull = new ProgressionAttempt(1238, "Duty", At);
        Assert.Null(pull.Finish(At, false));
        Assert.Equal(ProgressionAttempt.Step.Sample, pull.Advance(At, true));
        pull.ObserveEnemy(9707, .4);
        pull.ObserveBoss(At, 9707, "First", .4, "First Cast");
        Assert.Equal(ProgressionAttempt.Step.Wait, pull.Advance(At.AddMilliseconds(249), true));
        Assert.Equal(ProgressionAttempt.Step.Sample, pull.Advance(At.AddMilliseconds(250), true));
        pull.ObserveEnemy(12809, .8);
        pull.RecordDeath(At.AddSeconds(12));
        pull.ObserveBoss(At.AddSeconds(13), 12809, "Second", .8, "Later Cast");
        pull.RecordDeath(At.AddSeconds(14));

        var wipe = pull.Finish(At.AddSeconds(15), false)!;
        Assert.Equal(2, wipe.FflogsPhase);
        Assert.Equal(12d, wipe.FirstDeathSeconds);
        Assert.Equal("First Cast", wipe.WipeCast);
        var clear = pull.Finish(At.AddSeconds(15), true)!;
        Assert.Null(clear.WipeCast);
        Assert.Equal(0, clear.BossHpFraction);
        Assert.Equal(wipe.FirstDeathSeconds, clear.FirstDeathSeconds);
    }

    [Fact]
    public void CombatResumeRestartsTheDutyEventTimeout()
    {
        var pull = new ProgressionAttempt(1, "Duty", At);
        pull.Advance(At, true);
        pull.ObserveEnemy(7, .6);
        pull.ObserveBoss(At, 7, "Boss", .6, "Old Cast");
        pull.RecordDeath(At.AddSeconds(13));
        Assert.Null(pull.Finish(At.AddSeconds(14), false)!.WipeCast);
        Assert.Equal(ProgressionAttempt.Step.Wait, pull.Advance(At.AddSeconds(15), false));
        Assert.Equal(ProgressionAttempt.Step.Wait, pull.Advance(At.AddSeconds(45), false));
        Assert.Equal(ProgressionAttempt.Step.Sample, pull.Advance(At.AddSeconds(46), true));
        Assert.Equal(ProgressionAttempt.Step.Wait, pull.Advance(At.AddSeconds(47), false));
        Assert.Equal(ProgressionAttempt.Step.Discard, pull.Advance(At.AddSeconds(78), false));
    }

    [Fact]
    public void WipesGroupByCastOrHealthAndLatestPullWinsEqualProgress()
    {
        var first = new ProgressionPull(1, "Duty", At, At.AddMinutes(1), false, ["Boss"], .3, null, null);
        var second = first with { StartTime = At.AddMinutes(2), BossHpFraction = .32 };
        var third = first with { StartTime = At.AddMinutes(3), WipeCast = "End", FflogsPhase = 2 };
        var last = third with { StartTime = At.AddMinutes(4), DutyName = "Latest" };
        var duty = Assert.Single(DutyProgress.Summarize([last, second, third, first]));
        Assert.Same(last, duty.Best);
        Assert.Equal("Latest", duty.Name);
        Assert.Equal(new WipePoint(2, "End", null, 0, 2), duty.WipePoints[0]);
        Assert.Equal(new WipePoint(1, null, "Boss", 30, 2), duty.WipePoints[1]);
        Assert.Equal(0, duty.AverageProgress([]));
    }

    [Fact]
    public void RunAtTheGapBoundaryAcceptsLegacyMapNames()
    {
        var initial = Fight(0) with { TerritoryId = null, ZoneName = "middle la noscea" };
        var later = Fight(31) with { StartTime = initial.EndTime!.Value + EncounterHistoryRules.OpenWorldRunGap };
        var run = Assert.Single(EncounterHistoryRules.BuildRows([later, initial], HistoryFilter.OpenWorld));
        Assert.Equal(134u, run.Entry.TerritoryId);
        Assert.Equal(initial.EffectiveDuration + later.EffectiveDuration, run.Entry.CombatDuration);

        var split = later with { StartTime = later.StartTime.AddTicks(1) };
        Assert.Equal(2, EncounterHistoryRules.BuildRows([split, initial], HistoryFilter.OpenWorld).Count);
    }
}
