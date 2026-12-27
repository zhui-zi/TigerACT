using Advanced_Combat_Tracker;
using System.Globalization;

namespace TigerACT.ActRuntime;

/// <summary>
/// Builds FFLogs-compatible effective damage from confirmed network effects and
/// the parser's per-source periodic normalization.
/// </summary>
internal sealed class EffectiveDamageLedger
{
    private static readonly TimeSpan NormalizedCandidateLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PreviousTickLifetime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PreEncounterRawLineLifetime = TimeSpan.FromSeconds(2);
    private readonly object syncRoot = new();
    private readonly Func<string, string, bool>? includeCombatEvent;
    private readonly Func<uint, string, bool>? isLimitBreakAction;
    private IReadOnlyList<ActPlayerIdentity>? partySource;
    private readonly HashSet<string> partyActorIds = new(StringComparer.OrdinalIgnoreCase);
    // The same players as partyActorIds, by number. Every combat action passes the whole list
    // of nearby players again; this tells which of them still need their ID formatted.
    private readonly HashSet<uint> partyEntityIds = [];
    private readonly Dictionary<string, string> ownerIdsByActorId =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ActionTargetKey, Queue<PendingActionDamage>> pendingActions = [];
    private readonly List<PendingPeriodicDamage> pendingPeriodicEffects = [];
    private readonly Dictionary<string, NormalizedDamageCandidate> lastSingleEffects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NormalizedDamageCandidate> normalizedCandidates = [];
    private readonly Queue<ParsedLogLine> preEncounterRawLines = new();
    private readonly Dictionary<string, long> targetEffectiveHp =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> sourceDamage =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> ownerDamage =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EffectiveDamageEvent> committedEvents = [];
    private long limitBreakDamage;
    private bool encounterActive;
    internal bool HasActionConfirmation { get; private set; }

    public EffectiveDamageLedger(
        Func<string, string, bool>? includeCombatEvent = null,
        Func<uint, string, bool>? isLimitBreakAction = null)
    {
        this.includeCombatEvent = includeCombatEvent;
        this.isLimitBreakAction = isLimitBreakAction;
    }

    public void StartEncounter(IReadOnlyList<ActPlayerIdentity> identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        lock (syncRoot)
        {
            pendingActions.Clear();
            HasActionConfirmation = false;
            pendingPeriodicEffects.Clear();
            lastSingleEffects.Clear();
            normalizedCandidates.Clear();
            targetEffectiveHp.Clear();
            sourceDamage.Clear();
            ownerDamage.Clear();
            committedEvents.Clear();
            limitBreakDamage = 0;
            partyActorIds.Clear();
            partySource = null;
            partyEntityIds.Clear();
            UpdatePartyActorsUnsafe(identities);
            encounterActive = true;
            foreach (var buffered in preEncounterRawLines)
            {
                ObserveActiveRawLineUnsafe(
                    buffered.Timestamp,
                    buffered.Fields);
            }
            preEncounterRawLines.Clear();
        }
    }

    public void FinishEncounter()
    {
        lock (syncRoot)
        {
            encounterActive = false;
            FlushPeriodicEffectsUnsafe(DateTimeOffset.MaxValue);
            pendingActions.Clear();
            pendingPeriodicEffects.Clear();
            lastSingleEffects.Clear();
            normalizedCandidates.Clear();
            preEncounterRawLines.Clear();
            targetEffectiveHp.Clear();
        }
    }

    public void PrepareFinalSnapshot()
    {
        lock (syncRoot)
        {
            FlushPeriodicEffectsUnsafe(DateTimeOffset.MaxValue);
        }
    }

    public void Reset()
    {
        lock (syncRoot)
        {
            encounterActive = false;
            HasActionConfirmation = false;
            partyActorIds.Clear();
            partySource = null;
            partyEntityIds.Clear();
            ownerIdsByActorId.Clear();
            pendingActions.Clear();
            pendingPeriodicEffects.Clear();
            lastSingleEffects.Clear();
            normalizedCandidates.Clear();
            preEncounterRawLines.Clear();
            targetEffectiveHp.Clear();
            sourceDamage.Clear();
            ownerDamage.Clear();
            committedEvents.Clear();
            limitBreakDamage = 0;
        }
    }

