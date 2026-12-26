using TigerACT.Core.Models;

namespace TigerACT.Tests.Fixtures;

internal static class HistoryFixture
{
    internal static readonly DateTimeOffset At = new(2026, 11, 24, 20, 0, 0, TimeSpan.Zero);

    internal static Encounter Fight(int minute, uint territory = 134, string zone = "Middle La Noscea")
    {
        var start = At.AddMinutes(minute);
        return new Encounter(Guid.NewGuid(), start, start.AddSeconds(30), zone, "Striking Dummy", [], [], [])
        {
            TerritoryId = territory,
        };
    }

    internal static Encounter Duty(int minute)
    {
        const string name = "The Omega Protocol";
        var pull = Fight(minute, territory: 1122, zone: name);
        return new Encounter(Guid.NewGuid(), pull.StartTime, pull.EndTime, name, name, [], [], [])
        {
            TerritoryId = 1122,
            SegmentRecords = [pull],
        };
    }
}
