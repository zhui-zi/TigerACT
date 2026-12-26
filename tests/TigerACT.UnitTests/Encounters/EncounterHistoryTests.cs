using TigerACT.Core.Models;
using TigerACT.Encounters;
using static TigerACT.Tests.Fixtures.HistoryFixture;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class EncounterHistoryTests
{
    private readonly Encounter[] history =
    [
        Fight(50), Fight(40), Fight(30), Duty(20), Fight(10),
        Fight(5, 135, "Lower La Noscea"), Fight(-60, 135, "Lower La Noscea"),
    ];

    [Fact]
    public void OutOfOrderImportsDoNotBridgeDaysOrMixWithDuties()
    {
        var earlier = Fight(-2880) with { IsImported = true };
        var duty = Fight(1, 1238) with { IsImported = true, IsImportedDuty = true };
        var entries = new[] { earlier, Fight(0), duty };
        Assert.Equal(2, EncounterHistoryRules.BuildRows(entries, HistoryFilter.OpenWorld).Count);
        Assert.Same(duty, Assert.Single(EncounterHistoryRules.BuildRows(entries, HistoryFilter.Duty)).Entry);
    }

    [Fact]
    public void SeparateLimitsKeepTheNewestEntriesInOrder()
    {
        var mixed = Enumerable.Range(0, 10).Reverse().Select(i => i % 3 == 0 ? Duty(i) : Fight(i)).ToArray();
        Assert.Equal(mixed.Take(4), EncounterHistoryRules.Retain(mixed, 2));
    }

    [Fact]
    public void OpenWorldFightsCannotDisplaceTheOnlyDuty()
    {
        var flooded = Enumerable.Range(0, 30).Select(i => Fight(100 - i)).Append(Duty(0)).ToArray();
        var kept = EncounterHistoryRules.Retain(flooded, 2);

        Assert.Equal(3, kept.Count);
        Assert.Same(flooded[^1], kept[^1]);
        Assert.Equal(flooded, EncounterHistoryRules.Retain(flooded, 200));
    }

    [Fact]
    public void RunSpansItsFightsAndListsThemOldestFirst()
    {
        var run = EncounterHistoryRules.BuildRows(history, HistoryFilter.All)[0];
        Assert.True(run.IsOpenWorldRun);
        Assert.Equal(history.Take(3).Reverse().Select(e => e.Id), run.Entry.SegmentRecords.Select(e => e.Id));
        Assert.Equal(history[2].StartTime, run.Entry.StartTime);
        Assert.Equal(history[0].EndTime, run.Entry.EndTime);
        Assert.Equal(134u, run.Entry.TerritoryId);
        Assert.Equal(history[2].ZoneName, run.Entry.ZoneName);
        Assert.Equal(run.Entry.ZoneName, run.Entry.EnemyName);
        Assert.DoesNotContain(history, entry => entry.Id == run.Entry.Id);
    }

    [Fact]
    public void DutyMapChangeAndLongPauseEachSplitRuns()
    {
        var rows = EncounterHistoryRules.BuildRows(history, HistoryFilter.All);
        Assert.Equal(5, rows.Count);
        Assert.False(rows[1].OpenWorld);
        Assert.Same(history[3], rows[1].Entry);
        for (var i = 2; i < rows.Count; i++)
        {
            Assert.True(rows[i].OpenWorld);
            Assert.False(rows[i].IsOpenWorldRun);
            Assert.Same(history[i + 2], rows[i].Entry);
        }
    }

    [Fact]
    public void GrowingRunKeepsItsFolderId()
    {
        var run = EncounterHistoryRules.BuildRows(history, HistoryFilter.All)[0];
        var grown = EncounterHistoryRules.BuildRows([Fight(55), .. history], HistoryFilter.All)[0];

        Assert.Equal(run.Entry.Id, grown.Entry.Id);
        Assert.Equal(4, grown.Entry.SegmentRecords.Count);
    }

    [Fact]
    public void FilteringOutDutiesPreservesRunBoundaries()
    {
        var all = EncounterHistoryRules.BuildRows(history, HistoryFilter.All);
        var duties = EncounterHistoryRules.BuildRows(history, HistoryFilter.Duty);
        var field = EncounterHistoryRules.BuildRows(history, HistoryFilter.OpenWorld);

        Assert.Same(history[3], Assert.Single(duties).Entry);
        Assert.Equal(4, field.Count);
        Assert.Equal(all[0].Entry.Id, field[0].Entry.Id);
        Assert.Equal(3, field[0].Entry.SegmentRecords.Count);
        Assert.Same(history[4], field[1].Entry);
    }

    [Fact]
    public void EmptyHistoryHasNoRows()
        => Assert.Empty(EncounterHistoryRules.BuildRows([], HistoryFilter.All));
}
