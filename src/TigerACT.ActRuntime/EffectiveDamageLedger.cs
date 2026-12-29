using Advanced_Combat_Tracker;
using System.Globalization;
using static TigerACT.ActRuntime.ParsedLogLine;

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
    private readonly Func<uint, string?>? resolveStatusName;
    private readonly bool waitForPlayerIdentity;
    private PeriodicEffectTracker? damageEffects;
    private IReadOnlyList<ActPlayerIdentity>? partySource;
    private readonly HashSet<uint> currentPlayers = [];
    private readonly Dictionary<uint, ActPlayerIdentity> observedPlayers = [];
    private readonly Dictionary<uint, List<EffectiveDamageEvent>> waitingForIdentity = [];
    private readonly ActorOwnership owners = new();
    private readonly PendingActionQueue<PendingActionDamage> pendingActions = new();
    private readonly List<PendingPeriodicDamage> pendingPeriodicEffects = [];
    private readonly Dictionary<string, NormalizedDamageCandidate> lastSingleEffects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NormalizedDamageCandidate> normalizedCandidates = [];
    private readonly Queue<ParsedLogLine> preEncounterRawLines = new();
    private readonly Dictionary<uint, (long Hp, bool Snapshot, DateTimeOffset Time)> targetEffectiveHp = [];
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
        Func<uint, string, bool>? isLimitBreakAction = null,
        Func<uint, string?>? resolveStatusName = null,
        bool waitForPlayerIdentity = false)
    {
        this.includeCombatEvent = includeCombatEvent;
        this.isLimitBreakAction = isLimitBreakAction;
        this.resolveStatusName = resolveStatusName;
        this.waitForPlayerIdentity = waitForPlayerIdentity;
    }

    internal void SetPeriodicEffects(PeriodicEffectTracker? effects)
    {
        lock (syncRoot) damageEffects = effects;
    }

    public void StartEncounter(IReadOnlyList<ActPlayerIdentity> identities, ActorOwnership? knownOwners = null)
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
            currentPlayers.Clear();
            observedPlayers.Clear();
            waitingForIdentity.Clear();
            partySource = null;
            UpdatePartyActorsUnsafe(identities);
            if (knownOwners is not null) owners.CopyFrom(knownOwners);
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
            FlushPeriodicEffectsUnsafe(DateTimeOffset.MaxValue);
            damageEffects?.Clear();
            currentPlayers.Clear();
            partySource = null;
            waitingForIdentity.Clear();
            pendingActions.Clear();
            pendingPeriodicEffects.Clear();
            lastSingleEffects.Clear();
            normalizedCandidates.Clear();
            preEncounterRawLines.Clear();
            targetEffectiveHp.Clear();
        }
    }

    public void PrepareFinalSnapshot(IReadOnlyList<ActPlayerIdentity>? identities = null)
    {
        lock (syncRoot)
        {
            if (identities is not null) UpdatePartyActorsUnsafe(identities);
            FlushPeriodicEffectsUnsafe(DateTimeOffset.MaxValue);
        }
    }

    public void Reset()
    {
        lock (syncRoot)
        {
            encounterActive = false;
            HasActionConfirmation = false;
            currentPlayers.Clear();
            observedPlayers.Clear();
            waitingForIdentity.Clear();
            partySource = null;
            owners.Clear();
            damageEffects?.Clear();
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
            if (owners.IsCompanion(item.SourceId))
                item = item with { IsPartyOwned = false, OwnerId = string.Empty };
            if (pendingActions.Hits.Any(action => MatchesAction(item, action)))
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

    internal bool NeedsStatusList(DateTimeOffset timestamp)
    {
        lock (syncRoot)
            return damageEffects is not null && (encounterActive
                ? damageEffects.AwaitingSnapshot(timestamp)
                : preEncounterRawLines.Any(static line => line.Fields[0] == "24"));
    }

    // Most status lists only refresh HP. Avoid splitting every status and duration on the hot path.
    internal void ObserveStatusHp(DateTimeOffset timestamp, ReadOnlySpan<char> line)
    {
        Span<Range> fields = stackalloc Range[8];
        if (line.Split(fields, '|') < 7) return;
        lock (syncRoot)
            if (encounterActive) ObservePlayerHpUnsafe(timestamp, line[fields[2]], line[fields[5]], line[fields[6]]);
    }

    internal long? HpBeforeTick(string[] fields)
    {
        lock (syncRoot) return ResolveTickHpUnsafe(FullActorIdOrZero(fields[2]), ParseDecimalLong(fields[7]));
    }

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
                owners.ObserveSpawn(fields);
                if (encounterActive && fields.Length >= 13)
                {
                    var actor = FullActorIdOrZero(fields[2]);
                    if (ActorOwnership.IsPlayer(actor) && ParseDecimalLong(fields[11]) is > 0 and { } hp)
                        targetEffectiveHp[actor] = (hp, true, timestamp);
                }
                return changed;
            }
            if (!encounterActive)
            {
                if (fields[0] is "21" or "22" or "24" or "37" ||
                    damageEffects is not null && fields[0] is "26" or "30" or "25" or "38")
                {
                    // The raw action callback precedes the first MasterSwing that creates
                    // an ACT encounter, so retain only the tiny window needed to replay it.
                    line.Buffer(preEncounterRawLines, PreEncounterRawLineLifetime, damageEffects);
                }
                return false;
            }
            return ObserveActiveRawLineUnsafe(line);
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

    private bool ObserveActiveRawLineUnsafe(in ParsedLogLine line)
    {
        var (timestamp, fields) = line;
        var periodicChanged = FlushPeriodicEffectsUnsafe(timestamp);
        if (fields[0] is "26" or "30" or "25") damageEffects?.Observe(timestamp, fields);
        if (fields[0] is "21" or "22")
            QueueActionEffectsUnsafe(line);
        else if (fields[0] == "30" && pendingPeriodicEffects.Count != 0)
            ObservePeriodicRemovalUnsafe(timestamp, fields);
        else if (fields[0] == "38" && fields.Length >= 7)
        {
            ObservePlayerHpUnsafe(timestamp, fields[2], fields[5], fields[6]);
            if (damageEffects?.RecoverSnapshot(timestamp, fields, resolveStatusName) is { } recovered)
                AttachPeriodicShares(recovered.Tick.Time, fields[2], recovered.Shares);
        }
        var lineChanged = fields[0] switch
        {
            "24" => ObservePeriodicEffectUnsafe(timestamp, fields),
            "37" => ObserveEffectResultUnsafe(timestamp, fields),
            _ => false,
        };
        return periodicChanged || lineChanged;
    }

    private void QueueActionEffectsUnsafe(in ParsedLogLine line)
    {
        if (line.Action is not { Target: not null } action) return;
        if (action.DamageHitCount > 0) QueueDirectionUnsafe(line, action, counter: false);
        if (action.HasCounter) QueueDirectionUnsafe(line, action, counter: true);
    }

    private void QueueDirectionUnsafe(in ParsedLogLine line, DecodedNetworkAction action, bool counter)
    {
        var damage = action.ResolveDamage(line.Fields, owners, counter);
        var key = damage.Target;
        // The party snapshot can change between the action and its delayed result.
        var credit = SelectCreditUnsafe(damage.SourceId, damage.OwnerId, key.TargetId, out var owned);
        if (!owned && !owners.IsCompanion(damage.SourceId)) return;

        var isLimitBreak = !counter && isLimitBreakAction?.Invoke(damage.ActionId ?? 0, damage.ActionName) == true;
        var maxHp = ActorOwnership.IsPlayer(FullActorIdOrZero(key.TargetId)) ? ParseDecimalLong(damage.TargetMaxHp) ?? 0 : 0;
        var queue = pendingActions.ForTarget(key);
        foreach (var hit in action.Effects)
        {
            if (!hit.IsOutgoingDamage || hit.IsCounter != counter) continue;
            var pending = new PendingActionDamage(
                line.Timestamp, damage.SourceId, damage.SourceName, damage.OwnerId, key.TargetId,
                damage.TargetName, damage.ActionName, hit.Amount, damage.TargetCurrentHp, maxHp,
                hit.Critical, hit.DirectHit, isLimitBreak, credit);
            queue.Enqueue(pending);
            RemoveMatchingNormalizedCandidateUnsafe(pending);
        }
    }

    private bool ObserveEffectResultUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (pendingActions.Confirm(fields, out var resultHp) is not { } item)
        {
            // Healing and other non-damage actions also report the player's new HP.
            if (fields.Count >= 6 && resultHp > 1 && ActorOwnership.IsPlayer(FullActorIdOrZero(fields[2])))
                targetEffectiveHp[FullActorIdOrZero(fields[2])] = (resultHp, false, timestamp);
            return false;
        }
        var target = FullActorIdOrZero(item.TargetId);
        var currentHp = targetEffectiveHp.TryGetValue(target, out var state) ? state.Hp : item.TargetCurrentHp ?? 0;
        if (resultHp <= 1 && state.Time < item.Timestamp && item.TargetCurrentHp is { } reported &&
            IsPlayerRegenStep(target, currentHp, reported, item.TargetMaxHp))
            currentHp = reported;
        var effectiveDamage = resultHp <= 1
            ? Math.Min(item.Amount, Math.Max(0, currentHp))
            : item.Amount;
        // A one-HP boss floor has no remaining effective-damage budget. Keeping
        // the locally derived zero prevents later actions from receiving that HP twice.
        targetEffectiveHp[target] = (resultHp <= 1 ? Math.Max(0, currentHp - effectiveDamage) : resultHp, false, timestamp);
        HasActionConfirmation = true;
        // Companions and filtered hits still consume their share of target HP.
        if (item.Credit == false) return false;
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
            IsPeriodic: false, IsLimitBreak: item.IsLimitBreak, ConfirmedAt: timestamp, LateOwner: item.Credit is null));
        return effectiveDamage > 0;
    }

    private bool ObservePeriodicEffectUnsafe(DateTimeOffset timestamp, string[] fields)
    {
        if (fields.Length < 19 ||
            !long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rawAmount))
        {
            return false;
        }

        if (!string.Equals(fields[4], "DoT", StringComparison.Ordinal))
        {
            damageEffects?.ObserveConcurrentHeal(timestamp, fields);
            return false;
        }

        var targetId = NormalizeActorId(fields[2]);
        var target = FullActorIdOrZero(targetId);
        var targetName = fields[3];
        var targetCurrentHp = ParseDecimalLong(fields[7]);
        var before = ResolveTickHpUnsafe(target, targetCurrentHp);
        var currentHp = before ?? 0;
        var rawEffectiveDamage = Math.Min(Math.Max(0, rawAmount), Math.Max(0, currentHp));
        targetEffectiveHp[target] = (Math.Max(0, currentHp - rawEffectiveDamage), false, timestamp);

        uint.TryParse(fields[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var statusId);
        var taggedSource = statusId != 0 ? NormalizeActorId(fields[17]) : string.Empty;
        var tick = new PendingPeriodicDamage(
            timestamp,
            targetId,
            targetName,
            rawEffectiveDamage,
            IsLethal: currentHp > 0 && currentHp == targetCurrentHp && rawEffectiveDamage == currentHp,
            ConfirmsDamageTime: targetCurrentHp is not <= 1,
            taggedSource, fields[18], rawAmount, statusId, MissingHp: before is null);
        if (taggedSource.Length > 0)
        {
            tick.TaggedOwner = owners.OwnerOf(taggedSource);
            tick.CreditTagged = SelectCreditUnsafe(taggedSource, tick.TaggedOwner, targetId, out _);
        }
        else if (statusId == 0 && rawAmount > 0 && damageEffects is not null)
        {
            if (damageEffects.DamageShares(targetId, timestamp) is { } shares) CaptureSharesUnsafe(tick, shares);
            else damageEffects.AwaitSnapshot(timestamp, fields, before);
        }
        // Consume HP in wire order, but match explicit ticks before the pool at the same instant.
        var pool = taggedSource.Length == 0 ? -1 : pendingPeriodicEffects.FindIndex(other =>
            other.Timestamp == timestamp && other.TargetId == targetId && other.TaggedSource.Length == 0);
        if (pool >= 0) pendingPeriodicEffects.Insert(pool, tick);
        else pendingPeriodicEffects.Add(tick);
        return rawEffectiveDamage > 0;
    }

    internal void AttachPeriodicShares(DateTimeOffset time, string target, List<PeriodicDamageShare> shares)
    {
        lock (syncRoot)
        {
            var tick = pendingPeriodicEffects.FindLast(item => item.Timestamp == time && item.StatusId == 0 &&
                item.TargetId.Equals(target, StringComparison.OrdinalIgnoreCase) && item.ActiveEffects is null);
            if (tick is not null) CaptureSharesUnsafe(tick, shares);
        }
    }

    private void CaptureSharesUnsafe(PendingPeriodicDamage tick, List<PeriodicDamageShare> shares)
    {
        // Keep every weight, including other players' shares, before applying the roster filter.
        tick.ActiveEffects = new NormalizedDamageCandidate[shares.Count];
        for (var i = 0; i < shares.Count; i++)
        {
            var share = shares[i];
            var owner = owners.OwnerOf(share.SourceId);
            var credit = SelectCreditUnsafe(share.SourceId, owner, tick.TargetId, out _);
            tick.ActiveEffects[i] = new(tick.Timestamp, share.SourceId, share.SourceName, owner, tick.TargetId,
                tick.TargetName, share.Action, share.Weight, true, credit, false, share.Critical, share.DirectHit);
        }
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
                if (periodic.CreditTagged == false) return false;
                var count = committedEvents.Count;
                var action = resolveStatusName?.Invoke(periodic.StatusId);
                AddDamageUnsafe(new(periodic.Timestamp, periodic.TaggedSource, periodic.SourceName, periodic.TaggedOwner,
                    periodic.TargetId, periodic.TargetName, string.IsNullOrWhiteSpace(action) ? "DoT" : action,
                    periodic.RawEffectiveDamage, false, false, true,
                    ConfirmedAt: periodic.ConfirmsDamageTime ? periodic.Timestamp : null, LateOwner: periodic.CreditTagged is null));
                return count != committedEvents.Count;
            }
            normalizedCandidates.Remove(tagged);
            if (periodic.CreditTagged == false) return false;
            candidates = [tagged with { OwnerId = periodic.TaggedOwner, IsPartyOwned = periodic.CreditTagged }];
        }
        else
        {
            foreach (var candidate in candidates) normalizedCandidates.Remove(candidate);
        }
        if (periodic.ActiveEffects is { } tracked) candidates = tracked;

        if (candidates.Length == 1 && !periodic.IsLethal && periodic.RawEffectiveDamage > 0 &&
            candidates[0].IsPartyOwned == true && FullActorIdOrZero(candidates[0].SourceId) != 0)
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
        var split = new PeriodicDamageSplit(periodic.RawEffectiveDamage, normalizedTotal);
        var previousCount = committedEvents.Count;
        foreach (var item in candidates)
        {
            var effectiveAmount = split.Take(item.Amount);
            // Other players share the same tick but their portion is not party damage.
            if (item.IsPartyOwned == false) continue;
            if (periodic.ActiveEffects is null && periodic.TaggedSource.Length == 0 &&
                !IncludesEventUnsafe(item.SourceId, item.OwnerId, item.TargetId)) continue;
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
                ConfirmsSharedDamageTime: periodic.ConfirmsDamageTime && periodic.TaggedSource.Length == 0,
                ConfirmedAt: periodic.ConfirmsDamageTime ? periodic.Timestamp : null,
                LateOwner: item.IsPartyOwned is null));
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

    private long? ResolveTickHpUnsafe(uint id, long? reported)
    {
        // An effect result in the current batch is newer than the tick's client-side HP.
        // After a player status snapshot, the next tick can include passive regeneration.
        if (!targetEffectiveHp.TryGetValue(id, out var state)) return reported;
        return state.Snapshot ? reported ?? state.Hp : state.Hp;
    }

    private void ObservePlayerHpUnsafe(DateTimeOffset timestamp, ReadOnlySpan<char> actor,
        ReadOnlySpan<char> current, ReadOnlySpan<char> maximum)
    {
        if (actor.Length != 8 || !uint.TryParse(actor, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ||
            !ActorOwnership.IsPlayer(id) || !long.TryParse(current, CultureInfo.InvariantCulture, out var hp) ||
            !long.TryParse(maximum, CultureInfo.InvariantCulture, out var max) || hp < 0 || max <= 0 || hp > max) return;
        // A spawn between a tick and its status list can supply the missing pre-hit HP.
        if (targetEffectiveHp.TryGetValue(id, out var before) && before.Snapshot && before.Hp > hp)
        {
            for (var i = pendingPeriodicEffects.Count - 1; i >= 0; i--)
            {
                var tick = pendingPeriodicEffects[i];
                if (!tick.MissingHp || timestamp < tick.Timestamp || timestamp - tick.Timestamp > PeriodicEffectTracker.SnapshotGrace ||
                    !actor.Equals(tick.TargetId, StringComparison.OrdinalIgnoreCase) || before.Hp - hp != tick.RawAmount) continue;
                pendingPeriodicEffects[i] = tick with { RawEffectiveDamage = tick.RawAmount, MissingHp = false };
                break;
            }
        }
        targetEffectiveHp[id] = (hp, true, timestamp);
    }

    private void AddDamageUnsafe(EffectiveDamageEvent item)
    {
        if (item.Amount <= 0)
        {
            return;
        }
        var sourceKey = ActorKey(item.SourceId, item.SourceName);
        var ownerKey = !string.IsNullOrWhiteSpace(item.OwnerId)
            ? NormalizeActorId(item.OwnerId)
            : sourceKey;
        if (item.LateOwner)
        {
            var id = FullActorIdOrZero(ownerKey);
            if (!currentPlayers.Contains(id))
            {
                if (!waitingForIdentity.TryGetValue(id, out var earlier)) waitingForIdentity[id] = earlier = [];
                earlier.Add(item);
                return;
            }
            if (!IncludesEventUnsafe(item.SourceId, item.OwnerId, item.TargetId)) return;
        }
        if (item.IsLimitBreak)
        {
            limitBreakDamage += item.Amount;
            committedEvents.Add(item);
            return;
        }
        sourceDamage[sourceKey] = sourceDamage.GetValueOrDefault(sourceKey) + item.Amount;
        ownerDamage[ownerKey] = ownerDamage.GetValueOrDefault(ownerKey) + item.Amount;
        // Downstream metrics consume this immutable decision instead of reclassifying
        // the parser swing and silently diverging from the authoritative totals.
        committedEvents.Add(item);
    }

    // The observed list can contain opponents. Only the roster policy knows who is friendly.
    private bool IncludesEventUnsafe(string sourceId, string ownerId, string targetId)
        => includeCombatEvent?.Invoke(
            string.IsNullOrWhiteSpace(ownerId) ? sourceId : ownerId,
            owners.CreditTo(targetId)) ?? !observedPlayers.ContainsKey(FullActorIdOrZero(owners.CreditTo(targetId)));

    internal ActPlayerIdentity? ObservedPlayer(uint id)
    {
        lock (syncRoot) return observedPlayers.GetValueOrDefault(id);
    }

    private void UpdatePartyActorsUnsafe(IReadOnlyList<ActPlayerIdentity> identities)
    {
        if (ReferenceEquals(partySource, identities)) return;
        partySource = identities;
        // Keep earlier names for confirmed hits, but only the current roster can resolve missing scope.
        currentPlayers.Clear();
        foreach (var identity in identities)
        {
            if (identity.EntityId == 0) continue;
            observedPlayers[identity.EntityId] = identity;
            if (waitForPlayerIdentity) currentPlayers.Add(identity.EntityId);
            if (waitingForIdentity.Remove(identity.EntityId, out var earlier))
                foreach (var item in earlier) AddDamageUnsafe(item);
        }
    }

    // Null defers the scope decision until the caster appears or returns to the live roster.
    private bool? SelectCreditUnsafe(string sourceId, string ownerId, string targetId, out bool playerOwned)
    {
        // A player ID can precede the spawn and name. An explicit policy still checks scope.
        var id = FullActorIdOrZero(ownerId.Length == 0 ? sourceId : ownerId);
        playerOwned = observedPlayers.ContainsKey(id) || includeCombatEvent is not null && ActorOwnership.IsPlayer(id);
        if (!playerOwned) return false;
        if (waitForPlayerIdentity && !currentPlayers.Contains(id)) return null;
        return IncludesEventUnsafe(sourceId, ownerId, targetId);
    }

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

    private static string ResolveTagActorId(MasterSwing swing, string key)
        => swing.Tags.TryGetValue(key, out var value)
            ? NormalizeActorId(value?.ToString())
            : string.Empty;

    private static string ActorKey(string actorId, string actorName)
        => !string.IsNullOrWhiteSpace(actorId)
            ? NormalizeActorId(actorId)
            : $"name:{actorName.Trim().ToUpperInvariant()}";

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
        long TargetMaxHp,
        bool Critical,
        bool DirectHit,
        bool IsLimitBreak,
        bool? Credit);

    private sealed record PendingPeriodicDamage(
        DateTimeOffset Timestamp,
        string TargetId,
        string TargetName,
        long RawEffectiveDamage,
        bool IsLethal,
        bool ConfirmsDamageTime,
        string TaggedSource,
        string SourceName,
        long RawAmount,
        uint StatusId,
        bool MissingHp)
    {
        public NormalizedDamageCandidate[]? ActiveEffects { get; set; }
        public string TaggedOwner { get; set; } = string.Empty;
        public bool? CreditTagged { get; set; }
        public int Removals { get; set; }
        public NormalizedDamageCandidate? RemovedEffect { get; set; }
    }
}

// ACT estimates relative weights. Cumulative rounding preserves the exact server total.
internal struct PeriodicDamageSplit(long total, long totalWeight)
{
    private long weight;
    private long assigned;

    public long Take(long amount)
    {
        weight += amount;
        var cumulative = (long)((decimal)weight * total / totalWeight);
        var share = cumulative - assigned;
        assigned = cumulative;
        return share;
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
    bool? IsPartyOwned,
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
    bool ConfirmsSharedDamageTime = false,
    DateTimeOffset? ConfirmedAt = null,
    bool LateOwner = false);

internal sealed record EffectiveDamageLedgerSnapshot(
    long SourceDamage,
    long OwnerDamage,
    IReadOnlyDictionary<string, long> SourceTotals,
    IReadOnlyDictionary<string, long> OwnerTotals);
