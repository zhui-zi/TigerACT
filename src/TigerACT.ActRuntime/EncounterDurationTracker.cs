using System.Globalization;
using static TigerACT.ActRuntime.ParsedLogLine;

namespace TigerACT.ActRuntime;

/// <summary>
/// Separates encounter wall time, global damage-metric time, and per-actor
/// observed activity from confirmed network damage events.
/// </summary>
internal sealed class EncounterDurationTracker
{
    private static readonly TimeSpan PreEncounterRawLineLifetime = TimeSpan.FromSeconds(2);
    private readonly object syncRoot = new();
    private readonly Func<string, string, bool>? includeCombatEvent;
    private IReadOnlyList<ActPlayerIdentity>? partySource;
    private readonly HashSet<string> partyActorIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActorPresence> actors =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ActorOwnership owners = new();
    private readonly Dictionary<string, long> remainingHp = new(StringComparer.OrdinalIgnoreCase);
    private readonly PendingActionQueue<PendingDamage> pendingActions = new();
    private readonly Queue<ParsedLogLine> preEncounterRawLines = new();
    private readonly Dictionary<string, TargetTimeline> targets =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TargetTimeline> retiredTargetLifetimes = [];
    private readonly Dictionary<string, ActivitySpan> actorActivity =
        new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset encounterStart;
    private DateTimeOffset firstConfirmedDamage;
    private DateTimeOffset lastConfirmedDamage;
    private bool encounterActive;
    private bool confirmActionDamage;

    public EncounterDurationTracker(Func<string, string, bool>? includeCombatEvent = null)
        => this.includeCombatEvent = includeCombatEvent;

    /// <param name="confirmActionDamage">
    /// True outside ranked content. Striking dummies keep their HP, so the server sends
    /// no EffectResult for most hits; the damaging action itself must keep the DPS clock
    /// running there instead of stopping at the last hit that happened to get a result.
    /// </param>
    public void StartEncounter(
        DateTimeOffset startTime,
        IReadOnlyList<ActPlayerIdentity> identities,
        bool confirmActionDamage = false)
    {
        ArgumentNullException.ThrowIfNull(identities);
        lock (syncRoot)
        {
            this.confirmActionDamage = confirmActionDamage;
            pendingActions.Clear();
            remainingHp.Clear();
            targets.Clear();
            retiredTargetLifetimes.Clear();
            actorActivity.Clear();
            partyActorIds.Clear();
            partySource = null;
            UpdatePartyActorsUnsafe(identities);
            encounterStart = startTime;
            firstConfirmedDamage = default;
            lastConfirmedDamage = default;
            encounterActive = true;
            foreach (var buffered in preEncounterRawLines)
            {
                ObserveActiveRawLineUnsafe(buffered);
            }
            preEncounterRawLines.Clear();
        }
    }

    public void FinishEncounter()
    {
        lock (syncRoot)
        {
            encounterActive = false;
            pendingActions.Clear();
            remainingHp.Clear();
            preEncounterRawLines.Clear();
        }
    }

    public void Reset()
    {
        lock (syncRoot)
        {
            encounterActive = false;
            partyActorIds.Clear();
            partySource = null;
            actors.Clear();
            owners.Clear();
            pendingActions.Clear();
            remainingHp.Clear();
            preEncounterRawLines.Clear();
            targets.Clear();
            retiredTargetLifetimes.Clear();
            actorActivity.Clear();
            encounterStart = default;
            firstConfirmedDamage = default;
            lastConfirmedDamage = default;
        }
    }

    public bool ObserveRawLine(
        DateTimeOffset timestamp,
        string rawLine,
        IReadOnlyList<ActPlayerIdentity> identities)
        => Observe(new ParsedLogLine(timestamp, rawLine), identities);

