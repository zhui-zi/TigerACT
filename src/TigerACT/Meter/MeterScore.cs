using System.Numerics;
using TigerACT.Core.Models;
using TigerACT.Fflogs;

namespace TigerACT.Meter;

// A score belongs to a single pull, even when the meter displays cumulative totals.
internal readonly struct MeterScore
{
    private readonly Combatant? source;
    private MeterScore(Combatant member) => source = member;

    internal static MeterScore For(Encounter encounter, Combatant? member)
    {
        if (member is null || MeterService.IsLimitBreak(member.Id, member.Name)) return default;
        if (encounter.FflogsRankingEncounter is { } pull)
        {
            var ranked = FflogsEstimateService.ResolveRankingCombatant(pull, member.Id, member.Name);
            if (ranked is not null && FflogsEstimateService.HasPersistedEstimate(ranked)) return new(ranked);
            // A live aggregate may still contain a score from the previous pull.
            if (encounter.IsActive) return default;
        }
        return FflogsEstimateService.HasPersistedEstimate(member) ? new(member) : default;
    }

    internal static MeterScore Local(Encounter encounter)
    {
        var members = encounter.Combatants;
        for (var i = 0; i < members.Count; i++)
            if (members[i].IsLocalPlayer) return For(encounter, members[i]);
        return default;
    }

    internal bool Available => source is not null;
    internal Vector4 Color => source?.FflogsPercentile is { } value
        ? FflogsEstimateService.ColorForPercentile(value) : Vector4.Zero;
    internal string Text => source is null ? "—" :
        $"{Math.Round(source.FflogsPercentile!.Value):0}{(source.FflogsDataStale ? "*" : "")}";
    internal string Description => source is null ? "" :
        $"FF Logs · {source.FflogsMetric} 估算 {Text} · {source.FflogsEncounterName}\n" +
        $"参考数据 {source.FflogsDataUpdatedAt!.Value.LocalDateTime:yyyy-MM-dd HH:mm}" +
        (source.FflogsDataStale ? "（已过期）" : "");
}
