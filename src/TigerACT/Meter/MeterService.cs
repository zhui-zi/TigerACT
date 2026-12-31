using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Encounters;
using TigerACT.ActRuntime;

namespace TigerACT.Meter;

public sealed class MeterService
{
    private readonly EncounterStateStore stateStore;
    private readonly Func<MeterSettings> getSettings;
    private MeterSettings Settings => getSettings();
    private readonly Func<ParserScope> parserScope;
    private Encounter? projectedSource;
    private Encounter? projectedEncounter;
    private MeterDisplayScope projectedMode;
    private ParserScope projectedScope;
    private readonly object cacheLock = new();
    private readonly Dictionary<string, HitRateSnapshot> lastKnownHitRates =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<CombatantRow> cachedRows = Array.Empty<CombatantRow>();
    private Guid cachedEncounterId;
    private Encounter? cachedFinal;
    private (DpsMetric, MeterSortMode) cachedMetric;
    private DateTimeOffset nextRefresh;
    private Guid? selectedHistoryEncounterId;
    private Encounter? pinnedExternalEncounter;
    private bool pinnedExternalIsReplay;
    private Guid? lastSeenLiveActiveEncounterId;

    public MeterService(EncounterStateStore stateStore, MeterSettings settings, Func<ParserScope>? parserScope = null)
        : this(stateStore, () => settings, parserScope)
    {
    }

    public MeterService(EncounterStateStore stateStore, Func<MeterSettings> getSettings, Func<ParserScope>? parserScope = null)
    {
        this.stateStore = stateStore;
        this.getSettings = getSettings;
        this.parserScope = parserScope ?? (() => ParserScope.All);
    }

    public bool IsViewingHistory
    {
        get
        {
            lock (cacheLock)
            {
                return selectedHistoryEncounterId is not null ||
                       (pinnedExternalEncounter is not null && !pinnedExternalIsReplay);
            }
        }
    }

    public bool IsViewingReplay
    {
        get
        {
            lock (cacheLock)
            {
                return pinnedExternalEncounter is not null && pinnedExternalIsReplay;
            }
        }
    }

    public Guid? SelectedHistoryEncounterId
    {
        get
        {
            lock (cacheLock)
            {
                return selectedHistoryEncounterId ?? pinnedExternalEncounter?.Id;
            }
        }
    }

    public void SelectLiveEncounter()
    {
        lock (cacheLock)
        {
            selectedHistoryEncounterId = null;
            pinnedExternalEncounter = null;
            pinnedExternalIsReplay = false;
            nextRefresh = DateTimeOffset.MinValue;
            projectedSource = null;
            projectedEncounter = null;
        }
    }

    public bool SelectHistoryEncounter(Guid encounterId)
    {
        var snapshot = stateStore.GetSnapshot();
        var found = FindEncounterById(snapshot.Recent, encounterId);
        if (found is null)
        {
            return false;
        }

        lock (cacheLock)
        {
            selectedHistoryEncounterId = found.Id;
            pinnedExternalEncounter = null;
            pinnedExternalIsReplay = false;
            nextRefresh = DateTimeOffset.MinValue;
            projectedSource = null;
            projectedEncounter = null;
        }
        return true;
    }

    public void PinExternalEncounter(Encounter encounter, bool isReplay = false)
    {
        ArgumentNullException.ThrowIfNull(encounter);
        lock (cacheLock)
        {
            selectedHistoryEncounterId = null;
            pinnedExternalEncounter = encounter;
            pinnedExternalIsReplay = isReplay;
            nextRefresh = DateTimeOffset.MinValue;
            projectedSource = null;
            projectedEncounter = null;
        }
    }

    public void ClearReplayEncounter()
    {
        lock (cacheLock)
        {
            if (!pinnedExternalIsReplay)
            {
                return;
            }

            pinnedExternalEncounter = null;
            pinnedExternalIsReplay = false;
            nextRefresh = DateTimeOffset.MinValue;
            projectedSource = null;
            projectedEncounter = null;
        }
    }