    internal bool Observe(in ParsedLogLine line, IReadOnlyList<ActPlayerIdentity> identities)
    {
        var (timestamp, fields) = line;
        if (fields.Length < 2)
        {
            return false;
        }

        lock (syncRoot)
        {
            UpdatePartyActorsUnsafe(identities);
            if (fields[0] == "03")
            {
                if (owners.ObserveSpawn(fields) is { } actorId)
                    RememberActorPresenceUnsafe(timestamp, actorId);
                return false;
            }
            if (fields[0] == "261")
            {
                ObserveActorPresenceUnsafe(timestamp, fields);
                return false;
            }
            if (!encounterActive)
            {
                if (fields[0] is "21" or "22" or "24" or "34" or "37")
                {
                    // Raw input precedes the first MasterSwing that creates the ACT
                    // encounter, so preserve only enough input to recover that boundary.
                    line.Buffer(preEncounterRawLines, PreEncounterRawLineLifetime);
                }
                return false;
            }
            return ObserveActiveRawLineUnsafe(line);
        }
    }

    internal (DateTimeOffset First, DateTimeOffset Last) ConfirmedDamageWindow
    {
        get { lock (syncRoot) return (firstConfirmedDamage, lastConfirmedDamage); }
    }

    public double ResolveDamageMetricDurationSeconds(
        DateTimeOffset measurementEndTime,
        bool useObservedDamageEnd)
    {
        lock (syncRoot)
        {
            var endTime = useObservedDamageEnd ? lastConfirmedDamage : measurementEndTime;
            if (firstConfirmedDamage == default || endTime <= firstConfirmedDamage)
            {
                return 0;
            }
            return Math.Max(
                0,
                (endTime - firstConfirmedDamage).TotalSeconds -
                ResolveGlobalDowntimeSecondsUnsafe(firstConfirmedDamage, endTime));
        }
    }

    public double ResolveActorActiveTimeSeconds(string actorId)
    {
        lock (syncRoot)
        {
            var key = NormalizeActorId(actorId);
            return actorActivity.TryGetValue(key, out var activity) &&
                   activity.LastDamage > activity.FirstDamage
                ? (activity.LastDamage - activity.FirstDamage).TotalSeconds
                : 0;
        }
    }

    internal bool IsTransitioningAt(DateTimeOffset timestamp)
    {
        lock (syncRoot)
        {
            if (!encounterActive)
            {
                return false;
            }
            var intervals = BuildMembershipIntervalsUnsafe(timestamp.AddTicks(1))
                .Where(interval => interval.Start <= timestamp && timestamp < interval.End)
                .ToArray();
            return intervals.Length > 0 && intervals.All(interval =>
                !IsTargetableAtUnsafe(interval.Target, interval, timestamp));
        }
    }

    internal void ObserveTargetPresence(
        DateTimeOffset timestamp,
        string targetId,
        string targetName)
    {
        lock (syncRoot)
        {
            RememberActorPresenceUnsafe(timestamp, ActorKey(targetId, targetName));
        }
    }

    internal void ObserveTargetability(
        DateTimeOffset timestamp,
        string targetId,
        string targetName,
        bool targetable)
    {
        lock (syncRoot)
        {
            ObserveTargetabilityUnsafe(timestamp, targetId, targetName, targetable);
        }
    }

    internal void ObserveConfirmedDamage(
        DateTimeOffset timestamp,
        string sourceId,
        string sourceName,
        string ownerId,
        string targetId,
        string targetName,
        IReadOnlyList<ActPlayerIdentity>? party = null)
    {
        lock (syncRoot)
        {
            if (party is not null) UpdatePartyActorsUnsafe(party);
            if (!IsPartyOwnedUnsafe(sourceId, ownerId) || partyActorIds.Contains(owners.CreditTo(targetId)) ||
                !IncludesEventUnsafe(sourceId, ownerId, targetId)) return;
            RecordConfirmedDamageUnsafe(
                timestamp,
                sourceId,
                sourceName,
                ownerId,
                targetId,
                targetName);
        }
    }

    private bool ObserveActiveRawLineUnsafe(in ParsedLogLine line)
    {
        var (timestamp, fields) = line;
        return fields[0] switch
        {
            "21" or "22" => ObserveActionEffectUnsafe(line),
            "24" => ObservePeriodicEffectUnsafe(timestamp, fields),
            "25" => ObserveDeathUnsafe(timestamp, fields),
            "34" => ObserveTargetabilityLineUnsafe(timestamp, fields),
            "37" => ObserveEffectResultUnsafe(timestamp, fields),
            _ => false,
        };
    }

