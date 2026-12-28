using Advanced_Combat_Tracker;
using System.Globalization;

namespace TigerACT.ActRuntime;

/// <summary>
/// Incrementally aggregates per-combatant skill breakdowns (outgoing/incoming damage and healing,
/// overheal, crit/direct-hit stats) and bounded pre-death timelines for death recaps.
/// </summary>
internal sealed class EncounterDetailTracker
{
    private static readonly TimeSpan PreEncounterRawLineLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DeathRecapWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeathDeduplicationWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PendingEffectResultLifetime = TimeSpan.FromSeconds(4);
    private const int MaxBufferedRecapEventsPerPlayer = 32;
    private const int MaxSnapshotRecapEventsPerDeath = 20;
    private const int MaxTrackedDeathsPerEncounter = 128;

    private readonly object syncRoot = new();
    private readonly Func<string, string, bool>? includeCombatEvent;
    private readonly Func<uint, string?>? resolveStatusName;
    private readonly Func<uint, string, bool>? isLimitBreakAction;
    private readonly PeriodicHealingTracker regens = new();
    private readonly Dictionary<string, string> ownerIdsByActorId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActPlayerIdentity> trackedByActorId = new(StringComparer.OrdinalIgnoreCase);
    // The observed-player list is a snapshot replaced only when it changes, so the same
    // reference means there is nothing new to register (see UpdateTrackedIdentitiesUnsafe).
    private IReadOnlyList<ActPlayerIdentity>? lastRegisteredIdentities;
    private readonly Dictionary<string, ActPlayerIdentity> trackedByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<ParsedLogLine> preEncounterRawLines = new();

    // Action summaries are tracked per pipeline so duty effective-damage totals match
    // EffectiveDamageLedger without double-counting, while open-world and fallback fights
    // still retain full per-skill detail.
    private readonly Dictionary<string, ActionGroup> effectiveOutgoingDamage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> swingOutgoingDamage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> rawOutgoingHealing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> swingOutgoingHealing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> rawIncomingDamage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> swingIncomingDamage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> rawIncomingHealing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActionGroup> swingIncomingHealing = new(StringComparer.OrdinalIgnoreCase);

    // Bounded death recaps keyed by combatant.
    private readonly Dictionary<string, List<MutableRecapEvent>> recapBuffersByPlayer =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PendingRecapKey, MutableRecapEvent> pendingEffectResults = [];
    private readonly List<ActDeathEventSnapshot> recordedDeaths = [];

    private bool encounterActive;
    private EncounterDetailSnapshot? latestSnapshot;
    private bool latestUsesEffectiveDamage;
    private ActDeathEventSnapshot[]? orderedDeaths;
    private int rawHealingCount;
    private bool observedRawIncomingDamage;

    public EncounterDetailTracker(
        Func<string, string, bool>? includeCombatEvent = null,
        Func<uint, string?>? resolveStatusName = null,
        Func<uint, string, bool>? isLimitBreakAction = null)
    {
        this.includeCombatEvent = includeCombatEvent;
        this.resolveStatusName = resolveStatusName;
        this.isLimitBreakAction = isLimitBreakAction;
    }

    public void StartEncounter(IReadOnlyList<ActPlayerIdentity> identities, IReadOnlyDictionary<string, string>? knownOwners = null)
    {
        ArgumentNullException.ThrowIfNull(identities);
        lock (syncRoot)
        {
            if (encounterActive) regens.Clear();
            ClearEncounterDataUnsafe();
            // Start each fight from the players around now; otherwise every player seen
            // since the parser started (a city full of them) stays registered all session.
            trackedByActorId.Clear();
            trackedByName.Clear();
            lastRegisteredIdentities = null;
            UpdateTrackedIdentitiesUnsafe(identities);
            if (knownOwners != null)
                foreach (var (pet, owner) in knownOwners) ownerIdsByActorId[pet] = owner;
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
            ClearEncounterDataUnsafe();
            regens.Clear();
            preEncounterRawLines.Clear();
            encounterActive = false;
        }
    }

    public void Reset()
    {
        lock (syncRoot)
        {
            ClearEncounterDataUnsafe();
            regens.Clear();
            preEncounterRawLines.Clear();
            ownerIdsByActorId.Clear();
            trackedByActorId.Clear();
            trackedByName.Clear();
            lastRegisteredIdentities = null;
            encounterActive = false;
        }
    }

    public void ObserveRawLine(
        DateTimeOffset timestamp,
        string rawLine,
        IReadOnlyList<ActPlayerIdentity> identities)
        => Observe(new ParsedLogLine(timestamp, rawLine), identities);

    internal bool Observe(in ParsedLogLine line, IReadOnlyList<ActPlayerIdentity> identities)
    {
        var (timestamp, fields) = line;
        // Every parsed line passes through here; only these types carry anything the details
        // use, and the rest must not pay for the lock and the identity refresh.
        if (fields.Length < 2 || fields[0] is not ("03" or "21" or "22" or "24" or "25" or "26" or "30" or "37"))
        {
            return false;
        }

        lock (syncRoot)
        {
            if (fields[0] is "26" or "30")
            {
                regens.Observe(timestamp, fields);
                return false;
            }
            UpdateTrackedIdentitiesUnsafe(identities);
            if (fields[0] == "03")
            {
                ObserveActorUnsafe(fields);
                return false;
            }

            if (!encounterActive)
            {
                line.Buffer(preEncounterRawLines, PreEncounterRawLineLifetime);
                return false;
            }

            var previous = rawHealingCount;
            ObserveActiveRawLineUnsafe(timestamp, fields);
            return previous != rawHealingCount;
        }
    }