    public IReadOnlyList<MeterHistoryOption> GetQuickHistoryOptions(
        Func<uint?, string, string>? localizeZoneName = null,
        int maxEntries = 24)
    {
        var recent = stateStore.GetSnapshot().Recent;
        if (recent.Count == 0 || maxEntries <= 0)
        {
            return [];
        }

        var options = new List<MeterHistoryOption>(Math.Min(maxEntries, recent.Count * 2));
        foreach (var entry in recent)
        {
            if (options.Count >= maxEntries)
            {
                break;
            }

            if (entry.SegmentRecords.Count > 0)
            {
                var folderTitle = ResolveOptionTitle(entry, localizeZoneName);
                for (var index = entry.SegmentRecords.Count - 1; index >= 0 && options.Count < maxEntries; index--)
                {
                    var pull = entry.SegmentRecords[index];
                    var pullTitle = ResolveOptionTitle(pull, localizeZoneName);
                    var displayTitle = string.Equals(pullTitle, folderTitle, StringComparison.OrdinalIgnoreCase)
                        ? $"{folderTitle} #{index + 1}"
                        : $"{pullTitle} (#{index + 1})";
                    options.Add(new MeterHistoryOption(
                        pull.Id,
                        displayTitle,
                        localizeZoneName?.Invoke(pull.TerritoryId, pull.ZoneName) ?? pull.ZoneName,
                        pull.StartTime,
                        pull.EffectiveDuration,
                        pull.TotalDamage,
                        pull.TotalDeaths));
                }
            }
            else
            {
                options.Add(new MeterHistoryOption(
                    entry.Id,
                    ResolveOptionTitle(entry, localizeZoneName),
                    localizeZoneName?.Invoke(entry.TerritoryId, entry.ZoneName) ?? entry.ZoneName,
                    entry.StartTime,
                    entry.EffectiveDuration,
                    entry.TotalDamage,
                    entry.TotalDeaths));
            }
        }

        return options;
    }

    public Encounter? DisplayEncounter
    {
        get
        {
            var snapshot = stateStore.GetSnapshot();
            var liveCurrent = snapshot.Current;
            Encounter? selected = null;
            lock (cacheLock)
            {
                if (liveCurrent is { IsActive: true } && liveCurrent.Id != lastSeenLiveActiveEncounterId)
                {
                    lastSeenLiveActiveEncounterId = liveCurrent.Id;
                    if (Settings.AutoReturnToLiveOnCombat &&
                        (selectedHistoryEncounterId is not null || pinnedExternalEncounter is not null))
                    {
                        selectedHistoryEncounterId = null;
                        pinnedExternalEncounter = null;
                        pinnedExternalIsReplay = false;
                        nextRefresh = DateTimeOffset.MinValue;
                    }
                }

                if (pinnedExternalEncounter is not null)
                {
                    selected = pinnedExternalEncounter;
                }
                else if (selectedHistoryEncounterId is { } historyId)
                {
                    var found = FindEncounterById(snapshot.Recent, historyId);
                    if (found is not null)
                    {
                        selected = found;
                    }
                    else
                    {
                        selectedHistoryEncounterId = null;
                    }
                }
            }

            return Project(selected ?? stateStore.GetDisplayEncounter(Settings.DisplayScope == MeterDisplayScope.ParserScope));
        }
    }

    private static Encounter? FindEncounterById(IReadOnlyList<Encounter> recent, Guid encounterId)
    {
        foreach (var entry in recent)
        {
            if (entry.Id == encounterId)
            {
                return EncounterHistoryRules.DisplayRecord(entry);
            }

            foreach (var pull in entry.SegmentRecords)
            {
                if (pull.Id == encounterId)
                {
                    return pull;
                }
            }
        }

        return null;
    }

