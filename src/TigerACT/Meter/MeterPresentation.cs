using System.Globalization;
using TigerACT.Core.Models;
using TigerACT.UI;

namespace TigerACT.Meter;

internal readonly record struct MeterLine(string Id, string Player, string Job, uint Icon, string Rank,
    float Fraction, int Role, bool Local, string[] Values, MeterScore Score = default);

internal readonly record struct MeterColumn(MeterColumns Flag, string Title, string Heading, int Priority);

internal sealed record MeterFrame(string Metric, string Total, string Position, MeterColumn[] Headings,
    int Primary, MeterLine[] Lines)
{
    internal int ScoreColumn { get; init; } = -1;
    private MeterNpcNames? NpcNames { get; init; }

    private static readonly MeterColumn[] Damage =
    [
        new(MeterColumns.Share, "占比", "D%", 9),
        new(MeterColumns.Total, "总伤害", "伤害", 3),
        new(MeterColumns.Uptime, "活跃率", "活跃%", 4),
        new(MeterColumns.Hps, "HPS", "HPS", 2),
        new(MeterColumns.Rdps, "rDPS", "rDPS", 2),
        new(MeterColumns.EncDps, "EncDPS", "EncDPS", 2),
        new(MeterColumns.Critical, "暴击", "暴%", 6),
        new(MeterColumns.Direct, "直击", "直%", 5),
        new(MeterColumns.CriticalDirect, "直暴", "直暴%", 4),
        new(MeterColumns.Highest, "最高伤害", "最高伤害", 7),
        new(MeterColumns.Deaths, "死亡", "死", 8),
    ];

    private static readonly MeterColumn[] Healing =
    [
        new(MeterColumns.Share, "占比", "H%", 9),
        new(MeterColumns.Total, "总治疗", "治疗", 3),
        new(MeterColumns.Critical, "暴击", "暴%", 6),
        new(MeterColumns.EHps, "eHPS", "eHPS", 9),
        new(MeterColumns.Effective, "有效治疗", "有效", 8),
        new(MeterColumns.Overheal, "过量治疗", "过量%", 7),
        new(MeterColumns.Deaths, "死亡", "死", 5),
    ];

    private static readonly MeterColumn[] Incoming =
    [
        new(MeterColumns.Share, "占比", "T%", 9),
        new(MeterColumns.Taken, "总承伤", "承伤", 8),
        new(MeterColumns.Received, "受治疗", "受治疗", 6),
        new(MeterColumns.Deaths, "死亡", "死", 7),
    ];

    internal static ReadOnlySpan<MeterColumn> Options(MeterSortMode mode) => mode switch
    {
        MeterSortMode.Hps => Healing,
        MeterSortMode.Taken => Incoming,
        _ => Damage,
    };

    internal static string MetricName(MeterSettings settings) => settings.SortMode switch
    {
        MeterSortMode.Hps => "HPS",
        MeterSortMode.Taken => "DTPS",
        _ => settings.DpsMetric switch
        {
            DpsMetric.Adps => "aDPS",
            DpsMetric.Ndps => "nDPS",
            DpsMetric.Rdps => "rDPS",
            DpsMetric.ExtDps => "ExtDPS",
            _ => "DPS",
        },
    };

    internal static bool IsPrimary(MeterColumn column, MeterSettings settings) => column.Flag switch
    {
        MeterColumns.Rdps => settings.DpsMetric == DpsMetric.Rdps,
        MeterColumns.EncDps => settings.DpsMetric == DpsMetric.EncDps,
        _ => false,
    };

    private static string Number(double value) => value.ToString("N0", CultureInfo.InvariantCulture);
    private static string Compact(long amount) => amount switch
    {
        >= 1_000_000 => (amount / 1_000_000d).ToString("0.00", CultureInfo.InvariantCulture) + "M",
        >= 100_000 => (amount / 1_000d).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        _ => Number(amount),
    };
    private static string Percent(double? percent) => percent.HasValue
        ? percent.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "—";

    internal static MeterFrame Create(Encounter? encounter, IReadOnlyList<CombatantRow> rows,
        MeterSettings settings, UiText text, bool showEstimates = false, MeterFrame? previous = null)
    {
        MeterNpcNames? npcNames = null;
        if (settings.BlurNames)
        {
            var id = encounter?.Id ?? Guid.Empty;
            npcNames = previous?.NpcNames is { } names && names.EncounterId == id ? names : new MeterNpcNames(id);
        }

        var mode = settings.SortMode;
        var metric = MetricName(settings);
        var columns = new List<MeterColumn>(11);
        foreach (var column in Options(mode))
            if ((settings.Columns & column.Flag) != 0 && !IsPrimary(column, settings)) columns.Add(column);
        var primary = (settings.Columns & MeterColumns.Share) != 0 ? 1 : 0;
        columns.Insert(primary, new(MeterColumns.None, metric, metric, 10));
        var scoreColumn = -1;
        var players = 0;
        int? rank = null;
        double maximum = 1, total = 0;
        long amount = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (showEstimates && mode == MeterSortMode.Dps && scoreColumn < 0 &&
                encounter is not null && MeterScore.For(encounter, row.Member).Available)
            {
                scoreColumn = columns.Count;
                columns.Add(new(MeterColumns.None, "FF Logs · DPS 估算", "估算", 8));
            }
            if (row.Rank.HasValue) players++;
            if (row.IsLocalPlayer) rank = row.Rank;
            var rate = row.Rate(mode);
            maximum = Math.Max(maximum, rate);
            total += rate;
            amount += mode == MeterSortMode.Taken ? row.Member?.TotalDamageTaken ?? 0 : row.TotalHealing;
        }

        var lines = new MeterLine[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var member = row.Member;
            var score = scoreColumn < 0 ? default : MeterScore.For(encounter!, member);
            var lb = MeterService.IsLimitBreak(row.Id, row.Name);
            var label = lb ? "极限技" : npcNames != null ? npcNames.Get(row.Id, row.Name) :
                member == null || encounter == null ? row.Name :
                PlayerIdentityFormatter.Format(member, encounter.Combatants, settings, text);
            var job = lb ? "LB" : JobDisplayFormatter.NormalizeJobCode(row.Job);
            var role = lb ? 3 : JobRoleClassifier.IsHealer(job) ? 2 :
                job is "PLD" or "WAR" or "DRK" or "GNB" or "GLA" or "MRD" ? 0 : 1;
            var rate = row.Rate(mode);
            var values = new string[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                values[i] = columns[i].Flag switch
                {
                    MeterColumns.None => i == primary ? Number(rate) : score.Text,
                    MeterColumns.Share => Percent(mode switch
                    {
                        MeterSortMode.Hps => row.TotalHealing * 100d / Math.Max(1, amount),
                        MeterSortMode.Taken => (member?.TotalDamageTaken ?? 0) * 100d / Math.Max(1, amount),
                        _ => row.DamagePercent,
                    }),
                    MeterColumns.Total => Compact(mode == MeterSortMode.Hps ? row.TotalHealing : row.TotalDamage),
                    MeterColumns.Taken => Compact(member?.TotalDamageTaken ?? 0),
                    MeterColumns.Received => Compact(member?.TotalHealingTaken ?? 0),
                    MeterColumns.Effective => Compact(member?.EffectiveHealing ?? 0),
                    MeterColumns.Overheal => member?.TotalHealing > 0 ? Percent(member.OverhealPercent) : "—",
                    MeterColumns.EHps => Number(row.EHps),
            MeterColumns.Uptime => Percent(row.ActiveUptimePercent),
            MeterColumns.Hps => Number(row.Hps),
                    MeterColumns.Rdps => Number(row.Rdps),
                    MeterColumns.EncDps => Number(row.EncDps),
                    MeterColumns.Critical when mode == MeterSortMode.Hps =>
                        Percent(MeterService.CalculateHitRate(member?.CriticalHeals ?? 0, member?.HealHits ?? 0)),
                    MeterColumns.Critical => Percent(row.CriticalHitPercent),
                    MeterColumns.Direct => Percent(row.DirectHitPercent),
                    MeterColumns.CriticalDirect => Percent(row.CriticalDirectHitPercent),
                    MeterColumns.Highest => Compact(row.HighestDamage),
                    MeterColumns.Deaths => row.Deaths == 0 ? "·" : Number(row.Deaths),
                    _ => "",
                };
            }
            lines[index] = new(row.Id, label, job, JobDisplayFormatter.IconId(job), row.Rank?.ToString() ?? "",
                Math.Clamp((float)(rate / maximum), 0f, 1f), role, row.IsLocalPlayer, values, score);
        }

        if (settings.Layout == MeterLayout.ByRole)
            lines = lines.OrderBy(line => line.Role).ToArray();
        var position = rank is null ? $"{players}人" : $"{rank}/{players}";
        return new(metric, Number(total), position, columns.ToArray(), primary, lines)
        {
            ScoreColumn = scoreColumn,
            NpcNames = npcNames,
        };
    }
}