    public void ObserveCombatAction(
        MasterSwing swing,
        IReadOnlyList<ActPlayerIdentity> identities,
        ActPlayerIdentity? attackerIdentity,
        ActPlayerIdentity? victimIdentity)
    {
        ArgumentNullException.ThrowIfNull(swing);
        var sourceId = ResolveTagActorId(swing, "SourceId");
        var targetId = ResolveTagActorId(swing, "TargetId");
        var ownerId = attackerIdentity is not null &&
                      !string.Equals(swing.Attacker, attackerIdentity.Name, StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(swing.Attacker, attackerIdentity.DisplayName, StringComparison.OrdinalIgnoreCase)
            ? FormatActorId(attackerIdentity.EntityId)
            : string.Empty;
        ObserveNormalizedDamage(new NormalizedDamageCandidate(
            swing.Time == default ? DateTimeOffset.Now : new DateTimeOffset(swing.Time),
            sourceId,
            swing.Attacker,
            ownerId,
            targetId,
            swing.Victim,
            swing.AttackType,
            (long)swing.Damage,
            swing.SwingType == (int)FFXIV_ACT_Plugin.Parse.SwingType.DoT && RaidDpsEstimator.IsDamageSwing(swing),
            attackerIdentity is not null,
            victimIdentity is not null,
            swing.Critical,
            swing.Tags.TryGetValue("DirectHit", out var directHit) &&
            string.Equals(directHit?.ToString(), "True", StringComparison.OrdinalIgnoreCase)),
            identities);
    }

    internal void ObserveNormalizedDamage(
        NormalizedDamageCandidate item,
        IReadOnlyList<ActPlayerIdentity> identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        lock (syncRoot)
        {
            if (!encounterActive)
            {
                return;
            }
            UpdatePartyActorsUnsafe(identities);
            FlushPeriodicEffectsUnsafe(item.Timestamp);
            // Direct hits are confirmed by EffectResult. Only simulated DoTs weight a shared tick.
            if (!item.IsPeriodic || item.Amount <= 0 || item.IsPartyTarget)
            {
                return;
            }
            item = ResolveNormalizedSourceIdentity(item, identities);
            if (pendingActions.Values
                .SelectMany(static queue => queue)
                .Any(action => MatchesAction(item, action)))
            {
                return;
            }
            normalizedCandidates.Add(item);
        }
    }

    internal bool Advance(DateTimeOffset timestamp)
    {
        lock (syncRoot)
        {
            if (!encounterActive) return false;
            return FlushPeriodicEffectsUnsafe(timestamp);
        }
    }

    public bool ObserveRawLine(DateTimeOffset timestamp, string rawLine)
        => Observe(new ParsedLogLine(timestamp, rawLine));

    internal bool Observe(in ParsedLogLine line, IReadOnlyList<ActPlayerIdentity>? identities = null)
    {
        var (timestamp, fields) = line;
        if (fields.Length < 2)
        {
            return false;
        }

        lock (syncRoot)
        {
            if (identities is not null) UpdatePartyActorsUnsafe(identities);
            if (fields[0] == "03")
            {
                var changed = encounterActive && FlushPeriodicEffectsUnsafe(timestamp);
                ObserveActorUnsafe(fields);
                return changed;
            }
            if (!encounterActive)
            {
                if (fields[0] is "21" or "22" or "24" or "37")
                {
                    // The raw action callback precedes the first MasterSwing that creates
                    // an ACT encounter, so retain only the tiny window needed to replay it.
                    line.Buffer(preEncounterRawLines, PreEncounterRawLineLifetime);
                }
                return false;
            }
            return ObserveActiveRawLineUnsafe(timestamp, fields);
        }
    }

    public bool TryResolveDamage(ActPlayerIdentity identity, out long damage)
    {
        ArgumentNullException.ThrowIfNull(identity);
        lock (syncRoot)
        {
            damage = ownerDamage.GetValueOrDefault(FormatActorId(identity.EntityId));
            return encounterActive;
        }
    }

    public bool TryResolveLimitBreakDamage(out long damage)
    {
        lock (syncRoot)
        {
            damage = limitBreakDamage;
            // Without action metadata, only ACT can supply the Limit Break total.
            return encounterActive && isLimitBreakAction is not null;
        }
    }

    internal EffectiveDamageLedgerSnapshot GetSnapshot()
    {
        lock (syncRoot)
        {
            FlushPeriodicEffectsUnsafe(DateTimeOffset.MaxValue);
            return new EffectiveDamageLedgerSnapshot(
                sourceDamage.Values.Sum(),
                ownerDamage.Values.Sum(),
                new Dictionary<string, long>(sourceDamage, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, long>(ownerDamage, StringComparer.OrdinalIgnoreCase));
        }
    }

    internal int CopyCommittedEvents(int cursor, List<EffectiveDamageEvent> target)
    {
        lock (syncRoot)
        {
            target.Clear();
            for (var i = Math.Max(0, cursor); i < committedEvents.Count; i++) target.Add(committedEvents[i]);
            return committedEvents.Count;
        }
    }

    private void ObserveActorUnsafe(IReadOnlyList<string> fields)
    {
        if (fields.Count < 7 || !IsActorId(fields[2]))
        {
            return;
        }
        var actorId = NormalizeActorId(fields[2]);
        if (IsActorId(fields[6]))
        {
            ownerIdsByActorId[actorId] = NormalizeActorId(fields[6]);
        }
        else
        {
            ownerIdsByActorId.Remove(actorId);
        }
    }

    private bool ObserveActiveRawLineUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        var periodicChanged = FlushPeriodicEffectsUnsafe(timestamp);
        if (fields[0] is "21" or "22")
            QueueActionEffectsUnsafe(timestamp, fields);
        else if (fields[0] == "30" && pendingPeriodicEffects.Count != 0)
            ObservePeriodicRemovalUnsafe(timestamp, fields);
        var lineChanged = fields[0] switch
        {
            "24" => ObservePeriodicEffectUnsafe(timestamp, fields),
            "37" => ObserveEffectResultUnsafe(fields),
            _ => false,
        };
        return periodicChanged || lineChanged;
    }

    private void QueueActionEffectsUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 46)
        {
            return;
        }