    private static string ResolveOptionTitle(Encounter encounter, Func<uint?, string, string>? localizeZoneName)
    {
        if (string.IsNullOrWhiteSpace(encounter.EnemyName) ||
            string.Equals(encounter.EnemyName, "Encounter", StringComparison.OrdinalIgnoreCase))
        {
            return localizeZoneName?.Invoke(encounter.TerritoryId, encounter.ZoneName) ?? encounter.ZoneName;
        }

        return string.Equals(encounter.EnemyName, encounter.ZoneName, StringComparison.OrdinalIgnoreCase)
            ? localizeZoneName?.Invoke(encounter.TerritoryId, encounter.EnemyName) ?? encounter.EnemyName
            : encounter.EnemyName;
    }

    private Encounter? Project(Encounter? encounter)
    {
        lock (cacheLock)
        {
            var settings = Settings;
            var selected = parserScope();
            if (selected == ParserScope.Auto) selected = encounter?.ParserContext?.AutoScope ?? ParserScope.All;
            if (!Enum.IsDefined(selected)) selected = ParserScope.All;
            if (settings.DisplayScope != projectedMode || selected != projectedScope)
                nextRefresh = DateTimeOffset.MinValue;
            if (ReferenceEquals(encounter, projectedSource) && settings.DisplayScope == projectedMode && selected == projectedScope)
                return projectedEncounter;
            projectedSource = encounter; projectedMode = settings.DisplayScope; projectedScope = selected;
            if (encounter is null || projectedMode == MeterDisplayScope.Alliance)
                return projectedEncounter = encounter;

            IReadOnlyList<Combatant> players;
            if (projectedMode == MeterDisplayScope.ParserScope)
                players = SelectParsedPlayers(encounter, selected);
            else if (projectedMode == MeterDisplayScope.Self)
                players = encounter.Combatants.Where(static c => c.IsLocalPlayer).ToArray();
            else
            {
                var group = encounter.Combatants.FirstOrDefault(static c => c.IsLocalPlayer)?.PartyGroup ??
                    encounter.ParserContext?.LocalPartyGroup ?? 0;
                if (group == 0) return projectedEncounter = encounter;
                players = encounter.Combatants.Where(c => c.PartyGroup == group || IsLimitBreak(c)).ToArray();
            }
            if (ReferenceEquals(players, encounter.Combatants)) return projectedEncounter = encounter;

            // Project the encounter as well as rows, so totals and damage shares
            // use the same scope. The stored fight remains intact when switching back.
            return projectedEncounter = encounter with
            {
                Combatants = players,
                // Parser rows have their own totals. Scores stay on the original party snapshot.
                FflogsRankingEncounter = encounter.FflogsRankingEncounter ??
                    (projectedMode == MeterDisplayScope.ParserScope ? encounter : null),
            };
        }
    }

    internal static IReadOnlyList<Combatant> SelectParsedPlayers(Encounter encounter, ParserScope scope)
    {
        var players = encounter.ParsedPlayers ?? encounter.Combatants;
        var context = encounter.ParserContext;
        if (scope == ParserScope.Auto) scope = context?.AutoScope ?? ParserScope.All;
        if (scope == ParserScope.All) return players;
        var partyIds = (context?.PartyMemberIds ?? encounter.Combatants.Select(player => player.Id).ToArray())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var localGroup = context?.LocalPartyGroup ?? encounter.Combatants.FirstOrDefault(player => player.IsLocalPlayer)?.PartyGroup ?? 0;
        return players.Where(player => player.IsLocalPlayer || (scope != ParserScope.Self &&
            (IsLimitBreak(player) || partyIds.Contains(player.Id) &&
                (scope == ParserScope.Alliance || player.PartyGroup == localGroup)))).ToArray();
    }

    public void Invalidate()
    {
        lock (cacheLock) nextRefresh = DateTimeOffset.MinValue;
    }

    public IReadOnlyList<CombatantRow> GetRows()
    {
        var encounter = DisplayEncounter;
        if (encounter is null)
        {
            return Array.Empty<CombatantRow>();
        }

        return GetRows(encounter);
    }