    private void ObserveActorPresenceUnsafe(
        DateTimeOffset timestamp,
        string[] fields)
    {
        if (fields.Length < 4 || ParseFullActorId(fields[3]) is not { } actorId)
        {
            return;
        }
        if (string.Equals(fields[2], "Remove", StringComparison.OrdinalIgnoreCase))
        {
            if (actors.TryGetValue(actorId, out var actor))
            {
                actor.RemovedAt = timestamp;
            }
            if (targets.TryGetValue(actorId, out var target))
            {
                target.RemovedAt = timestamp;
            }
        }
        else if (string.Equals(fields[2], "Add", StringComparison.OrdinalIgnoreCase))
        {
            RememberActorPresenceUnsafe(timestamp, actorId);
        }
    }

    private bool ObserveActionEffectUnsafe(in ParsedLogLine line)
    {
        if (line.Action is not { Target: not null } action) return false;
        var changed = action.DamageHitCount > 0 && ObserveDirectionUnsafe(line, action, counter: false);
        if (action.HasCounter) changed |= ObserveDirectionUnsafe(line, action, counter: true);
        return changed;
    }

    private bool ObserveDirectionUnsafe(in ParsedLogLine line, DecodedNetworkAction action, bool counter)
    {
        var damage = action.ResolveDamage(line.Fields, owners, counter);
        var targetId = damage.Target.TargetId;
        if (!IsPartyOwnedUnsafe(damage.SourceId, damage.OwnerId) || partyActorIds.Contains(targetId) ||
            !IncludesEventUnsafe(damage.SourceId, damage.OwnerId, targetId))
            return false;

        var queue = pendingActions.ForTarget(damage.Target);
        foreach (var hit in action.Effects)
        {
            if (!hit.IsOutgoingDamage || hit.IsCounter != counter) continue;
            queue.Enqueue(new PendingDamage(damage.SourceId, damage.SourceName, damage.OwnerId, targetId,
                damage.TargetName, hit.Amount, damage.TargetCurrentHp));
        }
        if (!confirmActionDamage) return false;
        // A later EffectResult for the same hit only records the same span again.
        RecordConfirmedDamageUnsafe(line.Timestamp, damage.SourceId, damage.SourceName, damage.OwnerId, targetId, damage.TargetName);
        return true;
    }

    private bool ObserveEffectResultUnsafe(
        DateTimeOffset timestamp,
        IReadOnlyList<string> fields)
    {
        if (pendingActions.Confirm(fields, out var resultHp) is not { } item)
            return false;

        var hp = remainingHp.GetValueOrDefault(item.TargetId, item.TargetCurrentHp ?? 0);
        var effectiveDamage = resultHp <= 1 ? Math.Min(item.Amount, Math.Max(0, hp)) : item.Amount;
        remainingHp[item.TargetId] = resultHp <= 1 ? Math.Max(0, hp - effectiveDamage) : resultHp;
        if (effectiveDamage <= 0)
        {
            return false;
        }
        // FFLogs timestamps an accepted direct effect when its target-specific
        // EffectResult arrives, not when the tentative ActionEffect was emitted.
        RecordConfirmedDamageUnsafe(
            timestamp,
            item.SourceId,
            item.SourceName,
            item.OwnerId,
            item.TargetId,
            item.TargetName);
        return true;
    }

