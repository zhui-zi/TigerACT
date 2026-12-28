using TigerACT.Host;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "plugins")]
public sealed class TriggernometryActorControlTests
{
    private const string Init = "[21:38:41.638] 273 111:4001895C:019D:1:2:0:0:";
    private const string Second = "[21:38:41.639] 273 111:40018959:019D:40:80:0:0:";
    private const uint FirstActor = 0x4001895C;
    private const uint SecondActor = 0x40018959;

    private uint zone = 1363;
    private long clock;
    private bool replayComplete = true;
    private readonly HashSet<uint> ready = [];
    private readonly List<string> delivered = [];
    private readonly List<string> warnings = [];
    private readonly TriggernometryActorControlGate gate;

    public TriggernometryActorControlTests()
    {
        gate = new TriggernometryActorControlGate(() => zone, ready.Contains,
            (_, line, _) => delivered.Add(line), warnings.Add, () => clock);
    }

    [Fact]
    public void OrdinaryImportedAndOtherZoneLinesDoNotWait()
    {
        gate.Accept(false, "ordinary", "U7b");
        gate.Accept(true, Init, "U7b");
        zone = 128;
        gate.Accept(false, Init, "Limsa");

        Assert.Equal(new[] { "ordinary", Init, Init }, delivered);
        Assert.False(gate.HasPending);
    }

    [Fact]
    public void ReadyActorIsDeliveredImmediately()
    {
        ready.Add(FirstActor);
        gate.Accept(false, Init, "U7b");

        Assert.Equal(Init, Assert.Single(delivered));
        Assert.False(gate.HasPending);
    }

    [Fact]
    public void LateActorReleasesDependentEventsOnceInOrder()
    {
        gate.Accept(false, Init, "U7b");
        gate.Accept(false, "ice", "U7b");
        gate.Accept(false, "fire", "U7b");
        gate.Accept(false, "spread", "U7b");
        Assert.Empty(delivered);

        clock = 50;
        ready.Add(FirstActor);
        gate.Pump();
        gate.Pump();

        Assert.Equal(new[] { Init, "ice", "fire", "spread" }, delivered);
        Assert.False(gate.HasPending);
    }

    [Fact]
    public void DuplicateInputsArePreservedWithoutExtraRetries()
    {
        gate.Accept(false, Init, "U7b");
        gate.Accept(false, Init, "U7b");
        ready.Add(FirstActor);
        gate.Pump();
        gate.Pump();

        Assert.Equal(new[] { Init, Init }, delivered);
    }

    [Fact]
    public void MissingActorsShareOneDeadlineAndExpiredLinesNeverReplay()
    {
        gate.Accept(false, Init, "U7b");
        gate.Accept(false, Second, "U7b");
        gate.Accept(false, "after", "U7b");
        clock = 400;
        ready.Add(FirstActor);
        gate.Pump();
        Assert.Equal(Init, Assert.Single(delivered));

        clock = 500;
        gate.Pump();
        Assert.Equal(new[] { Init, Second, "after" }, delivered);
        Assert.Single(warnings);
        Assert.False(gate.HasPending);

        ready.Add(SecondActor);
        gate.Pump();
        Assert.Equal(new[] { Init, Second, "after" }, delivered);
    }

    [Fact]
    public void TerritoryChangeDiscardsOldBacklogEvenWhenActorIdIsReused()
    {
        gate.Accept(false, Init, "U7b");
        gate.Accept(false, "stale", "U7b");
        zone = 128;
        ready.Add(FirstActor);
        gate.Pump();
        Assert.Empty(delivered);
        Assert.False(gate.HasPending);

        zone = 1363;
        gate.Accept(false, Init, "U7b");
        Assert.Equal(Init, Assert.Single(delivered));
    }

    [Fact]
    public void ResetDiscardsWaitingLines()
    {
        gate.Accept(false, Init, "U7b");
        gate.Reset();
        ready.Add(FirstActor);
        gate.Pump();

        Assert.Empty(delivered);
        Assert.False(gate.HasPending);
    }

    [Fact]
    public void LineLimitForwardsEveryQueuedEventOnce()
    {
        gate.Accept(false, Init, "U7b");
        var lines = Enumerable.Range(0, TriggernometryActorControlGate.MaximumLines)
            .Select(index => index.ToString()).ToArray();
        foreach (var line in lines) gate.Accept(false, line, "U7b");

        Assert.Equal(lines.Prepend(Init), delivered);
        Assert.Single(warnings);
        Assert.False(gate.HasPending);
    }

    [Fact]
    public void CharacterLimitForwardsBothOriginalLines()
    {
        var oversized = new string('x', TriggernometryActorControlGate.MaximumCharacters);
        gate.Accept(false, Init, "U7b");
        gate.Accept(false, oversized, "U7b");

        Assert.Equal(new[] { Init, oversized }, delivered);
        Assert.Single(warnings);
        Assert.False(gate.HasPending);
    }

    [Fact]
    public void ReplayHoldsNewEventsUntilInitializationFinishes()
    {
        var replay = CreateReplayGate();
        replay.Accept(false, Init, "U7b");
        ready.Add(FirstActor);
        replay.Pump();
        replay.Accept(false, "ice", "U7b");
        replay.Accept(false, "fire", "U7b");
        Assert.Equal(Init, Assert.Single(delivered));
        Assert.True(replay.HasPending);

        replayComplete = true;
        replay.Pump();
        Assert.Equal(new[] { Init, "ice", "fire" }, delivered);
        Assert.False(replay.HasPending);
    }

    [Fact]
    public void ReplayCompletionUsesTheOriginalDeadline()
    {
        var replay = CreateReplayGate();
        replay.Accept(false, Init, "U7b");
        ready.Add(FirstActor);
        replay.Pump();
        Assert.False(replayComplete);
        Assert.True(replay.HasPending);

        clock = 500;
        replay.Pump();
        Assert.False(replay.HasPending);
        Assert.True(replayComplete);
    }

    private TriggernometryActorControlGate CreateReplayGate()
        => new(() => zone, ready.Contains, (_, line, _) => delivered.Add(line), warnings.Add, () => clock,
            beforeReplay: line => { if (line == Init) replayComplete = false; },
            replayReady: () => replayComplete, cancelReplay: () => replayComplete = true);
}
