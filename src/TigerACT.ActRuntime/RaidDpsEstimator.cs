using Advanced_Combat_Tracker;
using System.Globalization;
using static TigerACT.ActRuntime.ParsedLogLine;

namespace TigerACT.ActRuntime;

public static class RaidDpsModelInfo
{
    public const string OwnershipModel = "SharedBaseLog-v1";

    public const string StatusEngine = "Causal-2s";
}

/// <summary>
/// Estimates raid-contributing damage from committed effective damage and network
/// status add/remove lines. Published percentage and Crit/DH formulas provide the
/// component values; cross-component interaction is an explicitly versioned model.
/// Player base critical/direct chances are inferred conservatively from unbuffed hits.
/// </summary>
internal sealed class RaidDpsEstimator
{
    private static readonly TimeSpan PendingActionLifetime = TimeSpan.FromSeconds(2);
    // Status and action packets share the same bounded correlation horizon, so
    // delayed removals do not require a separately fitted production timeout.
    private static readonly TimeSpan StatusRemoveGracePeriod = PendingActionLifetime;
    private const uint LifeSurgeStatusId = 0x74;
    private const double DefaultCriticalChance = 0.25;
    private const double DefaultDirectHitChance = 0.25;
    private const double BaselinePriorHits = 40;
    private readonly object syncRoot = new();
    private readonly Dictionary<RaidStatusKey, RaidStatusInterval> activeStatuses = [];
    private readonly IntervalIndex<RaidStatusInterval> statusHistory = new();
    private readonly Dictionary<string, DateTimeOffset> innerRelease = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlySet<uint>? hammerActions;
    private readonly RaidActorIndex actors;
    private readonly Dictionary<(RaidActor From, RaidActor To, uint Status), double> transfers = [];
    private readonly Dictionary<RaidActor, double> damageAdjustments = [];
    private readonly Dictionary<RaidActor, HitBaseline> hitBaselines = [];
    private readonly Dictionary<PeriodicSnapshotKey, PeriodicBuffSnapshotInterval>
        activePeriodicSnapshots = [];
    private readonly IntervalIndex<PeriodicBuffSnapshotInterval> periodicSnapshotHistory = new();
    private readonly Dictionary<DamageActionKey, Queue<GuaranteedHitDimensions>>
        pendingGuaranteedActions = [];
    private readonly Dictionary<RaidActor, TechnicalFinishApplication>
        technicalFinishApplicationsBySource = [];
    private readonly Dictionary<string, DateTimeOffset> reassembleByActorId =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReassembleAction> consumedReassembleByActorId =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> lifeSurgeByActorId =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> pendingLifeSurgeRemovalByActorId =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ContextualGuaranteedAction> consumedLifeSurgeByActorId =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<uint, bool> isWeaponskillAction;
    private bool encounterActive;

    public RaidDpsEstimator(
        Func<uint, bool>? isWeaponskillAction = null, IReadOnlySet<uint>? hammerActions = null)
    {
        // The network action-effect line has no action category. Fail closed when a host
        // cannot provide game metadata rather than promoting arbitrary same-timestamp Crits.
        this.isWeaponskillAction = isWeaponskillAction ?? (static _ => false);
        this.hammerActions = hammerActions;
        actors = new RaidActorIndex(BindIdentity);
    }

    [Flags]
    private enum GuaranteedHitDimensions
    {
        None = 0,
        Critical = 1,
        DirectHit = 2,
    }

    internal enum AttributionKind
    {
        Percentage,
        Critical,
        DirectHit,
    }

    private static readonly IReadOnlyDictionary<uint, GuaranteedHitDimensions>
        GuaranteedActionsById = new Dictionary<uint, GuaranteedHitDimensions>
        {
            // These action IDs are protocol-stable; localized names are deliberately not used.
            [0x1D3F] = GuaranteedHitDimensions.Critical, // Midare Setsugekka
            [0x4066] = GuaranteedHitDimensions.Critical, // Kaeshi: Setsugekka
            [0x64B5] = GuaranteedHitDimensions.Critical, // Ogi Namikiri
            [0x64B6] = GuaranteedHitDimensions.Critical, // Kaeshi: Namikiri
            [0x9066] = GuaranteedHitDimensions.Critical, // Tendo Setsugekka
            [0x9068] = GuaranteedHitDimensions.Critical, // Tendo Kaeshi Setsugekka
            [0x9076] = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit, // Full Metal Field
            [0x64C0] = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit, // Starfall Dance
        [0x4051] = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit, // Inner Chaos
        [0x404F] = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit, // Chaotic Cyclone
        [0x6499] = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit, // Primal Rend
        [0x905F] = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit, // Primal Ruination
        };

    private static readonly HashSet<uint> ReassembleWeaponskills =
    [
        // Reassemble is contextual, but the action category is represented by stable IDs too.
        0x4072, // Drill
        0x4073, // Bioblaster
        0x4074, // Air Anchor
        0x64BC, // Chain Saw
        0x9075, // Excavator
    ];

    private static readonly IReadOnlyDictionary<uint, double>
        TechnicalFinishMultipliersByActionId = new Dictionary<uint, double>
        {
            [0x81C1] = 1.03, // Three-step Technical Finish
            [0x81C2] = 1.05, // Four-step Technical Finish
        };

    private static readonly IReadOnlyDictionary<uint, RaidBuffDefinition> StatusesById =
        new Dictionary<uint, RaidBuffDefinition>
        {
            // Percentage damage buffs.
            [0x756] = RaidBuffDefinition.Damage(1.06), // Divination
            [0x4A1] = RaidBuffDefinition.Damage(1.05), // Brotherhood
            [0xA8F] = RaidBuffDefinition.Damage(1.05), // Searing Light
            [0xA27] = RaidBuffDefinition.Damage(1.03), // Arcane Circle
            [0x511] = RaidBuffDefinition.Damage(1.05), // Embolden (party)
            [0xE65] = RaidBuffDefinition.Damage(1.05), // Starry Muse
            [0x839] = RaidBuffDefinition.Damage(1.05), // Standard Finish (partner)
            [0xF09] = RaidBuffDefinition.Damage(1.05), // Dokumori
            [0xF2F] = RaidBuffDefinition.Damage(1.06), // The Balance
            [0xF31] = RaidBuffDefinition.Damage(1.06), // The Spear
            [0x8A9] = RaidBuffDefinition.Damage(1.01), // Mage's Ballad
            [0x8A8] = RaidBuffDefinition.Critical(0.02), // The Wanderer's Minuet
            [0x8AA] = RaidBuffDefinition.Direct(0.03), // Army's Paeon
            [0xB94] = RaidBuffDefinition.Damage(1.04), // Radiant Finale

            // Critical/direct-hit buffs.
            [0x312] = RaidBuffDefinition.Critical(0.10), // Battle Litany
            [0x4C5] = RaidBuffDefinition.Critical(0.10), // Chain Stratagem
            [0x721] = RaidBuffDefinition.CriticalDirect(0.20, 0.20), // Devilment
            [0x08D] = RaidBuffDefinition.Direct(0.20), // Battle Voice
        };

