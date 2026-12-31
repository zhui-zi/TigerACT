namespace TigerACT.Meter;

public enum MeterSortMode
{
    Dps,
    Hps,
    Damage,
    Deaths,
    Taken,
}

public static class MeterSortModeOptions
{
    public static IReadOnlyList<MeterSortMode> Supported { get; } =
        [MeterSortMode.Dps, MeterSortMode.Taken, MeterSortMode.Hps];

    public static MeterSortMode Normalize(MeterSortMode mode)
        => mode is MeterSortMode.Hps or MeterSortMode.Taken ? mode : MeterSortMode.Dps;
}

public enum DpsMetric
{
    Dps,
    EncDps,
    ExtDps,
    Rdps,
    Adps,
    Ndps,
    PersonalDps = Dps,
}

public enum PlayerIdentityMode
{
    Original,
    Job,
    Anonymous,
}

public enum JobDisplayStyle
{
    Abbreviation,
    ChineseAbbreviation,
    MinimalIcon,
    ClassicIcon,
    FlatIcon,
}

public enum MeterDisplayScope
{
    Party = 0,
    ParserScope = 1,
    Self = 2,
    Alliance = 3,
}

public enum MeterLayout { List, Horizontal, ByRole }

[Flags]
public enum MeterColumns
{
    None = 0, Share = 1, Total = 2, Hps = 4, Critical = 8,
    Direct = 16, CriticalDirect = 32, Highest = 64, Deaths = 128, Rdps = 256, EncDps = 512,
    Effective = 1024, Overheal = 2048, Taken = 4096, Received = 8192, EHps = 16384, Uptime = 32768,
}

public sealed class MeterSettings
{
    internal const int DefaultWidth = 480;
    internal const int MinimumFontPercent = 70;
    internal const int MaximumFontPercent = 200;
    internal const int MinimumOpacityPercent = 5;
    internal const float DefaultOpacity = 0.83f;
    internal const int MinimumRefreshMs = 50;
    internal const int MaximumRefreshMs = 1000;
    internal const int DefaultRefreshMs = 150;
    internal const int MinimumWidth = 280;
    internal const int MaximumWidth = 1080;
    internal const MeterColumns SupportColumns = MeterColumns.Effective | MeterColumns.Overheal |
        MeterColumns.Taken | MeterColumns.Received;
    internal const MeterColumns DefaultColumns = SupportColumns | MeterColumns.Share | MeterColumns.Critical |
        MeterColumns.Direct | MeterColumns.Highest | MeterColumns.Deaths;
    public float? WindowLeft { get; set; }
    public float? WindowTop { get; set; }
    public int Width { get; set; } = DefaultWidth;
    public int Height { get; set; }
    public bool ShowJob { get; set; } = true;
    public bool ShowRank { get; set; } = true;
    public bool IsVisible { get; set; } = true;
    public bool IsLocked { get; set; }
    public bool ClickThroughWhenLocked { get; set; } = true;
    public bool AutoHideOutOfCombat { get; set; }
    public int AutoHideDelaySeconds { get; set; } = 10;
    public float BackgroundOpacity { get; set; } = DefaultOpacity;
    public float FontScale { get; set; } = 1;
    public int RefreshIntervalMs { get; set; } = DefaultRefreshMs;
    public DpsMetric DpsMetric { get; set; } = DpsMetric.EncDps;
    public MeterSortMode SortMode { get; set; }
    public PlayerIdentityMode PlayerIdentityMode { get; set; }
    public bool BlurNames { get; set; }
    public string LocalPlayerAlias { get; set; } = "自己";
    public JobDisplayStyle JobDisplayStyle { get; set; } = JobDisplayStyle.Abbreviation;
    public MeterDisplayScope DisplayScope { get; set; }
    public MeterColumns Columns { get; set; } = DefaultColumns;
    public MeterLayout Layout { get; set; }
    public bool AutoReturnToLiveOnCombat { get; set; } = true;
    public string ExportCustomTemplate { get; set; } = EncounterTextExporter.DefaultCustomTemplate;
    public string ExportCustomRowTemplate { get; set; } = EncounterTextExporter.DefaultCustomRowTemplate;
}