    private bool ObservePeriodicEffectUnsafe(
        DateTimeOffset timestamp,
        IReadOnlyList<string> fields)
    {
        if (fields.Count < 19 ||
            !string.Equals(fields[4], "DoT", StringComparison.Ordinal) ||
            !ParsedLogLine.HasPeriodicSource(fields[5]) ||
            !long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var amount) ||
            amount <= 0)
        {
            return false;
        }
        var sourceId = NormalizeActorId(fields[17]);
        var ownerId = owners.OwnerOf(sourceId);
        var targetId = NormalizeActorId(fields[2]);
        var targetCurrentHp = ParseDecimalLong(fields[7]);
        if (!IsPartyOwnedUnsafe(sourceId, ownerId) ||
            partyActorIds.Contains(targetId) ||
            !IncludesEventUnsafe(sourceId, ownerId, targetId) ||
            targetCurrentHp is <= 1)
        {
            return false;
        }
        RecordConfirmedDamageUnsafe(
            timestamp,
            sourceId,
            fields[18],
            ownerId,
            targetId,
            fields[3]);
        return true;
    }

    private bool ObserveDeathUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 4 || ParseFullActorId(fields[2]) is not { } targetId)
        {
            return false;
        }
        if (partyActorIds.Contains(targetId) ||
            !targets.TryGetValue(targetId, out var target) ||
            target.MembershipStart == default)
        {
            return false;
        }
        if (target.DefeatedAt is not null && target.DefeatedAt <= timestamp)
        {
            return false;
        }

        // HP floors are encounter mechanics as well as health values. Only the
        // explicit network death line is reliable enough to retire target membership.
        target.DefeatedAt = timestamp;
        return true;
    }

    private bool ObserveTargetabilityLineUnsafe(
        DateTimeOffset timestamp,
        IReadOnlyList<string> fields)
    {
        if (fields.Count < 7 || (fields[6] != "00" && fields[6] != "01"))
        {
            return false;
        }
        return ObserveTargetabilityUnsafe(
            timestamp,
            fields[2],
            fields[3],
            fields[6] == "01");
    }

    private bool ObserveTargetabilityUnsafe(
        DateTimeOffset timestamp,
        string targetId,
        string targetName,
        bool targetable)
    {
        var key = ActorKey(targetId, targetName);
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }
        if (!targets.TryGetValue(key, out var target))
        {
            target = new TargetTimeline();
            targets.Add(key, target);
        }
        var previous = target.Targetability.Count == 0 || target.Targetability[^1].Targetable;
        target.Targetability.Add(new TargetabilityChange(timestamp, targetable));
        return previous != targetable;
    }

    private bool IncludesEventUnsafe(string sourceId, string ownerId, string targetId)
        => includeCombatEvent?.Invoke(string.IsNullOrWhiteSpace(ownerId) ? sourceId : ownerId,
            owners.CreditTo(targetId)) ?? true;

    private void RecordConfirmedDamageUnsafe(
        DateTimeOffset timestamp,
        string sourceId,
        string sourceName,
        string ownerId,
        string targetId,
        string targetName)
    {
        if (!encounterActive)
        {
            return;
        }
        if (firstConfirmedDamage == default || timestamp < firstConfirmedDamage)
        {
            firstConfirmedDamage = timestamp;
        }
        if (lastConfirmedDamage == default || timestamp > lastConfirmedDamage)
        {
            lastConfirmedDamage = timestamp;
        }

        var targetKey = ActorKey(targetId, targetName);
        if (!targets.TryGetValue(targetKey, out var target))
        {
            target = new TargetTimeline();
            targets.Add(targetKey, target);
        }
        var presenceStart = timestamp;
        if (actors.TryGetValue(targetKey, out var presence))
        {
            if (presence.AddedAt <= encounterStart)
            {
                // Targets already present at pull can belong to the same multi-boss
                // phase even when their first individual damage occurs much later.
                presenceStart = encounterStart;
            }
            else
            {
                presenceStart = target.Targetability
                    .Where(change =>
                        change.Targetable &&
                        change.Timestamp >= presence.AddedAt &&
                        change.Timestamp <= timestamp)
                    .Select(static change => change.Timestamp)
                    .DefaultIfEmpty(timestamp)
                    .Min();
            }
        }
        if (target.MembershipStart == default || presenceStart < target.MembershipStart)
        {
            target.MembershipStart = presenceStart;
        }
        if (timestamp > target.LastDamage) target.LastDamage = timestamp;

        var activityKey = !string.IsNullOrWhiteSpace(ownerId)
            ? NormalizeActorId(ownerId)
            : ActorKey(sourceId, sourceName);
        if (!actorActivity.TryGetValue(activityKey, out var activity))
        {
            actorActivity.Add(activityKey, new ActivitySpan(timestamp, timestamp));
        }
        else
        {
            activity.FirstDamage = timestamp < activity.FirstDamage ? timestamp : activity.FirstDamage;
            activity.LastDamage = timestamp > activity.LastDamage ? timestamp : activity.LastDamage;
        }
    }

    private double ResolveGlobalDowntimeSecondsUnsafe(
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd)
    {
        var intervals = BuildMembershipIntervalsUnsafe(rangeEnd);
        // Remove/death is also a boundary when no separate targetability packet was emitted.
        var points = intervals
            .SelectMany(static interval => new[] { interval.Start, interval.End })
            .Concat(intervals.Where(static interval => interval.NaturalExit is not null)
                .Select(static interval => interval.NaturalExit!.Value))
            .Concat(targets.Values.Concat(retiredTargetLifetimes).SelectMany(static target =>
                target.Targetability.Select(static change => change.Timestamp)))
            .Append(rangeStart)
            .Append(rangeEnd)
            .Where(timestamp => timestamp >= rangeStart && timestamp <= rangeEnd)
            .Distinct()
            .OrderBy(static timestamp => timestamp)
            .ToArray();
        var downtime = 0d;
        for (var index = 0; index + 1 < points.Length; index++)
        {
            var start = points[index];
            var end = points[index + 1];
            if (end <= start)
            {
                continue;
            }
            var active = intervals
                .Where(interval => interval.Start <= start && start < interval.End)
                .ToArray();
            if (active.Length > 0 && active.All(interval =>
                    !IsTargetableAtUnsafe(interval.Target, interval, start)))
            {
                downtime += (end - start).TotalSeconds;
            }
        }
        return downtime;
    }

    private IReadOnlyList<TargetMembershipInterval> BuildMembershipIntervalsUnsafe(
        DateTimeOffset rangeEnd)
    {
        var candidates = targets.Values.Concat(retiredTargetLifetimes)
            .Where(static target => target.MembershipStart != default)
            .Select(target => new TargetMembershipCandidate(
                target,
                target.MembershipStart,
                ResolveNaturalExitUnsafe(target, rangeEnd)))
            .ToArray();
        var result = new List<TargetMembershipInterval>(candidates.Length);
        foreach (var candidate in candidates)
        {
            var end = rangeEnd;
            if (candidate.NaturalExit is DateTimeOffset exit)
            {
                var phaseHasSurvivor = candidates.Any(other =>
                    !ReferenceEquals(other.Target, candidate.Target) &&
                    other.Start <= exit &&
                    (other.NaturalExit is null || other.NaturalExit > exit));
                if (phaseHasSurvivor)
                {
                    end = exit;
                }
                else
                {
                    // When an entire phase leaves, its unavailable targets remain the
                    // current phase until the replacement target set actually begins.
                    end = candidates
                        .Where(other => other.Start > exit)
                        .Select(static other => other.Start)
                        .DefaultIfEmpty(rangeEnd)
                        .Min();
                }
            }
            if (end > candidate.Start)
            {
                result.Add(new TargetMembershipInterval(
                    candidate.Target,
                    candidate.Start,
                    end,
                    candidate.NaturalExit));
            }
        }
        return result;
    }

    private DateTimeOffset? ResolveNaturalExitUnsafe(
        TargetTimeline target,
        DateTimeOffset rangeEnd)
    {
        var explicitExit = new[] { target.DefeatedAt, target.RemovedAt }
            .Where(static timestamp => timestamp is not null)
            .Select(static timestamp => timestamp!.Value)
            .DefaultIfEmpty(DateTimeOffset.MaxValue)
            .Min();
        var lastTargetability = target.Targetability
            .Where(change => change.Timestamp <= rangeEnd)
            .OrderBy(static change => change.Timestamp)
            .LastOrDefault();
        var permanentUntargetable = lastTargetability is { Targetable: false } &&
                                    target.LastDamage <= lastTargetability.Timestamp
            ? lastTargetability.Timestamp
            : DateTimeOffset.MaxValue;
        var exit = explicitExit < permanentUntargetable ? explicitExit : permanentUntargetable;
        return exit == DateTimeOffset.MaxValue ? null : exit;
    }

    private static bool IsTargetableAtUnsafe(
        TargetTimeline target,
        TargetMembershipInterval membership,
        DateTimeOffset timestamp)
    {
        if (membership.NaturalExit is DateTimeOffset exit && timestamp >= exit)
        {
            return false;
        }
        return target.Targetability
            .Where(change => change.Timestamp <= timestamp)
            .OrderBy(static change => change.Timestamp)
            .Select(static change => change.Targetable)
            .DefaultIfEmpty(true)
            .Last();
    }

    private void RememberActorPresenceUnsafe(DateTimeOffset timestamp, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }
        if (targets.TryGetValue(key, out var target) &&
            (target.RemovedAt is { } removed && removed <= timestamp ||
             target.DefeatedAt is { } defeated && defeated <= timestamp))
        {
            // Entity IDs can return during the same encounter. Keep the old lifetime for
            // historical downtime, but never apply its departure/death to the new spawn.
            retiredTargetLifetimes.Add(target);
            targets[key] = new TargetTimeline();
            actors[key] = new ActorPresence(timestamp);
        }
        if (!actors.TryGetValue(key, out var actor) || actor.RemovedAt is not null)
        {
            actors[key] = new ActorPresence(timestamp);
        }
    }

    private void UpdatePartyActorsUnsafe(IReadOnlyList<ActPlayerIdentity> identities)
    {
        if (ReferenceEquals(partySource, identities)) return;
        partySource = identities;
        foreach (var identity in identities)
        {
            if (identity.EntityId != 0)
            {
                partyActorIds.Add(FormatActorId(identity.EntityId));
            }
        }
    }

    private bool IsPartyOwnedUnsafe(string sourceId, string ownerId)
        => partyActorIds.Contains(sourceId) ||
           !string.IsNullOrWhiteSpace(ownerId) && partyActorIds.Contains(ownerId);

    private static string ActorKey(string actorId, string actorName)
        => NormalizeActorId(actorId) is { Length: > 0 } id
            ? id
            : string.IsNullOrWhiteSpace(actorName)
                ? string.Empty
                : $"name:{actorName.Trim().ToUpperInvariant()}";

    private sealed record PendingDamage(
        string SourceId,
        string SourceName,
        string OwnerId,
        string TargetId,
        string TargetName,
        long Amount,
        long? TargetCurrentHp);

    private sealed class ActorPresence(DateTimeOffset addedAt)
    {
        public DateTimeOffset AddedAt { get; } = addedAt;
        public DateTimeOffset? RemovedAt { get; set; }
    }

    private sealed class TargetTimeline
    {
        public DateTimeOffset MembershipStart { get; set; }
        public DateTimeOffset LastDamage { get; set; }
        public DateTimeOffset? DefeatedAt { get; set; }
        public DateTimeOffset? RemovedAt { get; set; }
        public List<TargetabilityChange> Targetability { get; } = [];
    }

    private sealed class ActivitySpan(
        DateTimeOffset firstDamage,
        DateTimeOffset lastDamage)
    {
        public DateTimeOffset FirstDamage { get; set; } = firstDamage;
        public DateTimeOffset LastDamage { get; set; } = lastDamage;
    }

    private readonly record struct TargetabilityChange(
        DateTimeOffset Timestamp,
        bool Targetable);

    private readonly record struct TargetMembershipCandidate(
        TargetTimeline Target,
        DateTimeOffset Start,
        DateTimeOffset? NaturalExit);

    private readonly record struct TargetMembershipInterval(
        TargetTimeline Target,
        DateTimeOffset Start,
        DateTimeOffset End,
        DateTimeOffset? NaturalExit);
}
