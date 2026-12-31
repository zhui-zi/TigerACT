using TigerACT.ActRuntime;
using TigerACT.Core.Models;

namespace TigerACT.Parser;

internal sealed class DutyEncounterAccumulator
{
    private readonly Dictionary<string, CombatantTotals> completedCombatants =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CombatantTotals> completedParsedPlayers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Guid> completedSegmentIds = [];
    private readonly HashSet<Guid> segmentIds = [];
    private readonly List<Encounter> completedSegments = [];
    private readonly Dictionary<ActionMergeKey, CompletedSkills> completedSkills = [];
    private readonly List<DeathEvent> completedDeathEvents = [];
    private readonly List<string> displayRoster = [];
    private double completedDurationSeconds;
    private int partyCapacity;
    private Guid sessionId;
    private DateTimeOffset? startTime;
    private uint? territoryId;
    private string zoneName = string.Empty;
    private Encounter? latestSegment;

    public bool HasData => latestSegment is not null || completedCombatants.Count > 0;

    public DateTimeOffset CurrentTime => latestSegment?.TimeAnchor?.Now ?? DateTimeOffset.UtcNow;

    public string ZoneName => zoneName;

    public IReadOnlyCollection<Guid> SegmentIds => segmentIds;

    public Encounter Update(
        Encounter segment,
        bool finished,
        DateTimeOffset now,
        IReadOnlyList<string>? currentPartyMemberIds = null,
        int observedPartyCapacity = 0)
    {
        ArgumentNullException.ThrowIfNull(segment);
        BeginOrUpdateSession(segment);
        UpdateDisplayRoster(segment, currentPartyMemberIds, observedPartyCapacity);
        latestSegment = segment;
        segmentIds.Add(segment.Id);
        if (finished && completedSegmentIds.Add(segment.Id))
        {
            var segmentDurationSeconds = ResolveSegmentDurationSeconds(segment, now);
            AddCombatants(segment.Combatants, segmentDurationSeconds);
            AddCombatants(segment.ParsedPlayers ?? segment.Combatants, segmentDurationSeconds, completedParsedPlayers);
            AddCompletedSkills(segment.ActionSummaries);
            completedDeathEvents.AddRange(segment.DeathEvents);
            completedDurationSeconds += segmentDurationSeconds;
            completedSegments.Add(CompleteSegmentRecord(segment, now));
        }

        var activeSegment = !finished && !completedSegmentIds.Contains(segment.Id)
            ? segment
            : null;
        return Build(activeSegment, endTime: null, now);
    }

    public Encounter? Complete(DateTimeOffset endTime)
    {
        if (!HasData || startTime is null)
        {
            Reset();
            return null;
        }

        if (latestSegment is not null && completedSegmentIds.Add(latestSegment.Id))
        {
            var segmentDurationSeconds = ResolveSegmentDurationSeconds(latestSegment, endTime);
            AddCombatants(latestSegment.Combatants, segmentDurationSeconds);
            AddCombatants(latestSegment.ParsedPlayers ?? latestSegment.Combatants, segmentDurationSeconds, completedParsedPlayers);
            AddCompletedSkills(latestSegment.ActionSummaries);
            completedDeathEvents.AddRange(latestSegment.DeathEvents);
            completedDurationSeconds += segmentDurationSeconds;
            completedSegments.Add(CompleteSegmentRecord(latestSegment, endTime));
        }

        var completed = Build(activeSegment: null, endTime, endTime);
        Reset();
        return completed;
    }

    public void Reset()
    {
        completedCombatants.Clear();
        completedParsedPlayers.Clear();
        completedSegmentIds.Clear();
        segmentIds.Clear();
        completedSegments.Clear();
        completedSkills.Clear();
        completedDeathEvents.Clear();
        displayRoster.Clear();
        completedDurationSeconds = 0;
        partyCapacity = 0;
        sessionId = Guid.Empty;
        startTime = null;
        territoryId = null;
        zoneName = string.Empty;
        latestSegment = null;
    }

    private void BeginOrUpdateSession(Encounter segment)
    {
        if (sessionId == Guid.Empty)
        {
            sessionId = Guid.NewGuid();
            startTime = segment.StartTime;
        }
        else if (segment.StartTime < startTime)
        {
            startTime = segment.StartTime;
        }

        if (!string.IsNullOrWhiteSpace(segment.ZoneName))
        {
            zoneName = segment.ZoneName;
        }
        if (segment.TerritoryId is > 0)
        {
            territoryId = segment.TerritoryId;
        }
    }