    public void ObserveEffectiveDamage(EffectiveDamageEvent item, ActPlayerIdentity? owner)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!item.IsLimitBreak) ArgumentNullException.ThrowIfNull(owner);
        if (item.Amount <= 0)
        {
            return;
        }

        lock (syncRoot)
        {
            if (!encounterActive)
            {
                return;
            }

            if (owner is not null) RegisterTrackedIdentityUnsafe(owner);
            var actionName = NormalizeActionName(item.AbilityName, item.IsPeriodic ? "DoT" : "Attack");
            AddActionSampleUnsafe(
                effectiveOutgoingDamage,
                new ActionBucketKey(
                    item.IsLimitBreak ? ChineseCombatChatContext.LimitBreakActorName : owner!.CombatantId,
                    ActActionSummaryKind.OutgoingDamage,
                    actionName,
                    string.Empty),
                item.Amount,
                overheal: 0,
                isDamage: true,
                item.Critical,
                item.DirectHit);
        }
    }

    public void ObserveCombatAction(
        MasterSwing swing,
        IReadOnlyList<ActPlayerIdentity> identities,
        ActPlayerIdentity? attackerIdentity,
        ActPlayerIdentity? victimIdentity)
    {
        ArgumentNullException.ThrowIfNull(swing);
        ArgumentNullException.ThrowIfNull(identities);

        lock (syncRoot)
        {
            if (!encounterActive)
            {
                return;
            }

            UpdateTrackedIdentitiesUnsafe(identities);
            if (attackerIdentity is not null)
            {
                RegisterTrackedIdentityUnsafe(attackerIdentity);
            }
            if (victimIdentity is not null)
            {
                RegisterTrackedIdentityUnsafe(victimIdentity);
            }

            var timestamp = swing.Time == default ? DateTimeOffset.UtcNow : new DateTimeOffset(swing.Time);
            if (swing.Damage == Dnum.Death)
            {
                if (victimIdentity is not null)
                {
                    RecordDeathUnsafe(
                        timestamp,
                        victimIdentity.DisplayName,
                        victimIdentity.DisplayName,
                        swing.Attacker,
                        NormalizeActionName(swing.AttackType, string.Empty));
                }
                return;
            }

            var amount = (long)swing.Damage;
            var damageSwing = RaidDpsEstimator.IsDamageSwing(swing);
            // ACT counts a blocked outgoing hit in the rate denominator when blockIsHit is set.
            if (amount < 0 || amount == 0 && (!damageSwing || !ActGlobals.blockIsHit || victimIdentity is not null))
            {
                return;
            }

            var isDirectHit = swing.Tags.TryGetValue("DirectHit", out var directHit) &&
                              string.Equals(directHit?.ToString(), "True", StringComparison.OrdinalIgnoreCase);
            var actionName = NormalizeActionName(swing.AttackType, "Attack");
            var isLimitBreak = string.Equals(
                swing.Attacker,
                ChineseCombatChatContext.LimitBreakActorName,
                StringComparison.OrdinalIgnoreCase);

            if (damageSwing)
            {
                if ((attackerIdentity is not null || isLimitBreak) && victimIdentity is null)
                {
                    var attackerKey = isLimitBreak
                        ? ChineseCombatChatContext.LimitBreakActorName
                        : attackerIdentity!.DisplayName;
                    AddActionSampleUnsafe(
                        swingOutgoingDamage,
                        new ActionBucketKey(
                            attackerKey,
                            ActActionSummaryKind.OutgoingDamage,
                            actionName,
                            string.Empty),
                        amount,
                        overheal: 0,
                        isDamage: true,
                        swing.Critical,
                        isDirectHit);
                }

                if (victimIdentity is not null && attackerIdentity is null && !isLimitBreak)
                {
                    var sourceName = string.IsNullOrWhiteSpace(swing.Attacker)
                        ? "Unknown"
                        : swing.Attacker.Trim();
                    AddActionSampleUnsafe(
                        swingIncomingDamage,
                        new ActionBucketKey(
                            victimIdentity.DisplayName,
                            ActActionSummaryKind.IncomingDamage,
                            actionName,
                            sourceName),
                        amount,
                        overheal: 0,
                        isDamage: true,
                        swing.Critical,
                        isDirectHit);

                    if (!observedRawIncomingDamage)
                    {
                        AddRecapEventUnsafe(
                            victimIdentity.DisplayName,
                            new MutableRecapEvent(
                                timestamp,
                                ActDeathRecapEventKind.Damage,
                                sourceName,
                                actionName,
                                amount,
                                overheal: 0,
                                swing.Critical,
                                isDirectHit,
                                targetHpAfter: null,
                                targetMaxHp: null,
                                sourceId: null));
                    }
                }
                return;
            }

            if (IsHealingSwing(swing))
            {
                var overheal = ResolveSwingOverheal(swing, amount);
                if (attackerIdentity is not null)
                {
                    AddActionSampleUnsafe(
                        swingOutgoingHealing,
                        new ActionBucketKey(
                            attackerIdentity.DisplayName,
                            ActActionSummaryKind.OutgoingHealing,
                            actionName,
                            string.Empty),
                        amount,
                        overheal,
                        isDamage: false,
                        swing.Critical,
                        isDirectHit: false);
                }

                if (victimIdentity is not null)
                {
                    var healerLabel = attackerIdentity?.DisplayName
                        ?? (string.IsNullOrWhiteSpace(swing.Attacker) ? "Unknown" : swing.Attacker.Trim());
                    AddActionSampleUnsafe(
                        swingIncomingHealing,
                        new ActionBucketKey(
                            victimIdentity.DisplayName,
                            ActActionSummaryKind.IncomingHealing,
                            actionName,
                            healerLabel),
                        amount,
                        overheal,
                        isDamage: false,
                        swing.Critical,
                        isDirectHit: false);

                    if (rawHealingCount == 0)
                    {
                        AddRecapEventUnsafe(
                            victimIdentity.DisplayName,
                            new MutableRecapEvent(
                                timestamp,
                                ActDeathRecapEventKind.Healing,
                                healerLabel,
                                actionName,
                                amount,
                                overheal,
                                swing.Critical,
                                isDirect: false,
                                targetHpAfter: null,
                                targetMaxHp: null,
                                sourceId: attackerIdentity?.DisplayName));
                    }
                }
            }
        }
    }

    public void ObserveFallbackDamage(
        string actorDisplayName,
        string actionName,
        long amount,
        bool isCritical,
        bool isDirectHit)
    {
        if (string.IsNullOrWhiteSpace(actorDisplayName) || amount <= 0)
        {
            return;
        }

        lock (syncRoot)
        {
            AddActionSampleUnsafe(
                swingOutgoingDamage,
                new ActionBucketKey(
                    actorDisplayName,
                    ActActionSummaryKind.OutgoingDamage,
                    NormalizeActionName(actionName, "Attack"),
                    string.Empty),
                amount,
                overheal: 0,
                isDamage: true,
                isCritical,
                isDirectHit);
        }
    }

    public void ObserveObservedDeath(DateTimeOffset timestamp, ActPlayerIdentity victim)
    {
        ArgumentNullException.ThrowIfNull(victim);
        lock (syncRoot)
        {
            if (!encounterActive)
            {
                return;
            }

            RegisterTrackedIdentityUnsafe(victim);
            RecordDeathUnsafe(
                timestamp,
                victim.DisplayName,
                victim.DisplayName,
                lastDamageSource: null,
                lastDamageAction: null);
        }
    }

    public EncounterDetailSnapshot BuildSnapshot(
        EncounterMode mode,
        IReadOnlySet<string>? allowedCombatantIds = null,
        bool useActAttribution = false)
    {
        lock (syncRoot)
        {
            var effective = !useActAttribution && mode != EncounterMode.OpenWorld;
            if (latestSnapshot is null || latestUsesEffectiveDamage != effective)
            {
                var healing = rawHealingCount > 0 ? rawOutgoingHealing : swingOutgoingHealing;
                var incoming = observedRawIncomingDamage ? rawIncomingDamage : swingIncomingDamage;
                var received = rawHealingCount > 0 ? rawIncomingHealing : swingIncomingHealing;
                var pages = new List<ActionPage<ActActionSummarySnapshot>>(
                    swingOutgoingDamage.Count + healing.Count + incoming.Count + received.Count);
                var totals = new Dictionary<string, CombatantDetailTotals>(StringComparer.OrdinalIgnoreCase);
                if (effective)
                {
                    foreach (var (id, group) in effectiveOutgoingDamage)
                    {
                        pages.Add(group.Publish());
                        totals[id] = new() { EffectiveHits = group.DamageHits };
                    }
                }
                foreach (var (id, group) in swingOutgoingDamage)
                    if (!effective || !effectiveOutgoingDamage.ContainsKey(id)) pages.Add(group.Publish());

                foreach (var (id, group) in healing)
                {
                    pages.Add(group.Publish());
                    totals[id] = totals.GetValueOrDefault(id) with
                    {
                        TotalHealing = group.Amount, TotalOverheal = group.Overheal,
                        HealHits = group.Uses, CriticalHeals = group.Crits,
                    };
                }
                foreach (var (id, group) in incoming)
                {
                    pages.Add(group.Publish());
                    totals[id] = totals.GetValueOrDefault(id) with { TotalDamageTaken = group.Amount };
                }
                foreach (var (id, group) in received)
                {
                    pages.Add(group.Publish());
                    totals[id] = totals.GetValueOrDefault(id) with { TotalHealingTaken = group.Amount };
                }
                orderedDeaths ??= recordedDeaths.Count == 0 ? [] : recordedDeaths.OrderBy(d => d.Timestamp).ToArray();
                latestSnapshot = new(totals, new ActionPages<ActActionSummarySnapshot>(pages.ToArray()), orderedDeaths);
                latestUsesEffectiveDamage = effective;
            }

            if (allowedCombatantIds is not { Count: > 0 }) return latestSnapshot;
            var selected = latestSnapshot.TotalsByCombatant
                .Where(p => allowedCombatantIds.Contains(p.Key))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            return new(selected, latestSnapshot.ActionSummaries.Filter(allowedCombatantIds),
                latestSnapshot.DeathEvents.Where(d => allowedCombatantIds.Contains(d.CombatantId)).ToArray());
        }
    }

    private void ClearEncounterDataUnsafe()
    {
        latestSnapshot = null;
        orderedDeaths = null;
        effectiveOutgoingDamage.Clear();
        swingOutgoingDamage.Clear();
        rawOutgoingHealing.Clear();
        swingOutgoingHealing.Clear();
        rawIncomingDamage.Clear();
        swingIncomingDamage.Clear();
        rawIncomingHealing.Clear();
        swingIncomingHealing.Clear();
        recapBuffersByPlayer.Clear();
        pendingEffectResults.Clear();
        recordedDeaths.Clear();
        rawHealingCount = 0;
        observedRawIncomingDamage = false;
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

    private void ObserveActiveRawLineUnsafe(DateTimeOffset timestamp, string[] fields)
    {
        PrunePendingEffectResultsUnsafe(timestamp);
        switch (fields[0])
        {
            case "21":
            case "22":
                ObserveActionEffectUnsafe(timestamp, fields);
                break;
            case "24":
                ObservePeriodicEffectUnsafe(timestamp, fields);
                break;
            case "25":
                regens.Observe(timestamp, fields);
                ObserveDeathLineUnsafe(timestamp, fields);
                break;
            case "37":
                ObserveEffectResultUnsafe(fields);
                break;
        }
    }

    private void ObserveActionEffectUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 10)
        {
            return;
        }

        var sourceId = NormalizeActorId(fields[2]);
        var sourceName = fields[3].Trim();
        var actionName = NormalizeActionName(fields[5], "Attack");
        var targetId = NormalizeActorId(fields[6]);
        var targetName = fields[7].Trim();
        var ownerId = fields.Count > 46 && IsActorId(fields[46])
            ? NormalizeActorId(fields[46])
            : ownerIdsByActorId.GetValueOrDefault(sourceId, string.Empty);

        var sourcePlayer = ResolveTrackedPlayerUnsafe(sourceId, ownerId, sourceName);
        var targetPlayer = ResolveTrackedPlayerUnsafe(targetId, string.Empty, targetName);
        if (sourcePlayer is null && targetPlayer is null)
        {
            return;
        }

        if (!IncludesEventUnsafe(sourceId, ownerId, targetId))
        {
            return;
        }

        var targetHp = fields.Count > 25 ? ParseDecimalLong(fields[24]) : null;
        var targetMaxHp = fields.Count > 25 ? ParseDecimalLong(fields[25]) : null;
        var packetId = fields.Count > 44 ? NormalizePacketId(fields[44]) : string.Empty;

        var runningHp = targetHp;
        long? runningSourceHp = null;
        long? sourceMaxHp = null;
        for (var effectIndex = 8; effectIndex + 1 < Math.Min(24, fields.Count); effectIndex += 2)
        {
            if (FfxivActionEffectDecoder.TryDecodeHealing(
                    fields[effectIndex],
                    fields[effectIndex + 1],
                    out var healAmount,
                    out var healCritical,
                    out var appliesToSource) && healAmount > 0)
            {
                // One action can heal both actors. Self-targeted actions share a single HP pool.
                var separateSource = appliesToSource && sourceId != targetId;
                if (separateSource && fields.Count > 35)
                {
                    runningSourceHp ??= ParseDecimalLong(fields[34]);
                    sourceMaxHp ??= ParseDecimalLong(fields[35]);
                }
                var recipient = appliesToSource ? sourcePlayer : targetPlayer;
                ref var recipientHp = ref (separateSource ? ref runningSourceHp : ref runningHp);
                var recipientMaxHp = separateSource ? sourceMaxHp : targetMaxHp;
                var overheal = ComputeOverheal(healAmount, recipientHp, recipientMaxHp);
                if (recipientHp.HasValue && recipientMaxHp is > 0)
                {
                    recipientHp = Math.Min(recipientMaxHp.Value, recipientHp.Value + healAmount);
                }

                if (isLimitBreakAction != null &&
                    uint.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var actionId) &&
                    isLimitBreakAction(actionId, actionName)) continue;
                RecordHealingUnsafe(timestamp, sourcePlayer, sourceName, recipient, actionName,
                    healAmount, overheal, healCritical, recipientHp, recipientMaxHp,
                    packetId, appliesToSource ? sourceId : targetId);
                continue;
            }

            if (targetPlayer is null)
            {
                continue;
            }

            if (FfxivActionEffectDecoder.TryDecodeDamage(
                    fields[effectIndex],
                    fields[effectIndex + 1],
                    out var damageAmount,
                    out var damageCritical,
                    out var damageDirectHit) && damageAmount > 0)
            {
                if (runningHp.HasValue)
                {
                    runningHp = Math.Max(0, runningHp.Value - damageAmount);
                }

                observedRawIncomingDamage = true;
                var attackerLabel = sourcePlayer?.DisplayName
                    ?? (!string.IsNullOrWhiteSpace(sourceName) ? sourceName : "Unknown");
                AddActionSampleUnsafe(
                    rawIncomingDamage,
                    new ActionBucketKey(
                        targetPlayer.CombatantId,
                        ActActionSummaryKind.IncomingDamage,
                        actionName,
                        attackerLabel),
                    damageAmount,
                    overheal: 0,
                    isDamage: true,
                    damageCritical,
                    damageDirectHit);

                var recap = new MutableRecapEvent(
                    timestamp,
                    ActDeathRecapEventKind.Damage,
                    attackerLabel,
                    actionName,
                    damageAmount,
                    overheal: 0,
                    damageCritical,
                    damageDirectHit,
                    runningHp,
                    targetMaxHp,
                    sourcePlayer?.CombatantId);
                AddRecapEventUnsafe(targetPlayer.CombatantId, recap);
                RegisterPendingEffectResultUnsafe(packetId, targetId, recap);
            }
        }
    }

    private void RecordHealingUnsafe(
        DateTimeOffset timestamp, ActPlayerIdentity? source, string sourceName,
        ActPlayerIdentity? recipient, string action, long amount, long overheal, bool critical,
        long? hpAfter, long? maxHp, string packet = "", string recipientId = "")
    {
        if (amount <= 0 || source is null && recipient is null) return;
        rawHealingCount++;
        if (source is not null)
        {
            AddActionSampleUnsafe(rawOutgoingHealing,
                new(source.CombatantId, ActActionSummaryKind.OutgoingHealing, action, string.Empty),
                amount, overheal, false, critical, false);
        }
        if (recipient is null) return;

        var label = source?.DisplayName ?? NormalizeActionName(sourceName, "Unknown");
        AddActionSampleUnsafe(rawIncomingHealing,
            new(recipient.CombatantId, ActActionSummaryKind.IncomingHealing, action, label),
            amount, overheal, false, critical, false);
        var recap = new MutableRecapEvent(timestamp, ActDeathRecapEventKind.Healing, label, action,
            amount, overheal, critical, false, hpAfter, maxHp, source?.CombatantId);
        AddRecapEventUnsafe(recipient.CombatantId, recap);
        RegisterPendingEffectResultUnsafe(packet, recipientId, recap);
    }

    private void ObserveCombinedHealingUnsafe(
        DateTimeOffset time, string targetId, ActPlayerIdentity? recipient,
        long amount, long overheal, long? hpAfter, long? maxHp)
    {
        var effects = regens.Active(targetId, time);
        var remainingWeight = 0;
        foreach (var effect in effects)
            if (effect.Applied <= time) remainingWeight += effect.Potency;
        if (remainingWeight == 0)
        {
            // A partial log can omit the status application. Only the recipient is known.
            if (IncludesEventUnsafe("", "", targetId))
                RecordHealingUnsafe(time, null, "HoT", recipient, "HoT", amount, overheal, false, hpAfter, maxHp);
            return;
        }

        // Estimate overlapping contributions by potency. Carry integer remainders
        // forward so attributed healing and overheal both match the original tick.
        foreach (var effect in effects)
        {
            if (effect.Applied > time || amount == 0) continue;
            var share = effect.Potency == remainingWeight ? amount :
                (long)((decimal)amount * effect.Potency / remainingWeight);
            var excess = share == amount ? overheal : (long)((decimal)overheal * share / amount);
            amount -= share;
            overheal -= excess;
            remainingWeight -= effect.Potency;
            var owner = ownerIdsByActorId.GetValueOrDefault(effect.SourceId, string.Empty);
            if (!IncludesEventUnsafe(effect.SourceId, owner, targetId)) continue;
            var healer = ResolveTrackedPlayerUnsafe(effect.SourceId, owner, effect.SourceName);
            var action = resolveStatusName?.Invoke(effect.StatusId) ?? effect.Name;
            RecordHealingUnsafe(time, healer, effect.SourceName, recipient, NormalizeActionName(action, "HoT"),
                share, excess, false, hpAfter, maxHp);
        }
    }

    private void ObservePeriodicEffectUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 19 ||
            !long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var amount) ||
            amount <= 0)
        {
            return;
        }

        var targetId = NormalizeActorId(fields[2]);
        var effectKind = fields[4];
        var targetPlayer = ResolveTrackedPlayerUnsafe(targetId, string.Empty, fields[3].Trim());
        var targetHp = ParseDecimalLong(fields[7]);
        var targetMaxHp = ParseDecimalLong(fields[8]);
        if (effectKind == "HoT")
        {
            var overheal = ComputeOverheal(amount, targetHp, targetMaxHp);
            var hpAfter = targetHp.HasValue && targetMaxHp is > 0
                ? Math.Min(targetMaxHp.Value, targetHp.Value + amount)
                : targetHp;
            if (!ParsedLogLine.HasPeriodicSource(fields[5]))
            {
                ObserveCombinedHealingUnsafe(timestamp, targetId, targetPlayer, amount, overheal, hpAfter, targetMaxHp);
                return;
            }
            var caster = NormalizeActorId(fields[17]);
            var owner = ownerIdsByActorId.GetValueOrDefault(caster, string.Empty);
            if (!IncludesEventUnsafe(caster, owner, targetId)) return;
            var name = fields[18].Trim();
            RecordHealingUnsafe(timestamp, ResolveTrackedPlayerUnsafe(caster, owner, name), name, targetPlayer,
                ResolvePeriodicActionName(fields[5], effectKind), amount, overheal, false, hpAfter, targetMaxHp);
            return;
        }

        var tagged = ParsedLogLine.HasPeriodicSource(fields[5]);
        var sourceId = tagged ? NormalizeActorId(fields[17]) : string.Empty;
        var sourceName = tagged ? fields[18].Trim() : string.Empty;
        var ownerId = ownerIdsByActorId.GetValueOrDefault(sourceId, string.Empty);
        if (!IncludesEventUnsafe(sourceId, ownerId, targetId)) return;
        var sourcePlayer = ResolveTrackedPlayerUnsafe(sourceId, ownerId, sourceName);
        var statusName = ResolvePeriodicActionName(fields[5], effectKind);

        if (string.Equals(effectKind, "DoT", StringComparison.Ordinal) && targetPlayer is not null)
        {
            observedRawIncomingDamage = true;
            var attackerLabel = sourcePlayer?.DisplayName
                ?? (!string.IsNullOrWhiteSpace(sourceName) ? sourceName : "DoT");
            var hpAfter = targetHp.HasValue ? Math.Max(0, targetHp.Value - amount) : (long?)null;

            AddActionSampleUnsafe(
                rawIncomingDamage,
                new ActionBucketKey(
                    targetPlayer.CombatantId,
                    ActActionSummaryKind.IncomingDamage,
                    statusName,
                    attackerLabel),
                amount,
                overheal: 0,
                isDamage: true,
                isCritical: false,
                isDirectHit: false);

            AddRecapEventUnsafe(
                targetPlayer.CombatantId,
                new MutableRecapEvent(
                    timestamp,
                    ActDeathRecapEventKind.Damage,
                    attackerLabel,
                    statusName,
                    amount,
                    overheal: 0,
                    isCritical: false,
                    isDirect: false,
                    hpAfter,
                    targetMaxHp,
                    sourcePlayer?.CombatantId));
        }
    }

    private void ObserveEffectResultUnsafe(IReadOnlyList<string> fields)
    {
        if (fields.Count < 7 ||
            !long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var resultHp))
        {
            return;
        }

        var targetId = NormalizeActorId(fields[2]);
        var packetId = NormalizePacketId(fields[4]);
        if (string.IsNullOrEmpty(targetId) || string.IsNullOrEmpty(packetId))
        {
            return;
        }

        var key = new PendingRecapKey(packetId, targetId);
        if (!pendingEffectResults.Remove(key, out var recap))
        {
            return;
        }

        recap.TargetHpAfter = resultHp;
        if (long.TryParse(fields[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxHp) && maxHp > 0)
        {
            recap.TargetMaxHp = maxHp;
        }
    }

    private void ObserveDeathLineUnsafe(DateTimeOffset timestamp, IReadOnlyList<string> fields)
    {
        if (fields.Count < 6)
        {
            return;
        }

        var victimId = NormalizeActorId(fields[2]);
        var victimName = fields[3].Trim();
        var killerName = fields[5].Trim();
        if (ownerIdsByActorId.ContainsKey(victimId)) return;
        var victimPlayer = ResolveTrackedPlayerUnsafe(victimId, string.Empty, victimName);
        if (victimPlayer is null)
        {
            return;
        }

        RecordDeathUnsafe(
            timestamp,
            victimPlayer.CombatantId,
            victimPlayer.DisplayName,
            string.IsNullOrWhiteSpace(killerName) ? null : killerName,
            lastDamageAction: null);
    }

    private void RecordDeathUnsafe(
        DateTimeOffset timestamp,
        string combatantId,
        string combatantName,
        string? lastDamageSource,
        string? lastDamageAction)
    {
        if (recordedDeaths.Count >= MaxTrackedDeathsPerEncounter)
        {
            return;
        }

        // Deduplicate multiple death signals (line 25, MasterSwing Death, Dalamud HP=0) for the same death.
        for (var index = recordedDeaths.Count - 1; index >= 0; index--)
        {
            var existing = recordedDeaths[index];
            if (!string.Equals(existing.CombatantId, combatantId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (Math.Abs((timestamp - existing.Timestamp).TotalSeconds) <= DeathDeduplicationWindow.TotalSeconds)
            {
                // Enrich killer/action if the earlier signal lacked them.
                if ((string.IsNullOrWhiteSpace(existing.LastDamageSource) && !string.IsNullOrWhiteSpace(lastDamageSource)) ||
                    (string.IsNullOrWhiteSpace(existing.LastDamageAction) && !string.IsNullOrWhiteSpace(lastDamageAction)))
                {
                    latestSnapshot = null;
                    orderedDeaths = null;
                    recordedDeaths[index] = existing with
                    {
                        LastDamageSource = string.IsNullOrWhiteSpace(existing.LastDamageSource)
                            ? lastDamageSource
                            : existing.LastDamageSource,
                        LastDamageAction = string.IsNullOrWhiteSpace(existing.LastDamageAction)
                            ? lastDamageAction
                            : existing.LastDamageAction,
                    };
                }
                return;
            }
            break;
        }

        var recapSnapshots = Array.Empty<ActDeathRecapEventSnapshot>();
        if (recapBuffersByPlayer.TryGetValue(combatantId, out var buffer) && buffer.Count > 0)
        {
            var cutoff = timestamp - DeathRecapWindow;
            recapSnapshots = buffer
                .Where(item => item.Timestamp >= cutoff && item.Timestamp <= timestamp + TimeSpan.FromSeconds(1))
                .TakeLast(MaxSnapshotRecapEventsPerDeath)
                .Select(static item => item.ToSnapshot())
                .ToArray();
            buffer.Clear();
        }

        var lastDamage = recapSnapshots.LastOrDefault(static item => item.Kind == ActDeathRecapEventKind.Damage);
        var resolvedSource = !string.IsNullOrWhiteSpace(lastDamageSource)
            ? lastDamageSource
            : lastDamage?.SourceName;
        var resolvedAction = !string.IsNullOrWhiteSpace(lastDamageAction)
            ? lastDamageAction
            : lastDamage?.ActionName;
        var resolvedAmount = lastDamage?.Amount ?? 0;

        latestSnapshot = null;
        orderedDeaths = null;
        recordedDeaths.Add(new ActDeathEventSnapshot(
            timestamp,
            combatantId,
            combatantName,
            resolvedSource,
            resolvedAction,
            resolvedAmount,
            recapSnapshots));
    }

    private void AddRecapEventUnsafe(string playerDisplayName, MutableRecapEvent recap)
    {
        if (!recapBuffersByPlayer.TryGetValue(playerDisplayName, out var buffer))
        {
            buffer = new List<MutableRecapEvent>(MaxBufferedRecapEventsPerPlayer);
            recapBuffersByPlayer.Add(playerDisplayName, buffer);
        }

        buffer.Add(recap);
        var cutoff = recap.Timestamp - DeathRecapWindow - TimeSpan.FromSeconds(5);
        while (buffer.Count > MaxBufferedRecapEventsPerPlayer ||
               (buffer.Count > 0 && buffer[0].Timestamp < cutoff))
        {
            buffer.RemoveAt(0);
        }
    }

    private void RegisterPendingEffectResultUnsafe(
        string packetId,
        string targetId,
        MutableRecapEvent recap)
    {
        if (string.IsNullOrEmpty(packetId) || string.IsNullOrEmpty(targetId))
        {
            return;
        }

        pendingEffectResults[new PendingRecapKey(packetId, targetId)] = recap;
    }

    private void PrunePendingEffectResultsUnsafe(DateTimeOffset timestamp)
    {
        if (pendingEffectResults.Count <= 32)
        {
            return;
        }

        var cutoff = timestamp - PendingEffectResultLifetime;
        var expired = pendingEffectResults
            .Where(pair => pair.Value.Timestamp < cutoff)
            .Select(static pair => pair.Key)
            .ToArray();
        foreach (var key in expired)
        {
            pendingEffectResults.Remove(key);
        }
    }

    private void UpdateTrackedIdentitiesUnsafe(IReadOnlyList<ActPlayerIdentity> identities)
    {
        if (ReferenceEquals(identities, lastRegisteredIdentities))
        {
            return;
        }

        lastRegisteredIdentities = identities;
        foreach (var identity in identities)
        {
            RegisterTrackedIdentityUnsafe(identity);
        }
    }

    private void RegisterTrackedIdentityUnsafe(ActPlayerIdentity identity)
    {
        if (identity.EntityId != 0)
        {
            trackedByActorId[FormatActorId(identity.EntityId)] = identity;
        }
        if (!string.IsNullOrWhiteSpace(identity.Name))
        {
            trackedByName[identity.Name] = identity;
        }
        if (!string.IsNullOrWhiteSpace(identity.DisplayName))
        {
            trackedByName[identity.DisplayName] = identity;
        }
    }

    private ActPlayerIdentity? ResolveTrackedPlayerUnsafe(
        string actorId,
        string ownerId,
        string actorName)
    {
        if (!string.IsNullOrEmpty(ownerId) && trackedByActorId.TryGetValue(ownerId, out var owner))
        {
            return owner;
        }
        if (!string.IsNullOrEmpty(actorId) && trackedByActorId.TryGetValue(actorId, out var direct))
        {
            return direct;
        }
        if (!string.IsNullOrEmpty(actorId) &&
            ownerIdsByActorId.TryGetValue(actorId, out var mappedOwnerId) &&
            trackedByActorId.TryGetValue(mappedOwnerId, out var mappedOwner))
        {
            return mappedOwner;
        }
        if (!string.IsNullOrWhiteSpace(actorName) && trackedByName.TryGetValue(actorName, out var byName) &&
            (byName.LogActorId is null || string.IsNullOrEmpty(actorId)))
        {
            return byName;
        }
        return null;
    }

    private bool IncludesEventUnsafe(string sourceId, string ownerId, string targetId)
        => includeCombatEvent?.Invoke(
            string.IsNullOrWhiteSpace(ownerId) ? sourceId : ownerId,
            ownerIdsByActorId.GetValueOrDefault(targetId, targetId)) ?? true;

    private string ResolvePeriodicActionName(string statusHex, string fallbackKind)
    {
        if (uint.TryParse(statusHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var statusId) &&
            statusId != 0 &&
            resolveStatusName?.Invoke(statusId) is { Length: > 0 } resolved)
        {
            return resolved;
        }

        return fallbackKind;
    }

    private void AddActionSampleUnsafe(
        Dictionary<string, ActionGroup> target,
        ActionBucketKey key,
        long amount,
        long overheal,
        bool isDamage,
        bool isCritical,
        bool isDirectHit)
    {
        latestSnapshot = null;
        if (!target.TryGetValue(key.CombatantId, out var group))
            target.Add(key.CombatantId, group = new(key.CombatantId, key.Kind));
        group.Add(key, amount, overheal, isDamage, isCritical, isDirectHit);
    }

    private static long ComputeOverheal(long amount, long? currentHp, long? maxHp)
    {
        if (amount <= 0 || !currentHp.HasValue || !maxHp.HasValue || maxHp.Value <= 0)
        {
            return 0;
        }

        var missingHp = Math.Max(0, maxHp.Value - Math.Max(0, currentHp.Value));
        return Math.Max(0, amount - missingHp);
    }

    private static bool IsHealingSwing(MasterSwing swing)
        // FFXIV also lists status and dispel events in HealingSwingTypes.
        => CombatantData.SwingTypeToDamageTypeDataLinksOutgoing.TryGetValue(swing.SwingType, out var groups)
            ? groups.Contains(CombatantData.DamageTypeDataOutgoingHealing)
            : swing.SwingType == (int)FFXIV_ACT_Plugin.Parse.SwingType.Healing;

    private static long ResolveSwingOverheal(MasterSwing swing, long healAmount)
    {
        if (!swing.Tags.TryGetValue("Overheal", out var raw) || raw is null)
        {
            return 0;
        }

        var text = raw.ToString()?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        if (text.EndsWith('%') &&
            double.TryParse(text.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
        {
            return Math.Clamp((long)Math.Round(healAmount * pct / 100.0), 0, healAmount);
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
        {
            // FFXIV_ACT_Plugin can tag Overheal as an integer percentage (0..100) or raw amount.
            return parsed <= 100 && healAmount > 100
                ? Math.Clamp((long)Math.Round(healAmount * parsed / 100.0), 0, healAmount)
                : Math.Clamp(parsed, 0, healAmount);
        }

        return 0;
    }

    private static string NormalizeActionName(string? name, string fallback)
        => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();

    private static long? ParseDecimalLong(string value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static bool IsActorId(string value)
        => value.Length == 8 && uint.TryParse(
            value,
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out var actorId) && actorId != 0;

    private static string NormalizeActorId(string? value)
        => uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var actorId) && actorId != 0
            ? FormatActorId(actorId)
            : string.Empty;

    private static string NormalizePacketId(string value)
        => value.Trim().ToUpperInvariant();

    private static string FormatActorId(uint actorId)
        => actorId == 0 ? string.Empty : actorId.ToString("X8", CultureInfo.InvariantCulture);

    private readonly record struct PendingRecapKey(string PacketId, string TargetId);

    private readonly struct ActionBucketKey(
        string combatantId,
        ActActionSummaryKind kind,
        string actionName,
        string counterpartyName) : IEquatable<ActionBucketKey>
    {
        public string CombatantId { get; } = combatantId;
        public ActActionSummaryKind Kind { get; } = kind;
        public string ActionName { get; } = actionName;
        public string CounterpartyName { get; } = counterpartyName;

        public bool Equals(ActionBucketKey other)
            => Kind == other.Kind &&
               string.Equals(CombatantId, other.CombatantId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(ActionName, other.ActionName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(CounterpartyName, other.CounterpartyName, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is ActionBucketKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(
                (int)Kind,
                StringComparer.OrdinalIgnoreCase.GetHashCode(CombatantId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(ActionName),
                StringComparer.OrdinalIgnoreCase.GetHashCode(CounterpartyName));
    }

    private sealed class ActionGroup(string actor, ActActionSummaryKind kind)
    {
        private readonly Dictionary<ActionBucketKey, ActionBucket> buckets = [];
        private readonly List<ActionBucket> dirty = [];
        private ActionPage<ActActionSummarySnapshot>? page;
        public long Amount { get; private set; }
        public long Overheal { get; private set; }
        public int Uses { get; private set; }
        public int Crits { get; private set; }
        private int directHits;
        private int criticalDirectHits;
        private long highest;
        private string highestAction = string.Empty;
        public DamageHitSummary DamageHits => new(Uses, Crits, directHits, criticalDirectHits, highestAction, highest);

        public void Add(ActionBucketKey key, long amount, long overheal, bool damage, bool crit, bool direct)
        {
            if (!buckets.TryGetValue(key, out var bucket))
                buckets.Add(key, bucket = new(key, buckets.Count));
            if (!bucket.Dirty)
            {
                bucket.Dirty = true;
                dirty.Add(bucket);
            }
            bucket.Add(amount, overheal, damage, crit, direct);
            Amount += amount;
            if (!damage) Overheal += Math.Clamp(overheal, 0, amount);
            Uses++;
            if (crit) Crits++;
            if (kind != ActActionSummaryKind.OutgoingDamage) return;
            if (direct) directHits++;
            if (crit && direct) criticalDirectHits++;
            if (amount > highest)
            {
                highest = amount;
                highestAction = key.ActionName;
            }
        }

        public ActionPage<ActActionSummarySnapshot> Publish()
        {
            if (page != null && dirty.Count == 0) return page;
            var rows = new ActActionSummarySnapshot[buckets.Count];
            if (page != null && dirty.Count != rows.Length) page.Rows.CopyTo(rows, 0);
            foreach (var bucket in dirty)
            {
                rows[bucket.Index] = bucket.ToSnapshot();
                bucket.Dirty = false;
            }
            dirty.Clear();
            return page = new(actor, kind, rows);
        }
    }

    private sealed class ActionBucket(ActionBucketKey key, int index)
    {
        public int Index { get; } = index;
        public bool Dirty { get; set; }
        public long TotalDamage { get; private set; }
        public long TotalHealing { get; private set; }
        public long TotalOverheal { get; private set; }
        public int Uses { get; private set; }
        public int Crits { get; private set; }
        public int DirectHits { get; private set; }
        public int CriticalDirectHits { get; private set; }
        public long MinAmount { get; private set; }
        public long MaxAmount { get; private set; }

        public void Add(
            long amount,
            long overheal,
            bool isDamage,
            bool isCritical,
            bool isDirectHit)
        {
            if (isDamage)
            {
                TotalDamage += amount;
            }
            else
            {
                TotalHealing += amount;
                TotalOverheal += Math.Clamp(overheal, 0, amount);
            }

            Uses++;
            if (isCritical) Crits++;
            if (isDirectHit) DirectHits++;
            if (isCritical && isDirectHit) CriticalDirectHits++;
            if (Uses == 1 || amount < MinAmount) MinAmount = amount;
            if (amount > MaxAmount) MaxAmount = amount;
        }

        public ActActionSummarySnapshot ToSnapshot()
            => new(
                key.CombatantId,
                key.ActionName,
                TotalDamage,
                TotalHealing,
                Uses,
                Crits,
                DirectHits,
                CriticalDirectHits,
                MinAmount,
                MaxAmount,
                TotalOverheal,
                key.Kind,
                key.CounterpartyName);
    }

    private sealed class MutableRecapEvent(
        DateTimeOffset timestamp,
        ActDeathRecapEventKind kind,
        string sourceName,
        string actionName,
        long amount,
        long overheal,
        bool isCritical,
        bool isDirect,
        long? targetHpAfter,
        long? targetMaxHp,
        string? sourceId)
    {
        public DateTimeOffset Timestamp { get; } = timestamp;
        public ActDeathRecapEventKind Kind { get; } = kind;
        public string SourceName { get; } = sourceName;
        public string ActionName { get; } = actionName;
        public long Amount { get; } = amount;
        public long Overheal { get; } = overheal;
        public bool IsCritical { get; } = isCritical;
        public bool IsDirect { get; } = isDirect;
        public long? TargetHpAfter { get; set; } = targetHpAfter;
        public long? TargetMaxHp { get; set; } = targetMaxHp;
        public string? SourceId { get; } = sourceId;

        public ActDeathRecapEventSnapshot ToSnapshot()
            => new(
                Timestamp,
                Kind,
                SourceName,
                ActionName,
                Amount,
                Overheal,
                IsCritical,
                IsDirect,
                TargetHpAfter,
                TargetMaxHp,
                SourceId);
    }
}

internal readonly record struct CombatantDetailTotals(
    long TotalDamageTaken,
    long TotalHealingTaken,
    long TotalHealing,
    long TotalOverheal,
    int HealHits,
    int CriticalHeals)
{
    public DamageHitSummary EffectiveHits { get; init; }
}

internal readonly record struct DamageHitSummary(
    int DamageHits, int CriticalHits, int DirectHits, int CriticalDirectHits,
    string? HighestDamageAction, long HighestDamage);

internal sealed record EncounterDetailSnapshot(
    IReadOnlyDictionary<string, CombatantDetailTotals> TotalsByCombatant,
    ActionPages<ActActionSummarySnapshot> ActionSummaries,
    IReadOnlyList<ActDeathEventSnapshot> DeathEvents);