        var sourceId = NormalizeActorId(fields[2]);
        var targetId = NormalizeActorId(fields[6]);
        var ownerId = fields.Count > 46 && IsActorId(fields[46])
            ? NormalizeActorId(fields[46])
            : ownerIdsByActorId.GetValueOrDefault(sourceId, string.Empty);
        if (!IsPartyOwnedUnsafe(sourceId, ownerId))
        {
            return;
        }

        var actionId = uint.TryParse(
            fields[4],
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out var parsedActionId)
            ? parsedActionId
            : 0u;
        var isLimitBreak = isLimitBreakAction?.Invoke(actionId, fields[5]) == true;

        var packetId = NormalizePacketId(fields[44]);
        var key = new ActionTargetKey(packetId, targetId);
        if (!pendingActions.TryGetValue(key, out var queue))
        {
            queue = new Queue<PendingActionDamage>();
            pendingActions.Add(key, queue);
        }

        for (var effectIndex = 8; effectIndex < 24; effectIndex += 2)
        {
            if (!FfxivActionEffectDecoder.TryDecodeDamage(
                    fields[effectIndex],
                    fields[effectIndex + 1],
                    out var amount,
                    out var critical,
                    out var directHit) || amount <= 0)
            {
                continue;
            }

            var pending = new PendingActionDamage(
                timestamp,
                sourceId,
                fields[3],
                ownerId,
                targetId,
                fields[7],
                fields[5],
                amount,
                ParseDecimalLong(fields[24]),
                critical,
                directHit,
                isLimitBreak);
            queue.Enqueue(pending);
            RemoveMatchingNormalizedCandidateUnsafe(pending);
        }

