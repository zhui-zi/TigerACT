using TigerACT.Host;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "plugins")]
public sealed class TriggernometryEntityFreshnessTests
{
    private const int MaxWait = TriggernometryEntityFreshnessBarrier.MaximumWaitMilliseconds;
    private long clock;
    private long applied;
    private readonly List<string> delivered = [];
    private readonly List<string> warnings = [];
    private readonly TriggernometryEntityFreshnessBarrier barrier;

    public TriggernometryEntityFreshnessTests()
    {
        barrier = new TriggernometryEntityFreshnessBarrier(epoch => applied >= epoch,
            (_, line, _) => delivered.Add(line), warnings.Add, () => clock);
    }

    [Fact]
    public void UnorderedCurrentAndImportedLinesDoNotWait()
    {
        barrier.Accept(false, "unordered", "zone", 0);
        applied = 5;
        barrier.Accept(false, "current", "zone", 5);
        barrier.Accept(true, "import", "zone", 99);

        Assert.Equal(new[] { "unordered", "current", "import" }, delivered);
        Assert.False(barrier.HasPending);
    }

    [Fact]
    public void CaptureReleasesHeldLinesOnceInArrivalOrder()
    {
        applied = 5;
        barrier.Accept(false, "tether", "zone", 6);
        barrier.Accept(false, "derived", "zone", 0);
        barrier.Accept(false, "cast", "zone", 6);
        Assert.Empty(delivered);
        Assert.True(barrier.HasPending);

        clock = 30;
        applied = 6;
        barrier.Pump();
        Assert.Equal(new[] { "tether", "derived", "cast" }, delivered);
        Assert.False(barrier.HasPending);
        Assert.Empty(warnings);
    }

    [Fact]
    public void NewerCaptureSatisfiesSkippedEpochs()
    {
        barrier.Accept(false, "a", "zone", 3);
        barrier.Accept(false, "b", "zone", 4);
        applied = 9;
        barrier.Pump();

        Assert.Equal(new[] { "a", "b" }, delivered);
    }

    [Fact]
    public void EachHeldLineHasItsOwnDeadline()
    {
        barrier.Accept(false, "first", "zone", 1);
        clock = 100;
        barrier.Accept(false, "second", "zone", 1);
        clock = MaxWait - 1;
        barrier.Pump();
        Assert.Empty(delivered);

        clock++;
        barrier.Pump();
        Assert.Equal("first", Assert.Single(delivered));
        Assert.True(barrier.HasPending);

        clock += 100;
        barrier.Pump();
        Assert.Equal(new[] { "first", "second" }, delivered);
        Assert.False(barrier.HasPending);
        Assert.Single(warnings);
    }

    [Fact]
    public void ExpiryDiagnosticsAreRateLimitedAndResumeAfterTheInterval()
    {
        foreach (var line in new[] { "first", "second", "third" })
        {
            barrier.Accept(false, line, "zone", 1);
            clock += MaxWait;
            barrier.Pump();
        }

        Assert.Equal(new[] { "first", "second", "third" }, delivered);
        Assert.Single(warnings);

        clock += TriggernometryEntityFreshnessBarrier.DiagnosticIntervalMilliseconds;
        barrier.Accept(false, "fourth", "zone", 1);
        clock += MaxWait;
        barrier.Pump();
        Assert.Equal(new[] { "first", "second", "third", "fourth" }, delivered);
        Assert.Collection(warnings, Assert.NotEmpty, Assert.NotEmpty);
    }

    [Fact]
    public void FlushForwardsHeldLinesWithoutExpiryWarnings()
    {
        barrier.Accept(false, "before-zone", "zone", 1);
        barrier.Flush();

        Assert.Equal("before-zone", Assert.Single(delivered));
        Assert.False(barrier.HasPending);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ResetDiscardsHeldLinesEvenAfterCaptureArrives()
    {
        barrier.Accept(false, "revoked", "zone", 1);
        barrier.Reset();
        applied = 1;
        barrier.Pump();

        Assert.Empty(delivered);
        Assert.False(barrier.HasPending);
    }

    [Fact]
    public void ReentrantEventsStayInsideTheCurrentDelivery()
    {
        TriggernometryEntityFreshnessBarrier? nested = null;
        nested = new TriggernometryEntityFreshnessBarrier(epoch => applied >= epoch, (_, line, _) =>
        {
            delivered.Add(line);
            if (line == "outer") nested!.Accept(false, "inner", "zone", 99);
        }, warnings.Add, () => clock);

        nested.Accept(false, "outer", "zone", 1);
        nested.Accept(false, "next", "zone", 1);
        applied = 1;
        nested.Pump();

        Assert.Equal(new[] { "outer", "inner", "next" }, delivered);
    }

    [Fact]
    public void LineOverflowPreservesAllEventsInOrder()
    {
        barrier.Accept(false, "head", "zone", 1);
        var lines = Enumerable.Range(0, TriggernometryEntityFreshnessBarrier.MaximumLines)
            .Select(index => index.ToString()).ToArray();
        foreach (var line in lines) barrier.Accept(false, line, "zone", 1);

        Assert.Equal(lines.Prepend("head"), delivered);
        Assert.Single(warnings);
        Assert.False(barrier.HasPending);
    }

    [Fact]
    public void CharacterLimitForwardsBothOriginalLines()
    {
        var oversized = new string('x', TriggernometryEntityFreshnessBarrier.MaximumCharacters);
        barrier.Accept(false, "head", "zone", 1);
        barrier.Accept(false, oversized, "zone", 1);

        Assert.Equal(new[] { "head", oversized }, delivered);
        Assert.Single(warnings);
        Assert.False(barrier.HasPending);
    }
}
