using TigerACT.Core.Models;
using TigerACT.Meter;

namespace TigerACT.Encounters;

internal static class EncounterWindow
{
    internal static IReadOnlyList<Combatant> OrderCombatantsForDisplay(
        Encounter encounter,
        double encounterDuration,
        MeterSortMode sortMode,
        DpsMetric dpsMetric)
        => encounter.Combatants
            .OrderBy(static combatant => MeterService.IsLimitBreak(combatant))
            .ThenByDescending(combatant => ResolveRate(
                combatant,
                encounterDuration,
                sortMode,
                dpsMetric))
            .ToArray();

    internal static double ResolveRate(
        Combatant combatant,
        double encounterDuration,
        MeterSortMode sortMode,
        DpsMetric dpsMetric)
    {
        if (sortMode == MeterSortMode.Taken) return combatant.TotalDamageTaken / Math.Max(1, encounterDuration);
        if (sortMode == MeterSortMode.Hps)
        {
            return combatant.TotalHealing / Math.Max(1, encounterDuration);
        }

        return dpsMetric switch
        {
            DpsMetric.Adps when combatant.Adps > 0 => combatant.Adps,
            DpsMetric.Ndps when combatant.Ndps > 0 => combatant.Ndps,
            DpsMetric.Rdps when combatant.Rdps > 0 => combatant.Rdps,
            DpsMetric.Dps when combatant.Dps > 0 => combatant.Dps,
            DpsMetric.ExtDps when combatant.ExtDps > 0 => combatant.ExtDps,
            DpsMetric.EncDps when combatant.EncDps > 0 => combatant.EncDps,
            _ => combatant.TotalDamage / Math.Max(1, encounterDuration),
        };
}
}