    public IReadOnlyList<CombatantRow> GetRows(Encounter encounter)
    {
        ArgumentNullException.ThrowIfNull(encounter);

        lock (cacheLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (cachedEncounterId != encounter.Id)
            {
                // Never carry a player's final percentages into the next pull.
                lastKnownHitRates.Clear();
            }
            var metric = (Settings.DpsMetric, Settings.SortMode);
            if (cachedEncounterId == encounter.Id && cachedMetric == metric && nextRefresh != DateTimeOffset.MinValue &&
                (ReferenceEquals(cachedFinal, encounter) || (encounter.IsActive && cachedFinal is null && now < nextRefresh)))
                return cachedRows;

            cachedFinal = encounter.IsActive ? null : encounter;
            cachedMetric = metric;
            cachedEncounterId = encounter.Id;
            nextRefresh = now.AddMilliseconds(Math.Clamp(Settings.RefreshIntervalMs, MeterSettings.MinimumRefreshMs, MeterSettings.MaximumRefreshMs));
            cachedRows = BuildRows(encounter);
            return cachedRows;
        }
    }

    private IReadOnlyList<CombatantRow> BuildRows(Encounter encounter)
    {
        var damageDuration = Math.Max(1.0, encounter.EffectiveDuration.TotalSeconds);
        var healingDuration = Math.Max(1.0, encounter.Duration.TotalSeconds);
        var totalDamage = Math.Max(1, encounter.TotalDamage);
        var rows = encounter.Combatants.Select(combatant =>
        {
            var hitRates = ResolveHitRates(combatant);
            return new CombatantRow(
                combatant.Id,
                combatant.Name,
                combatant.Job,
                combatant.IsLocalPlayer,
                EncounterWindow.ResolveRate(combatant, damageDuration, MeterSortMode.Dps, Settings.DpsMetric),
                combatant.TotalHealing / healingDuration,
                combatant.TotalDamage,
                combatant.TotalHealing,
                combatant.TotalDamage * 100.0 / totalDamage,
                hitRates.CriticalHitPercent,
                hitRates.DirectHitPercent,
                hitRates.CriticalDirectHitPercent,
                combatant.Deaths,
                HighestDamageAction: combatant.HighestDamageAction,
                HighestDamage: combatant.HighestDamage,
                PartyGroup: combatant.PartyGroup,
                PersonalDps: ResolvePersonalDps(combatant, damageDuration),
                Rdps: ResolveRdps(combatant, damageDuration),
                EncDps: ResolveEncounterDps(combatant, damageDuration),
                ExtDps: ResolveExternalDps(combatant, damageDuration),
                TakenPerSecond: combatant.TotalDamageTaken / healingDuration,
                Adps: combatant.Adps > 0 ? combatant.Adps : combatant.TotalDamage / damageDuration,
                Ndps: combatant.Ndps > 0 ? combatant.Ndps : combatant.TotalDamage / damageDuration,
                RaidBuffGivenDamage: combatant.RaidBuffGivenDamage,
                RaidBuffReceivedDamage: combatant.RaidBuffReceivedDamage,
                ActiveTimeSeconds: combatant.ActiveTimeSeconds,
                ActiveUptimePercent: combatant.ActiveUptimePercent,
                EHps: combatant.EffectiveHealing / healingDuration,
                RaidBuffBreakdown: combatant.RaidBuffBreakdown) { Member = combatant };
        });

        var mode = MeterSortModeOptions.Normalize(Settings.SortMode);
        var ordered = rows.OrderBy(static row => IsLimitBreak(row.Id, row.Name))
            .ThenByDescending(row => row.Rate(mode));
        var playerRank = 0;
        var ranked = new List<CombatantRow>(encounter.Combatants.Count);
        foreach (var row in ordered)
        {
            ranked.Add(row with
            {
                Rank = NextPlayerRank(IsLimitBreak(row.Id, row.Name), ref playerRank),
            });
        }

        return ranked;
    }