    private static readonly IReadOnlyDictionary<string, RaidBuffDefinition> StatusesByName =
        new Dictionary<string, RaidBuffDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["Divination"] = RaidBuffDefinition.Damage(1.06),
            ["占卜"] = RaidBuffDefinition.Damage(1.06),
            ["Brotherhood"] = RaidBuffDefinition.Damage(1.05),
            ["义结金兰：攻击"] = RaidBuffDefinition.Damage(1.05),
            ["Searing Light"] = RaidBuffDefinition.Damage(1.05),
            ["灼热之光"] = RaidBuffDefinition.Damage(1.05),
            ["Arcane Circle"] = RaidBuffDefinition.Damage(1.03),
            ["神秘环"] = RaidBuffDefinition.Damage(1.03),
            ["Embolden"] = RaidBuffDefinition.Damage(1.05),
            ["鼓励"] = RaidBuffDefinition.Damage(1.05),
            ["Starry Muse"] = RaidBuffDefinition.Damage(1.05),
            ["星空构想"] = RaidBuffDefinition.Damage(1.05),
            ["Standard Finish"] = RaidBuffDefinition.Damage(1.05),
            ["标准舞步结束"] = RaidBuffDefinition.Damage(1.05),
            ["Dokumori"] = RaidBuffDefinition.Damage(1.05),
            ["介毒之术"] = RaidBuffDefinition.Damage(1.05),
            ["The Balance"] = RaidBuffDefinition.Damage(1.06),
            ["太阳神之衡"] = RaidBuffDefinition.Damage(1.06),
            ["The Spear"] = RaidBuffDefinition.Damage(1.06),
            ["Mage's Ballad"] = RaidBuffDefinition.Damage(1.01),
            ["战争神之枪"] = RaidBuffDefinition.Damage(1.06),
            ["Radiant Finale"] = RaidBuffDefinition.Damage(1.04),
            ["光明神的最终乐章"] = RaidBuffDefinition.Damage(1.04),
            ["Battle Litany"] = RaidBuffDefinition.Critical(0.10),
            ["战斗连祷"] = RaidBuffDefinition.Critical(0.10),
            ["Chain Stratagem"] = RaidBuffDefinition.Critical(0.10),
            ["连环计"] = RaidBuffDefinition.Critical(0.10),
            ["Devilment"] = RaidBuffDefinition.CriticalDirect(0.20, 0.20),
            ["进攻之探戈"] = RaidBuffDefinition.CriticalDirect(0.20, 0.20),
            ["Battle Voice"] = RaidBuffDefinition.Direct(0.20),
            ["战斗之声"] = RaidBuffDefinition.Direct(0.20),
        };

    public void StartEncounter(DateTimeOffset startTime, IReadOnlyList<ActPlayerIdentity>? roster = null)
    {
        lock (syncRoot)
        {
            actors.StartEncounter(roster);
            PruneExpiredStatuses(startTime);
            statusHistory.Clear();
            foreach (var status in activeStatuses.Values)
                statusHistory.Add(status, startTime, status.EndTime);
            damageAdjustments.Clear();
            transfers.Clear();
            hitBaselines.Clear();
            activePeriodicSnapshots.Clear();
            periodicSnapshotHistory.Clear();
            PrunePendingGuaranteedActions(startTime);
            PruneTechnicalFinishApplications(startTime);
            PruneReassemble(startTime);
            PruneLifeSurge(startTime);
            encounterActive = true;
        }
    }

    public void FinishEncounter()
    {
        lock (syncRoot)
        {
            encounterActive = false;
        }
    }

    public void Reset()
    {
        lock (syncRoot)
        {
            encounterActive = false;
            activeStatuses.Clear();
            statusHistory.Clear();
            damageAdjustments.Clear();
            transfers.Clear();
            hitBaselines.Clear();
            actors.Reset();
            activePeriodicSnapshots.Clear();
            periodicSnapshotHistory.Clear();
            pendingGuaranteedActions.Clear();
            technicalFinishApplicationsBySource.Clear();
            innerRelease.Clear();
            reassembleByActorId.Clear();
            consumedReassembleByActorId.Clear();
            lifeSurgeByActorId.Clear();
            pendingLifeSurgeRemovalByActorId.Clear();
            consumedLifeSurgeByActorId.Clear();
        }
    }

    public bool ObserveNetworkLine(DateTimeOffset timestamp, string rawLine)
        => Observe(new ParsedLogLine(timestamp, rawLine));

    internal bool Observe(in ParsedLogLine line)
    {
        var (timestamp, fields) = line;
        if (fields.Length < 2) return false;
        if (fields[0] == "03")
        {
            if (fields.Length >= 7)
            {
                lock (syncRoot) actors.ObserveCombatant(fields);
            }
            return false;
        }

        if (fields[0] is "21" or "22")
        {
            ObserveActionLine(line);
            return false;
        }

        if (fields[0] == "25")
        {
            if (fields.Length >= 3)
            {
                lock (syncRoot)
                {
                    ClearLifeSurge(NormalizeActorId(fields[2]));
                }
            }
            return false;
        }

        ObserveStatusFields(timestamp, fields);
        return false;
    }

    private void ObserveStatusFields(DateTimeOffset timestamp, string[] fields)
    {
        if (fields.Length < 9 || fields[0] is not ("26" or "30") ||
            !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var statusId))
        {
            return;
        }

        var sourceId = fields[5];
        var targetId = fields[7];
        lock (syncRoot)
        {
            var source = actors.Observe(sourceId, fields[6]);
            var target = actors.Observe(targetId, fields[8]);
            if (source == default || target == default) return;
            var key = new RaidStatusKey(statusId, source, target);
            var periodicKey = new PeriodicSnapshotKey(source, target, NormalizePeriodicEffectName(fields[3]));
            PruneExpiredStatuses(timestamp);
            PruneExpiredPeriodicSnapshots(timestamp);
            PruneTechnicalFinishApplications(timestamp);
            PruneReassemble(timestamp);
            PruneLifeSurge(timestamp);
            if (fields[0] == "30")
            {
                if (statusId == 0x499) innerRelease.Remove(NormalizeActorId(targetId));
                if (statusId == 0x353)
                {
                    reassembleByActorId.Remove(NormalizeActorId(sourceId));
                }
                if (IsContextualGuaranteedCriticalStatus(statusId))
                {
                    ObserveLifeSurgeRemoval(timestamp, NormalizeActorId(targetId));
                }
                if (activeStatuses.Remove(key, out var removed))
                {
                    removed.ObserveRemoval(timestamp);
                }
                ClosePeriodicSnapshot(periodicKey, timestamp);
                return;
            }

            if (!double.TryParse(
                    fields[4],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var durationSeconds) ||
                !double.IsFinite(durationSeconds) ||
                durationSeconds <= 0)
            {
                return;
            }

            var isRaidBuff = ResolveDefinition(
                timestamp,
                statusId,
                fields[3],
                source,
                targetId,
                out var definition);
            if (!isRaidBuff && IsTechnicalFinishStatus(statusId, fields[3]))
            {
                // A carrier without its application action has no observable step count;
                // treating it as a fixed 5% window would recreate the attribution bug.
                return;
            }
            var endTime = timestamp.AddSeconds(Math.Min(durationSeconds, 600));
            if (statusId == 0x499) innerRelease[NormalizeActorId(targetId)] = endTime;
            if (statusId == 0xB94 && fields.Length > 9 && int.TryParse(fields[9], out var coda) && coda is >= 1 and <= 3)
                definition = RaidBuffDefinition.Damage(1 + 0.02 * coda);
            if (statusId == 0x353)
            {
                reassembleByActorId[NormalizeActorId(sourceId)] = endTime;
            }
            if (IsContextualGuaranteedCriticalStatus(statusId))
            {
                var actorId = NormalizeActorId(targetId);
                if (!string.IsNullOrEmpty(actorId))
                {
                    lifeSurgeByActorId[actorId] = endTime;
                    pendingLifeSurgeRemovalByActorId.Remove(actorId);
                    consumedLifeSurgeByActorId.Remove(actorId);
                }
            }
            if (!isRaidBuff)
            {
                if (encounterActive)
                {
                    // Unknown statuses are retained only until an effective periodic event
                    // proves the matching DoT or self-status ground effect needs the snapshot.
                    ClosePeriodicSnapshot(periodicKey, timestamp);
                    var buffs = ResolveExternalBuffs(timestamp, actors.Owner(source), actors.Resolve(source), default);
                    var percentageBuffs = PercentageBuffs(buffs);
                    var criticalDirectBuffs = CriticalDirectBuffs(buffs);
                    var snapshot = new PeriodicBuffSnapshotInterval(
                        periodicKey,
                        timestamp,
                        endTime,
                        percentageBuffs,
                        criticalDirectBuffs);
                    activePeriodicSnapshots[periodicKey] = snapshot;
                    periodicSnapshotHistory.Add(snapshot, timestamp, endTime);
                }
                return;
            }

            foreach (var prior in activeStatuses.Keys.Where(k => k.StatusId == statusId &&
                         k.Target == target && k.Source != source).ToArray())
            {
                activeStatuses[prior].ObserveRemoval(timestamp);
                activeStatuses.Remove(prior);
            }
            if (activeStatuses.TryGetValue(key, out var existing))
            {
                if (existing.Definition == definition)
                {
                    // Refresh is a new observed lifetime even when the carrier rounds to
                    // the same nominal duration. Reset both nominal and bounded fallback.
                    var oldEnd = existing.EndTime;
                    existing.Refresh(endTime);
                    if (encounterActive) statusHistory.Extend(existing, oldEnd, existing.EndTime);
                    return;
                }

                existing.ObserveRemoval(timestamp);
            }

            var interval = new RaidStatusInterval(
                key,
                timestamp,
                endTime,
                endTime + StatusRemoveGracePeriod,
                definition, AttributionStatus(statusId, fields[3]));
            activeStatuses[key] = interval;
            if (encounterActive)
            {
                statusHistory.Add(interval, timestamp, interval.EndTime);
            }
        }
    }

    internal static bool IsDamageSwing(MasterSwing swing)
        => IsDamageSwingType(swing.SwingType);

    internal static bool IsDamageSwingType(int swingType)
        // FFXIV replaces ACT's default damage types when it installs its tables.
        => CombatantData.DamageSwingTypes.Count == 0
            ? swingType is 1 or 2
            : CombatantData.DamageSwingTypes.Contains(swingType);

    internal static bool IsContextualGuaranteedCriticalStatus(uint statusId)
        => statusId == LifeSurgeStatusId;

    internal ActPlayerIdentity? ResolvePetOwner(string name, IReadOnlyList<ActPlayerIdentity> roster)
    {
        lock (syncRoot) return actors.ResolvePetOwner(name, roster);
    }

    internal void ObserveRoster(IReadOnlyList<ActPlayerIdentity> roster)
    {
        lock (syncRoot) actors.ObserveRoster(roster);
    }

    private void BindIdentity(RaidActor name, RaidActor id)
    {
        foreach (var (key, value) in transfers.Where(p => p.Key.From == name || p.Key.To == name).ToArray())
        {
            transfers.Remove(key);
            var bound = (key.From == name ? id : key.From, key.To == name ? id : key.To, key.Status);
            transfers[bound] = transfers.GetValueOrDefault(bound) + value;
        }
        if (damageAdjustments.Remove(name, out var adjustment))
            damageAdjustments[id] = damageAdjustments.GetValueOrDefault(id) + adjustment;
        if (hitBaselines.Remove(name, out var samples))
        {
            if (hitBaselines.TryGetValue(id, out var existing))
                existing.Merge(samples);
            else
                hitBaselines[id] = samples;
        }

        foreach (var key in activePeriodicSnapshots.Keys.Where(k => k.SourceKey == name || k.TargetKey == name).ToArray())
        {
            var next = new PeriodicSnapshotKey(actors.Resolve(key.SourceKey), actors.Resolve(key.TargetKey), key.EffectName);
            if (activePeriodicSnapshots.Remove(key, out var snapshot)) activePeriodicSnapshots.TryAdd(next, snapshot);
        }
    }

    internal void ObserveEffectiveDamage(EffectiveDamageEvent item, ActPlayerIdentity owner)
        => ObserveEffectiveDamage(item, RaidActor.FromPlayer(owner),
            owner.EntityId == 0 ? owner.DisplayName : owner.Name);

    // Imported pulls use the eight-digit network ID as the combatant key.
    internal void ObserveEffectiveDamage(EffectiveDamageEvent item, string ownerName)
        => ObserveEffectiveDamage(item, ActorFromLabel(ownerName), ownerName);

    private void ObserveEffectiveDamage(EffectiveDamageEvent item, RaidActor owner, string ownerName)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (syncRoot)
        {
            if (!encounterActive || item.Amount <= 0) return;
            var source = actors.Observe(item.SourceId, item.SourceName);
            var target = actors.Observe(item.TargetId, item.TargetName);
            if (owner.Id == 0)
            {
                var ownerId = RaidActor.ParseId(item.OwnerId);
                var known = ownerId != 0 ? new RaidActor(ownerId) : actors.Owner(source);
                if (known.Id != 0) owner = known;
            }
            if (owner.Id != 0) actors.RememberName(owner, ownerName);
            var attacker = actors.Resolve(owner);
            if (attacker == default) return;

            var damage = item.Amount;
            var critical = item.Critical;
            var directHit = item.DirectHit;
            var isDot = item.IsPeriodic;
            var timestamp = item.Timestamp;
            var guaranteedDimensions = isDot ? GuaranteedHitDimensions.None : ConsumeGuaranteedDimensions(item);
            var (percentageBuffs, criticalDirectBuffs) = ResolveDamageBuffs(item, attacker, source, target);
            var damageAfterPercentageRemoval = (double)damage;
            var pendingContributions = new List<PendingContribution>();
            var percentageMultiplier = 1.0;
            if (percentageBuffs.Count > 0)
            {
                percentageMultiplier = percentageBuffs.Aggregate(
                    1.0,
                    static (current, status) => current * status.DamageMultiplier);
                if (percentageMultiplier > 1)
                {
                    damageAfterPercentageRemoval = damage / percentageMultiplier;
                    var lostDamage = damage - damageAfterPercentageRemoval;
                    var combinedLog = Math.Log(percentageMultiplier);
                    foreach (var status in percentageBuffs)
                    {
                        var contribution = lostDamage *
                                           Math.Log(status.DamageMultiplier) /
                                           combinedLog;
                        QueueContribution(
                            pendingContributions,
                            attacker,
                            status.Source, status.StatusId,
                            contribution,
                            AttributionKind.Percentage);
                    }
                }
            }

            var criticalBuffs = criticalDirectBuffs
                .Where(static status => status.CriticalChance > 0)
                .ToArray();
            var directBuffs = criticalDirectBuffs
                .Where(static status => status.DirectHitChance > 0)
                .ToArray();
            var baseline = hitBaselines.GetValueOrDefault(attacker) ?? new HitBaseline();
            hitBaselines[attacker] = baseline;
            var unbuffedCriticalChance = baseline.ResolveCriticalChance();
            var unbuffedDirectChance = baseline.ResolveDirectHitChance();

            if (isDot && (criticalBuffs.Length > 0 || directBuffs.Length > 0))
            {
                TransferDotCriticalDirectContribution(
                    pendingContributions,
                    attacker,
                    damageAfterPercentageRemoval,
                    unbuffedCriticalChance,
                    unbuffedDirectChance,
                    criticalBuffs,
                    directBuffs);
            }
            else
            {
                TransferGuaranteedCriticalDirectContribution(
                    pendingContributions,
                    attacker,
                    damageAfterPercentageRemoval,
                    unbuffedCriticalChance,
                    guaranteedDimensions,
                    criticalBuffs,
                    directBuffs);

                if ((guaranteedDimensions & GuaranteedHitDimensions.Critical) == 0 &&
                    critical && criticalBuffs.Length > 0)
                {
                    var criticalMultiplier = 1.35 + unbuffedCriticalChance;
                    var combinedHitMultiplier = criticalMultiplier * (directHit ? 1.25 : 1);
                    var criticalPortion = LogWeightedBonusPortion(
                        damageAfterPercentageRemoval,
                        criticalMultiplier,
                        combinedHitMultiplier);
                    var buffedCriticalChance = Math.Clamp(
                        unbuffedCriticalChance + criticalBuffs.Sum(static status => status.CriticalChance),
                        0.01,
                        1);
                    foreach (var status in criticalBuffs)
                    {
                        QueueContribution(
                            pendingContributions,
                            attacker,
                            status.Source, status.StatusId,
                            criticalPortion * status.CriticalChance / buffedCriticalChance,
                            AttributionKind.Critical);
                    }
                }

                if ((guaranteedDimensions & GuaranteedHitDimensions.DirectHit) == 0 &&
                    directHit && directBuffs.Length > 0)
                {
                    var criticalMultiplier = critical ? 1.35 + unbuffedCriticalChance : 1;
                    var combinedHitMultiplier = criticalMultiplier * 1.25;
                    var directPortion = LogWeightedBonusPortion(
                        damageAfterPercentageRemoval,
                        1.25,
                        combinedHitMultiplier);
                    var buffedDirectChance = Math.Clamp(
                        unbuffedDirectChance + directBuffs.Sum(static status => status.DirectHitChance),
                        0.01,
                        1);
                    foreach (var status in directBuffs)
                    {
                        QueueContribution(
                            pendingContributions,
                            attacker,
                            status.Source, status.StatusId,
                            directPortion * status.DirectHitChance / buffedDirectChance,
                            AttributionKind.DirectHit);
                    }
                }
            }

            ApplyOwnership(
                pendingContributions,
                damage,
                damageAfterPercentageRemoval,
                percentageMultiplier);

            if (!isDot && criticalBuffs.Length == 0 && directBuffs.Length == 0)
            {
                baseline.Observe(
                    critical,
                    directHit,
                    (guaranteedDimensions & GuaranteedHitDimensions.Critical) == 0,
                    (guaranteedDimensions & GuaranteedHitDimensions.DirectHit) == 0);
            }
        }
    }

    private void ObserveActionLine(in ParsedLogLine line)
    {
        var (timestamp, fields) = line;
        if (fields.Length < 24 || line.Action is not { ActionId: { } actionId } action)
            return;

        lock (syncRoot)
        {
            PrunePendingGuaranteedActions(timestamp);
            PruneTechnicalFinishApplications(timestamp);
            PruneReassemble(timestamp);
            PruneLifeSurge(timestamp);
            var sourceId = action.SourceId;
            if (TechnicalFinishMultipliersByActionId.TryGetValue(actionId, out var multiplier))
            {
                // Status 0x71E is shared by every finish rank; only the application action
                // carries the completed-step multiplier that each target window must retain.
                technicalFinishApplicationsBySource[RaidActor.FromPacket(fields[2], fields[3])] =
                    new TechnicalFinishApplication(timestamp, multiplier);
            }
            var key = new DamageActionKey(
                timestamp,
                RaidActor.FromPacket(fields[2], fields[3]),
                RaidActor.FromPacket(fields[6], fields[7]),
                NormalizePeriodicEffectName(fields[5]));
            var dimensions = GuaranteedActionsById.GetValueOrDefault(actionId);
            if (hammerActions?.Contains(actionId) == true ||
                (actionId is 3549 or 3550) && innerRelease.GetValueOrDefault(sourceId) > timestamp)
                dimensions = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit;
            if (dimensions == GuaranteedHitDimensions.None &&
                (reassembleByActorId.ContainsKey(sourceId) || consumedReassembleByActorId.ContainsKey(sourceId)) &&
                (isWeaponskillAction(actionId) || ReassembleWeaponskills.Contains(actionId)))
            {
                if (reassembleByActorId.Remove(sourceId))
                {
                    dimensions = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit;
                    consumedReassembleByActorId[sourceId] = new ReassembleAction(timestamp, actionId);
                }
                else if (consumedReassembleByActorId.TryGetValue(sourceId, out var consumed) &&
                         consumed.Timestamp == timestamp && consumed.ActionId == actionId)
                {
                    // A single AoE action has one raw line per target; every target shares
                    // the guarantee even though Reassemble itself is consumed only once.
                    dimensions = GuaranteedHitDimensions.Critical | GuaranteedHitDimensions.DirectHit;
                }
            }
            if (dimensions == GuaranteedHitDimensions.None)
            {
                dimensions = ResolveLifeSurgeDimensions(
                    timestamp,
                    sourceId,
                    actionId,
                    action.DamageHitCount,
                    action.HasCriticalDamage);
            }
            if (dimensions == GuaranteedHitDimensions.None)
            {
                return;
            }

            EnqueueGuaranteedDimensions(key, action.DamageHitCount, dimensions);
        }
    }

    private GuaranteedHitDimensions ResolveLifeSurgeDimensions(
        DateTimeOffset timestamp,
        string sourceId,
        uint actionId,
        int damageEffectCount,
        bool hasCriticalDamage)
    {
        if (string.IsNullOrEmpty(sourceId) ||
            damageEffectCount == 0 ||
            !hasCriticalDamage ||
            !isWeaponskillAction(actionId))
        {
            return GuaranteedHitDimensions.None;
        }

        if (consumedLifeSurgeByActorId.TryGetValue(sourceId, out var consumed) &&
            consumed.Timestamp == timestamp && consumed.ActionId == actionId)
        {
            // AoE targets arrive as separate action lines but share one Life Surge consume.
            return GuaranteedHitDimensions.Critical;
        }

        if (pendingLifeSurgeRemovalByActorId.TryGetValue(sourceId, out var removal) &&
            removal == timestamp)
        {
            pendingLifeSurgeRemovalByActorId.Remove(sourceId);
            consumedLifeSurgeByActorId[sourceId] = new ContextualGuaranteedAction(timestamp, actionId);
            return GuaranteedHitDimensions.Critical;
        }

        if (!lifeSurgeByActorId.Remove(sourceId, out var endTime) || endTime <= timestamp)
        {
            return GuaranteedHitDimensions.None;
        }
        consumedLifeSurgeByActorId[sourceId] = new ContextualGuaranteedAction(timestamp, actionId);
        return GuaranteedHitDimensions.Critical;
    }

    private void ObserveLifeSurgeRemoval(DateTimeOffset timestamp, string actorId)
    {
        if (string.IsNullOrEmpty(actorId) || !lifeSurgeByActorId.Remove(actorId))
        {
            return;
        }

        // FFLogs can order the remove before its packet-correlated damage action. Retain
        // only the exact timestamp; the weaponskill metadata gate still rejects autos/oGCDs.
        pendingLifeSurgeRemovalByActorId[actorId] = timestamp;
    }

    private void EnqueueGuaranteedDimensions(
        DamageActionKey key,
        int effectCount,
        GuaranteedHitDimensions dimensions)
    {
        if (effectCount <= 0 || dimensions == GuaranteedHitDimensions.None)
        {
            return;
        }
        if (!pendingGuaranteedActions.TryGetValue(key, out var queue))
        {
            queue = new Queue<GuaranteedHitDimensions>();
            pendingGuaranteedActions.Add(key, queue);
        }
        for (var index = 0; index < effectCount; index++)
        {
            queue.Enqueue(dimensions);
        }
    }

    private GuaranteedHitDimensions ConsumeGuaranteedDimensions(EffectiveDamageEvent item)
    {
        PrunePendingGuaranteedActions(item.Timestamp);
        var key = new DamageActionKey(
            item.Timestamp,
            RaidActor.FromPacket(item.SourceId, item.SourceName),
            RaidActor.FromPacket(item.TargetId, item.TargetName),
            NormalizePeriodicEffectName(item.AbilityName));
        if (!pendingGuaranteedActions.TryGetValue(key, out var queue) || queue.Count == 0)
        {
            return GuaranteedHitDimensions.None;
        }

        var dimensions = queue.Dequeue();
        if (queue.Count == 0)
        {
            pendingGuaranteedActions.Remove(key);
        }
        return dimensions;
    }

    private void PrunePendingGuaranteedActions(DateTimeOffset timestamp)
    {
        foreach (var key in pendingGuaranteedActions.Keys
                     .Where(key => timestamp - key.Timestamp > PendingActionLifetime)
                     .ToArray())
        {
            pendingGuaranteedActions.Remove(key);
        }
    }

    private void PruneTechnicalFinishApplications(DateTimeOffset timestamp)
    {
        foreach (var pair in technicalFinishApplicationsBySource
                     .Where(pair => timestamp - pair.Value.Timestamp > PendingActionLifetime)
                     .ToArray())
        {
            technicalFinishApplicationsBySource.Remove(pair.Key);
        }
    }

    private void PruneReassemble(DateTimeOffset timestamp)
    {
        foreach (var pair in reassembleByActorId.Where(pair => pair.Value <= timestamp).ToArray())
        {
            reassembleByActorId.Remove(pair.Key);
        }
        foreach (var pair in consumedReassembleByActorId
                     .Where(pair => timestamp - pair.Value.Timestamp > PendingActionLifetime)
                     .ToArray())
        {
            consumedReassembleByActorId.Remove(pair.Key);
        }
    }

    private void PruneLifeSurge(DateTimeOffset timestamp)
    {
        foreach (var pair in lifeSurgeByActorId.Where(pair => pair.Value <= timestamp).ToArray())
        {
            ClearLifeSurge(pair.Key);
        }
        foreach (var pair in pendingLifeSurgeRemovalByActorId
                     .Where(pair => timestamp - pair.Value > PendingActionLifetime)
                     .ToArray())
        {
            pendingLifeSurgeRemovalByActorId.Remove(pair.Key);
        }
        foreach (var pair in consumedLifeSurgeByActorId
                     .Where(pair => timestamp - pair.Value.Timestamp > PendingActionLifetime)
                     .ToArray())
        {
            consumedLifeSurgeByActorId.Remove(pair.Key);
        }
    }

    private void ClearLifeSurge(string actorId)
    {
        if (string.IsNullOrEmpty(actorId))
        {
            return;
        }
        lifeSurgeByActorId.Remove(actorId);
        pendingLifeSurgeRemovalByActorId.Remove(actorId);
        consumedLifeSurgeByActorId.Remove(actorId);
    }

    private static RaidActor ActorFromLabel(string label)
        => label.Length == 8 ? RaidActor.FromPacket(label, label) : RaidActor.FromName(label);

    internal RaidTransfers ResolveTransfers(ActPlayerIdentity player, IReadOnlyList<ActPlayerIdentity>? roster = null)
    {
        lock (syncRoot)
        {
            var actor = actors.Resolve(RaidActor.FromPlayer(player));
            List<RaidBuffTransfer> items = [];
            foreach (var (key, amount) in transfers)
            {
                if (key.From == key.To || (key.From != actor && key.To != actor)) continue;
                var given = key.From == actor;
                var other = given ? key.To : key.From;
                var id = other.Name ?? other.Id.ToString("X8");
                if (roster != null && other.Id != 0)
                    for (var i = 0; i < roster.Count; i++)
                        if (roster[i].EntityId == other.Id) { id = roster[i].CombatantId; break; }
                items.Add(new(key.Status, id, given, amount));
            }
            return new(items);
        }
    }

    internal double ResolveLiveRate(ActPlayerIdentity actor, long damage, double duration, bool confirmed)
        => confirmed ? ResolveRate(actor, damage, duration) : duration > 0 ? damage / duration : 0;
    internal double ResolveRate(ActPlayerIdentity actor, long rawDamage, double duration)
        => ResolveRate(RaidActor.FromPlayer(actor), rawDamage, duration);

    public double ResolveRate(string label, long rawDamage, double duration)
        => ResolveRate(ActorFromLabel(label), rawDamage, duration);

    private double ResolveRate(RaidActor actor, long rawDamage, double duration)
    {
        if (rawDamage < 0 || !double.IsFinite(duration) || duration <= 0) return 0;
        lock (syncRoot)
        {
            var adjustedDamage = rawDamage + damageAdjustments.GetValueOrDefault(actors.Resolve(actor));
            return Math.Max(0, adjustedDamage) / duration;
        }
    }

    internal HitBaselineSnapshot ResolveHitBaseline(string label)
    {
        lock (syncRoot)
        {
            var actor = actors.Resolve(ActorFromLabel(label));
            return (hitBaselines.GetValueOrDefault(actor) ?? new HitBaseline()).Snapshot();
        }
    }

    private bool ResolveDefinition(
        DateTimeOffset timestamp,
        uint statusId,
        string statusName,
        RaidActor source,
        string targetId,
        out RaidBuffDefinition definition)
    {
        if (IsTechnicalFinishStatus(statusId, statusName))
        {
            if (technicalFinishApplicationsBySource.TryGetValue(source, out var application) &&
                application.Timestamp <= timestamp &&
                timestamp - application.Timestamp <= PendingActionLifetime)
            {
                definition = RaidBuffDefinition.Damage(application.DamageMultiplier);
                return true;
            }

            definition = default;
            return false;
        }

        if (IsAstrologianCard(statusId, statusName))
        {
            var targetJobId = actors.JobId(targetId);
            var isBalance = statusId == 0xF2F || statusName.Trim() == "太阳神之衡" ||
                            string.Equals(statusName.Trim(), "The Balance", StringComparison.OrdinalIgnoreCase);
            var isFullStrength = isBalance
                ? IsMeleeOrTank(targetJobId)
                : IsRangedOrHealer(targetJobId);
            // AddCombatant normally provides the target job before status traffic. Retain
            // the historical 6% fallback when a third-party parser omits that metadata.
            definition = RaidBuffDefinition.Damage(targetJobId == 0 || isFullStrength ? 1.06 : 1.03);
            return true;
        }

        return StatusesById.TryGetValue(statusId, out definition) ||
               StatusesByName.TryGetValue(statusName.Trim(), out definition);
    }

    private static uint AttributionStatus(uint status, string name)
    {
        if (StatusesById.ContainsKey(status)) return status;
        return name.Trim().ToUpperInvariant() switch
        {
            "THE BALANCE" or "太阳神之衡" => 0xF2F,
            "THE SPEAR" or "战争神之枪" => 0xF31,
            "DEVILMENT" or "进攻之探戈" => 0x721,
            "STANDARD FINISH" or "标准舞步结束" => 0x839,
            _ => status,
        };
    }

    private static bool IsAstrologianCard(uint statusId, string statusName)
        => statusId is 0xF2F or 0xF31 || statusName.Trim() is "太阳神之衡" or "战争神之枪" ||
           string.Equals(statusName.Trim(), "The Balance", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(statusName.Trim(), "The Spear", StringComparison.OrdinalIgnoreCase);

    private static bool IsMeleeOrTank(uint jobId)
        // AddCombatant carries stable ClassJob row IDs, so role selection remains
        // language-independent and does not depend on display-name metadata.
        => jobId is 19 or 20 or 21 or 22 or 30 or 32 or 34 or 37 or 39 or 41;

    private static bool IsRangedOrHealer(uint jobId)
        => jobId is 23 or 24 or 25 or 27 or 28 or 31 or 33 or 35 or 36 or 38 or 40 or 42;

    private static bool IsTechnicalFinishStatus(uint statusId, string statusName)
        => statusId == 0x71E ||
           string.Equals(statusName.Trim(), "Technical Finish", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(statusName.Trim(), "技巧舞步结束", StringComparison.OrdinalIgnoreCase);

    private (IReadOnlyList<PercentageBuffSnapshot>, IReadOnlyList<CriticalDirectBuffSnapshot>) ResolveDamageBuffs(
        EffectiveDamageEvent item, RaidActor attacker, RaidActor source, RaidActor target)
    {
        if (item.IsPeriodic)
        {
            var key = new PeriodicSnapshotKey(source, target, NormalizePeriodicEffectName(item.AbilityName));
            var debuffs = ResolveExternalBuffs(item.Timestamp, attacker, default, actors.Resolve(target), victimOnly: true);
            if (TryResolvePeriodicBuffSnapshot(key, item.Timestamp, out var snapshot))
            {
                return ([..snapshot.PercentageBuffs, ..PercentageBuffs(debuffs)],
                    [..snapshot.CriticalDirectBuffs, ..CriticalDirectBuffs(debuffs)]);
            }
            // Without an application snapshot, keep target debuffs and hit-time rate attribution.
            var current = ResolveExternalBuffs(item.Timestamp, attacker, actors.Resolve(source), actors.Resolve(target));
            return (PercentageBuffs(debuffs), CriticalDirectBuffs(current));
        }

        var buffs = ResolveExternalBuffs(item.Timestamp, attacker, actors.Resolve(source), actors.Resolve(target));
        return (PercentageBuffs(buffs), CriticalDirectBuffs(buffs));
    }

    private AppliedBuff[] ResolveExternalBuffs(DateTimeOffset timestamp, RaidActor attacker, RaidActor source,
        RaidActor victim, bool victimOnly = false)
    {
        if (attacker == default) return [];
        return statusHistory.At(timestamp)
            .Where(status => status.StartTime <= timestamp && timestamp < status.EndTime)
            .Where(status =>
            {
                var target = actors.Resolve(status.Key.Target);
                return target != default && (target == victim || !victimOnly && (target == attacker || target == source));
            })
            .Select(status => new AppliedBuff(status.AttributionId, actors.Owner(status.Key.Source), status.Definition))
            .Where(buff => buff.Source != default && (buff.Source != attacker || buff.Definition.DamageMultiplier == 1))
            .DistinctBy(buff => buff.StatusId)
            .ToArray();
    }

    private static PercentageBuffSnapshot[] PercentageBuffs(AppliedBuff[] buffs)
        => buffs.Where(static buff => buff.Definition.DamageMultiplier > 1)
            .Select(static buff => new PercentageBuffSnapshot(buff.Source, buff.StatusId, buff.Definition.DamageMultiplier))
            .ToArray();

    private static CriticalDirectBuffSnapshot[] CriticalDirectBuffs(AppliedBuff[] buffs)
        => buffs.Where(static buff => buff.Definition.CriticalChance > 0 || buff.Definition.DirectHitChance > 0)
            .Select(static buff => new CriticalDirectBuffSnapshot(
                buff.Source, buff.StatusId, buff.Definition.CriticalChance, buff.Definition.DirectHitChance))
            .ToArray();

    private bool TryResolvePeriodicBuffSnapshot(
        PeriodicSnapshotKey key,
        DateTimeOffset timestamp,
        out PeriodicBuffSnapshotInterval snapshot)
    {
        var resolved = periodicSnapshotHistory.At(timestamp).LastOrDefault(item =>
            item.Key.EffectName == key.EffectName &&
            actors.Resolve(item.Key.SourceKey) == key.SourceKey &&
            (actors.Resolve(item.Key.TargetKey) == key.TargetKey || item.Key.TargetKey == item.Key.SourceKey) &&
            item.StartTime <= timestamp &&
            timestamp < item.EndTime);
        if (resolved is not null)
        {
            snapshot = resolved;
            return true;
        }
        snapshot = null!;
        return false;
    }

    private void ClosePeriodicSnapshot(PeriodicSnapshotKey key, DateTimeOffset timestamp)
    {
        if (activePeriodicSnapshots.Remove(key, out var snapshot))
        {
            snapshot.EndTime = timestamp < snapshot.EndTime ? timestamp : snapshot.EndTime;
        }
    }

    private void PruneExpiredPeriodicSnapshots(DateTimeOffset timestamp)
    {
        foreach (var pair in activePeriodicSnapshots
                     .Where(pair => pair.Value.EndTime <= timestamp)
                     .ToArray())
        {
            activePeriodicSnapshots.Remove(pair.Key);
        }
    }

    internal static string NormalizePeriodicEffectName(string effectName)
    {
        effectName = effectName.Trim();
        foreach (var suffix in new[] { " (*)", " (DoT)" })
        {
            if (effectName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                effectName = effectName[..^suffix.Length].TrimEnd();
            }
        }
        return effectName.ToUpperInvariant();
    }

    private void TransferGuaranteedCriticalDirectContribution(
        ICollection<PendingContribution> pendingContributions,
        RaidActor attacker,
        double damage,
        double unbuffedCriticalChance,
        GuaranteedHitDimensions dimensions,
        IReadOnlyList<CriticalDirectBuffSnapshot> criticalBuffs,
        IReadOnlyList<CriticalDirectBuffSnapshot> directBuffs)
    {
        var criticalChanceIncrease =
            (dimensions & GuaranteedHitDimensions.Critical) != 0
                ? criticalBuffs.Sum(static status => status.CriticalChance)
                : 0;
        var directChanceIncrease =
            (dimensions & GuaranteedHitDimensions.DirectHit) != 0
                ? directBuffs.Sum(static status => status.DirectHitChance)
                : 0;
        var criticalMultiplier = 1.35 + unbuffedCriticalChance;
        var criticalRatio = criticalChanceIncrease > 0
            ? (criticalMultiplier + criticalChanceIncrease * (criticalMultiplier - 1)) /
              criticalMultiplier
            : 1;
        var directRatio = directChanceIncrease > 0
            ? (1.25 + directChanceIncrease * (1.25 - 1)) / 1.25
            : 1;
        var combinedRatio = criticalRatio * directRatio;
        if (combinedRatio <= 1)
        {
            return;
        }

        // Guaranteed hits still scale with rate buffs. Only their probability sample is
        // deterministic; attribution is the incremental multiplier embedded in the hit.
        if (criticalRatio > 1)
        {
            var portion = LogWeightedBonusPortion(damage, criticalRatio, combinedRatio);
            foreach (var status in criticalBuffs)
            {
                QueueContribution(
                    pendingContributions,
                    attacker,
                    status.Source, status.StatusId,
                    portion * status.CriticalChance / criticalChanceIncrease,
                    AttributionKind.Critical);
            }
        }
        if (directRatio > 1)
        {
            var portion = LogWeightedBonusPortion(damage, directRatio, combinedRatio);
            foreach (var status in directBuffs)
            {
                QueueContribution(
                    pendingContributions,
                    attacker,
                    status.Source, status.StatusId,
                    portion * status.DirectHitChance / directChanceIncrease,
                    AttributionKind.DirectHit);
            }
        }
    }

    private void TransferDotCriticalDirectContribution(
        ICollection<PendingContribution> pendingContributions,
        RaidActor attacker,
        double damage,
        double unbuffedCriticalChance,
        double unbuffedDirectChance,
        IReadOnlyList<CriticalDirectBuffSnapshot> criticalBuffs,
        IReadOnlyList<CriticalDirectBuffSnapshot> directBuffs)
    {
        var criticalIncrease = criticalBuffs.Sum(static status => status.CriticalChance);
        var directIncrease = directBuffs.Sum(static status => status.DirectHitChance);
        var criticalBonus = 1.35 + unbuffedCriticalChance - 1;
        const double directBonus = 1.25 - 1;
        // Compare expected damage with and without the raid bonuses. The product
        // includes the joint crit/direct bonus exactly once, even at the rate cap.
        var criticalRatio = (1 + Math.Min(1, unbuffedCriticalChance + criticalIncrease) * criticalBonus) /
                            (1 + unbuffedCriticalChance * criticalBonus);
        var directRatio = (1 + Math.Min(1, unbuffedDirectChance + directIncrease) * directBonus) /
                          (1 + unbuffedDirectChance * directBonus);
        var combinedRatio = criticalRatio * directRatio;
        var criticalPortion = LogWeightedBonusPortion(damage, criticalRatio, combinedRatio);
        var directPortion = LogWeightedBonusPortion(damage, directRatio, combinedRatio);

        foreach (var status in criticalBuffs)
        {
            QueueContribution(
                pendingContributions,
                attacker,
                status.Source, status.StatusId,
                criticalPortion * status.CriticalChance / criticalIncrease,
                AttributionKind.Critical);
        }
        foreach (var status in directBuffs)
        {
            QueueContribution(
                pendingContributions,
                attacker,
                status.Source, status.StatusId,
                directPortion * status.DirectHitChance / directIncrease,
                AttributionKind.DirectHit);
        }
    }

    private static void QueueContribution(
        ICollection<PendingContribution> pendingContributions,
        RaidActor attacker,
        RaidActor source, uint statusId,
        double amount,
        AttributionKind kind)
    {
        if (!double.IsFinite(amount) || amount <= 0 || attacker == source || source == default)
        {
            return;
        }

        pendingContributions.Add(new PendingContribution(attacker, source, statusId, amount, kind));
    }

    private void ApplyOwnership(
        IReadOnlyCollection<PendingContribution> pendingContributions,
        double rawDamage,
        double damageAfterPercentageRemoval,
        double percentageMultiplier)
    {
        if (pendingContributions.Count == 0)
        {
            return;
        }

        var percentageTotal = pendingContributions
            .Where(static item => item.Kind == AttributionKind.Percentage)
            .Sum(static item => item.Amount);
        var rateTotal = pendingContributions
            .Where(static item => item.Kind != AttributionKind.Percentage)
            .Sum(static item => item.Amount);
        var percentageScale = 1.0;
        var rateScale = 1.0;
        if (percentageTotal > 0 &&
            rateTotal > 0 &&
            percentageMultiplier > 1)
        {
            var damageAfterBothRemoval = damageAfterPercentageRemoval - rateTotal;
            if (damageAfterBothRemoval > 0)
            {
                var rateMultiplier = damageAfterPercentageRemoval / damageAfterBothRemoval;
                var combinedLog = Math.Log(percentageMultiplier * rateMultiplier);
                if (rateMultiplier > 1 && combinedLog > 0)
                {
                    // SharedBaseLog assigns the joint removal in proportion to each
                    // component's log multiplier. This is parameter-free and preserves
                    // both total conservation and the established within-family weights.
                    var totalRemoval = rawDamage - damageAfterBothRemoval;
                    var sharedPercentageTotal =
                        totalRemoval * Math.Log(percentageMultiplier) / combinedLog;
                    var sharedRateTotal = totalRemoval - sharedPercentageTotal;
                    percentageScale = sharedPercentageTotal / percentageTotal;
                    rateScale = sharedRateTotal / rateTotal;
                }
            }
        }

        foreach (var item in pendingContributions)
        {
            var amount = item.Amount * (item.Kind == AttributionKind.Percentage ? percentageScale : rateScale);
            var source = actors.Resolve(item.Source);
            if (!double.IsFinite(amount) || amount <= 0 || source == default || source == item.Attacker)
                continue;
            var key = (source, item.Attacker, item.StatusId);
            transfers[key] = transfers.GetValueOrDefault(key) + amount;
            damageAdjustments[item.Attacker] = damageAdjustments.GetValueOrDefault(item.Attacker) - amount;
            damageAdjustments[source] = damageAdjustments.GetValueOrDefault(source) + amount;
        }
    }

    private void PruneExpiredStatuses(DateTimeOffset timestamp)
    {
        foreach (var pair in activeStatuses.ToArray())
        {
            pair.Value.Advance(timestamp);
            if (pair.Value.State == RaidStatusLifecycleState.ExpiredFallback)
            {
                activeStatuses.Remove(pair.Key);
                continue;
            }

            // A pre-pull application can precede the roster. Keep the same interval in
            // history when its removal starts arriving with entity IDs.
            if (pair.Key.Source.Id != 0 && pair.Key.Target.Id != 0) continue;
            var source = actors.Resolve(pair.Key.Source);
            var target = actors.Resolve(pair.Key.Target);
            if (source == default || target == default) continue;
            var resolved = new RaidStatusKey(pair.Key.StatusId, source, target);
            if (resolved != pair.Key)
            {
                activeStatuses.Remove(pair.Key);
                activeStatuses.TryAdd(resolved, pair.Value);
            }
        }
    }

    private static double LogWeightedBonusPortion(
        double damage,
        double componentMultiplier,
        double combinedMultiplier)
    {
        if (damage <= 0 || componentMultiplier <= 1 || combinedMultiplier <= 1)
        {
            return 0;
        }

        var bonusDamage = damage - (damage / combinedMultiplier);
        return Math.Abs(componentMultiplier - combinedMultiplier) < 0.000001
            ? bonusDamage
            : bonusDamage * Math.Log(componentMultiplier) / Math.Log(combinedMultiplier);
    }

    private sealed class HitBaseline
    {
        private int criticalSamples;
        private int directSamples;
        private int criticalHits;
        private int directHits;

        public void Observe(
            bool critical,
            bool direct,
            bool observeCritical,
            bool observeDirect)
        {
            if (observeCritical)
            {
                criticalSamples++;
                if (critical)
                {
                    criticalHits++;
                }
            }
            if (observeDirect)
            {
                directSamples++;
                if (direct)
                {
                    directHits++;
                }
            }
        }

        public void Merge(HitBaseline other)
        {
            criticalSamples += other.criticalSamples;
            directSamples += other.directSamples;
            criticalHits += other.criticalHits;
            directHits += other.directHits;
        }

        public double ResolveCriticalChance()
            => Math.Clamp(
                ((BaselinePriorHits * DefaultCriticalChance) + criticalHits) /
                (BaselinePriorHits + criticalSamples),
                0.05,
                0.50);

        public double ResolveDirectHitChance()
            => Math.Clamp(
                ((BaselinePriorHits * DefaultDirectHitChance) + directHits) /
                (BaselinePriorHits + directSamples),
                0.05,
                0.50);

        public HitBaselineSnapshot Snapshot()
            => new(
                criticalSamples,
                criticalHits,
                ResolveCriticalChance(),
                directSamples,
                directHits,
                ResolveDirectHitChance());
    }

    // Offline imports may apply unconfirmed hits at the end of the fight.
    private sealed class IntervalIndex<T> where T : class
    {
        private readonly Dictionary<long, List<T>> buckets = [];
        private static long Bucket(DateTimeOffset time) => time.UtcTicks / (10 * TimeSpan.TicksPerSecond);
        public void Clear() => buckets.Clear();
        public IReadOnlyList<T> At(DateTimeOffset time) => buckets.GetValueOrDefault(Bucket(time)) ?? [];
        public void Add(T value, DateTimeOffset start, DateTimeOffset end) => Insert(value, Bucket(start), Bucket(end));
        public void Extend(T value, DateTimeOffset previous, DateTimeOffset end) => Insert(value, Bucket(previous) + 1, Bucket(end));

        private void Insert(T value, long first, long last)
        {
            for (var i = first; i <= last; i++)
            {
                if (!buckets.TryGetValue(i, out var list)) buckets[i] = list = [];
                list.Add(value);
            }
        }
    }
    private readonly record struct RaidStatusKey(uint StatusId, RaidActor Source, RaidActor Target);

    private readonly record struct AppliedBuff(uint StatusId, RaidActor Source, RaidBuffDefinition Definition);

    private readonly record struct PeriodicSnapshotKey(
        RaidActor SourceKey,
        RaidActor TargetKey,
        string EffectName);

    private readonly record struct DamageActionKey(
        DateTimeOffset Timestamp,
        RaidActor SourceKey,
        RaidActor TargetKey,
        string AbilityName);

    private readonly record struct ReassembleAction(DateTimeOffset Timestamp, uint ActionId);

    private readonly record struct ContextualGuaranteedAction(DateTimeOffset Timestamp, uint ActionId);

    private readonly record struct TechnicalFinishApplication(
        DateTimeOffset Timestamp,
        double DamageMultiplier);

    private readonly record struct PercentageBuffSnapshot(
        RaidActor Source, uint StatusId,
        double DamageMultiplier);

    private readonly record struct CriticalDirectBuffSnapshot(
        RaidActor Source, uint StatusId,
        double CriticalChance,
        double DirectHitChance);

    private readonly record struct PendingContribution(
        RaidActor Attacker,
        RaidActor Source, uint StatusId,
        double Amount,
        AttributionKind Kind);

    private sealed record PeriodicBuffSnapshotInterval(
        PeriodicSnapshotKey Key,
        DateTimeOffset StartTime,
        DateTimeOffset InitialEndTime,
        IReadOnlyList<PercentageBuffSnapshot> PercentageBuffs,
        IReadOnlyList<CriticalDirectBuffSnapshot> CriticalDirectBuffs)
    {
        public DateTimeOffset EndTime { get; set; } = InitialEndTime;
    }

    private sealed record RaidStatusInterval(
        RaidStatusKey Key,
        DateTimeOffset StartTime,
        DateTimeOffset InitialNominalEndTime,
        DateTimeOffset InitialFallbackEndTime,
        RaidBuffDefinition Definition, uint AttributionId)
    {
        public DateTimeOffset NominalEndTime { get; private set; } = InitialNominalEndTime;

        public DateTimeOffset EndTime { get; private set; } = InitialFallbackEndTime;

        public RaidStatusLifecycleState State { get; private set; } =
            RaidStatusLifecycleState.ActiveObserved;

        public void Refresh(DateTimeOffset nominalEndTime)
        {
            NominalEndTime = nominalEndTime;
            EndTime = nominalEndTime + StatusRemoveGracePeriod;
            State = RaidStatusLifecycleState.ActiveRefreshed;
        }

        public void ObserveRemoval(DateTimeOffset timestamp)
        {
            EndTime = timestamp < EndTime ? timestamp : EndTime;
            State = RaidStatusLifecycleState.RemovedObserved;
        }

        public void Advance(DateTimeOffset timestamp)
        {
            if (State is RaidStatusLifecycleState.RemovedObserved or
                RaidStatusLifecycleState.ExpiredFallback)
            {
                return;
            }
            if (timestamp >= NominalEndTime)
            {
                // Nominal expiry is evidence to start a bounded wait, not proof that
                // the server-side status already ended for this recipient.
                State = RaidStatusLifecycleState.PendingRemoveGrace;
            }
            if (timestamp >= EndTime)
            {
                State = RaidStatusLifecycleState.ExpiredFallback;
            }
        }
    }

    private enum RaidStatusLifecycleState
    {
        ActiveObserved,
        ActiveRefreshed,
        PendingRemoveGrace,
        RemovedObserved,
        ExpiredFallback,
    }

    private readonly record struct RaidBuffDefinition(
        double DamageMultiplier,
        double CriticalChance,
        double DirectHitChance)
    {
        public static RaidBuffDefinition Damage(double multiplier) => new(multiplier, 0, 0);

        public static RaidBuffDefinition Critical(double chance) => new(1, chance, 0);

        public static RaidBuffDefinition Direct(double chance) => new(1, 0, chance);

        public static RaidBuffDefinition CriticalDirect(double critical, double direct)
            => new(1, critical, direct);
    }
}

internal readonly record struct HitBaselineSnapshot(
    int CriticalSamples,
    int CriticalHits,
    double CriticalChance,
    int DirectHitSamples,
    int DirectHits,
    double DirectHitChance);
