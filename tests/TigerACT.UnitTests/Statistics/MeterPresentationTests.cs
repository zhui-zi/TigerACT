using TigerACT.ActRuntime;
using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Fflogs;
using TigerACT.Meter;
using TigerACT.Plugin;
using TigerACT.UI;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class MeterPresentationTests
{
    private readonly MeterSettings settings = new();
    private readonly MeterService meter;

    public MeterPresentationTests()
    {
        var encounter = SampleEncounterFactory.CreateMeter(DateTimeOffset.UnixEpoch);
        var store = new EncounterStateStore();
        store.Replace(encounter, [encounter]);
        meter = new MeterService(store, settings);
    }

    [Theory]
    [InlineData(400, MeterColumns.Share | MeterColumns.Deaths, MeterSettings.DefaultWidth, MeterSettings.DefaultColumns)]
    [InlineData(305, MeterColumns.Total, 305, MeterColumns.Total | MeterSettings.SupportColumns)]
    public void MigratesLegacyDefaultsAndPreservesCustomColumns(
        int width, MeterColumns columns, int expectedWidth, MeterColumns expectedColumns)
    {
        var config = new PluginConfiguration { Version = 1, Meter = new() { Width = width, Columns = columns } };

        config.Normalize();
        Assert.Equal(expectedWidth, config.Meter.Width);
        Assert.Equal(expectedColumns, config.Meter.Columns);

        config.Normalize();
        Assert.Equal(expectedWidth, config.Meter.Width);
        Assert.Equal(expectedColumns, config.Meter.Columns);
    }

    [Fact]
    public void DamageFrameShowsRankShareAndJobIcon()
    {
        var frame = Frame(MeterSortMode.Dps);

        Assert.Equal(new[] { "D%", "DPS", "暴%", "直%", "最高伤害", "死" }, frame.Headings.Select(c => c.Heading));
        Assert.Equal("2/8", frame.Position);
        Assert.Equal("135,211", frame.Total);
        Assert.Equal(1f, frame.Lines[0].Fraction);
        Assert.Equal(62134u, frame.Lines[0].Icon);
        Assert.Equal("19.5%", Value(frame, MeterColumns.Share));
    }

    [Fact]
    public void MeterJobColorsMatchCombatRoles()
    {
        var sample = meter.DisplayEncounter!;
        var fight = sample with
        {
            Combatants = JobDisplayFormatter.SupportedJobCodes.Select(job =>
                sample.Combatants[0] with { Id = job, Job = job }).ToArray(),
        };
        var frame = MeterFrame.Create(fight, meter.GetRows(fight), settings, new UiText());
        Assert.Equal(JobDisplayFormatter.SupportedJobCodes.Count, frame.Lines.Length);
        foreach (var line in frame.Lines)
        {
            var rgb = Plugin.Plugin.JobColor(line);
            var red = rgb >> 16;
            var green = (rgb >> 8) & 255;
            var blue = rgb & 255;
            Assert.True(line.Role switch
            {
                0 => blue > Math.Max(red, green),
                1 => red > Math.Max(green, blue),
                2 => green > Math.Max(red, blue),
                _ => false,
            }, $"{line.Job} color #{rgb:X6} does not match role {line.Role}.");
        }
    }

    [Fact]
    public void StableMeterReusesRows()
    {
        Frame(MeterSortMode.Dps);
        Assert.Same(meter.GetRows(), meter.GetRows());
    }

    [Fact]
    public void MeterBarsFollowActorsAndRetargetFromTheDisplayedWidth()
    {
        var bars = new MeterBarAnimation();
        var id = meter.DisplayEncounter!.Id;
        var frame = Frame(MeterSortMode.Dps);
        var swapped = frame with { Lines = [frame.Lines[1] with { Fraction = 1f }, frame.Lines[0] with { Fraction = 0f }] };
        bars.Update(frame, id, settings, 0);
        bars.Update(swapped, id, settings, 0.05);
        Assert.Equal(frame.Lines[1].Fraction, bars[0]);
        Assert.Equal(1f, bars[1]);

        bars.Update(swapped, id, settings, 0.13);
        var midway = bars[1];
        Assert.InRange(midway, 0.01f, 0.49f);
        Assert.Equal(0f, swapped.Lines[1].Fraction);
        bars.Update(frame, id, settings, 0.13);
        Assert.Equal(midway, bars[0]);
        bars.Update(frame with { }, id, settings, 0.20);
        Assert.InRange(bars[0], midway, 0.99f);
        bars.Update(frame, id, settings, 0.30);
        Assert.Equal(1f, bars[0]);
    }

    [Fact]
    public void MeterBarsResetOnEncounterMetricOrScopeChanges()
    {
        var bars = new MeterBarAnimation();
        var frame = Frame(MeterSortMode.Dps);
        var lower = frame with { Lines = [frame.Lines[0] with { Fraction = 0.4f }] };
        var next = Guid.NewGuid();
        bars.Update(frame, meter.DisplayEncounter!.Id, settings, 0);
        bars.Update(lower, next, settings, 0.01);
        Assert.Equal(0.4f, bars[0]);
        settings.DpsMetric = DpsMetric.Rdps;
        bars.Update(frame, next, settings, 0.02);
        Assert.Equal(1f, bars[0]);
        settings.SortMode = MeterSortMode.Hps;
        bars.Update(lower, next, settings, 0.03);
        Assert.Equal(0.4f, bars[0]);
        settings.DisplayScope = MeterDisplayScope.Self;
        bars.Update(frame, next, settings, 0.04);
        Assert.Equal(1f, bars[0]);
    }

    [Fact]
    public void HealingFrameShowsEffectiveHealingCritsAndOverheal()
    {
        var frame = Frame(MeterSortMode.Hps);

        Assert.Equal("HPS", frame.Metric);
        Assert.Equal("AST", frame.Lines[0].Job);
        Assert.Equal("14,465", frame.Total);
        Assert.Equal("1.84M", Value(frame, MeterColumns.Effective));
        Assert.Equal("31.8%", Value(frame, MeterColumns.Critical));
        Assert.Equal("19.5%", Value(frame, MeterColumns.Overheal));
    }

    [Fact]
    public void IncomingFrameShowsDamageTakenAndHealingReceived()
    {
        var frame = Frame(MeterSortMode.Taken);

        Assert.Equal("DTPS", frame.Metric);
        Assert.Equal("WAR", frame.Lines[0].Job);
        Assert.Equal("7/8", frame.Position);
        Assert.Equal("778.4k", Value(frame, MeterColumns.Taken));
        Assert.Equal("340.1k", Value(frame, MeterColumns.Received));
    }

    [Fact]
    public void PersonalScopeRecomputesShareAndMasksThePlayer()
    {
        settings.DisplayScope = MeterDisplayScope.Self;
        settings.PlayerIdentityMode = PlayerIdentityMode.Anonymous;
        var frame = Frame(MeterSortMode.Dps);

        Assert.NotEqual("Tiger Test", Assert.Single(frame.Lines).Player);
        Assert.Equal("1/1", frame.Position);
        Assert.Equal("23,702", frame.Total);
        Assert.Equal("100%", Value(frame, MeterColumns.Share));
    }

    [Fact]
    public void NpcNamesFollowPlayersAcrossSortingAndLeaveLimitBreakIntact()
    {
        var example = meter.DisplayEncounter!;
        var lb = example.Combatants[0] with { Id = "Limit Break", Name = "Limit Break", Job = "" };
        var fight = example with { Combatants = [.. example.Combatants, lb] };
        settings.BlurNames = true;
        var rows = meter.GetRows(fight);
        var frame = MeterFrame.Create(fight, rows, settings, new UiText());
        Assert.Equal("极限技", Assert.Single(frame.Lines, line => line.Job == "LB").Player);
        var names = frame.Lines.ToDictionary(line => line.Id, line => line.Player);
        Assert.All(rows, row => Assert.NotEqual(row.Name, names[row.Id]));

        settings.SortMode = MeterSortMode.Hps;
        settings.Layout = MeterLayout.ByRole;
        settings.PlayerIdentityMode = PlayerIdentityMode.Job;
        var healing = MeterFrame.Create(fight, meter.GetRows(fight), settings, new UiText(), previous: frame);
        Assert.All(healing.Lines, line => Assert.Equal(names[line.Id], line.Player));
        Assert.Equal("Tiger Test", Assert.Single(fight.Combatants, member => member.IsLocalPlayer).Name);
    }

    [Fact]
    public void LargeRostersGetDistinctNpcNamesEvenWithoutActorIds()
    {
        var aliases = new MeterNpcNames(Guid.NewGuid());
        var names = Enumerable.Range(1, 120).Select(i => aliases.Get("", $"Player {i}")).ToArray();
        Assert.Distinct(names);
        Assert.Contains("塔塔露", names);
        Assert.Equal(names[0], aliases.Get("", "Player 1"));
        Assert.DoesNotContain(aliases.Get("new", "Player 121"), names);
    }

    [Fact]
    public void EmptyColumnSelectionKeepsThePrimaryMetric()
    {
        settings.DisplayScope = MeterDisplayScope.Self;
        settings.PlayerIdentityMode = PlayerIdentityMode.Anonymous;
        settings.Columns = MeterColumns.None;
        Assert.Equal("HPS", Assert.Single(Frame(MeterSortMode.Hps).Headings).Heading);
    }

    [Theory]
    [InlineData(MeterLayout.List)]
    [InlineData(MeterLayout.Horizontal)]
    [InlineData(MeterLayout.ByRole)]
    public void ScoreFollowsThePlayerWithoutChangingRanksOrTotals(MeterLayout layout)
    {
        settings.Layout = layout;
        var example = meter.DisplayEncounter!;
        var fight = example with
        {
            Combatants = example.Combatants.Select(c => c.IsLocalPlayer ? Scored(c, 95.2) : c).ToArray(),
        };
        var rows = meter.GetRows(fight);
        var normal = MeterFrame.Create(fight, rows, settings, new UiText());
        var scored = MeterFrame.Create(fight, rows, settings, new UiText(), showEstimates: true);
        Assert.Equal(-1, normal.ScoreColumn);
        Assert.Equal(normal.Total, scored.Total);
        Assert.Equal(normal.Lines.Select(r => (r.Id, r.Rank)), scored.Lines.Select(r => (r.Id, r.Rank)));
        Assert.Equal("估算", scored.Headings[scored.ScoreColumn].Heading);
        Assert.Equal("95", Assert.Single(scored.Lines, line => line.Local).Values[scored.ScoreColumn]);
        Assert.All(scored.Lines.Where(r => !r.Local), r => Assert.Equal("—", r.Values[scored.ScoreColumn]));
        Assert.Equal("95", MeterScore.Local(fight).Text);
        settings.SortMode = MeterSortMode.Hps;
        Assert.Equal(-1, MeterFrame.Create(fight, rows, settings, new UiText(), true).ScoreColumn);
    }

    [Fact]
    public void ParserScopeKeepsItsOwnTotalsAndUsesScoresFromTheSameFight()
    {
        var example = meter.DisplayEncounter!;
        var player = example.Combatants.First(c => c.IsLocalPlayer);
        var parsed = player with { TotalDamage = player.TotalDamage + 100 };
        var fight = example with { Combatants = [Scored(player, 82)], ParsedPlayers = [parsed] };
        var store = new EncounterStateStore();
        store.Replace(fight, [fight]);
        settings.DisplayScope = MeterDisplayScope.ParserScope;
        var projected = new MeterService(store, settings).DisplayEncounter!;
        Assert.Same(parsed, Assert.Single(projected.Combatants));
        Assert.Equal("82", MeterScore.Local(projected).Text);
        Assert.Null(fight.FflogsRankingEncounter);
    }

    [Fact]
    public void LiveScoresUseTheCurrentPullAndFinishedScoresSurviveReload()
    {
        var fight = meter.DisplayEncounter!;
        var player = fight.Combatants.First(c => c.IsLocalPlayer);
        var current = Scored(player, 0) with { FflogsDataStale = true };
        var total = fight with
        {
            EndTime = null,
            Combatants = [Scored(player, 98)],
            FflogsRankingEncounter = fight with { Combatants = [current] },
        };
        Assert.Equal("0*", MeterScore.Local(total).Text);
        var next = total with { FflogsRankingEncounter = fight with { Combatants = [player] } };
        Assert.False(MeterScore.Local(next).Available);
        Assert.Equal("98", MeterScore.Local(next with { EndTime = DateTimeOffset.UnixEpoch }).Text);
        Assert.Equal("98", MeterScore.Local(next with { EndTime = DateTimeOffset.UnixEpoch, FflogsRankingEncounter = null }).Text);
        Assert.False(MeterScore.For(fight, current with { FflogsMetric = "rdps" }).Available);
        Assert.False(MeterScore.For(fight, current with { Id = "Limit Break" }).Available);
    }

    private static Combatant Scored(Combatant member, double score) => member with
    {
        FflogsPercentile = score, FflogsMetric = "DPS", FflogsEncounterName = "Raid",
        FflogsDataUpdatedAt = DateTimeOffset.UnixEpoch,
    };

    [Theory]
    [InlineData("20")]
    [InlineData("21")]
    public void PhaseActionAdvancesOnlyTheRankedFight(string kind)
    {
        var line = new ParsedLogLine(DateTimeOffset.UnixEpoch, $"{kind}|time|source|name|BBD8|skill");

        Assert.True(line.TryGetPhaseAction(out var action));
        Assert.Equal(2, CurrentFflogsEncounterTable.ObservePhase(1327, 1, action));
        Assert.Equal(1, CurrentFflogsEncounterTable.ObservePhase(999, 1, action));
    }

    private MeterFrame Frame(MeterSortMode mode)
    {
        settings.SortMode = mode;
        var encounter = meter.DisplayEncounter!;
        return MeterFrame.Create(encounter, meter.GetRows(encounter), settings, new UiText());
    }

    private static string Value(MeterFrame frame, MeterColumns column)
        => frame.Lines[0].Values[Array.FindIndex(frame.Headings, c => c.Flag == column)];
}
