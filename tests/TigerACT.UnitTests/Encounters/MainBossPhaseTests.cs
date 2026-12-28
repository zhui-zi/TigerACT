using TigerACT.Encounters;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class MainBossPhaseTests
{
    private const uint A = 1, B = 2;
    private readonly MainBossPhases phases = new();
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;

    public MainBossPhaseTests() => phases.Reset(now);

    [Fact]
    public void BossesSharingTheArenaStayInOnePhaseWhenTargetabilityChanges()
    {
        Feed(40, A, A, B);
        Feed(20, B, B);
        Feed(40, A, A, B);
        Assert.True(Feed(20, B, B));
        Assert.Equal("enemy 2", Assert.Single(phases.Bosses));
    }

    [Fact]
    public void ReturningAfterAddsStartsAThirdPhase()
    {
        Feed(60, A, A);
        Feed(40, B, B);
        Feed(40, A, A);
        Assert.Equal(["enemy 1", "enemy 2", "enemy 1"], phases.Bosses);
    }

    [Fact]
    public void ShortOverlapKeepsSuccessiveBossesSeparate()
    {
        Feed(60, A, A);
        Feed(3, A, A, B);
        Feed(40, B, B);
        Assert.Equal(["enemy 1", "enemy 2"], phases.Bosses);
    }

    [Fact]
    public void MissingSamplesDoNotCountAsSharedTime()
    {
        Feed(1, A, A, B);
        now = now.AddSeconds(120);
        Feed(1, A, A, B);
        Feed(40, B, B);
        Assert.Equal(2, phases.Bosses.Count);
    }

    [Fact]
    public void BriefTargetChangeDoesNotAdvanceThePhase()
    {
        Feed(60, A, A);
        Feed(1, B, B);
        Assert.True(Feed(10, A, A));
        Assert.Single(phases.Bosses);
    }

    [Fact]
    public void ResetClearsSharedBossesAndRestartsTheMinimumDuration()
    {
        Feed(40, A, A, B);
        now = now.AddHours(1);
        phases.Reset(now);
        Feed(10, A, A);
        Assert.False(Feed(10, B, B));
        Assert.Single(phases.Bosses);
        Assert.True(Feed(15, B, B));
        Assert.Equal(2, phases.Bosses.Count);
    }

    private bool Feed(int seconds, uint main, params uint[] present)
    {
        var targetable = present.ToHashSet();
        var counted = false;
        for (var elapsed = 0d; elapsed < seconds; elapsed += .25)
        {
            now = now.AddSeconds(.25);
            counted = phases.See(now, main, $"enemy {main}", targetable);
        }
        return counted;
    }
}
