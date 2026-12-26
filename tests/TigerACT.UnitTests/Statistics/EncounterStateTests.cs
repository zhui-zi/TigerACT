using TigerACT.Core.Models;
using TigerACT.Core.State;
using static TigerACT.Tests.Fixtures.HistoryFixture;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "runtime")]
public sealed class EncounterStateTests
{
    private readonly EncounterStateStore store = new();
    private static readonly Combatant Ally = new("1", "Ally", "WHM", true, 0, 500, 0);
    private static readonly Combatant Stranger = new("2", "Other", "WAR", false, 200, 0, 0);

    [Fact]
    public void NearbyActivityStartsOnlyTheParserView()
    {
        var outside = Fight(0) with { EndTime = null, ParsedPlayers = [Stranger] };
        store.UpdateCurrent(outside);
        Assert.Null(store.GetDisplayEncounter());
        Assert.Same(outside, store.GetDisplayEncounter(parserView: true));
        Assert.Same(outside, store.GetSnapshot().Current);

        var joined = outside with { Combatants = [Ally] };
        store.UpdateCurrent(joined);
        var end = outside with { EndTime = At.AddSeconds(30) };
        store.UpdateCurrent(end);
        Assert.Same(end, store.GetDisplayEncounter(parserView: true));
        Assert.Equal(joined with { EndTime = end.EndTime }, store.GetDisplayEncounter());
    }

    [Fact]
    public void ResetClearsBothViewsWithoutChangingThePublishedHistory()
    {
        var saved = Duty(1);
        Encounter[] history = [saved];
        var live = Fight(3) with { EndTime = null, Combatants = [Ally] };
        store.Replace(live, history);
        history[0] = Fight(5);
        var snapshot = store.GetSnapshot();
        Assert.Same(saved, Assert.Single(snapshot.Recent));
        store.UpdateCurrent(live with { Combatants = [], EndTime = At });
        Assert.Equal(live.StartTime, store.GetDisplayEncounter()?.EndTime);
        store.ResetCurrent();
        Assert.Null(store.GetDisplayEncounter());
        Assert.Null(store.GetDisplayEncounter(parserView: true));
        Assert.Same(saved, Assert.Single(store.GetSnapshot().Recent));
        Assert.Same(live, snapshot.Current);
    }
}
