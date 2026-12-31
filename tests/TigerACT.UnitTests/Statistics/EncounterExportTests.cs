using System.Text;
using TigerACT.ActRuntime;
using TigerACT.Core.Models;
using TigerACT.Meter;
using TigerACT.Plugin;
using TigerACT.UI;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "replay")]
public sealed class EncounterExportTests
{
    private readonly Encounter encounter = SampleEncounterFactory.CreateMeter(DateTimeOffset.UnixEpoch);
    private readonly MeterSettings settings = new PluginConfiguration().Meter;
    private readonly UiText text = new();

    [Fact]
    public void MissingLocalPlayerDoesNotExportSomeoneElse()
    {
        var data = encounter with { Combatants = [encounter.Combatants[0] with { IsLocalPlayer = false }], SegmentRecords = [] };
        var result = EncounterTextExporter.Format(data, settings, text, preset: EncounterExportPreset.SelfOnly);
        Assert.Contains("未识别本人", result, StringComparison.Ordinal);
        Assert.DoesNotContain(data.Combatants[0].Name, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(EncounterExportPreset.SelfOnly)]
    [InlineData(EncounterExportPreset.PartyMultiline)]
    [InlineData(EncounterExportPreset.PartySummary)]
    [InlineData(EncounterExportPreset.Custom)]
    public void TakenUsesElapsedTimeAndDamageTakenShare(EncounterExportPreset preset)
    {
        var first = new Combatant("1", "Alice", "SAM", true, 5000, 0, 0, TotalDamageTaken: 90000);
        var other = new Combatant("2", "Bob", "WAR", false, 15000, 0, 0, TotalDamageTaken: 30000);
        var data = encounter with { Combatants = [other, first], SegmentRecords = [],
            EndTime = encounter.StartTime.AddSeconds(60), CombatDuration = TimeSpan.FromSeconds(30) };
        settings.SortMode = MeterSortMode.Taken;
        var result = EncounterTextExporter.Format(data, settings, text, preset: preset);
        Assert.Contains("DTPS", result, StringComparison.Ordinal);
        Assert.DoesNotContain("eDPS", result, StringComparison.Ordinal);
        Assert.Contains("75", result, StringComparison.Ordinal);
        if (preset == EncounterExportPreset.SelfOnly) Assert.Contains("1,500", result, StringComparison.Ordinal);
    }

    [Fact]
    public void PartySummaryUsesSingleLineWithPlayerSeparators()
    {
        var summary = EncounterTextExporter.Format(encounter, settings, text, preset: EncounterExportPreset.PartySummary);

        Assert.Contains('[', summary);
        Assert.Contains(" | ", summary);
        Assert.DoesNotContain('\n', summary);
    }

    [Theory]
    [InlineData(EncounterExportPreset.PartyMultiline, "\n")]
    [InlineData(EncounterExportPreset.SelfOnly, "死亡")]
    [InlineData(EncounterExportPreset.HealerSummary, "HPS")]
    public void PresetFormatsItsExpectedFields(EncounterExportPreset preset, string marker)
    {
        var result = EncounterTextExporter.Format(encounter, settings, text, preset: preset);

        Assert.Contains(marker, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, "1")]
    [InlineData(0, "1 | 2 | LB")]
    [InlineData(8, "1 | 2 | LB")]
    public void ExportLimitsRankedRowsAndKeepsLimitBreakLast(int maxPlayers, string ranks)
    {
        var data = encounter with
        {
            Combatants = [new("Limit Break", "Limit Break", "", false, 5000, 0, 0),
                new("1", "Alice", "SAM", true, 3000, 0, 0), new("2", "Bob", "WAR", false, 2000, 0, 0)],
            SegmentRecords = [],
        };
        Assert.Equal(ranks, EncounterTextExporter.Format(data, settings, text, preset: EncounterExportPreset.Custom,
            customTemplate: "{rows}", customRowTemplate: "{rank}", maxPlayers: maxPlayers));
    }

    [Fact]
    public void CustomTemplateExpandsRows()
    {
        var result = EncounterTextExporter.Format(encounter, settings, text,
            preset: EncounterExportPreset.Custom,
            customTemplate: "CUSTOM {title} ({duration}): {rows}",
            customRowTemplate: "{rank}:{job}={rate}");

        Assert.StartsWith("CUSTOM ", result, StringComparison.Ordinal);
        Assert.Contains('=', result);
    }

    [Fact]
    public void AnonymousExportMasksPartyNames()
    {
        settings.PlayerIdentityMode = PlayerIdentityMode.Anonymous;
        var result = EncounterTextExporter.Format(encounter, settings, text, preset: EncounterExportPreset.PartySummary);

        var player = encounter.Combatants.First(c => !c.IsLocalPlayer && !MeterService.IsLimitBreak(c));
        Assert.DoesNotContain(player.Name, result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EchoCommandsStayWithinUtf8Budget()
    {
        var lines = EncounterTextExporter.BuildChatCommands(encounter, settings, text, GameChatChannel.Echo,
            preset: EncounterExportPreset.PartySummary, maxUtf8Bytes: 150);

        Assert.InRange(lines.Count, 1, EncounterTextExporter.MaximumChatLinesPerExport);
        Assert.All(lines, line =>
        {
            Assert.StartsWith("/e ", line, StringComparison.Ordinal);
            Assert.True(EncounterTextExporter.IsAllowedChatCommand(line));
            Assert.InRange(Encoding.UTF8.GetByteCount(line), 1, 150);
        });
    }

    [Theory]
    [InlineData(GameChatChannel.Party, "/p ")]
    [InlineData(GameChatChannel.FreeCompany, "/fc ")]
    public void SharedCommandsRequireExactConfirmation(GameChatChannel channel, string prefix)
    {
        Assert.True(EncounterTextExporter.IsAllowedChatCommand(prefix + "test", channel));
        Assert.False(EncounterTextExporter.IsAllowedChatCommand(prefix + "test"));
        Assert.False(EncounterTextExporter.IsAllowedChatCommand(prefix + "test\n/logout", channel));
        Assert.False(EncounterTextExporter.IsAllowedChatCommand("/a test", channel));
    }

    [Theory]
    [InlineData("/shutdown now")]
    [InlineData("/e hello\n/logout")]
    [InlineData("/p 1. PLD 10k")]
    [InlineData("/a 1. PLD 10k")]
    [InlineData("/fc 1. PLD 10k")]
    [InlineData("/cwls1 1. PLD 10k")]
    public void RejectsUnsafeCommandsAndSharedChannels(string command)
        => Assert.False(EncounterTextExporter.IsAllowedChatCommand(command));

    [Theory]
    [InlineData("01", "04D6|Futures Rewritten (Ultimate)|x", 1)]
    [InlineData("02", "10000001|Alice|x", 2)]
    [InlineData("00", "40000010|x", 0)]
    [InlineData("21", "40000010|x", 0)]
    [InlineData("33", "40000010|x", 0)]
    [InlineData("260", "40000010|x", 0)]
    [InlineData("261", "40000010|x", 0)]
    [InlineData("abc", "40000010|x", 0)]
    public void ReplayKeepsOnlyZoneAndPrimaryPlayerTypes(string type, string payload, int expected)
    {
        var time = new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.FromHours(8));
        Assert.Equal(expected, SelfHostedActRuntime.ReplayDetectedType($"{type}|{time:O}|{payload}"));
    }
}
