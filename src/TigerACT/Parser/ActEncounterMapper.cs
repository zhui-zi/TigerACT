using System.Runtime.CompilerServices;
using TigerACT.ActRuntime;
using TigerACT.Core.Models;

namespace TigerACT.Parser;

public static class ActEncounterMapper
{
    private static readonly ConditionalWeakTable<ActActionSummarySnapshot, ActionSummary> Rows = new();
    private static readonly ConditionalWeakTable<ActionPage<ActActionSummarySnapshot>, ActionPage<ActionSummary>> Pages = new();
    private static readonly ConditionalWeakTable<ActDeathEventSnapshot, DeathEvent> Deaths = new();

    private static IReadOnlyList<ActionSummary> MapActions(IReadOnlyList<ActActionSummarySnapshot> source)
    {
        if (source.Count == 0) return [];
        if (source is not ActionPages<ActActionSummarySnapshot> pages)
            return source.Select(MapActionSummary).ToArray();

        var result = new ActionPage<ActionSummary>[pages.Pages.Length];
        for (var i = 0; i < result.Length; i++)
            result[i] = Pages.GetValue(pages.Pages[i], static page => new(page.Actor, page.Kind,
                Array.ConvertAll(page.Rows, static row => Rows.GetValue(row, MapActionSummary))));
        return new ActionPages<ActionSummary>(result);
    }

    public static Encounter Map(ActEncounterSnapshot source)
    {
        var combatants = source.Combatants.Select(MapCombatant).ToArray();
        var actions = MapActions(source.ActionSummaries);
        var deaths = source.DeathEvents.Count == 0 ? [] :
            source.DeathEvents.Select(static death => Deaths.GetValue(death, MapDeathEvent)).ToArray();

        return new Encounter(
            source.Id, source.StartTime, source.EndTime, source.ZoneName, source.EnemyName,
            combatants, deaths, actions)
        {
            TerritoryId = source.TerritoryId == 0 ? null : source.TerritoryId,
            TimeAnchor = source.TimeAnchor,
            CombatDuration = source.CombatDuration,
            IsTransitioning = source.IsTransitioning,
            PartyCapacity = Math.Max(0, source.PartyCapacity),
            ParsedPlayers = source.ParsedPlayers?.Select(MapCombatant).ToArray(),
            ParserContext = source.ParserContext,
        };
    }

    private static Combatant MapCombatant(ActCombatantSnapshot combatant) => new(
        combatant.Id,
        combatant.Name,
        combatant.Job,
        combatant.IsLocalPlayer,
        combatant.TotalDamage,
        combatant.TotalHealing,
        combatant.Deaths,
        NormalizeRate(combatant.Dps),
        NormalizeRate(combatant.EncDps),
        NormalizeRate(combatant.ExtDps),
        Math.Max(0, combatant.DamageHits),
        Math.Max(0, combatant.CriticalHits),
        Math.Max(0, combatant.CriticalDirectHits),
        Rdps: NormalizeRate(combatant.Rdps),
        DirectHits: Math.Max(0, combatant.DirectHits),
        HighestDamageAction: combatant.HighestDamageAction ?? string.Empty,
        HighestDamage: Math.Max(0, combatant.HighestDamage),
        PartyGroup: Math.Clamp(combatant.PartyGroup, 0, 3),
        TotalDamageTaken: Math.Max(0, combatant.TotalDamageTaken),
        TotalHealingTaken: Math.Max(0, combatant.TotalHealingTaken),
        TotalOverheal: Math.Max(0, combatant.TotalOverheal),
        HealHits: Math.Max(0, combatant.HealHits),
        CriticalHeals: Math.Max(0, combatant.CriticalHeals),
        Adps: combatant.Adps,
        Ndps: combatant.Ndps,
        RaidBuffGivenDamage: combatant.RaidBuffGivenDamage,
        RaidBuffReceivedDamage: combatant.RaidBuffReceivedDamage,
        ActiveTimeSeconds: combatant.ActiveTimeSeconds,
        ActiveUptimePercent: combatant.ActiveUptimePercent,
        EHps: combatant.EHps,
        RaidBuffBreakdown: combatant.RaidBuffBreakdown);

    private static ActionSummary MapActionSummary(ActActionSummarySnapshot summary) => new(
        summary.CombatantId,
        summary.ActionName,
        Math.Max(0, summary.TotalDamage),
        Math.Max(0, summary.TotalHealing),
        Math.Max(0, summary.Uses),
        Math.Max(0, summary.Crits),
        Math.Max(0, summary.DirectHits),
        Math.Max(0, summary.CriticalDirectHits),
        Math.Max(0, summary.MinAmount),
        Math.Max(0, summary.MaxAmount),
        Math.Max(0, summary.TotalOverheal),
        (ActionSummaryKind)summary.Kind,
        summary.CounterpartyName ?? string.Empty);

    private static DeathEvent MapDeathEvent(ActDeathEventSnapshot death) => new(
        death.Timestamp,
        death.CombatantId,
        death.CombatantName,
        death.LastDamageSource,
        death.LastDamageAction,
        Math.Max(0, death.LastDamageAmount),
        death.RecapEvents?.Select(static item => new DeathRecapEvent(
            item.Timestamp,
            (DeathRecapEventKind)item.Kind,
            item.SourceName,
            item.ActionName,
            Math.Max(0, item.Amount),
            Math.Max(0, item.Overheal),
            item.IsCritical,
            item.IsDirect,
            item.TargetHpAfter,
            item.TargetMaxHp,
            item.SourceId, item.ActiveMitigations)).ToArray());

    private static double NormalizeRate(double value)
        => double.IsFinite(value) ? value : 0;
}