    private void AddCombatants(
        IEnumerable<Combatant> combatants,
        double encounterDurationSeconds,
        Dictionary<string, CombatantTotals>? target = null)
    {
        target ??= completedCombatants;
        foreach (var combatant in combatants)
        {
            var key = CombatantKey(combatant);
            if (!target.TryGetValue(key, out var totals))
            {
                totals = new CombatantTotals();
                target.Add(key, totals);
            }

            totals.Add(combatant, encounterDurationSeconds);
        }
    }

    private void UpdateDisplayRoster(
        Encounter segment,
        IReadOnlyList<string>? currentPartyMemberIds,
        int observedPartyCapacity)
    {
        if (currentPartyMemberIds is null)
        {
            return;
        }

        var currentRoster = currentPartyMemberIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        partyCapacity = Math.Max(
            partyCapacity,
            Math.Max(observedPartyCapacity, currentRoster.Length));
        if (currentRoster.Length == 0 || partyCapacity == 0)
        {
            return;
        }

        var nextRoster = new List<string>(partyCapacity);
        AddRosterMembers(nextRoster, currentRoster);
        if (nextRoster.Count < partyCapacity)
        {
            // During a vacancy the most recent roster fills the empty slot. Once a replacement
            // makes the live roster full, this branch is skipped and the departed member leaves
            // the current pull's ranking without transferring their totals to another player.
            AddRosterMembers(nextRoster, displayRoster);
            AddRosterMembers(
                nextRoster,
                segment.Combatants
                    .Where(static combatant => !IsLimitBreak(combatant))
                    .Select(CombatantKey));
        }

        displayRoster.Clear();
        displayRoster.AddRange(nextRoster);
    }

