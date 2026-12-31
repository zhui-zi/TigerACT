namespace TigerACT.ActRuntime;

public sealed record ActEncounterSnapshot(
    Guid Id,
    DateTimeOffset StartTime,
    DateTimeOffset? EndTime,
    string ZoneName,
    string EnemyName,
    IReadOnlyList<ActCombatantSnapshot> Combatants)
{
    public EncounterTimeAnchor? TimeAnchor { get; init; }

    public TimeSpan? CombatDuration { get; init; }

    public bool IsTransitioning { get; init; }

    // The mode belongs to the ACT segment at creation time. Carrying it with worker-thread
    // callbacks prevents a late completion from being reclassified after a zone boundary.
    public EncounterMode EncounterMode { get; init; } = EncounterMode.OpenWorld;

    public uint TerritoryId { get; init; }

    // Combatants contain ACT totals, while this transient roster metadata lets the duty
    // accumulator distinguish a replacement from an additional historical participant.
    public IReadOnlyList<string> CurrentPartyMemberIds { get; init; } = [];

    public int PartyCapacity { get; init; }

    // Keep the original party snapshot intact for history/FFLogs consumers while
    // the optional meter projection can include other parsed player characters.
    public IReadOnlyList<ActCombatantSnapshot>? ParsedPlayers { get; init; }

    public ParserScopeContext? ParserContext { get; init; }

    public IReadOnlyList<ActActionSummarySnapshot> ActionSummaries { get; init; } = [];

    public IReadOnlyList<ActDeathEventSnapshot> DeathEvents { get; init; } = [];
}

public sealed record ParserScopeContext(ParserScope AutoScope, int LocalPartyGroup,
    IReadOnlyList<string> PartyMemberIds);

public enum ActActionSummaryKind
{
    OutgoingDamage = 0,
    OutgoingHealing = 1,
    IncomingDamage = 2,
    IncomingHealing = 3,
}

public sealed record ActActionSummarySnapshot(
    string CombatantId,
    string ActionName,
    long TotalDamage,
    long TotalHealing,
    int Uses,
    int Crits,
    int DirectHits,
    int CriticalDirectHits = 0,
    long MinAmount = 0,
    long MaxAmount = 0,
    long TotalOverheal = 0,
    ActActionSummaryKind Kind = ActActionSummaryKind.OutgoingDamage,
    string CounterpartyName = "");

public enum ActDeathRecapEventKind
{
    Damage = 0,
    Healing = 1,
}

public sealed record ActDeathRecapEventSnapshot(
    DateTimeOffset Timestamp,
    ActDeathRecapEventKind Kind,
    string SourceName,
    string ActionName,
    long Amount,
    long Overheal = 0,
    bool IsCritical = false,
    bool IsDirect = false,
    long? TargetHpAfter = null,
    long? TargetMaxHp = null,
    string? SourceId = null,
    IReadOnlyList<string>? ActiveMitigations = null);

public sealed record ActDeathEventSnapshot(
    DateTimeOffset Timestamp,
    string CombatantId,
    string CombatantName,
    string? LastDamageSource,
    string? LastDamageAction = null,
    long LastDamageAmount = 0,
    IReadOnlyList<ActDeathRecapEventSnapshot>? RecapEvents = null);

public sealed record RaidBuffTransfer(uint StatusId, string Actor, bool Given, double Damage);

internal readonly record struct RaidTransfers(IReadOnlyList<RaidBuffTransfer> Items)
{
    public double GivenDamage => Items.Sum(x => x.Given ? x.Damage : 0);
    public double ReceivedSingleTargetDamage => Items.Sum(x => !x.Given && x.StatusId is 0x839 or 0x721 or 0xF2F or 0xF31 ? x.Damage : 0);
    public double ReceivedRaidWideDamage => Items.Sum(x => !x.Given ? x.Damage : 0) - ReceivedSingleTargetDamage;

    public ActCombatantSnapshot Apply(ActCombatantSnapshot row, double duration, double active, double healingDuration)
    {
        var single = ReceivedSingleTargetDamage;
        var received = single + ReceivedRaidWideDamage;
        return row with
        {
            Adps = Math.Max(0, row.TotalDamage - single) / duration,
            Ndps = Math.Max(0, row.TotalDamage - received) / duration,
            RaidBuffGivenDamage = GivenDamage,
            RaidBuffReceivedDamage = received,
            RaidBuffBreakdown = Items,
            ActiveTimeSeconds = active,
            ActiveUptimePercent = Math.Clamp(active * 100 / duration, 0, 100),
            EHps = Math.Max(0, row.TotalHealing - row.TotalOverheal) / Math.Max(1, healingDuration),
        };
    }
}

public sealed record ActCombatantSnapshot(
    string Id,
    string Name,
    string Job,
    bool IsLocalPlayer,
    long TotalDamage,
    long TotalHealing,
    int Deaths,
    double Dps = 0,
    double EncDps = 0,
    double ExtDps = 0,
    int DamageHits = 0,
    int CriticalHits = 0,
    int CriticalDirectHits = 0,
    double Rdps = 0,
    int DirectHits = 0,
    string HighestDamageAction = "",
    long HighestDamage = 0,
    int PartyGroup = 0,
    long TotalDamageTaken = 0,
    long TotalHealingTaken = 0,
    long TotalOverheal = 0,
    int HealHits = 0,
    int CriticalHeals = 0,
    double Adps = 0,
    double Ndps = 0,
    double RaidBuffGivenDamage = 0,
    double RaidBuffReceivedDamage = 0,
    double ActiveTimeSeconds = 0,
    double ActiveUptimePercent = 0,
    double EHps = 0,
    IReadOnlyList<TigerACT.ActRuntime.RaidBuffTransfer>? RaidBuffBreakdown = null);