        if (queue.Count == 0)
        {
            pendingActions.Remove(key);
        }
    }

    private bool ObserveEffectResultUnsafe(IReadOnlyList<string> fields)
    {
        if (fields.Count < 6 ||
            !long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var resultHp))
        {
            return false;
        }

        var key = new ActionTargetKey(
            NormalizePacketId(fields[4]),
            NormalizeActorId(fields[2]));
        if (!pendingActions.TryGetValue(key, out var queue) || queue.Count == 0)
        {
            return false;
        }

        var item = queue.Dequeue();
        HasActionConfirmation = true;
        if (queue.Count == 0)
        {
            pendingActions.Remove(key);
        }

        var currentHp = ResolveTargetEffectiveHpUnsafe(item.TargetId, item.TargetCurrentHp);
        var effectiveDamage = resultHp <= 1
            ? Math.Min(item.Amount, Math.Max(0, currentHp))
            : item.Amount;
        // A one-HP boss floor has no remaining effective-damage budget. Keeping
        // the locally derived zero prevents later actions from receiving that HP twice.
        targetEffectiveHp[item.TargetId] = resultHp <= 1
            ? Math.Max(0, currentHp - effectiveDamage)
            : resultHp;
        // Limit Break reduces target HP like any other hit, but its damage belongs to
        // the synthetic Limit Break row rather than the casting player's personal DPS/rDPS.
        if (item.IsLimitBreak)
        {
            if (effectiveDamage > 0 && IncludesEventUnsafe(item.SourceId, item.OwnerId, item.TargetId))
            {
                limitBreakDamage += effectiveDamage;
                committedEvents.Add(new(item.Timestamp, item.SourceId, item.SourceName, item.OwnerId,
                    item.TargetId, item.TargetName, item.AbilityName, effectiveDamage, item.Critical,
                    item.DirectHit, IsPeriodic: false, IsLimitBreak: true));
            }
            return effectiveDamage > 0;
        }
        AddDamageUnsafe(new EffectiveDamageEvent(
            item.Timestamp,
            item.SourceId,
            item.SourceName,
            item.OwnerId,
            item.TargetId,
            item.TargetName,
            item.AbilityName,
            effectiveDamage,
            item.Critical,
            item.DirectHit,
            IsPeriodic: false));
        return effectiveDamage > 0;
    }

    private bool ObservePeriodicEffectUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 20 ||
            !long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rawAmount))
        {
            return false;
        }

        if (!string.Equals(fields[4], "DoT", StringComparison.Ordinal))
        {
            return false;
        }

        var targetId = NormalizeActorId(fields[2]);
        var targetName = fields[3];
        var targetCurrentHp = ParseDecimalLong(fields[7]);
        var currentHp = ResolveTargetEffectiveHpUnsafe(targetId, targetCurrentHp);
        var rawEffectiveDamage = Math.Min(Math.Max(0, rawAmount), Math.Max(0, currentHp));
        targetEffectiveHp[targetId] = Math.Max(0, currentHp - rawEffectiveDamage);

        var taggedSource = ParsedLogLine.HasPeriodicSource(fields[5]) ? NormalizeActorId(fields[17]) : string.Empty;
        var tick = new PendingPeriodicDamage(
            timestamp,
            targetId,
            targetName,
            rawEffectiveDamage,
            IsLethal: currentHp > 0 && currentHp == targetCurrentHp && rawEffectiveDamage == currentHp,
            ConfirmsSharedDamageTime: taggedSource.Length == 0 && targetCurrentHp is not <= 1 &&
                !partyActorIds.Contains(targetId),
            taggedSource, fields[18], rawAmount);
        // Consume HP in wire order, but match explicit ticks before the pool at the same instant.
        var pool = taggedSource.Length == 0 ? -1 : pendingPeriodicEffects.FindIndex(other =>
            other.Timestamp == timestamp && other.TargetId == targetId && other.TaggedSource.Length == 0);
        if (pool >= 0) pendingPeriodicEffects.Insert(pool, tick);
        else pendingPeriodicEffects.Add(tick);
        return rawEffectiveDamage > 0;
    }

    private void ObservePeriodicRemovalUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 9) return;
        foreach (var tick in pendingPeriodicEffects)
        {
            if (!tick.IsLethal || tick.Timestamp != timestamp || tick.TargetId.Length == 0 ||
                !tick.TargetId.Equals(fields[7], StringComparison.OrdinalIgnoreCase)) continue;
            if (++tick.Removals > 1)
            {
                tick.RemovedEffect = null;
                continue;
            }
            // Death can clear the effect before ACT emits its final estimate. The raw
            // tick's source field may belong to an unrelated status on the same target.
            if (lastSingleEffects.TryGetValue(tick.TargetId, out var previous) &&
                timestamp > previous.Timestamp && timestamp - previous.Timestamp <= PreviousTickLifetime &&
                previous.SourceId.Equals(fields[5], StringComparison.OrdinalIgnoreCase) &&
                RaidDpsEstimator.NormalizePeriodicEffectName(previous.AbilityName) ==
                RaidDpsEstimator.NormalizePeriodicEffectName(fields[3]))
                tick.RemovedEffect = previous;
        }
    }

    private bool FlushPeriodicEffectsUnsafe(DateTimeOffset beforeTimestamp)
    {
        var force = beforeTimestamp == DateTimeOffset.MaxValue;
        var changed = false;
        for (var i = 0; i < pendingPeriodicEffects.Count;)
        {
            var item = pendingPeriodicEffects[i];
            if (!force && beforeTimestamp - item.Timestamp <= NormalizedCandidateLifetime)
            {
                i++;
                continue;
            }
            pendingPeriodicEffects.RemoveAt(i);
            changed |= CommitPeriodicEffectUnsafe(item);
        }
        // Ticks and their source estimates age out together. Match before expiring either.
        if (!force && normalizedCandidates.Count != 0) PruneNormalizedCandidatesUnsafe(beforeTimestamp);
        return changed;
    }

    private bool CommitPeriodicEffectUnsafe(PendingPeriodicDamage periodic)
    {
        var candidates = normalizedCandidates
            .Where(item =>
                item.Timestamp == periodic.Timestamp &&
                EquivalentActor(
                    item.TargetId,
                    item.TargetName,
                    periodic.TargetId,
                    periodic.TargetName))
            .ToArray();
        if (periodic.TaggedSource.Length != 0)
        {
            var tagged = candidates.FirstOrDefault(item =>
                item.SourceId == periodic.TaggedSource && item.Amount == periodic.RawAmount);
            if (tagged is null)
            {
                var owner = ownerIdsByActorId.GetValueOrDefault(periodic.TaggedSource, string.Empty);
                if (!IsPartyOwnedUnsafe(periodic.TaggedSource, owner) || partyActorIds.Contains(periodic.TargetId))
                    return false;
                var count = committedEvents.Count;
                AddDamageUnsafe(new(periodic.Timestamp, periodic.TaggedSource, periodic.SourceName, owner,
                    periodic.TargetId, periodic.TargetName, "DoT", periodic.RawEffectiveDamage, false, false, true));
                return count != committedEvents.Count;
            }
            candidates = [tagged];
        }
        foreach (var candidate in candidates)
        {
            normalizedCandidates.Remove(candidate);
        }

        if (candidates.Length == 1 && !periodic.IsLethal && periodic.RawEffectiveDamage > 0 &&
            candidates[0].IsPartyOwned && IsActorId(candidates[0].SourceId))
            lastSingleEffects[periodic.TargetId] = candidates[0];
        else
            lastSingleEffects.Remove(periodic.TargetId);

        if (candidates.Length == 0)
        {
            if (periodic.RemovedEffect is not { } previous) return false;
            candidates = [previous with
            {
                Timestamp = periodic.Timestamp, TargetId = periodic.TargetId, TargetName = periodic.TargetName,
                Amount = periodic.RawEffectiveDamage, Critical = false, DirectHit = false,
            }];
        }

        var normalizedTotal = candidates.Sum(static item => Math.Max(0, item.Amount));
        if (normalizedTotal <= 0 || periodic.RawEffectiveDamage <= 0)
        {
            return false;
        }
        // ACT estimates the relative contribution of each effect. The server owns the total.
        long weight = 0;
        long assigned = 0;
        var previousCount = committedEvents.Count;
        foreach (var item in candidates)
        {
            weight += item.Amount;
            var cumulative = (long)((decimal)weight * periodic.RawEffectiveDamage / normalizedTotal);
            var effectiveAmount = cumulative - assigned;
            assigned = cumulative;
            // Other players share the same tick but their portion is not party damage.
            if (!item.IsPartyOwned) continue;
            AddDamageUnsafe(new EffectiveDamageEvent(
                item.Timestamp,
                item.SourceId,
                item.SourceName,
                item.OwnerId,
                item.TargetId,
                item.TargetName,
                item.AbilityName,
                effectiveAmount,
                item.Critical,
                item.DirectHit,
                IsPeriodic: true,
                ConfirmsSharedDamageTime: periodic.ConfirmsSharedDamageTime));
        }
        return committedEvents.Count != previousCount;
    }

    private void RemoveMatchingNormalizedCandidateUnsafe(PendingActionDamage action)
    {
        var candidate = normalizedCandidates.FirstOrDefault(item => MatchesAction(item, action));
        if (candidate is not null)
        {
            normalizedCandidates.Remove(candidate);
        }
    }

    private static bool MatchesAction(
        NormalizedDamageCandidate candidate,
        PendingActionDamage action)
        => candidate.Timestamp == action.Timestamp &&
           candidate.Amount == action.Amount &&
           EquivalentActor(
               candidate.SourceId,
               candidate.SourceName,
               action.SourceId,
               action.SourceName) &&
           EquivalentActor(
               candidate.TargetId,
               candidate.TargetName,
               action.TargetId,
               action.TargetName) &&
           string.Equals(
               candidate.AbilityName,
               action.AbilityName,
               StringComparison.OrdinalIgnoreCase);

    private long ResolveTargetEffectiveHpUnsafe(string targetId, long? observedCurrentHp)
    {
        if (targetEffectiveHp.TryGetValue(targetId, out var currentHp))
        {
            return currentHp;
        }
        currentHp = Math.Max(0, observedCurrentHp ?? 0);
        targetEffectiveHp[targetId] = currentHp;
        return currentHp;
    }

    private void AddDamageUnsafe(EffectiveDamageEvent item)
    {
        // Consume target HP before filtering the attribution: an excluded party
        // member can still reduce the HP available for the next included hit.
        if (item.Amount <= 0 || !IncludesEventUnsafe(item.SourceId, item.OwnerId, item.TargetId))
        {
            return;
        }
        var sourceKey = ActorKey(item.SourceId, item.SourceName);
        var ownerKey = !string.IsNullOrWhiteSpace(item.OwnerId)
            ? NormalizeActorId(item.OwnerId)
            : sourceKey;
        sourceDamage[sourceKey] = sourceDamage.GetValueOrDefault(sourceKey) + item.Amount;
        ownerDamage[ownerKey] = ownerDamage.GetValueOrDefault(ownerKey) + item.Amount;
        // Downstream metrics consume this immutable decision instead of reclassifying
        // the parser swing and silently diverging from the authoritative totals.
        committedEvents.Add(item);
    }

    private bool IncludesEventUnsafe(string sourceId, string ownerId, string targetId)
        => includeCombatEvent?.Invoke(
            string.IsNullOrWhiteSpace(ownerId) ? sourceId : ownerId,
            ownerIdsByActorId.GetValueOrDefault(targetId, targetId)) ?? true;

    private void UpdatePartyActorsUnsafe(IReadOnlyList<ActPlayerIdentity> identities)
    {
        if (ReferenceEquals(partySource, identities)) return;
        partySource = identities;
        foreach (var identity in identities)
        {
            if (identity.EntityId == 0 || !partyEntityIds.Add(identity.EntityId))
            {
                continue;
            }
            var actorId = FormatActorId(identity.EntityId);
            partyActorIds.Add(actorId);
        }
    }

    private bool IsPartyOwnedUnsafe(string sourceId, string ownerId)
        => partyActorIds.Contains(sourceId) ||
           !string.IsNullOrWhiteSpace(ownerId) && partyActorIds.Contains(ownerId);

    private static NormalizedDamageCandidate ResolveNormalizedSourceIdentity(
        NormalizedDamageCandidate item,
        IReadOnlyList<ActPlayerIdentity> identities)
    {
        if (!string.IsNullOrWhiteSpace(item.SourceId))
        {
            return item;
        }

        var identity = ActPlayerIdentityResolver.Resolve(identities, item.SourceName);
        if (identity?.EntityId is null or 0)
        {
            return item;
        }

        // Simulated periodic swings can omit SourceId even though ACT has already
        // resolved the player name. Use the party identity so owner totals remain
        // addressable by the entity ID consumed by TryResolveDamage.
        return item with { SourceId = FormatActorId(identity.EntityId) };
    }

    private void PruneNormalizedCandidatesUnsafe(DateTimeOffset timestamp)
        => normalizedCandidates.RemoveAll(item => timestamp - item.Timestamp > NormalizedCandidateLifetime);

    private static bool EquivalentActor(
        string leftId,
        string leftName,
        string rightId,
        string rightName)
    {
        if (!string.IsNullOrWhiteSpace(leftId) && !string.IsNullOrWhiteSpace(rightId))
        {
            return string.Equals(leftId, rightId, StringComparison.OrdinalIgnoreCase);
        }
        return !string.IsNullOrWhiteSpace(leftName) &&
               !string.IsNullOrWhiteSpace(rightName) &&
               string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase);
    }

    private static long? ParseDecimalLong(string value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static string ResolveTagActorId(MasterSwing swing, string key)
        => swing.Tags.TryGetValue(key, out var value)
            ? NormalizeActorId(value?.ToString())
            : string.Empty;

    private static bool IsActorId(string value)
        => value.Length == 8 && uint.TryParse(
            value,
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out var actorId) && actorId != 0;

    private static string ActorKey(string actorId, string actorName)
        => !string.IsNullOrWhiteSpace(actorId)
            ? NormalizeActorId(actorId)
            : $"name:{actorName.Trim().ToUpperInvariant()}";

    private static string NormalizeActorId(string? value)
        => uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var actorId) && actorId != 0
            ? FormatActorId(actorId)
            : string.Empty;

    private static string NormalizePacketId(string value)
        => value.Trim().ToUpperInvariant();

    private static string FormatActorId(uint actorId)
        => actorId == 0 ? string.Empty : actorId.ToString("X8", CultureInfo.InvariantCulture);

    private readonly record struct ActionTargetKey(string PacketId, string TargetId);

    private sealed record PendingActionDamage(
        DateTimeOffset Timestamp,
        string SourceId,
        string SourceName,
        string OwnerId,
        string TargetId,
        string TargetName,
        string AbilityName,
        long Amount,
        long? TargetCurrentHp,
        bool Critical,
        bool DirectHit,
        bool IsLimitBreak);

    private sealed record PendingPeriodicDamage(
        DateTimeOffset Timestamp,
        string TargetId,
        string TargetName,
        long RawEffectiveDamage,
        bool IsLethal,
        bool ConfirmsSharedDamageTime,
        string TaggedSource,
        string SourceName,
        long RawAmount)
    {
        public int Removals { get; set; }
        public NormalizedDamageCandidate? RemovedEffect { get; set; }
    }
}

internal sealed record NormalizedDamageCandidate(
    DateTimeOffset Timestamp,
    string SourceId,
    string SourceName,
    string OwnerId,
    string TargetId,
    string TargetName,
    string AbilityName,
    long Amount,
    bool IsPeriodic,
    bool IsPartyOwned,
    bool IsPartyTarget,
    bool Critical = false,
    bool DirectHit = false);

internal sealed record EffectiveDamageEvent(
    DateTimeOffset Timestamp,
    string SourceId,
    string SourceName,
    string OwnerId,
    string TargetId,
    string TargetName,
    string AbilityName,
    long Amount,
    bool Critical,
    bool DirectHit,
    bool IsPeriodic,
    bool IsLimitBreak = false,
    bool ConfirmsSharedDamageTime = false);

internal sealed record EffectiveDamageLedgerSnapshot(
    long SourceDamage,
    long OwnerDamage,
    IReadOnlyDictionary<string, long> SourceTotals,
    IReadOnlyDictionary<string, long> OwnerTotals);