    internal static bool IsLimitBreak(Combatant combatant)
        => IsLimitBreak(combatant.Id, combatant.Name);

    internal static bool IsLimitBreak(string id, string name)
        => string.Equals(id, "Limit Break", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "Limit Break", StringComparison.OrdinalIgnoreCase);

    internal static int? NextPlayerRank(bool isLimitBreak, ref int playerRank)
        => isLimitBreak ? null : ++playerRank;

    private static double ResolvePersonalDps(Combatant combatant, double encounterDuration)
        => combatant.Dps > 0
            ? combatant.Dps
            : combatant.TotalDamage / encounterDuration;

    private static double ResolveRdps(Combatant combatant, double encounterDuration)
        => combatant.Rdps > 0
            ? combatant.Rdps
            : ResolvePersonalDps(combatant, encounterDuration);

    private static double ResolveEncounterDps(Combatant combatant, double encounterDuration)
        => combatant.EncDps > 0
            ? combatant.EncDps
            : combatant.TotalDamage / encounterDuration;

    private static double ResolveExternalDps(Combatant combatant, double encounterDuration)
        => combatant.ExtDps > 0
            ? combatant.ExtDps
            : ResolveEncounterDps(combatant, encounterDuration);

    internal static double? CalculateHitRate(int matchingHits, int damageHits)
        => damageHits > 0
            ? Math.Clamp(matchingHits, 0, damageHits) * 100.0 / damageHits
            : null;

    private HitRateSnapshot ResolveHitRates(Combatant combatant)
    {
        var key = string.IsNullOrWhiteSpace(combatant.Id)
            ? combatant.Name
            : combatant.Id;
        var current = new HitRateSnapshot(
            CalculateHitRate(combatant.CriticalHits, combatant.DamageHits),
            CalculateHitRate(combatant.DirectHits, combatant.DamageHits),
            CalculateHitRate(combatant.CriticalDirectHits, combatant.DamageHits));
        if (current.CriticalHitPercent is not null)
        {
            lastKnownHitRates[key] = current;
            return current;
        }

        // ACT can briefly publish a zero-hit snapshot while rebuilding live totals.
        // Keep the last valid display value so a refresh cannot insert "--" between numbers.
        return lastKnownHitRates.GetValueOrDefault(key, current);
    }

    private readonly record struct HitRateSnapshot(
        double? CriticalHitPercent,
        double? DirectHitPercent,
        double? CriticalDirectHitPercent);
}

public sealed record CombatantRow(
    string Id,
    string Name,
    string Job,
    bool IsLocalPlayer,
    double Dps,
    double Hps,
    long TotalDamage,
    long TotalHealing,
    double DamagePercent,
    double? CriticalHitPercent,
    double? DirectHitPercent,
    double? CriticalDirectHitPercent,
    int Deaths,
    int? Rank = null,
    string HighestDamageAction = "",
    long HighestDamage = 0,
    int PartyGroup = 0,
    double PersonalDps = 0,
    double Rdps = 0,
    double EncDps = 0,
    double ExtDps = 0,
    double TakenPerSecond = 0,
    double Adps = 0,
    double Ndps = 0,
    double RaidBuffGivenDamage = 0,
    double RaidBuffReceivedDamage = 0,
    double ActiveTimeSeconds = 0,
    double ActiveUptimePercent = 0,
    double EHps = 0,
    IReadOnlyList<RaidBuffTransfer>? RaidBuffBreakdown = null)
{
    internal Combatant? Member { get; init; }

    internal double Rate(MeterSortMode mode) => mode switch
    {
        MeterSortMode.Hps => Hps,
        MeterSortMode.Taken => TakenPerSecond,
        _ => Dps,
    };
}

public sealed record MeterHistoryOption(
    Guid EncounterId,
    string Title,
    string ZoneName,
    DateTimeOffset StartTime,
    TimeSpan Duration,
    long TotalDamage,
    int TotalDeaths);
