namespace TigerACT.Fflogs;

internal sealed record CurrentFflogsEncounter(
    uint TerritoryId,
    int Phase,
    int EncounterId,
    string EncounterName,
    int Difficulty);

internal sealed record FflogsRankingScope(
    string DisplayRegion,
    string CacheRegion,
    string? ServerRegion,
    int? Partition);

internal static class CurrentFflogsEncounterTable
{
    internal const int ZoneId = 73;
    internal const string ZoneName = "AAC Heavyweight";
    internal const string RankingMetric = "dps";
    internal static readonly string MetricLabel = RankingMetric.ToUpperInvariant();

    private static readonly FflogsRankingScope China = new("CN", "CN", "CN", 9);
    private static readonly FflogsRankingScope Worldwide = new("Global", "GLOBAL-LATEST", null, null);

    private static readonly CurrentFflogsEncounter[] Tier =
    [
        new(1320, 1, 101, "Vamp Fatale", 100),
        new(1321, 1, 101, "Vamp Fatale", 101),
        new(1322, 1, 102, "Red Hot and Deep Blue", 100),
        new(1323, 1, 102, "Red Hot and Deep Blue", 101),
        new(1324, 1, 103, "The Tyrant", 100),
        new(1325, 1, 103, "The Tyrant", 101),
        new(1326, 1, 104, "Lindwurm", 100),
        new(1327, 1, 104, "Lindwurm", 101),
        new(1327, 2, 105, "Lindwurm II", 101),
    ];

    internal static bool IsSupportedEncounter(int encounterId)
        => Array.Exists(Tier, row => row.EncounterId == encounterId);

    internal static bool IsSupportedRanking(int encounterId, int difficulty)
        => Array.Exists(Tier, row => (row.EncounterId, row.Difficulty) == (encounterId, difficulty));

    internal static FflogsRankingScope GetRankingScope(bool chineseRegion)
        => chineseRegion ? China : Worldwide;

    internal static bool TryGetRankingScope(string region, int? partition, out FflogsRankingScope scope)
    {
        var candidate = partition is null ? Worldwide : China;
        if (candidate.Partition == partition && StringComparer.OrdinalIgnoreCase.Equals(region, candidate.CacheRegion))
        {
            scope = candidate;
            return true;
        }

        scope = null!;
        return false;
    }

    internal static bool TryResolve(uint territoryId, int phase, out CurrentFflogsEncounter encounter)
    {
        encounter = null!;
        foreach (var row in Tier)
        {
            if (row.TerritoryId == territoryId && row.Phase <= Math.Max(1, phase) &&
                (encounter is null || row.Phase > encounter.Phase))
                encounter = row;
        }
        return encounter is not null;
    }

    internal static int ObservePhase(uint territoryId, int currentPhase, uint actionId)
        => (territoryId, currentPhase, actionId) switch
        {
            (1327, < 2, >= 0xBBD8 and <= 0xBBDF or 0xBBE1 or 0xBCF3) => 2,
            _ => currentPhase,
        };
}