    private void AddRosterMembers(List<string> target, IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (target.Count == partyCapacity)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(candidate) ||
                target.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            target.Add(candidate);
        }
    }

    private Encounter Build(
        Encounter? activeSegment,
        DateTimeOffset? endTime,
        DateTimeOffset now)
    {
        var activeDurationSeconds = activeSegment is null
            ? 0
            : ResolveSegmentDurationSeconds(activeSegment, now);
        var merged = completedCombatants.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Clone(),
            StringComparer.OrdinalIgnoreCase);
        if (activeSegment is not null)
        {
            foreach (var combatant in activeSegment.Combatants)
            {
                var key = CombatantKey(combatant);
                if (!merged.TryGetValue(key, out var totals))
                {
                    totals = new CombatantTotals();
                    merged.Add(key, totals);
                }

                totals.Add(combatant, activeDurationSeconds);
            }
        }

        var sessionStart = startTime ?? now;
        var durationSeconds = Math.Max(
            1,
            completedDurationSeconds + activeDurationSeconds);
        // Accumulate the parser view independently of roster replacement. Switching
        // display policy must not erase recorded non-party players or count a segment twice.
        var parsed = completedParsedPlayers.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        if (activeSegment is not null)
            AddCombatants(activeSegment.ParsedPlayers ?? activeSegment.Combatants, activeDurationSeconds, parsed);
        var visibleRoster = displayRoster.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var combatants = merged
            .Where(pair =>
                visibleRoster.Count == 0 ||
                visibleRoster.Contains(pair.Key) ||
                pair.Value.IsLimitBreak)
            .Select(pair => pair.Value.ToCombatant(durationSeconds, Math.Max(1, (now - sessionStart).TotalSeconds)))
            .ToArray();
        var displayName = string.IsNullOrWhiteSpace(zoneName)
            ? activeSegment?.EnemyName ?? "Duty"
            : zoneName;
        var mergedActions = MergeActionSummaries(activeSegment?.ActionSummaries, visibleRoster);
        var mergedDeaths = MergeDeathEvents(
            completedDeathEvents,
            activeSegment?.DeathEvents,
            visibleRoster);
        return new Encounter(
            sessionId,
            sessionStart,
            endTime,
            zoneName,
            displayName,
            combatants,
            mergedDeaths,
            mergedActions)
        {
            // FFLogs comparisons must use a concrete ACT record, never the pull folder
            // aggregate that can span several phase records.
            FflogsRankingEncounter = activeSegment ?? latestSegment,
            TimeAnchor = (activeSegment ?? latestSegment)?.TimeAnchor,
            TerritoryId = territoryId,
            IsTransitioning = (activeSegment ?? latestSegment)?.IsTransitioning == true,
            PartyCapacity = partyCapacity,
            ParsedPlayers = parsed.Values.Select(value => value.ToCombatant(durationSeconds, Math.Max(1, (now - sessionStart).TotalSeconds))).ToArray(),
            ParserContext = (activeSegment ?? latestSegment)?.ParserContext,
            SegmentRecords = BuildSegmentRecords(activeSegment),
            // ACT treats merged fragments as the sum of their active encounter durations.
            // Transition downtime inside one pull must not lower DPS.
            CombatDuration = TimeSpan.FromSeconds(durationSeconds),
        };
    }

    private IReadOnlyList<Encounter> BuildSegmentRecords(Encounter? activeSegment)
    {
        if (activeSegment is null || completedSegmentIds.Contains(activeSegment.Id))
        {
            return completedSegments.ToArray();
        }

        return completedSegments.Append(WithoutDetails(activeSegment)).ToArray();
    }

    // The pull itself carries the merged skill breakdown and death recap (built from
    // completedSkills / completedDeathEvents, not from these records). The ACT
    // fragments kept as SegmentRecords would only store the same details a second time, and
    // every pull is written to the history file.
    private static Encounter WithoutDetails(Encounter segment)
        => segment with { ActionSummaries = [], DeathEvents = [] };

    private static Encounter CompleteSegmentRecord(
        Encounter segment,
        DateTimeOffset fallbackEndTime)
        => WithoutDetails(segment) with
        {
            EndTime = segment.EndTime ?? fallbackEndTime,
            SegmentRecords = [],
        };

    private static double ResolveSegmentDurationSeconds(
        Encounter segment,
        DateTimeOffset fallbackEndTime)
        => segment.CombatDuration is { } combatDuration && combatDuration > TimeSpan.Zero
            ? Math.Max(1, combatDuration.TotalSeconds)
            : Math.Max(
                1,
                (segment.EndTime.GetValueOrDefault(fallbackEndTime) - segment.StartTime)
                .TotalSeconds);

    private static ActionMergeKey SkillKey(ActionSummary row)
        => new(row.CombatantId, row.EffectiveKind, row.ActionName, row.CounterpartyName ?? string.Empty);

    private static ActionMergeKey PageKey(ActionPage<ActionSummary> page)
        => new(page.Actor, (ActionSummaryKind)page.Kind, string.Empty, string.Empty);

    private static ActionSummary Sum(ActionSummary previous, ActionSummary next) => previous with
    {
        TotalDamage = previous.TotalDamage + next.TotalDamage,
        TotalHealing = previous.TotalHealing + next.TotalHealing,
        TotalOverheal = previous.TotalOverheal + next.TotalOverheal,
        Uses = previous.Uses + next.Uses,
        Crits = previous.Crits + next.Crits,
        DirectHits = previous.DirectHits + next.DirectHits,
        CriticalDirectHits = previous.CriticalDirectHits + next.CriticalDirectHits,
        MinAmount = previous.MinAmount == 0 ? next.MinAmount : next.MinAmount == 0
            ? previous.MinAmount : Math.Min(previous.MinAmount, next.MinAmount),
        MaxAmount = Math.Max(previous.MaxAmount, next.MaxAmount),
    };

    private static ActionPage<ActionSummary>[] PagesFor(IReadOnlyList<ActionSummary>? rows)
    {
        if (rows is not { Count: > 0 }) return [];
        if (rows is ActionPages<ActionSummary> pages) return pages.Pages;

        var unique = new Dictionary<ActionMergeKey, ActionSummary>();
        foreach (var row in rows)
        {
            var key = SkillKey(row);
            unique[key] = unique.TryGetValue(key, out var previous) ? Sum(previous, row) : row;
        }
        return unique.Values.GroupBy(row => new ActionMergeKey(row.CombatantId, row.EffectiveKind, "", ""))
            .Select(group => new ActionPage<ActionSummary>(group.Key.CombatantId, (ActActionSummaryKind)group.Key.Kind,
                group.ToArray())).ToArray();
    }

    private void AddCompletedSkills(IReadOnlyList<ActionSummary> rows)
    {
        foreach (var page in PagesFor(rows))
        {
            var key = PageKey(page);
            completedSkills[key] = new(completedSkills.TryGetValue(key, out var previous) ? previous.Combine(page) : page);
        }
    }

    private IReadOnlyList<ActionSummary> MergeActionSummaries(IReadOnlyList<ActionSummary>? active,
        HashSet<string> visibleRoster)
    {
        var incoming = PagesFor(active);
        if (incoming.Length == 0 && completedSkills.Count == 0) return [];
        bool Visible(string actor) => visibleRoster.Count == 0 || visibleRoster.Contains(actor)
            || actor.Equals(ChineseCombatChatContext.LimitBreakActorName, StringComparison.OrdinalIgnoreCase);

        var result = new List<ActionPage<ActionSummary>>(incoming.Length + completedSkills.Count);
        foreach (var completed in completedSkills.Values) completed.Current = null;
        foreach (var page in incoming)
        {
            if (!Visible(page.Actor)) continue;
            if (completedSkills.TryGetValue(PageKey(page), out var completed)) completed.Current = page;
            else result.Add(page);
        }
        foreach (var completed in completedSkills.Values)
            if (Visible(completed.Page.Actor)) result.Add(completed.Combine(completed.Current));
        return new ActionPages<ActionSummary>(result.ToArray());
    }

    private sealed class CompletedSkills
    {
        private readonly Dictionary<ActionMergeKey, int> positions = [];
        private ActionPage<ActionSummary>? lastActive;
        private ActionPage<ActionSummary>? lastMerge;
        public ActionPage<ActionSummary> Page { get; }
        public ActionPage<ActionSummary>? Current { get; set; }

        public CompletedSkills(ActionPage<ActionSummary> page)
        {
            Page = page;
            for (var i = 0; i < page.Rows.Length; i++) positions.Add(SkillKey(page.Rows[i]), i);
        }

        public ActionPage<ActionSummary> Combine(ActionPage<ActionSummary>? active)
        {
            if (active is null) return Page;
            if (ReferenceEquals(lastActive, active)) return lastMerge!;
            var rows = new ActionSummary[Page.Rows.Length + active.Rows.Length];
            Page.Rows.CopyTo(rows, 0);
            var count = Page.Rows.Length;
            for (var i = 0; i < active.Rows.Length; i++)
            {
                var row = active.Rows[i];
                if (!positions.TryGetValue(SkillKey(row), out var index)) rows[count++] = row;
                else if (lastActive != null && i < lastActive.Rows.Length && ReferenceEquals(row, lastActive.Rows[i]))
                    rows[index] = lastMerge!.Rows[index];
                else rows[index] = Sum(Page.Rows[index], row);
            }
            if (count != rows.Length) Array.Resize(ref rows, count);
            lastActive = active;
            return lastMerge = new(Page.Actor, Page.Kind, rows);
        }
    }

    private static IReadOnlyList<DeathEvent> MergeDeathEvents(
        IReadOnlyList<DeathEvent> completed,
        IReadOnlyList<DeathEvent>? active,
        HashSet<string> visibleRoster)
    {
        if (completed.Count == 0 && (active is null || active.Count == 0))
        {
            return Array.Empty<DeathEvent>();
        }

        var result = new List<DeathEvent>(completed.Count + (active?.Count ?? 0));
        var combined = active is null ? completed : completed.Concat(active);
        foreach (var item in combined.OrderBy(static death => death.Timestamp))
        {
            if (visibleRoster.Count > 0 && !visibleRoster.Contains(item.CombatantId))
            {
                continue;
            }

            if (result.Any(existing =>
                    string.Equals(existing.CombatantId, item.CombatantId, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs((existing.Timestamp - item.Timestamp).TotalSeconds) <= 1.0))
            {
                continue;
            }

            result.Add(item);
        }

        return result.ToArray();
    }

    private readonly struct ActionMergeKey(
        string combatantId,
        ActionSummaryKind kind,
        string actionName,
        string counterpartyName) : IEquatable<ActionMergeKey>
    {
        public string CombatantId { get; } = combatantId;
        public ActionSummaryKind Kind { get; } = kind;
        public string ActionName { get; } = actionName;
        public string CounterpartyName { get; } = counterpartyName;

        public bool Equals(ActionMergeKey other)
            => Kind == other.Kind &&
               string.Equals(CombatantId, other.CombatantId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(ActionName, other.ActionName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(CounterpartyName, other.CounterpartyName, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is ActionMergeKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(
                (int)Kind,
                StringComparer.OrdinalIgnoreCase.GetHashCode(CombatantId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(ActionName),
                StringComparer.OrdinalIgnoreCase.GetHashCode(CounterpartyName));
    }

    private static string CombatantKey(Combatant combatant)
        => string.IsNullOrWhiteSpace(combatant.Id)
            ? combatant.Name
            : combatant.Id;

    private static bool IsLimitBreak(Combatant combatant)
        => string.Equals(
            combatant.Name,
            ChineseCombatChatContext.LimitBreakActorName,
            StringComparison.OrdinalIgnoreCase);

    private sealed class CombatantTotals
    {
        private string id = string.Empty;
        private string name = string.Empty;
        private string job = string.Empty;
        private bool isLocalPlayer;
        private long totalDamage;
        private long totalHealing;
        private long totalDamageTaken;
        private long totalHealingTaken;
        private long totalOverheal;
        private int healHits;
        private int criticalHeals;
        private int deaths;
        private int damageHits;
        private int criticalHits;
        private int directHits;
        private int criticalDirectHits;
        private string highestDamageAction = string.Empty;
        private long highestDamage;
        private int partyGroup;
        private double? fflogsPercentile;
        private string? fflogsEncounterName;
        private DateTimeOffset? fflogsDataUpdatedAt;
        private string? fflogsMetric;
        private bool fflogsDataStale;
        private double personalDamageDurationSeconds;
        private double externalDamageDurationSeconds;
        private double raidContributionDamage;
        private double activeSeconds;
        private Dictionary<(uint Status, string Actor, bool Given), double> transfers = [];

        public bool IsLimitBreak
            => string.Equals(
                name,
                ChineseCombatChatContext.LimitBreakActorName,
                StringComparison.OrdinalIgnoreCase);

        public void Add(Combatant combatant, double encounterDurationSeconds)
        {
            if (!string.IsNullOrWhiteSpace(combatant.Id))
            {
                id = combatant.Id;
            }
            if (!string.IsNullOrWhiteSpace(combatant.Name))
            {
                name = combatant.Name;
            }
            if (!string.IsNullOrWhiteSpace(combatant.Job))
            {
                job = combatant.Job;
            }
            isLocalPlayer |= combatant.IsLocalPlayer;
            totalDamage += combatant.TotalDamage;
            totalHealing += combatant.TotalHealing;
            totalDamageTaken += combatant.TotalDamageTaken;
            totalHealingTaken += combatant.TotalHealingTaken;
            totalOverheal += combatant.TotalOverheal;
            healHits += combatant.HealHits;
            criticalHeals += combatant.CriticalHeals;
            deaths += combatant.Deaths;
            damageHits += combatant.DamageHits;
            criticalHits += combatant.CriticalHits;
            directHits += combatant.DirectHits;
            criticalDirectHits += combatant.CriticalDirectHits;
            // A duty total is a running maximum, not a sum across encounter segments.
            if (combatant.HighestDamage > highestDamage)
            {
                highestDamage = combatant.HighestDamage;
                highestDamageAction = combatant.HighestDamageAction;
            }
            if (combatant.PartyGroup > 0)
            {
                partyGroup = combatant.PartyGroup;
            }
            if (combatant.FflogsPercentile is { } percentile &&
                double.IsFinite(percentile) &&
                percentile >= 0 &&
                percentile <= 100 &&
                !string.IsNullOrWhiteSpace(combatant.FflogsEncounterName))
            {
                fflogsPercentile = percentile;
                fflogsEncounterName = combatant.FflogsEncounterName;
                fflogsDataUpdatedAt = combatant.FflogsDataUpdatedAt;
                fflogsMetric = combatant.FflogsMetric;
                fflogsDataStale = combatant.FflogsDataStale;
            }
            personalDamageDurationSeconds += ResolveDamageDuration(
                combatant.TotalDamage,
                combatant.Dps,
                encounterDurationSeconds);
            externalDamageDurationSeconds += ResolveDamageDuration(
                combatant.TotalDamage,
                combatant.ExtDps,
                encounterDurationSeconds);
            activeSeconds += combatant.ActiveTimeSeconds;
            foreach (var buff in combatant.RaidBuffBreakdown ?? [])
            {
                var key = (buff.StatusId, buff.Actor, buff.Given);
                transfers[key] = transfers.GetValueOrDefault(key) + buff.Damage;
            }
            raidContributionDamage += (combatant.Rdps > 0
                    ? combatant.Rdps
                    : combatant.EncDps > 0
                        ? combatant.EncDps
                        : combatant.TotalDamage / Math.Max(1, encounterDurationSeconds)) *
                encounterDurationSeconds;
        }

        public CombatantTotals Clone()
            => new()
            {
                id = id,
                name = name,
                job = job,
                isLocalPlayer = isLocalPlayer,
                totalDamage = totalDamage,
                totalHealing = totalHealing,
                totalDamageTaken = totalDamageTaken,
                totalHealingTaken = totalHealingTaken,
                totalOverheal = totalOverheal,
                healHits = healHits,
                criticalHeals = criticalHeals,
                deaths = deaths,
                damageHits = damageHits,
                criticalHits = criticalHits,
                directHits = directHits,
                criticalDirectHits = criticalDirectHits,
                highestDamageAction = highestDamageAction,
                highestDamage = highestDamage,
                partyGroup = partyGroup,
                fflogsPercentile = fflogsPercentile,
                fflogsEncounterName = fflogsEncounterName,
                fflogsDataUpdatedAt = fflogsDataUpdatedAt,
                fflogsMetric = fflogsMetric,
                fflogsDataStale = fflogsDataStale,
                personalDamageDurationSeconds = personalDamageDurationSeconds,
                externalDamageDurationSeconds = externalDamageDurationSeconds,
                raidContributionDamage = raidContributionDamage,
                activeSeconds = activeSeconds,
                transfers = new(transfers),
            };

        public Combatant ToCombatant(double durationSeconds, double healingSeconds)
        {
            var buffs = new RaidTransfers(transfers.Select(x => new RaidBuffTransfer(
                x.Key.Status, x.Key.Actor, x.Key.Given, x.Value)).ToArray());
            var single = buffs.ReceivedSingleTargetDamage;
            var received = single + buffs.ReceivedRaidWideDamage;
            var encounterRate = totalDamage / durationSeconds;
            var personalRate = totalDamage / Math.Max(
                1,
                personalDamageDurationSeconds > 0
                    ? personalDamageDurationSeconds
                    : durationSeconds);
            var externalRate = totalDamage / Math.Max(
                1,
                externalDamageDurationSeconds > 0
                    ? externalDamageDurationSeconds
                    : durationSeconds);
            return new Combatant(
                id,
                name,
                job,
                isLocalPlayer,
                totalDamage,
                totalHealing,
                deaths,
                personalRate,
                encounterRate,
                externalRate,
                damageHits,
                criticalHits,
                criticalDirectHits,
                fflogsPercentile,
                fflogsEncounterName,
                raidContributionDamage / durationSeconds,
                fflogsDataUpdatedAt,
                fflogsMetric,
                fflogsDataStale,
                directHits,
                highestDamageAction,
                highestDamage,
                partyGroup,
                totalDamageTaken,
                totalHealingTaken,
                Math.Min(totalHealing, totalOverheal),
                healHits,
                criticalHeals,
                Math.Max(0, totalDamage - single) / durationSeconds,
                Math.Max(0, totalDamage - received) / durationSeconds,
                buffs.GivenDamage, received, activeSeconds, Math.Min(100, activeSeconds * 100 / durationSeconds),
                Math.Max(0, totalHealing - totalOverheal) / healingSeconds, buffs.Items);
        }

        private static double ResolveDamageDuration(
            long damage,
            double rate,
            double encounterDurationSeconds)
            => damage > 0 && double.IsFinite(rate) && rate > 0
                ? damage / rate
                : damage > 0
                    ? encounterDurationSeconds
                    : 0;
    }
}
