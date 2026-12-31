using Advanced_Combat_Tracker;
using System.Globalization;
using static TigerACT.ActRuntime.ParsedLogLine;
using static TigerACT.ActRuntime.DefenseCatalog;

namespace TigerACT.ActRuntime;

/// <summary>
/// Incrementally aggregates per-combatant skill breakdowns (outgoing/incoming damage and healing,
/// overheal, crit/direct-hit stats) and bounded pre-death timelines for death recaps.
/// </summary>
internal sealed class EncounterDetailTracker
{
    internal static readonly TimeSpan PreEncounterRawLineLifetime = TimeSpan.FromSeconds(2);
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
    private readonly Dictionary<(string Target, string Source, uint Status), (string Name, bool Enemy, DateTimeOffset Until)> defenses = [];

    private DateTimeOffset pruneDefensesAt;

    private void ObserveDefense(DateTimeOffset time, string[] fields)
    {
        if (defenses.Count > 0 && time >= pruneDefensesAt)
        {
            foreach (var (key, value) in defenses)
                if (value.Until <= time) defenses.Remove(key);
            pruneDefensesAt = time.AddSeconds(5);
        }
        if (fields[0] == "25" && fields.Length > 2)
        {
            var victim = NormalizeActorId(fields[2]);
            foreach (var key in defenses.Keys.Where(k => k.Target == victim).ToArray()) defenses.Remove(key);
            return;
        }
        if (fields.Length < 9 || fields[0] is not ("26" or "30") ||
            !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var status)) return;
        var id = (NormalizeActorId(fields[7]), NormalizeActorId(fields[5]), status);
        defenses.Remove(id);
        if (fields[0] == "30" || id.Item1.Length == 0) return;
        var name = resolveStatusName?.Invoke(status) ?? fields[3];
        if (!DefensiveStatuses.Contains(name) && !OffensiveDebuffs.Contains(name)) name = fields[3];
        var enemy = OffensiveDebuffs.Contains(name);
        if (!enemy && !DefensiveStatuses.Contains(name)) return;
        if (!double.TryParse(fields[4], CultureInfo.InvariantCulture, out var duration) || duration is not (> 0 and < 86400)) return;
        defenses[id] = (name, enemy, time.AddSeconds(duration));
    }

    private string[] Mitigations(DateTimeOffset time, string victim, string attacker)
    {
        List<string>? names = null;
        foreach (var (key, effect) in defenses)
            if (time < effect.Until && key.Target == (effect.Enemy ? attacker : victim))
                (names ??= []).Add(effect.Name);
        return names?.Distinct().ToArray() ?? [];
    }

    private readonly PeriodicEffectTracker regens = PeriodicEffectTracker.Healing();
    private readonly ActorOwnership owners = new();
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
    private readonly Dictionary<ActionTargetKey, MutableRecapEvent> pendingEffectResults = [];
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

    public void StartEncounter(IReadOnlyList<ActPlayerIdentity> identities, ActorOwnership? knownOwners = null)
    {
        ArgumentNullException.ThrowIfNull(identities);
        lock (syncRoot)
        {
            if (encounterActive) { regens.Clear(); defenses.Clear(); }
            ClearEncounterDataUnsafe();
            // Start each fight from the players around now; otherwise every player seen
            // since the parser started (a city full of them) stays registered all session.
            trackedByActorId.Clear();
            trackedByName.Clear();
            lastRegisteredIdentities = null;
            UpdateTrackedIdentitiesUnsafe(identities);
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
            ClearEncounterDataUnsafe();
            regens.Clear();
            defenses.Clear();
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
            defenses.Clear();
            preEncounterRawLines.Clear();
            owners.Clear();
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
        var fields = line.Fields;
        // Every parsed line passes through here; only these types carry anything the details
        // use, and the rest must not pay for the lock and the identity refresh.
        if (fields.Length < 2 || fields[0] is not ("03" or "21" or "22" or "24" or "25" or "26" or "30" or "37"))
        {
            return false;
        }

        lock (syncRoot)
        {
            if (fields[0] is not ("26" or "30")) UpdateTrackedIdentitiesUnsafe(identities);
            if (fields[0] == "03")
            {
                owners.ObserveSpawn(fields);
                return false;
            }

            if (!encounterActive)
            {
                while (preEncounterRawLines.TryPeek(out var first) && line.Timestamp - first.Timestamp > PreEncounterRawLineLifetime)
                {
                    preEncounterRawLines.Dequeue();
                    regens.Observe(first.Timestamp, first.Fields);
                    ObserveDefense(first.Timestamp, first.Fields);
                }
                preEncounterRawLines.Enqueue(line);
                return false;
            }

            var previous = rawHealingCount;
            ObserveActiveRawLineUnsafe(line);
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
                        victimIdentity.CombatantId,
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
                            victimIdentity.CombatantId,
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
                            victimIdentity.CombatantId,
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
                                sourceId: null, Mitigations(timestamp, FormatActorId(victimIdentity.EntityId), "")));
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
                            attackerIdentity.CombatantId,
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
                            victimIdentity.CombatantId,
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
                            victimIdentity.CombatantId,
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
                                sourceId: attackerIdentity?.CombatantId));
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
                victim.CombatantId,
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

    private void ObserveActiveRawLineUnsafe(in ParsedLogLine line)
    {
        var (timestamp, fields) = line;
        ObserveDefense(timestamp, fields);
        PrunePendingEffectResultsUnsafe(timestamp);
        switch (fields[0])
        {
            case "21":
            case "22":
                ObserveActionEffectUnsafe(line);
                break;
            case "24":
                ObservePeriodicEffectUnsafe(timestamp, fields);
                break;
            case "26":
            case "30":
                regens.Observe(timestamp, fields);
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

    private void ObserveActionEffectUnsafe(in ParsedLogLine line)
    {
        if (line.Action is not { } action) return;

        var (timestamp, fields) = line;
        var sourceId = action.SourceId;
        var sourceName = fields[3].Trim();
        var actionName = NormalizeActionName(fields[5], "Attack");
        var (packetId, targetId) = action.Target ??
            ActionTargetKey.Create(fields.Length > 44 ? fields[44] : null, fields[6]);
        var targetName = fields[7].Trim();
        var ownerId = action.ResolveOwnerId(owners);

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

        var runningHp = action.TargetCurrentHp;
        var targetMaxHp = fields.Length > 25 ? ParseDecimalLong(fields[25]) : null;
        long? runningSourceHp = null;
        long? sourceMaxHp = null;
        foreach (var effect in action.Effects)
        {
            // Advance both HP pools in packet order even when scope hides one of the actors.
            var separateSource = effect.AppliesToSource && sourceId != targetId;
            if (separateSource && fields.Length > 35)
            {
                runningSourceHp ??= ParseDecimalLong(fields[34]);
                sourceMaxHp ??= ParseDecimalLong(fields[35]);
            }
            var recipient = effect.AppliesToSource ? sourcePlayer : targetPlayer;
            var recipientId = effect.AppliesToSource ? sourceId : targetId;
            ref var hp = ref (separateSource ? ref runningSourceHp : ref runningHp);
            var maxHp = separateSource ? sourceMaxHp : targetMaxHp;
            var counter = effect.IsCounter || action.IsCounterHeal(effect);
            var actor = counter ? targetPlayer : sourcePlayer;
            var actorName = counter ? targetName : sourceName;
            var ability = counter ? DecodedNetworkAction.CounterName : actionName;

            if (effect.IsHealing)
            {
                var overheal = ComputeOverheal(effect.Amount, hp, maxHp);
                if (hp.HasValue && maxHp is > 0)
                    hp = Math.Min(maxHp.Value, hp.Value + effect.Amount);

                if (!counter && action.ActionId is { } actionId &&
                    isLimitBreakAction?.Invoke(actionId, actionName) == true) continue;
                RecordHealingUnsafe(timestamp, actor, actorName, recipient, ability,
                    effect.Amount, overheal, effect.Critical, hp, maxHp, packetId, recipientId);
                continue;
            }

            if (hp.HasValue) hp = Math.Max(0, hp.Value - effect.Amount);
            if (recipient is null) continue;

            observedRawIncomingDamage = true;
            var attackerLabel = actor?.DisplayName
                ?? (!string.IsNullOrWhiteSpace(actorName) ? actorName : "Unknown");
            AddActionSampleUnsafe(rawIncomingDamage,
                new(recipient.CombatantId, ActActionSummaryKind.IncomingDamage, ability, attackerLabel),
                effect.Amount, 0, true, effect.Critical, effect.DirectHit);
            var recap = new MutableRecapEvent(timestamp, ActDeathRecapEventKind.Damage,
                attackerLabel, ability, effect.Amount, 0, effect.Critical, effect.DirectHit,
                hp, maxHp, actor?.CombatantId, Mitigations(timestamp, recipientId, sourceId));
            AddRecapEventUnsafe(recipient.CombatantId, recap);
            RegisterPendingEffectResultUnsafe(packetId, recipientId, recap);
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
            var owner = owners.OwnerOf(effect.SourceId);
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
            var owner = owners.OwnerOf(caster);
            if (!IncludesEventUnsafe(caster, owner, targetId)) return;
            var name = fields[18].Trim();
            RecordHealingUnsafe(timestamp, ResolveTrackedPlayerUnsafe(caster, owner, name), name, targetPlayer,
                ResolvePeriodicActionName(fields[5], effectKind), amount, overheal, false, hpAfter, targetMaxHp);
            return;
        }

        var tagged = ParsedLogLine.HasPeriodicSource(fields[5]);
        var sourceId = tagged ? NormalizeActorId(fields[17]) : string.Empty;
        var sourceName = tagged ? fields[18].Trim() : string.Empty;
        var ownerId = owners.OwnerOf(sourceId);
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
                    sourcePlayer?.CombatantId, Mitigations(timestamp, targetId, sourceId)));
        }
    }

    private void ObserveEffectResultUnsafe(IReadOnlyList<string> fields)
    {
        if (fields.Count < 7 || ActionTargetKey.FromResult(fields, out var resultHp) is not { } key ||
            !pendingEffectResults.Remove(key, out var recap))
            return;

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
        if (owners.OwnerOf(victimId).Length > 0) return;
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

        pendingEffectResults[new ActionTargetKey(packetId, targetId)] = recap;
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

    internal ActPlayerIdentity? FindDamageOwner(string combatantId)
    {
        lock (syncRoot)
        {
            // The name index also contains unqualified aliases shared by different worlds.
            return trackedByName.TryGetValue(combatantId, out var owner) &&
                   owner.CombatantId.Equals(combatantId, StringComparison.OrdinalIgnoreCase) ? owner : null;
        }
    }

    private ActPlayerIdentity? ResolveTrackedPlayerUnsafe(
        string actorId,
        string ownerId,
        string actorName)
    {
        if (owners.IsCompanion(actorId)) return null;
        if (!string.IsNullOrEmpty(ownerId) && trackedByActorId.TryGetValue(ownerId, out var owner))
        {
            return owner;
        }
        if (!string.IsNullOrEmpty(actorId) && trackedByActorId.TryGetValue(actorId, out var direct))
        {
            return direct;
        }
        if (!string.IsNullOrEmpty(actorId) &&
            owners.OwnerOf(actorId) is { Length: > 0 } mappedOwnerId &&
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
            owners.CreditTo(targetId)) ?? true;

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
        string? sourceId, string[]? mitigations = null)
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
                SourceId, mitigations);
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
