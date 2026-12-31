using Dalamud.Configuration;
using TigerACT.ActRuntime;
using TigerACT.Audio;
using TigerACT.Meter;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Encounters;
using TigerACT.Fflogs;
using Newtonsoft.Json;

namespace TigerACT.Plugin;

public sealed class PluginConfiguration : IPluginConfiguration
{
    private const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;

    internal static PluginConfiguration Load(FileInfo? configFile, PluginConfiguration? current)
    {
        if (current is not null) return current;
        if (configFile is null || !File.Exists(configFile.FullName)) return new();
        using var stream = File.OpenText(configFile.FullName);
        using var reader = new JsonTextReader(stream) { MaxDepth = 64 };
        var serializer = JsonSerializer.Create(new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None });
        return serializer.Deserialize<PluginConfiguration>(reader)
            ?? throw new JsonSerializationException("Invalid TigerACT configuration.");
    }

    public bool EnableParsing { get; set; } = true;

    public bool AutoStartParser { get; set; } = true;

    public bool DebugMode { get; set; }

    internal const int MaximumHistoryLimit = 200;
    internal const int MaximumDelaySeconds = 120;
    public int HistoryLimit { get; set; } = 20;

    public HistoryFilter HistoryFilter { get; set; } = HistoryFilter.All;

    public string LogDirectory { get; set; } = string.Empty;

    public string ActPluginDirectory { get; set; } = string.Empty;

    public string UiLanguage { get; set; } = "zh-CN";

    public GameRegionMode GameRegionMode { get; set; } = GameRegionMode.Auto;

    public ParserScope ParserScope { get; set; } = ParserScope.Auto;

    public ParserCaptureMode ParserCaptureMode { get; set; } = ParserCaptureMode.Auto;

    public string LastDay0HookNoticeGameVersion { get; set; } = string.Empty;

    public EncounterResetMode EncounterResetMode { get; set; } = EncounterResetMode.DactDefault;
    public int EncounterResetSeconds { get; set; } = 5;

    public bool HideHtmlOverlaysWhenGameUnfocused { get; set; } = true;

    public GameUiFusionSettings OverlayFusion { get; set; } = new() { RenderMode = OverlayRenderMode.NativeInGame };

    public string SelectedCactbotOverlay { get; set; } =
        SelfHostedActRuntime.CactbotOverlayName;

    public Dictionary<string, HtmlOverlayWindowSettings> OverlayWindows { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public MeterSettings Meter { get; set; } = new();

    public AudioSettings Audio { get; set; } = new();
    public FflogsSettings Fflogs { get; set; } = new();

    public EmbeddedPluginSettings EmbeddedPlugins { get; set; } = new();

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public HashSet<string> DisabledActPluginIds { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public HashSet<string> ManualActPluginIds { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> BundledPluginDisclosureKeys { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, Dictionary<ActCapability, bool>> ActPluginPermissions { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public CactbotAppearance CactbotStyle { get; set; } = new();
    public bool EnableCactbot { get; set; }
    public bool CactbotVoiceOnly { get; set; }
    public bool CactbotSplitWindows { get; set; }
    public bool UseChineseUploadSite { get; set; } = true;

    public void Normalize()
    {
        Meter ??= new();
        if (Version < 2)
        {
            if (Meter.Layout == MeterLayout.List && Meter.Width == 400 &&
                Meter.Columns == (MeterColumns.Share | MeterColumns.Deaths))
            {
                Meter.Columns = MeterSettings.DefaultColumns;
                Meter.Width = MeterSettings.DefaultWidth;
            }
            Meter.Columns |= MeterSettings.SupportColumns;
        }
        if (Version < 3 && !EnableCactbot) CactbotVoiceOnly = false;
        if (Version < CurrentVersion) Version = CurrentVersion;
        Audio ??= new();
        CactbotStyle ??= new();
        OverlayFusion ??= new();
        OverlayFusion.Normalize();
        Fflogs ??= new();
        Audio.Normalize();
        EmbeddedPlugins ??= new();
        HistoryLimit = Math.Clamp(HistoryLimit, 1, MaximumHistoryLimit);
        EncounterResetSeconds = Math.Clamp(EncounterResetSeconds, 0, MaximumDelaySeconds);
        if (!Enum.IsDefined(EncounterResetMode)) EncounterResetMode = EncounterResetMode.DactDefault;
        Meter.Width = Math.Clamp(Meter.Width, MeterSettings.MinimumWidth, MeterSettings.MaximumWidth);
        Meter.Height = Math.Max(0, Meter.Height);
        Meter.AutoHideDelaySeconds = Math.Clamp(Meter.AutoHideDelaySeconds, 0, MaximumDelaySeconds);
        if (!Enum.IsDefined(Meter.DisplayScope)) Meter.DisplayScope = MeterDisplayScope.Party;
        Meter.RefreshIntervalMs = Math.Clamp(Meter.RefreshIntervalMs, MeterSettings.MinimumRefreshMs, MeterSettings.MaximumRefreshMs);
        Meter.SortMode = MeterSortModeOptions.Normalize(Meter.SortMode);
        Meter.BackgroundOpacity = float.IsFinite(Meter.BackgroundOpacity)
            ? Math.Clamp(Meter.BackgroundOpacity, MeterSettings.MinimumOpacityPercent / 100f, 1f) : MeterSettings.DefaultOpacity;
        Meter.FontScale = float.IsFinite(Meter.FontScale)
            ? Math.Clamp(Meter.FontScale, MeterSettings.MinimumFontPercent / 100f, MeterSettings.MaximumFontPercent / 100f) : 1f;
        OverlayWindows = new(OverlayWindows ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var window in OverlayWindows.Values)
        {
            window.ZoomFactor = HtmlOverlayWindowSettings.ClampZoom(window.ZoomFactor);
            window.AutoHideDelaySeconds = Math.Clamp(window.AutoHideDelaySeconds, 0, MaximumDelaySeconds);
            if (!Enum.IsDefined(window.ConnectionMode)) window.ConnectionMode = OverlayConnectionMode.Auto;
        }
        DisabledActPluginIds = new(DisabledActPluginIds ?? [], StringComparer.OrdinalIgnoreCase);
        ManualActPluginIds = new(ManualActPluginIds ?? [], StringComparer.OrdinalIgnoreCase);
        ActPluginPermissions = new(ActPluginPermissions ?? [], StringComparer.OrdinalIgnoreCase);
        BundledPluginDisclosureKeys = new(BundledPluginDisclosureKeys ?? [], StringComparer.OrdinalIgnoreCase);
        ManualActPluginIds.RemoveWhere(id => string.IsNullOrWhiteSpace(id) ||
            ExtensionPolicy.IsBundled(id) || ActPluginPackageInstaller.IsSpecializedPluginId(id));
        DisabledActPluginIds.RemoveWhere(id => !ExtensionPolicy.IsBundled(id) && !ManualActPluginIds.Contains(id));
        foreach (var id in BundledPluginDisclosureKeys.Keys.Except(ExtensionPolicy.Order, StringComparer.OrdinalIgnoreCase).ToArray())
            BundledPluginDisclosureKeys.Remove(id);
        foreach (var (id, choices) in ActPluginPermissions.ToArray())
        {
            if (ExtensionPolicy.IsBundled(id))
            {
                foreach (var (feature, value) in choices.ToArray())
                    if (!ExtensionPolicy.Requested(id).Contains(feature) || ExtensionPolicy.Standard(id, feature) == value)
                        choices.Remove(feature);
            }
            else if (ManualActPluginIds.Contains(id))
            {
                foreach (var (feature, value) in choices.ToArray())
                    if (!Enum.IsDefined(feature) || ExtensionPolicy.ManualStandard(feature) == value)
                        choices.Remove(feature);
            }
            else
            {
                choices.Clear();
            }
            if (choices.Count == 0) ActPluginPermissions.Remove(id);
        }
    }

    public bool ShouldSerializeActPluginPermissions() => ActPluginPermissions.Count != 0;
    public bool ShouldSerializeBundledPluginDisclosureKeys() => BundledPluginDisclosureKeys.Count != 0;
    public bool ShouldSerializeDisabledActPluginIds() => DisabledActPluginIds.Count != 0;
    public bool ShouldSerializeManualActPluginIds() => ManualActPluginIds.Count != 0;

    public bool IsActCapabilityAllowed(string pluginId, ActCapability capability)
    {
        lock (SyncRoot)
        {
            if (DisabledActPluginIds.Contains(pluginId))
                return false;
            var bundledId = ExtensionPolicy.Order.FirstOrDefault(key => key.Equals(pluginId, StringComparison.OrdinalIgnoreCase));
            if (bundledId is not null)
            {
                if (!BundledPluginDisclosureKeys.ContainsKey(bundledId))
                    return false;
                if (capability is ActCapability.ReadCombatLogs or ActCapability.ReadLocalConfiguration)
                    return true;
                return ExtensionPolicy.Requested(bundledId).Contains(capability) && GetActPreference(bundledId, capability);
            }

            if (!ManualActPluginIds.Contains(pluginId))
                return false;
            if (capability is ActCapability.ReadCombatLogs or ActCapability.ReadLocalConfiguration)
                return true;
            return GetActPreference(pluginId, capability);
        }
    }

    internal bool GetActPreference(string id, ActCapability capability)
    {
        if (ActPluginPermissions.TryGetValue(id, out var saved) && saved.TryGetValue(capability, out var enabled))
            return enabled;
        return ExtensionPolicy.IsBundled(id)
            ? ExtensionPolicy.Standard(id, capability)
            : ExtensionPolicy.ManualStandard(capability);
    }

    internal void SetActCapability(string id, ActCapability capability, bool enabled)
    {
        lock (SyncRoot)
        {
            var bundled = ExtensionPolicy.IsBundled(id);
            if (bundled && !ExtensionPolicy.Requested(id).Contains(capability))
                throw new ArgumentOutOfRangeException(nameof(capability));
            if (!bundled && !ManualActPluginIds.Contains(id))
                throw new ArgumentOutOfRangeException(nameof(id));
            var defaultValue = bundled
                ? ExtensionPolicy.Standard(id, capability)
                : ExtensionPolicy.ManualStandard(capability);
            var updated = new Dictionary<string, Dictionary<ActCapability, bool>>(ActPluginPermissions, StringComparer.OrdinalIgnoreCase);
            var values = updated.TryGetValue(id, out var current) ? new Dictionary<ActCapability, bool>(current) : [];
            if (enabled == defaultValue) values.Remove(capability);
            else values[capability] = enabled;
            if (values.Count == 0) updated.Remove(id);
            else updated[id] = values;
            ActPluginPermissions = updated;
        }
    }

    internal object SyncRoot { get; } = new();

    public HtmlOverlayWindowSettings GetOverlayWindowSettings(string name)
    {
        lock (SyncRoot)
        {
            if (OverlayWindows.TryGetValue(name, out var settings)) return settings;
            settings = new HtmlOverlayWindowSettings();
            OverlayWindows = new Dictionary<string, HtmlOverlayWindowSettings>(OverlayWindows,
                StringComparer.OrdinalIgnoreCase) { [name] = settings };
            return settings;
        }
    }

    public HtmlOverlayWindowSettings RegisterOverlayWindow(string name)
    {
        var settings = GetOverlayWindowSettings(name);
        settings.HasBeenOpened = true;
        return settings;
    }

    public bool RemoveOverlayWindow(string name)
    {
        lock (SyncRoot)
        {
            if (!OverlayWindows.ContainsKey(name)) return false;
            var updated = new Dictionary<string, HtmlOverlayWindowSettings>(OverlayWindows,
                StringComparer.OrdinalIgnoreCase);
            updated.Remove(name);
            OverlayWindows = updated;
            return true;
        }
    }

    public IReadOnlyDictionary<string, HtmlOverlayWindowSettings> GetOverlayWindowSettingsSnapshot()
    {
        lock (SyncRoot) return OverlayWindows;
    }
}

public sealed class CactbotAppearance
{
    public int BackgroundPercent { get; set; } = 64;
    public int MaxRows { get; set; }
    public int Direction { get; set; }
    public int FontPercent { get; set; } = 100;
    public int AlarmPercent { get; set; } = 100;
    public int AlertPercent { get; set; } = 100;
    public int InfoPercent { get; set; } = 100;
}
