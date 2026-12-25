using TigerACT.ActRuntime;
using TigerACT.Core.State;
using TigerACT.Fflogs;
using TigerACT.Meter;
using TigerACT.Plugin;
using TigerACT.UI;

internal static class MeterPresentationTests
{
    internal static void Run()
    {
        var config = new PluginConfiguration
        {
            Version = 1,
            Meter = new() { Width = 400, Columns = MeterColumns.Share | MeterColumns.Deaths }
        };
        config.Normalize();
        Check(config.Meter.Columns == MeterSettings.DefaultColumns && config.Meter.Width == MeterSettings.DefaultWidth,
            "Initial column migration");
        config.Version = 1;
        config.Meter.Columns = MeterColumns.Total;
        config.Meter.Width = 305;
        config.Normalize();
        config.Normalize();
        Check(config.Meter.Width == 305 && (config.Meter.Columns & ~MeterSettings.SupportColumns) == MeterColumns.Total,
            "Custom columns or width changed");

        var encounter = NativeUiTests.Sample();
        var settings = new MeterSettings();
        var store = new EncounterStateStore();
        store.Replace(encounter, [encounter]);
        var service = new MeterService(store, settings);
        MeterFrame Frame(MeterSortMode mode)
        {
            settings.SortMode = mode;
            var selected = service.DisplayEncounter!;
            return MeterFrame.Create(selected, service.GetRows(selected), settings, new UiText());
        }
        string Value(MeterFrame frame, MeterColumns flag) =>
            frame.Lines[0].Values[Array.FindIndex(frame.Headings, c => c.Flag == flag)];

        var damage = Frame(MeterSortMode.Dps);
        Check(damage.Headings.Select(c => c.Heading).SequenceEqual(["D%", "DPS", "暴%", "直%", "最高伤害", "死"]) &&
              damage.Position == "2/8" && damage.Total == "135,211" && damage.Lines[0].Fraction == 1 &&
              damage.Lines[0].Icon == 62134 && Value(damage, MeterColumns.Share) == "19.5%", "Damage output");
        Check(ReferenceEquals(service.GetRows(), service.GetRows()), "Stable meter rows were rebuilt");
        var healing = Frame(MeterSortMode.Hps);
        Check(healing.Metric == "HPS" && healing.Lines[0].Job == "AST" && healing.Total == "14,465" &&
              Value(healing, MeterColumns.Effective) == "1.84M" && Value(healing, MeterColumns.Critical) == "31.8%" &&
              Value(healing, MeterColumns.Overheal) == "19.5%", "Healing output");
        var taken = Frame(MeterSortMode.Taken);
        Check(taken.Metric == "DTPS" && taken.Lines[0].Job == "WAR" && taken.Position == "7/8" &&
              Value(taken, MeterColumns.Taken) == "778.4k" && Value(taken, MeterColumns.Received) == "340.1k",
            "Incoming output");
        settings.DisplayScope = MeterDisplayScope.Self;
        settings.PlayerIdentityMode = PlayerIdentityMode.Anonymous;
        var personal = Frame(MeterSortMode.Dps);
        Check(personal.Lines.Length == 1 && personal.Position == "1/1" && personal.Total == "23,702" &&
              personal.Lines[0].Player != "Tiger Test" && Value(personal, MeterColumns.Share) == "100%", "Personal scope");
        settings.Columns = MeterColumns.None;
        Check(Frame(MeterSortMode.Hps).Headings is [{ Heading: "HPS" }], "Minimal columns");
        foreach (var kind in new[] { "20", "21" })
        {
            var line = new ParsedLogLine(DateTimeOffset.UtcNow, $"{kind}|time|source|name|BBD8|skill");
            Check(line.TryGetPhaseAction(out var action) && CurrentFflogsEncounterTable.ObservePhase(1327, 1, action) == 2 &&
                CurrentFflogsEncounterTable.ObservePhase(999, 1, action) == 1, "Ranked fight phase marker");
        }
        Console.WriteLine("PASS  Meter defaults, migration, damage, healing, incoming, privacy, projection and phase detection");
    }

    private static void Check(bool pass, string name)
    {
        if (!pass) throw new InvalidOperationException(name);
    }
}
