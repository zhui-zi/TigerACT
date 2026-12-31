using Advanced_Combat_Tracker;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.MinIoC;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Newtonsoft.Json.Linq;
using TigerACT.Protocol;

namespace TigerACT.ActRuntime;

public sealed class SelfHostedActRuntime : IDisposable
{
    private static readonly TimeSpan CustomOverlayConnectionTimeout = TimeSpan.FromSeconds(8);
    public const string CactbotOverlayName = "Cactbot Raidboss";
    public const string CactbotAlertsOverlayName = "Cactbot Raidboss Alerts only";
    public const string CactbotTimelineOverlayName = "Cactbot Raidboss Timeline only";
    public const string CactbotRadarOverlayName = "Cactbot Radar";
    public const string CactbotCombinedTemplateName =
        "Cactbot Raidboss (Combined Alerts & Timeline)";
    private static readonly IReadOnlySet<string> ManagedCactbotOverlayNames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CactbotOverlayName,
            CactbotAlertsOverlayName,
            CactbotTimelineOverlayName,
            CactbotCombinedTemplateName,
            "Cactbot Configuration",
            "Cactbot DPS Xephero",
            "Cactbot DPS Rdmty",
            "Cactbot Eureka",
            "Cactbot Fisher",
            "Cactbot Jobs",
            "Cactbot OopsyRaidsy",
            "Cactbot PullCounter",
            CactbotRadarOverlayName,
            "Cactbot Test",
        };

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly DirectoryInfo? profileDirectory;
    private DirectoryInfo ProfileDirectory => profileDirectory ?? pluginInterface.ConfigDirectory;
    private readonly IPluginLog log;
    private readonly IDataManager dataManager;
    private readonly Func<bool> useChineseRegion;
    // The name ACT itself gives the local player; see where the parser is started.
    internal const string ActSelfName = "YOU";

    private readonly Func<string> playerName;
    private readonly Func<uint?, string, string>? localizeZoneName;
    // Parser zone name -> the name overlays are shown; filled as zones are entered.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> overlayZoneNames =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyList<ActPlayerIdentity>> playerIdentities;
    private readonly Func<ActPlayerPose?> localPlayerPose;
    private readonly IChatGui chatGui;
    private readonly IFramework framework;
    private readonly ICondition condition;
    private readonly Func<EncounterModeSnapshot> encounterModeSnapshot;
    private readonly IGameInteropProvider gameInteropProvider;
    private readonly INotificationManager notificationManager;
    private readonly Func<bool> localDeathWhilePartyContinues;
    private readonly Func<string, HtmlOverlayWindowSettings> getOverlayWindowSettings;
    private readonly Func<IReadOnlyDictionary<string, HtmlOverlayWindowSettings>>
        getOverlayWindowSettingsSnapshot;
    private readonly Action persistOverlaySettings;
    private readonly Func<bool> debugMode;
    private readonly Func<ParserScope> getParserScope;
    private readonly Func<EncounterResetOptions> getEncounterResetOptions;
    private readonly Func<ParserCaptureMode> getParserCaptureMode;
    private readonly Func<GameUiFusionSettings> getGameUiFusionSettings;
    private readonly EncounterResetTimer statisticsResetTimer = new();
    private readonly StatisticsEncounterSegments statisticsSegments = new();
    private readonly object statisticsLifecycleLock = new();
    private readonly Func<IReadOnlyList<ActPlayerIdentity>> observedPlayerIdentities;
    private IReadOnlyList<ActPlayerIdentity> observedPlayerSnapshot = [];
    private IReadOnlyList<ActPlayerIdentity>? lastObservedIdentitiesSource;
    private ObservedPlayerCache? observedPlayerCache;
    private IReadOnlyList<ActPlayerIdentity>? lastDeathTrackedIdentities;
    private ParserScope lastDeathTrackedScope;
    private static MethodInfo? cachedResolveOverlayDispatcher;
    private static MethodInfo? cachedCallOverlayHandler;
    // A live snapshot walks every combatant of the encounter, and a 48-player duty produces
    // several hundred combat actions per second. Rebuilding one per action kept the parser
    // thread inside the locks the game's frame thread takes every frame; alliance raids and
    // crowded field operations fell to a few frames per second. Both fields are guarded by
    // encounterSync.
    private static readonly TimeSpan LivePublishInterval = TimeSpan.FromMilliseconds(100);
    private DateTimeOffset nextLivePublishAt;
    private bool livePublishPending;
    private readonly Dictionary<string, ActPlayerIdentity> parsedPlayerIdentities = new(StringComparer.OrdinalIgnoreCase);
    private readonly CachedDalamudGameStateProvider gameStateProvider = new();
    private readonly object encounterSync = new();
    private readonly object radarReloadSync = new();
    private readonly Dictionary<string, DamageHitCounter> damageHitCounters =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<uint> weaponskillActionIds;
    private readonly HashSet<uint> hammerActions = [];
    public bool IsWeaponskillAction(uint id) => weaponskillActionIds.Contains(id);
    public IReadOnlySet<uint> HammerActions => hammerActions;
    private readonly RaidDpsEstimator raidDpsEstimator;
    private readonly EffectiveDamageLedger effectiveDamageLedger;
    private readonly EncounterDetailTracker encounterDetailTracker;
    private readonly EncounterDurationTracker encounterDurationTracker;
    private readonly EncounterEventClock eventClock = new();
    private int effectiveDamageEventCursor;
    private EncounterData? effectiveDamageEncounter;
    private IINACT.FfxivActPluginWrapper? parser;
    private ActPluginData? parserPluginData;
    private IINACT.Network.ZoneDownHookManager? zoneDownHookManager;
    private volatile ClientHookParserManager? clientHookParserManager;
    private volatile ParserCaptureStatus captureStatus = ParserCaptureStatus.Inactive();
    private long lastUnverifiedMarkerLocalDateTicks;
    private RainbowMage.OverlayPlugin.PluginMain? overlay;
    private volatile IHtmlOverlayHost? cactbotOverlay;
    private volatile bool htmlOverlaysSuppressed;
    private volatile IHtmlOverlayHost? cactbotSettings;
    private readonly ConcurrentDictionary<string, IHtmlOverlayHost> htmlOverlays =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, OverlayConnectionAttempt>
        overlayConnectionAttempts = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyList<ActOverlayTemplate> overlayTemplates = [];
    private IReadOnlyList<OverlayTemplateSource> overlayTemplateSources = [];
    private string? overlayWebSocketUri;
    // Read by the control center on the draw thread while the lifecycle runs on a worker.
    private volatile RainbowMage.OverlayPlugin.WebSocket.ServerController? overlayWebSocketServer;
    private volatile RainbowMage.OverlayPlugin.IPluginConfig? overlayPluginConfig;
    private FileStream? webViewSessionLock;
    private HttpClient? httpClient;
    private Func<string, bool>? externalTtsDispatcher;
    private Func<string, int, bool>? externalSoundDispatcher;
    private Func<string, string, bool>? externalPostNamazuDispatcher;
    private PostNamazuEventSource? externalPostNamazuEventSource;
    private RainbowMage.OverlayPlugin.EventSources.CactbotEventSource? cactbotEventSource;
    private System.Threading.Timer? radarOptionsReloadTimer;
    private string? lastRaidbossOptionsJson;
    private bool actGlobalsInitialized;
    private EncounterData? activeEncounter;
    private Guid activeEncounterId;
    private EncounterMode activeEncounterMode;
    private uint activeEncounterTerritoryId;
    private int activeEncounterPartyCapacity;
    private readonly Dictionary<string, ActPlayerIdentity> activeEncounterIdentities =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> lastKnownDead = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> observedDeaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> chatDamageTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> chatDamageHitTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> chatCriticalHitTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> chatDirectHitTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> chatCriticalDirectHitTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> chatHighestDamageActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> chatHighestDamageTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly EncounterDetailTracker chatDetails = new();
    private readonly List<RecentNetworkDamage> recentNetworkDamage = [];
    private Guid chatEncounterId;
    private EncounterMode chatEncounterMode;
    private uint chatEncounterTerritoryId;
    private DateTimeOffset chatEncounterStart;
    private DateTimeOffset chatLastDamage;
    private DateTimeOffset activeEncounterRelevantStart;
    private DateTimeOffset lastRelevantCombatAction;
    private bool transitionStateDirty;
    private bool chatEncounterDirty;
    private bool chatEncounterPublished;
    private bool chatEncounterObservedInCombat;
    private readonly ChineseCombatChatContext chatParser;
    private readonly IReadOnlyDictionary<uint, string> statusNames;
    private readonly IReadOnlySet<uint> limitBreakActionIds;
    private readonly IReadOnlySet<string> limitBreakActionNames;
    private string chatEnemy = string.Empty;
    private string chatZone = string.Empty;
    private bool activeEncounterPublished;
    private bool activeEncounterNamesLogged;
    // Parser and overlay startup run on a worker; only the framework callback may refresh this
    // value from ICondition, so startup never touches the game's condition memory directly.
    private volatile bool frameworkInCombat;

    public SelfHostedActRuntime(
        IDalamudPluginInterface pluginInterface,
        IPluginLog log,
        IDataManager dataManager,
        Func<bool> useChineseRegion,
        Func<string> playerName,
        Func<IReadOnlyList<ActPlayerIdentity>> playerIdentities,
        Func<ActPlayerPose?> localPlayerPose,
        IChatGui chatGui,
        IFramework framework,
        ICondition condition,
        Func<EncounterModeSnapshot> encounterModeSnapshot,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        INotificationManager notificationManager,
        Func<string, uint?> resolveActorId,
        Func<bool> localDeathWhilePartyContinues,
        Func<string, HtmlOverlayWindowSettings> getOverlayWindowSettings,
        Func<IReadOnlyDictionary<string, HtmlOverlayWindowSettings>> getOverlayWindowSettingsSnapshot,
        Action persistOverlaySettings,
        Func<bool> debugMode,
        Func<string, ActCapability, bool> permissionCheck,
        Func<ParserScope>? getParserScope = null,
        Func<IReadOnlyList<ActPlayerIdentity>>? observedPlayerIdentities = null,
        Func<EncounterResetOptions>? getEncounterResetOptions = null,
        Func<uint?, string, string>? localizeZoneName = null,
        Func<ParserCaptureMode>? getParserCaptureMode = null,
        Func<GameUiFusionSettings>? getGameUiFusionSettings = null,
        DirectoryInfo? profileDirectory = null)
    {
        this.localizeZoneName = localizeZoneName;
        this.getParserCaptureMode = getParserCaptureMode ?? (() => ParserCaptureMode.Auto);
        this.getGameUiFusionSettings = getGameUiFusionSettings ?? (() => new GameUiFusionSettings());
        this.pluginInterface = pluginInterface;
        this.profileDirectory = profileDirectory;
        this.log = log;
        this.dataManager = dataManager;
        this.useChineseRegion = useChineseRegion;
        this.playerName = playerName;
        this.playerIdentities = playerIdentities;
        this.localPlayerPose = localPlayerPose;
        this.chatGui = chatGui;
        this.framework = framework;
        this.condition = condition;
        this.encounterModeSnapshot = encounterModeSnapshot;
        frameworkInCombat = encounterModeSnapshot().InCombat;
        this.gameInteropProvider = gameInteropProvider;
        this.notificationManager = notificationManager;
        this.localDeathWhilePartyContinues = localDeathWhilePartyContinues;
        this.getOverlayWindowSettings = getOverlayWindowSettings;
        this.getOverlayWindowSettingsSnapshot = getOverlayWindowSettingsSnapshot;
        this.persistOverlaySettings = persistOverlaySettings;
        this.debugMode = debugMode;
        this.getParserScope = getParserScope ?? (() => ParserScope.All);
        this.getEncounterResetOptions = getEncounterResetOptions ?? (() => default);
        this.observedPlayerIdentities = observedPlayerIdentities ?? playerIdentities;
        HashSet<uint> limitBreakActionIds;
        HashSet<string> limitBreakActionNames;
        try
        {
            (limitBreakActionIds, limitBreakActionNames) = LoadLimitBreakActions(dataManager);
        }
        catch (Exception ex)
        {
            limitBreakActionIds = [];
            limitBreakActionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            log.Warning(ex, "Limit Break action metadata could not be loaded.");
        }
        this.limitBreakActionIds = limitBreakActionIds;
        this.limitBreakActionNames = limitBreakActionNames;
        chatParser = new ChineseCombatChatContext(limitBreakActionNames);
        log.Information(
            $"Loaded {limitBreakActionIds.Count} Limit Break action IDs and {limitBreakActionNames.Count} localized names for combat attribution.");
        effectiveDamageLedger = new EffectiveDamageLedger(
            IncludesOutgoingDamage, limitBreakActionIds.Count == 0 ? null : IsLimitBreakAction, ResolveStatusName,
            waitForPlayerIdentity: true);
        try
        {
            statusNames = LoadStatusNames(dataManager);
        }
        catch (Exception ex)
        {
            statusNames = new Dictionary<uint, string>();
            log.Warning(ex, "Localized status names could not be loaded for periodic combat details.");
        }
        encounterDetailTracker = new EncounterDetailTracker(
            IncludesParserEvent,
            ResolveStatusName,
            IsLimitBreakAction);
        encounterDurationTracker = new EncounterDurationTracker(IncludesParserEvent);
        try
        {
            weaponskillActionIds = LoadWeaponskillActionIds(dataManager);
        }
        catch (Exception ex)
        {
            weaponskillActionIds = [];
            log.Warning(ex, "Weaponskill action metadata could not be loaded; contextual guarantees will fail closed.");
        }
        try
        {
            foreach (var action in dataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>(Dalamud.Game.ClientLanguage.English))
                if (!action.IsPvP && action.Name.ToString() is "Hammer Stamp" or "Hammer Brush" or "Polishing Hammer")
                    hammerActions.Add(action.RowId);
        }
        catch (Exception ex) { log.Warning(ex, "English hammer action metadata unavailable."); }
        raidDpsEstimator = new RaidDpsEstimator(IsWeaponskillAction, hammerActions);
        NativePostNamazuBridge.Configure(
            framework,
            log,
            resolveActorId,
            () => frameworkInCombat);
        CompatibilityPermissionBroker.Configure(
            permissionCheck,
            message => log.Information($"ACT permission audit: {message}"));
    }

    public bool IsParserRunning => parser is not null;

    public ParserCaptureStatus CaptureStatus
    {
        get
        {
            var current = captureStatus;
            var lines = clientHookParserManager?.SynthesizedLineCount ?? 0;
            return current.SynthesizedLineCount == lines
                ? current
                : current with { SynthesizedLineCount = lines };
        }
    }

    public bool IsOverlayRunning => overlay is not null;

    // Null while OverlayPlugin is not running: its config is only loaded with it.
    public OverlayWebSocketEndpoint? OverlayWebSocketEndpoint
    {
        get
        {
            var config = overlayPluginConfig;
            var server = overlayWebSocketServer;
            return config is null || server is null
                ? null
                : new OverlayWebSocketEndpoint(config.WSServerIP ?? string.Empty, config.WSServerPort, server.Running);
        }
    }

    // Open overlay pages keep the old socket address in their URL. The caller restarts the
    // overlay through the parser lifecycle afterwards, which also serialises this call.
    public OverlayWebSocketChange SetOverlayWebSocketEndpoint(string address, int port)
    {
        var config = overlayPluginConfig;
        var server = overlayWebSocketServer;
        return config is null || server is null
            ? new OverlayWebSocketChange(OverlayWebSocketChangeStatus.NotRunning)
            : OverlayWebSocketEndpointSwitch.Apply(server, config, address, port);
    }

    public void ConfigureExternalPluginBridges(
        Func<string, bool> ttsDispatcher,
        Func<string, string, bool> postNamazuDispatcher,
        Func<string, int, bool>? soundDispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(ttsDispatcher);
        ArgumentNullException.ThrowIfNull(postNamazuDispatcher);
        Volatile.Write(ref externalTtsDispatcher, ttsDispatcher);
        Volatile.Write(ref externalPostNamazuDispatcher, postNamazuDispatcher);
        Volatile.Write(ref externalSoundDispatcher, soundDispatcher);
    }

    public bool HasVisibleEditingOverlay
        => cactbotOverlay?.IsVisibleEditing == true ||
           htmlOverlays.Values.Any(static window => window.IsVisibleEditing);

    public bool HasVisibleLegacyEditingOverlay
        => (cactbotOverlay is { IsNativeInGame: false, IsVisibleEditing: true }) ||
           htmlOverlays.Values.Any(static window => !window.IsNativeInGame && window.IsVisibleEditing);

    public OverlayRenderMode ActiveOverlayRenderMode
        => getGameUiFusionSettings().RenderMode;

    internal void CopyActiveNativeOverlays(List<IHtmlOverlayHost> result, bool skipRaidboss)
    {
        result.Clear();
        if (htmlOverlays.IsEmpty && (skipRaidboss || cactbotOverlay is null) && cactbotSettings is null) return;
        var cactbot = cactbotOverlay;
        if (!skipRaidboss && cactbot is { IsNativeInGame: true, IsShown: true })
        {
            result.Add(cactbot);
        }

        foreach (var (_, window) in htmlOverlays)
        {
            if (window.IsNativeInGame && window.IsShown)
            {
                result.Add(window);
            }
        }

        var settingsHost = cactbotSettings;
        if (settingsHost is { IsNativeInGame: true, IsShown: true })
        {
            result.Add(settingsHost);
        }
    }

    public void ApplyGameUiFusionSettings()
    {
        var fusion = getGameUiFusionSettings();
        ApplyCapturePolicy(cactbotOverlay, fusion);
        ApplyCapturePolicy(cactbotSettings, fusion);
        foreach (var (_, window) in htmlOverlays)
        {
            ApplyCapturePolicy(window, fusion);
        }
    }

    private static void ApplyCapturePolicy(IHtmlOverlayHost? host, GameUiFusionSettings fusion)
    {
        if (host is null || !host.IsNativeInGame)
        {
            return;
        }

        // When Native ImGui Cactbot Raidboss is enabled, the headless WebView2 runs JS logic only
        // and skips visual screencast frames completely for zero capture overhead.
        var captureVisuals = !(fusion.NativeCactbotRaidboss && host.IsCactbotRaidboss && host.IsOverlayMode);
        host.SetCapturePolicy(captureVisuals, fusion.OffscreenOverlayTargetFps);
    }

    private IHtmlOverlayHost CreateOverlayHost(
        Uri pageUri,
        string userDataDirectory,
        string loaderPath,
        string title,
        bool overlayMode,
        HtmlOverlayWindowSettings? settings,
        Size clientSize,
        Action<Uri>? webSocketConnected = null)
    {
        var fusion = getGameUiFusionSettings();
        IHtmlOverlayHost host = fusion.RenderMode == OverlayRenderMode.NativeInGame
            ? new OffscreenHtmlOverlayHost(
                pageUri,
                userDataDirectory,
                loaderPath,
                title,
                overlayMode,
                settings,
                clientSize,
                debugMode(),
                log,
                NotifyOverlayBrowserFailure,
                webSocketConnected)
            : new HtmlOverlayForm(
                pageUri,
                userDataDirectory,
                loaderPath,
                title,
                overlayMode,
                settings,
                clientSize,
                debugMode(),
                log,
                NotifyOverlayBrowserFailure,
                webSocketConnected);
        ApplyCapturePolicy(host, fusion);
        return host;
    }

    public void SetHtmlOverlaysSuppressed(bool suppressed)
    {
        htmlOverlaysSuppressed = suppressed;
        cactbotOverlay?.SetTemporarilyHidden(suppressed);
        cactbotSettings?.SetTemporarilyHidden(suppressed);
        foreach (var window in htmlOverlays.Values)
        {
            window.SetTemporarilyHidden(suppressed);
        }
    }

    public bool ShowCactbotOverlay()
        => ShowHtmlOverlay(CactbotOverlayName);

    public bool RaidbossOpen => cactbotOverlay is { IsShown: true };

    internal IHtmlOverlayHost? RaidbossHost => cactbotOverlay;

    public void StartCactbot()
    {
        if (overlayWebSocketUri is not { } socket) throw new InvalidOperationException("悬浮窗服务尚未启动。");
        // Another extension can start OverlayPlugin before the Cactbot files arrive.
        RefreshOverlayTemplates(socket);
        if (!ShowCactbotOverlay()) throw new InvalidOperationException("无法载入 Cactbot Raidboss。");
        RestoreHtmlOverlays(cactbotOnly: true);
    }

    public string CactbotUserDirectory
    {
        get
        {
            var configured = cactbotEventSource?.Config?.UserConfigFile;
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(ProfileDirectory.FullName, "cactbot_user")
                : configured;
        }
    }

    public bool ShowCactbotSettings()
    {
        if (cactbotOverlay is null || overlayWebSocketUri is not { } socket) return false;
        if (cactbotSettings is null)
        {
            var config = Path.Combine(ProfileDirectory.FullName, "cactbot", "ui", "config", "config.html");
            if (!File.Exists(config)) return false;
            cactbotSettings = CreateOverlayHost(
                BuildOverlayUri(new Uri(config), "OVERLAY_WS", socket),
                Path.Combine(ProfileDirectory.FullName, "webview2"),
                Path.Combine(pluginInterface.AssemblyLocation.Directory!.FullName, "WebView2Loader.dll"),
                "Cactbot Settings", false, null, new Size(1100, 760));
            if (cactbotSettings is OffscreenHtmlOverlayHost offscreen)
                offscreen.Hidden += OnCactbotSettingsClosed;
        }
        lastRaidbossOptionsJson = CaptureRaidbossOptionsJson();
        cactbotSettings.Show();
        return true;
    }

    private IHtmlOverlayHost? CreateRaidbossHost()
    {
        if (overlayWebSocketUri is not { } socket) return null;
        var directory = ProfileDirectory.FullName;
        var file = Path.Combine(directory, "cactbot", "ui", "raidboss", "raidboss.html");
        if (!File.Exists(file)) return null;
        return CreateOverlayHost(RaidbossUri(file, socket),
            Path.Combine(directory, "webview2"),
            Path.Combine(pluginInterface.AssemblyLocation.Directory!.FullName, "WebView2Loader.dll"),
            CactbotOverlayName, true, getOverlayWindowSettings(CactbotOverlayName), new Size(900, 320));
    }

    // Hiding a browser keeps its websocket subscriptions and trigger timers alive.
    public async Task StopCactbotAsync()
    {
        var settings = Interlocked.Exchange(ref cactbotSettings, null);
        var raidboss = Interlocked.Exchange(ref cactbotOverlay, null);
        if (settings is OffscreenHtmlOverlayHost offscreen)
            offscreen.Hidden -= OnCactbotSettingsClosed;
        var profile = getOverlayWindowSettings(CactbotOverlayName);
        profile.IsVisible = false;
        profile.OpenOnStartup = false;
        profile.SetEditing(false);
        var pending = new List<Task>();
        if (settings != null) pending.Add(CloseHostAsync(settings));
        if (raidboss != null) pending.Add(CloseHostAsync(raidboss));
        foreach (var name in htmlOverlays.Keys.Where(IsCactbotOverlayName))
            pending.Add(StopCactbotWindowAsync(name));
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    public Task StopCactbotWindowAsync(string name)
        => IsCactbotOverlayName(name) && htmlOverlays.TryRemove(name, out var host)
            ? CloseHostAsync(host) : Task.CompletedTask;

    private static async Task CloseHostAsync(IHtmlOverlayHost host)
    {
        host.Dispose();
        await host.ShutdownCompletion.ConfigureAwait(false);
    }

    private string? CaptureRaidbossOptionsJson()
    {
        try
        {
            var data = cactbotEventSource?.Config?.OverlayData;
            if (data is not null && data.TryGetValue("options", out var options))
            {
                return options?["raidboss"]?.ToString(Newtonsoft.Json.Formatting.None);
            }
        }
        catch
        {
        }

        return null;
    }

    private void OnCactbotSettingsClosed()
    {
        var next = CaptureRaidbossOptionsJson();
        if (string.Equals(lastRaidbossOptionsJson, next, StringComparison.Ordinal))
        {
            return;
        }

        lastRaidbossOptionsJson = next;
        ReloadOpenCactbotRaidbossOverlays();
    }

    private void ReloadOpenCactbotRaidbossOverlays()
    {
        var reloaded = false;
        var cactbot = cactbotOverlay;
        if (cactbot is { IsShown: true } && cactbot.Reload())
        {
            reloaded = true;
        }

        foreach (var splitName in new[] { CactbotAlertsOverlayName, CactbotTimelineOverlayName })
        {
            if (htmlOverlays.TryGetValue(splitName, out var splitWindow) && splitWindow.IsShown && splitWindow.Reload())
            {
                reloaded = true;
            }
        }

        if (reloaded)
        {
            log.Information("Reloaded active Cactbot Raidboss overlay(s) after Cactbot Settings changed.");
        }
    }

    public bool DispatchTts(string text)
    {
        if (!IsParserRunning || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ActGlobals.oFormActMain.TTS(text);
        return true;
    }

    public IReadOnlyList<ActOverlayTemplate> OverlayTemplates => overlayTemplates;

    internal void RefreshOverlayTemplates(string webSocketUri)
    {
        if (overlayTemplateSources.Count == 0) overlayTemplateSources = LoadOverlayTemplateConfig().Overlays;
        var cactbotDirectory = Path.Combine(
            ProfileDirectory.FullName,
            "cactbot");
        var raidbossHtml = Path.Combine(
            cactbotDirectory,
            "ui",
            "raidboss",
            "raidboss.html");
        var availableTemplates = overlayTemplateSources
            .Where(template => !template.Features.Contains("system"))
            .Where(template => !string.Equals(
                template.Name,
                CactbotCombinedTemplateName,
                StringComparison.OrdinalIgnoreCase))
            .Where(template =>
                !template.Features.Contains("cactbot") ||
                TryBuildLocalCactbotOverlayUri(
                    template.Uri,
                    cactbotDirectory,
                    new Uri(webSocketUri),
                    out _))
            .Select(ToOverlayTemplate)
            .ToList();
        if (File.Exists(raidbossHtml))
        {
            availableTemplates.Insert(
                0,
                new ActOverlayTemplate(
                    CactbotOverlayName,
                    new Uri(raidbossHtml).AbsoluteUri,
                    900,
                    320,
                    true));
        }

        overlayTemplates = availableTemplates.ToArray();
    }

    public bool ApplyOverlayWindowSettings(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase))
        {
            cactbotOverlay?.ApplySettings();
            return cactbotOverlay is not null;
        }

        if (!htmlOverlays.TryGetValue(name, out var overlayWindow))
        {
            return false;
        }

        overlayWindow.ApplySettings();
        return true;
    }

    public bool ShowHtmlOverlay(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase))
        {
            var host = cactbotOverlay ??= CreateRaidbossHost();
            if (host is null) return false;
            host.SetTemporarilyHidden(htmlOverlaysSuppressed);
            host.SetCombatState(frameworkInCombat);
            host.Show();
            CloseConflictingRaidbossWindows(name);
            return true;
        }

        var template = overlayTemplates.FirstOrDefault(
            candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (overlayWebSocketUri is null)
        {
            return false;
        }

        var settings = getOverlayWindowSettings(name);
        Uri pageUri;
        Size clientSize;
        string windowName;
        string userDataDirectory;
        var customOverlay = false;
        var initialConnectionMode = OverlayConnectionMode.Original;
        if (template is not null)
        {
            var source = overlayTemplateSources.First(
                candidate => string.Equals(candidate.Name, template.Name, StringComparison.OrdinalIgnoreCase));
            if (template.IsCactbot)
            {
                if (!TryBuildLocalCactbotOverlayUri(
                        source.Uri,
                        Path.Combine(ProfileDirectory.FullName, "cactbot"),
                        new Uri(overlayWebSocketUri),
                        out pageUri))
                {
                    log.Warning(
                        $"Cactbot overlay '{name}' is unavailable in the installed local package.");
                    return false;
                }
            }
            else
            {
                // The claim is made only where the official page can be used, so an overlay
                // that had to start on the proxy is never recorded as living elsewhere.
                var socketUri = new Uri(overlayWebSocketUri);
                pageUri = BuildTemplateUri(
                    source,
                    socketUri,
                    CanLoadOfficialPage(source, socketUri) && settings.ClaimTemplatePageSource());
            }
            clientSize = new Size(template.Width, template.Height);
            windowName = template.Name;
            userDataDirectory = Path.Combine(
                ProfileDirectory.FullName,
                "webview2",
                SanitizePath(template.Name));
        }
        else
        {
            customOverlay = true;
            initialConnectionMode = ResolveInitialConnectionMode(settings);
            if (!TryBuildCustomOverlayUri(
                    settings.SourceUrl,
                    new Uri(overlayWebSocketUri),
                    initialConnectionMode,
                    out pageUri))
            {
                return false;
            }

            clientSize = new Size(900, 500);
            windowName = name;
            userDataDirectory = Path.Combine(
                ProfileDirectory.FullName,
                "webview2",
                BuildCustomOverlayProfileName(name));
        }
        var created = false;
        if (!htmlOverlays.TryGetValue(windowName, out var window))
        {
            created = true;
            window = CreateOverlayHost(
                pageUri,
                userDataDirectory,
                Path.Combine(
                    pluginInterface.AssemblyLocation.Directory!.FullName,
                    "WebView2Loader.dll"),
                windowName,
                true,
                settings,
                clientSize,
                customOverlay
                    ? uri => OnCustomOverlayWebSocketConnected(windowName, uri)
                    : null);
            if (!htmlOverlays.TryAdd(windowName, window))
            {
                window.Dispose();
                window = htmlOverlays[windowName];
            }
        }

        if (customOverlay && !created &&
            settings.ConnectionState is OverlayConnectionState.None or
                OverlayConnectionState.Failed)
        {
            window.Navigate(pageUri);
        }
        window.SetTemporarilyHidden(htmlOverlaysSuppressed);
        window.SetCombatState(frameworkInCombat);
        window.Show();
        if (customOverlay &&
            (created || settings.ConnectionState is OverlayConnectionState.None or
                OverlayConnectionState.Failed))
        {
            StartCustomOverlayConnectionDetection(
                windowName,
                window,
                new Uri(overlayWebSocketUri),
                initialConnectionMode);
        }
        CloseConflictingRaidbossWindows(windowName);
        return true;
    }

    public bool HideHtmlOverlay(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        var settings = getOverlayWindowSettings(name);
        settings.IsVisible = false;
        if (string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase))
        {
            if (cactbotOverlay is null)
            {
                return false;
            }

            cactbotOverlay.Hide();
            return true;
        }

        if (!htmlOverlays.TryGetValue(name, out var window))
        {
            return overlayTemplates.Any(candidate => string.Equals(
                       candidate.Name,
                       name,
                       StringComparison.OrdinalIgnoreCase)) ||
                   TryNormalizeCustomOverlayUri(settings.SourceUrl, out _);
        }

        window.Hide();
        return true;
    }

    public bool DeleteHtmlOverlay(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (string.IsNullOrWhiteSpace(name) || IsCactbotOverlayName(name))
        {
            return false;
        }

        if (overlayConnectionAttempts.TryRemove(name, out var attempt))
        {
            attempt.Cancel();
            attempt.Dispose();
        }

        if (htmlOverlays.TryRemove(name, out var window))
        {
            window.Dispose();
            return true;
        }

        return overlayTemplates.Any(candidate => string.Equals(
                   candidate.Name,
                   name,
                   StringComparison.OrdinalIgnoreCase)) ||
               TryNormalizeCustomOverlayUri(
                   getOverlayWindowSettings(name).SourceUrl,
                   out _);
    }

    public Task DeleteHtmlOverlayAsync(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (string.IsNullOrWhiteSpace(name) || IsCactbotOverlayName(name))
        {
            return Task.CompletedTask;
        }

        if (overlayConnectionAttempts.TryRemove(name, out var attempt))
        {
            attempt.Cancel();
            attempt.Dispose();
        }

        return htmlOverlays.TryRemove(name, out var window)
            ? CloseHostAsync(window)
            : Task.CompletedTask;
    }

    public bool ReloadHtmlOverlay(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase))
        {
            return cactbotOverlay?.Reload() == true;
        }

        return htmlOverlays.TryGetValue(name, out var window) && window.Reload();
    }

    public bool ApplyCustomOverlaySource(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (string.IsNullOrWhiteSpace(name) || IsCactbotOverlayName(name))
        {
            return false;
        }

        var settings = getOverlayWindowSettings(name);
        settings.ResetConnectionDetection();
        if (!TryNormalizeCustomOverlayUri(settings.SourceUrl, out _))
        {
            return false;
        }

        if (overlayWebSocketUri is not { } socket || !htmlOverlays.TryGetValue(name, out var window))
        {
            return true;
        }

        var socketUri = new Uri(socket);
        var mode = ResolveInitialConnectionMode(settings);
        if (!TryBuildCustomOverlayUri(settings.SourceUrl, socketUri, mode, out var pageUri))
        {
            return false;
        }

        if (!window.Navigate(pageUri))
        {
            return false;
        }

        if (window.IsShown)
        {
            StartCustomOverlayConnectionDetection(name, window, socketUri, mode);
        }

        return true;
    }

    public bool TryGetOverlayStatus(string name, out OffscreenOverlayStatus status, out string detail)
    {
        name = NormalizeCactbotOverlayName(name);
        IHtmlOverlayHost? host = string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase)
            ? cactbotOverlay
            : htmlOverlays.TryGetValue(name, out var found) ? found : null;
        if (host is null)
        {
            status = OffscreenOverlayStatus.Idle;
            detail = string.Empty;
            return false;
        }

        status = host.Status;
        detail = host.StatusDetail;
        return true;
    }

    public bool ResetCactbotOverlayWindow(string name)
    {
        name = NormalizeCactbotOverlayName(name);
        if (!IsCactbotOverlayName(name))
        {
            return false;
        }

        var settings = getOverlayWindowSettings(name);
        IHtmlOverlayHost? window;
        if (string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase))
        {
            window = cactbotOverlay;
        }
        else
        {
            htmlOverlays.TryGetValue(name, out window);
        }

        if (window is null)
        {
            settings.ResetRegistration();
        }
        else
        {
            window.ResetRegistrationAndLayout();
        }
        return true;
    }

    private void CloseConflictingRaidbossWindows(string openingName)
    {
        openingName = NormalizeCactbotOverlayName(openingName);
        if (string.Equals(
                openingName,
                CactbotOverlayName,
                StringComparison.OrdinalIgnoreCase))
        {
            CloseOverlayWindow(CactbotAlertsOverlayName);
            CloseOverlayWindow(CactbotTimelineOverlayName);
            return;
        }

        if (string.Equals(
                openingName,
                CactbotAlertsOverlayName,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                openingName,
                CactbotTimelineOverlayName,
                StringComparison.OrdinalIgnoreCase))
        {
            CloseOverlayWindow(CactbotOverlayName);
        }
    }

    private void CloseOverlayWindow(string name)
    {
        var settings = getOverlayWindowSettings(name);
        settings.OpenOnStartup = false;
        settings.IsVisible = false;
        if (string.Equals(name, CactbotOverlayName, StringComparison.OrdinalIgnoreCase))
        {
            cactbotOverlay?.Hide();
            return;
        }

        if (htmlOverlays.TryGetValue(name, out var window))
        {
            window.Hide();
        }
    }

    private void NotifyOverlayBrowserFailure(string message)
    {
        try
        {
            _ = framework.RunOnFrameworkThread(() =>
                notificationManager.AddNotification(new Notification
                {
                    Title = "HTML 悬浮窗",
                    Content = message,
                    Type = NotificationType.Error,
                }));
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not display the HTML overlay failure notification.");
        }
    }

    public event Action<ActEncounterSnapshot, bool>? EncounterChanged;
    public event Action<bool>? PluginCombatStateChanged;
    public event Action<DateTimeOffset>? StatisticsReset;

    private void DispatchEncounter(ActEncounterSnapshot snapshot, bool finished, bool statisticsOnly = false)
    {
        snapshot = snapshot with { TimeAnchor = eventClock.Capture() };
        if (!statisticsOnly) PluginCombatStateChanged?.Invoke(finished);
        EncounterChanged?.Invoke(snapshot, finished);
    }

    public event Action<DateTimeOffset, string, string, bool>? RawLogLineReceived;
    internal event Action<uint>? PhaseActionObserved;

    /// <summary>
    /// Fires for replayed historical log lines when the user explicitly opts in to
    /// forwarding replay traffic to external ACT Hosts (for example, testing triggers).
    /// Deliberately separate from <see cref="RawLogLineReceived"/> so replay never feeds
    /// live FFLogs estimation or live parser state.
    /// </summary>
    public event Action<DateTimeOffset, string, string>? ReplayLogLineForHost;

    // Cactbot triggers fire inside the page some time after their line (delays, timelines),
    // so overlay calls into PostNamazu stay refused for a while after the last replayed line.
    private const long ReplayOverlayGuardMilliseconds = 30_000;
    private long replayOverlayGuardUntil;

    private static readonly FieldInfo? BeforeLogLineReadHandlers = typeof(FormActMain).GetField(
        nameof(FormActMain.BeforeLogLineRead), BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? OnLogLineReadHandlers = typeof(FormActMain).GetField(
        nameof(FormActMain.OnLogLineRead), BindingFlags.Instance | BindingFlags.NonPublic);

    // Both are field-like events in NotACT; if that ever changes, replay to overlays would
    // silently send nothing, so the smoke tests check this.
    internal static bool CanDispatchReplayToOverlayPlugin
        => BeforeLogLineReadHandlers?.FieldType == typeof(LogLineEventDelegate) &&
           OnLogLineReadHandlers?.FieldType == typeof(LogLineEventDelegate);

    /// <summary>
    /// True while a replay is feeding overlays, and for a grace period after it: overlay
    /// requests that would act in the real game (PostNamazu waymarks, markers, chat) are
    /// refused then, because they were triggered by an old fight.
    /// </summary>
    public bool IsReplayOverlayGuardActive
        => Environment.TickCount64 < Volatile.Read(ref replayOverlayGuardUntil);

    public void DispatchReplayLogLine(
        DateTimeOffset detectedTime,
        string rawLine,
        bool dispatchToOverlays,
        bool dispatchToExternalHosts)
    {
        if (string.IsNullOrWhiteSpace(rawLine) || (!dispatchToOverlays && !dispatchToExternalHosts))
        {
            return;
        }

        if (dispatchToOverlays && IsOverlayRunning)
        {
            Volatile.Write(ref replayOverlayGuardUntil, Environment.TickCount64 + ReplayOverlayGuardMilliseconds);
            try
            {
                DispatchReplayLineToOverlayPlugin(detectedTime, rawLine);
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Offline log replay failed to dispatch a line to OverlayPlugin.");
            }
        }

        if (dispatchToExternalHosts)
        {
            ReplayLogLineForHost?.Invoke(detectedTime, rawLine, rawLine);
        }
    }

    // FormActMain.ParseRawLogLine would append the old line to today's Network log and run it
    // through FFXIV_ACT_Plugin and DACT's own handlers: a fake live encounter, history entry
    // and FFLogs live upload, merged into a real pull. Only OverlayPlugin's own subscribers of
    // the two log events get the line here, so Cactbot and the other overlays see it and
    // nothing else does.
    private static void DispatchReplayLineToOverlayPlugin(DateTimeOffset detectedTime, string rawLine)
    {
        var form = ActGlobals.oFormActMain;
        var overlayAssembly = typeof(RainbowMage.OverlayPlugin.PluginMain).Assembly;
        var time = detectedTime.LocalDateTime;
        var before = new LogLineEventArgs(rawLine, ReplayDetectedType(rawLine), time, form.CurrentZone, form.InCombat, "Plugin");
        InvokeOverlaySubscribers(BeforeLogLineReadHandlers, form, overlayAssembly, before);
        var after = new LogLineEventArgs(before.logLine, before.detectedType, time, form.CurrentZone, form.InCombat, "Plugin");
        InvokeOverlaySubscribers(OnLogLineReadHandlers, form, overlayAssembly, after);
    }

    // OverlayPlugin acts on a few line types beyond passing them to the pages: a director wipe
    // or an in-combat line ends the live ACT encounter. Only zone and primary-player changes
    // keep their type, so Cactbot loads the replayed duty and the right "me"; every other
    // line goes out as type 0, which OverlayPlugin only forwards. RestoreLiveOverlayState puts
    // the real zone and player back when the replay ends.
    internal static int ReplayDetectedType(string rawLine)
    {
        var separator = rawLine.IndexOf('|');
        return separator > 0 &&
               int.TryParse(rawLine.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var type) &&
               type is 1 or 2 // 01 ChangeZone, 02 ChangePrimaryPlayer (OverlayPlugin's LogMessageType)
            ? type
            : 0;
    }

    private static void InvokeOverlaySubscribers(
        FieldInfo? handlersField,
        FormActMain form,
        Assembly overlayAssembly,
        LogLineEventArgs args)
    {
        if (handlersField?.GetValue(form) is not Delegate handlers)
        {
            return;
        }

        Exception? failure = null;
        foreach (var handler in handlers.GetInvocationList())
        {
            if (handler.Method.DeclaringType?.Assembly != overlayAssembly)
            {
                continue;
            }

            try
            {
                ((LogLineEventDelegate)handler)(false, args);
            }
            catch (Exception ex)
            {
                // One overlay source failing must not keep the line from the others.
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>
    /// After a replay has fed overlays, sends them the real zone and primary player again
    /// (the replay may have switched both to the old log's).
    /// </summary>
    public void RestoreLiveOverlayState()
    {
        try
        {
            if (ActGlobals.oFormActMain?.OverlayPluginContainer is not RainbowMage.OverlayPlugin.TinyIoCContainer container)
            {
                return;
            }

            var registry = container.Resolve<RainbowMage.OverlayPlugin.Registry>();
            var source = registry.EventSources.FirstOrDefault(item =>
                item.GetType().FullName == "RainbowMage.OverlayPlugin.EventSources.FFXIVOptionalEventSource");
            source?.GetType()
                .GetMethod("CacheCurrentGameState", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(source, null);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not restore the live zone and player in overlays after a replay.");
        }
    }

    public event Action<uint, string>? ZoneChanged;

    public event Action<string, long, byte[]>? NetworkReceived;

    public event Action<ParserCaptureStatus>? CaptureStatusChanged;

    public IINACT.FfxivActPluginWrapper Parser
        => parser ?? throw new InvalidOperationException("FFXIV_ACT_Plugin is not running.");

    public string? ActiveLogDirectory
        => actGlobalsInitialized && ActGlobals.oFormActMain?.ActiveLogFilePath is { } path
            ? Path.GetDirectoryName(path)
            : null;

    public void StartParser(string logDirectory)
    {
        if (IsParserRunning)
        {
            return;
        }

        Directory.CreateDirectory(logDirectory);
        var sessionStartedAt = DateTime.Now;
        var logfileVersion = typeof(FFXIV_ACT_Plugin.Logfile.ILogOutput).Assembly
            .GetName()
            .Version
            ?? throw new InvalidOperationException(
                "FFXIV_ACT_Plugin.Logfile does not expose an assembly version.");
        var archivedLogPath = NetworkLogSessionRotator.RotateExisting(
            logDirectory,
            logfileVersion,
            sessionStartedAt,
            TimeSpan.FromSeconds(3));
        if (archivedLogPath is not null)
        {
            log.Information(
                $"Archived the previous parser session log as '{archivedLogPath}'.");
        }

        Directory.CreateDirectory(Path.Combine(ProfileDirectory.FullName, "Config"));
        SetUpstreamLogger();
        ActGlobals.Init();
        actGlobalsInitialized = true;
        ActGlobals.oFormActMain = new FormActMain(log)
        {
            AppDataFolder = ProfileDirectory,
            LogFilePath = logDirectory,
            WriteLogFile = true,
            InvokeSynchronously = true,
        };
        ActGlobals.oFormActMain.PlayTtsMethod = text =>
        {
            var dispatcher = Volatile.Read(ref externalTtsDispatcher);
            if (dispatcher?.Invoke(text) != true)
            {
                log.Warning("Audio/TTS dispatcher rejected a game-side TTS request.");
            }
        };
        ActGlobals.oFormActMain.PlaySoundMethod = (fileName, volume) =>
        {
            var dispatcher = Volatile.Read(ref externalSoundDispatcher);
            if (dispatcher is not null)
            {
                if (!dispatcher(fileName, volume))
                {
                    // The WASAPI player only takes existing local files; URLs and file:/// paths
                    // that SoundPlayer used to play still go through it.
                    log.Warning($"Native audio router could not play sound '{fileName}'; using SoundPlayer.");
                    ActGlobals.oFormActMain.PlaySound(fileName);
                }
                return;
            }

            ActGlobals.oFormActMain.PlaySound(fileName);
        };
        ActGlobals.oFormActMain.AfterCombatAction += OnAfterCombatAction;
        ActGlobals.oFormActMain.AfterCombatEnd += OnAfterCombatEnd;

        var configuration = new IINACT.Configuration
        {
            LogFilePath = logDirectory,
            WriteLogFile = true,
            ParseFilterMode = (int)ParserScopePolicy.ResolveEffectiveScope(getParserScope(), playerIdentities()),
        };
        configuration.Initialize(pluginInterface);
        // ACT calls the local player "YOU", and overlays find the player's own row by that
        // name (Skyline's own-row colour, feedback a50f567d). This used to be the character's
        // name, which is only known once a character is logged in: a normal launch starts the
        // parser at the title screen and got "YOU", while a parser restarted in game (after an
        // in-game update, for one) got the name and those overlays lost the row. The name is a
        // process-wide static, so it is written on every start rather than left alone.
        configuration.PlayerCharacterName = ActSelfName;
        // The character's name used to reach OverlayPlugin's first ChangePrimaryPlayer event
        // through the line above whenever the parser started in game; it still does, directly.
        RainbowMage.OverlayPlugin.OverlayPrimaryPlayer.NameProvider = playerName;
        try
        {
            var chineseRegion = useChineseRegion();
            // ACT builds for the Chinese client show zone names in Chinese and overlays made
            // for them print the name as it comes; this parser reports English names. Other
            // regions keep the parser's name, which is what ACT shows there too.
            RainbowMage.OverlayPlugin.OverlayZoneNames.Localizer =
                chineseRegion && localizeZoneName is not null ? LocalizeOverlayZoneName : null;
            log.Information(
                $"Starting ACT parser with region={(chineseRegion ? "Chinese" : "Global")}, " +
                $"language={dataManager.Language}.");
            IINACT.FfxivActPluginWrapper.ConfigureRegion(dataManager.Language, chineseRegion);
            parser = new IINACT.FfxivActPluginWrapper(
                configuration,
                dataManager.Language,
                chatGui,
                framework,
                condition,
                chineseRegion);
            if (parser.ActPluginInstance is FFXIV_ACT_Plugin.FFXIV_ACT_Plugin plugin &&
                plugin._iocContainer.Resolve<FFXIV_ACT_Plugin.Resource.IDefinitionRepository>() is { } definitions)
                effectiveDamageLedger.SetPeriodicEffects(PeriodicEffectTracker.Damage(definitions));
            // Keep the native hook disabled until every parser dependency has loaded.
            // A failed or stalled wrapper construction must not leave a half-started hook.
            StartCaptureBackend(chineseRegion);
            // IINACT registers its formatter in the wrapper constructor. Subscribe after it
            // so the external ACT Host receives both the raw pipe line and ACT's legacy line.
            ActGlobals.oFormActMain.BeforeLogLineRead += OnBeforeLogLineRead;
            parser.Subscription.ZoneChanged += OnZoneChangedForHost;
            parser.Subscription.NetworkReceived += OnNetworkReceivedForHost;
            parserPluginData = RegisterSystemPlugin(
                parser.ActPluginInstance,
                "FFXIV_ACT_Plugin.dll");
            BeginFrameProcessing();
            framework.Update += OnFrameworkUpdate;
        }
        catch
        {
            RemovePluginData(parserPluginData);
            parserPluginData = null;
            // Dispose hooks before disposing FFXIV_ACT_Plugin so live game-thread detours
            // never call into a disposed plugin instance.
            clientHookParserManager?.Dispose();
            clientHookParserManager = null;
            zoneDownHookManager?.Dispose();
            zoneDownHookManager = null;
            effectiveDamageLedger.SetPeriodicEffects(null);
            parser?.Dispose();
            parser = null;
            UpdateCaptureStatus(ParserCaptureStatus.Inactive(Day0ParserPolicy.Normalize(getParserCaptureMode())));
            ActGlobals.Dispose();
            actGlobalsInitialized = false;
            throw;
        }
    }

    public void StartOverlay()
    {
        if (IsOverlayRunning)
        {
            return;
        }

        if (!IsParserRunning)
        {
            throw new InvalidOperationException("FFXIV_ACT_Plugin must be running before OverlayPlugin.");
        }

        try
        {
            webViewSessionLock = AcquireWebViewSessionLock(
                Path.Combine(
                    ProfileDirectory.FullName,
                    "webview2-session.lock"),
                TimeSpan.FromSeconds(8));
            httpClient = new HttpClient();
            var container = new RainbowMage.OverlayPlugin.TinyIoCContainer();
            var overlayLogger = new RainbowMage.OverlayPlugin.Logger(log);
            container.Register(overlayLogger);
            container.Register<RainbowMage.OverlayPlugin.ILogger>(overlayLogger);
            gameStateProvider.Update(
                playerIdentities(),
                localPlayerPose(),
                frameworkInCombat);
            container.Register<RainbowMage.OverlayPlugin.MemoryProcessors.IDalamudGameStateProvider>(
                gameStateProvider);
            container.Register(httpClient);
            container.Register(new FileDialogManager());
            container.Register<RainbowMage.OverlayPlugin.EventSources.ICactbotDirectoryPicker>(
                new CactbotDirectoryPicker(current => cactbotSettings?.ChooseCactbotDirectory(current) ?? current));
            container.Register(pluginInterface);

            overlay = new RainbowMage.OverlayPlugin.PluginMain(
                pluginInterface.AssemblyLocation.Directory!.FullName,
                overlayLogger,
                container);
            container.Register(overlay);
            ActGlobals.oFormActMain.OverlayPluginContainer = container;
            overlay.InitPlugin(ProfileDirectory.FullName);
            RegisterCactbotRadarReload(container);
            RegisterExternalPostNamazuAdapter(container);
            RegisterNativeSoundAdapter(container);
            var server = container.Resolve<RainbowMage.OverlayPlugin.WebSocket.ServerController>();
            var config = container.Resolve<RainbowMage.OverlayPlugin.IPluginConfig>();
            var initialPort = config.WSServerPort;
            if (!OverlayWebSocketEndpointSwitch.EnsureStarted(server, config))
            {
                throw new InvalidOperationException(
                    "OverlayPlugin WebSocket server could not be started.",
                    server.LastException);
            }

            if (config.WSServerPort != initialPort)
                log.Information($"OverlayPlugin selected local port {config.WSServerPort} instead of {initialPort}.");
            var webSocketUri = server.GetModernUrl("http://localhost/")
                .Split("OVERLAY_WS=", 2)[1];
            overlayWebSocketUri = webSocketUri;
            overlayPluginConfig = config;
            overlayWebSocketServer = server;
            RefreshOverlayTemplates(webSocketUri);

            RestoreHtmlOverlays();
        }
        catch
        {
            UnregisterCactbotRadarReload();
            var windowsShutdown = Task.CompletedTask;
            try
            {
                try
                {
                    windowsShutdown = DisposeOverlayWindows();
                }
                catch (Exception ex)
                {
                    log.Error(ex, "Failed to close HTML overlay windows after startup failure.");
                }

                overlayWebSocketUri = null;
                overlayWebSocketServer = null;
                overlayPluginConfig = null;
                overlayTemplates = [];
                overlayTemplateSources = [];
                try
                {
                    overlay?.DeInitPlugin();
                }
                catch (Exception ex)
                {
                    log.Error(ex, "Failed to roll back OverlayPlugin after startup failure.");
                }
            }
            finally
            {
                overlay = null;
                httpClient?.Dispose();
                httpClient = null;
                ReleaseWebViewSessionLockWhenSafe(windowsShutdown);
            }
            throw;
        }
    }

    private static OverlayTemplateDocument LoadOverlayTemplateConfig()
    {
        var assembly = typeof(RainbowMage.OverlayPlugin.PluginMain).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("overlays.json", StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("OverlayPlugin template resource could not be opened.");
        using var reader = new StreamReader(stream);
        return JsonSerializer.Deserialize<OverlayTemplateDocument>(
                   reader.ReadToEnd(),
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidDataException("OverlayPlugin template resource is invalid.");
    }

    private static readonly Lazy<IReadOnlyList<ActOverlayTemplate>> BuiltInCustomTemplatesCache = new(() =>
        LoadOverlayTemplateConfig().Overlays
            .Where(template => !template.Features.Contains("system") && !template.Features.Contains("cactbot"))
            .Select(ToOverlayTemplate)
            .ToArray());

    public static IReadOnlyList<ActOverlayTemplate> BuiltInCustomTemplates
        => BuiltInCustomTemplatesCache.Value;

    internal static IReadOnlyList<ActOverlayTemplate> ProbeOverlayTemplates()
    {
        var sources = LoadOverlayTemplateConfig().Overlays;
        var webSocket = new Uri("ws://127.0.0.1:10501/ws");
        foreach (var source in sources)
        {
            _ = BuildTemplateUri(source, webSocket, officialPage: false);
            _ = BuildTemplateUri(source, webSocket, officialPage: true);
        }

        return sources
            .Where(template => !template.Features.Contains("system"))
            .Select(ToOverlayTemplate)
            .ToArray();
    }

    private static ActOverlayTemplate ToOverlayTemplate(OverlayTemplateSource source)
        => new(source.Name, source.Uri, source.SuggestedWidth ?? 900, source.SuggestedHeight ?? 500,
            source.Features.Contains("cactbot"));

    // Ember's own site opens no socket when it is handed HOST_PORT; the copy on IINACT's proxy
    // is adapted and does. These templates have no page of their own that works here.
    private static readonly HashSet<string> ProxyOnlyTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ember Overlay",
        "Ember Spell Timers",
    };

    // A template's own https site stands in for IINACT's plaintext proxy wherever it works.
    // The socket must be on this machine, because WebView2 lets an https page open ws:// to a
    // loopback address and nowhere else, and the page must be able to connect by itself.
    private static bool CanLoadOfficialPage(OverlayTemplateSource template, Uri webSocketUri)
        => webSocketUri.IsLoopback && !ProxyOnlyTemplates.Contains(template.Name);

    private static Uri BuildTemplateUri(
        OverlayTemplateSource template,
        Uri webSocketUri,
        bool officialPage)
    {
        // Loading every template through the proxy left Skyline and Ikegami blank: the proxy
        // serves their scripts in an encoding browsers refuse over plain http.
        var plaintextProxy = !string.IsNullOrWhiteSpace(template.PlaintextUri) &&
                             webSocketUri.Scheme == "ws" &&
                             !(officialPage && CanLoadOfficialPage(template, webSocketUri));
        var pageUri = new Uri(plaintextProxy ? template.PlaintextUri! : template.Uri);
        if (template.Features.Contains("overlay_ws"))
        {
            return BuildOverlayUri(pageUri, "OVERLAY_WS", webSocketUri.ToString());
        }

        if (template.Features.Contains("host_port"))
        {
            // ACTWebSocket addresses end in a slash, and Horizoverlay appends "MiniParse" to
            // the value as it is: without the slash it asked for ws://host:portMiniParse and
            // never connected. The other HOST_PORT templates accept either form. Custom
            // overlays keep the address they have always been given.
            return BuildOverlayUri(
                pageUri,
                "HOST_PORT",
                webSocketUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.SafeUnescaped) + "/");
        }

        return pageUri;
    }

    public static bool IsCactbotOverlayName(string? name)
        => !string.IsNullOrWhiteSpace(name) &&
           ManagedCactbotOverlayNames.Contains(name);

    public static string NormalizeCactbotOverlayName(string name)
        => string.Equals(
            name,
            CactbotCombinedTemplateName,
            StringComparison.OrdinalIgnoreCase)
            ? CactbotOverlayName
            : name;

    internal static bool TryBuildLocalCactbotOverlayUri(
        string templateUri,
        string cactbotDirectory,
        Uri webSocketUri,
        out Uri pageUri)
    {
        pageUri = null!;
        if (!Uri.TryCreate(templateUri, UriKind.Absolute, out var remoteUri) ||
            string.IsNullOrWhiteSpace(cactbotDirectory))
        {
            return false;
        }

        const string cactbotPathMarker = "/cactbot/";
        var markerIndex = remoteUri.AbsolutePath.IndexOf(
            cactbotPathMarker,
            StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return false;
        }

        var relativePath = Uri.UnescapeDataString(
                remoteUri.AbsolutePath[(markerIndex + cactbotPathMarker.Length)..])
            .Replace('/', Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var root = Path.GetFullPath(cactbotDirectory);
        var localPath = Path.GetFullPath(Path.Combine(root, relativePath));
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!localPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(localPath))
        {
            return false;
        }

        var localUri = new Uri(
            new Uri(localPath).AbsoluteUri + remoteUri.Query + remoteUri.Fragment);
        pageUri = BuildOverlayUri(
            localUri,
            "OVERLAY_WS",
            webSocketUri.ToString());
        return true;
    }

    internal static Uri RaidbossUri(string file, string socket)
    {
        var page = new UriBuilder(new Uri(file)) { Query = "forceTTS=1" };
        return BuildOverlayUri(page.Uri, "OVERLAY_WS", socket);
    }

    private static Uri BuildOverlayUri(Uri pageUri, string parameter, string value)
    {
        // OverlayPlugin templates historically consume raw OVERLAY_WS/HOST_PORT
        // values before URLSearchParams decoding, so preserve the unescaped value.
        var fragment = pageUri.Fragment;
        var separator = !string.IsNullOrEmpty(fragment)
            ? fragment.Contains('?') ? "&" : "?"
            : string.IsNullOrEmpty(pageUri.Query) ? "?" : "&";
        // Some pages initialize a hash router before reading the socket URL with
        // /[?&]OVERLAY_WS=([^&]+)/ (or HOST_PORT). Terminate the query value so a
        // later-added #/ cannot become part of the socket address. Existing hash
        // routes already precede the parameter and must keep their routing intact.
        var terminator = string.IsNullOrEmpty(fragment) ? "&" : string.Empty;
        return new Uri($"{pageUri.AbsoluteUri}{separator}{parameter}={value}{terminator}");
    }

    internal static bool TryBuildCustomOverlayUri(
        string sourceUrl,
        Uri webSocketUri,
        OverlayConnectionMode connectionMode,
        out Uri pageUri)
    {
        if (!TryNormalizeCustomOverlayUri(sourceUrl, out pageUri))
        {
            return false;
        }

        if (connectionMode == OverlayConnectionMode.Original)
        {
            return true;
        }

        // Retry modes must not inherit a stale parameter for the other protocol.
        // The saved source URL itself is never changed, so manual recovery remains reversible.
        pageUri = RemoveOverlayConnectionParameters(pageUri);

        if (connectionMode is OverlayConnectionMode.Auto or OverlayConnectionMode.OverlayPlugin &&
            !HasOverlayParameter(pageUri, "OVERLAY_WS"))
        {
            pageUri = BuildOverlayUri(
                pageUri,
                "OVERLAY_WS",
                webSocketUri.ToString());
        }
        if (connectionMode == OverlayConnectionMode.ActWebSocket &&
            !HasOverlayParameter(pageUri, "HOST_PORT"))
        {
            pageUri = BuildOverlayUri(
                pageUri,
                "HOST_PORT",
                webSocketUri.GetComponents(
                    UriComponents.SchemeAndServer,
                    UriFormat.SafeUnescaped));
        }

        return true;
    }

    private static Uri RemoveOverlayConnectionParameters(Uri pageUri)
    {
        var absolute = pageUri.AbsoluteUri;
        var fragmentIndex = absolute.IndexOf('#');
        var basePart = fragmentIndex >= 0 ? absolute[..fragmentIndex] : absolute;
        var fragment = fragmentIndex >= 0 ? absolute[(fragmentIndex + 1)..] : null;
        basePart = RemoveQueryParameters(basePart);
        if (fragment is not null)
        {
            fragment = RemoveQueryParameters(fragment);
        }

        return new Uri(fragment is null ? basePart : $"{basePart}#{fragment}");
    }

    private static string RemoveQueryParameters(string value)
    {
        var queryIndex = value.IndexOf('?');
        if (queryIndex < 0)
        {
            return value;
        }

        var retained = value[(queryIndex + 1)..]
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(parameter =>
            {
                var equalsIndex = parameter.IndexOf('=');
                var key = equalsIndex >= 0 ? parameter[..equalsIndex] : parameter;
                return !key.Equals("OVERLAY_WS", StringComparison.OrdinalIgnoreCase) &&
                       !key.Equals("HOST_PORT", StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
        return retained.Length == 0
            ? value[..queryIndex]
            : $"{value[..queryIndex]}?{string.Join('&', retained)}";
    }

    internal static bool TryBuildCustomOverlayUri(
        string sourceUrl,
        Uri webSocketUri,
        out Uri pageUri)
        => TryBuildCustomOverlayUri(
            sourceUrl,
            webSocketUri,
            OverlayConnectionMode.OverlayPlugin,
            out pageUri);

    internal static OverlayConnectionMode ResolveInitialConnectionMode(
        HtmlOverlayWindowSettings settings)
        => settings.ConnectionMode == OverlayConnectionMode.Auto
            ? settings.DetectedConnectionMode is
                OverlayConnectionMode.OverlayPlugin or OverlayConnectionMode.ActWebSocket
                ? settings.DetectedConnectionMode.Value
                : OverlayConnectionMode.OverlayPlugin
            : settings.ConnectionMode;

    internal static OverlayConnectionMode GetFallbackConnectionMode(
        OverlayConnectionMode mode)
        => mode == OverlayConnectionMode.ActWebSocket
            ? OverlayConnectionMode.OverlayPlugin
            : OverlayConnectionMode.ActWebSocket;

    private void StartCustomOverlayConnectionDetection(
        string name,
        IHtmlOverlayHost window,
        Uri webSocketUri,
        OverlayConnectionMode initialMode)
    {
        if (overlayConnectionAttempts.TryRemove(name, out var previousAttempt))
        {
            previousAttempt.Cancel();
            previousAttempt.Dispose();
        }

        var settings = getOverlayWindowSettings(name);
        if (initialMode == OverlayConnectionMode.Original)
        {
            settings.ConnectionState = OverlayConnectionState.None;
            settings.ConnectionStateDetail = "原样打开，不检测解析器连接";
            return;
        }

        var attempt = new OverlayConnectionAttempt(initialMode);
        overlayConnectionAttempts[name] = attempt;
        settings.ConnectionState = OverlayConnectionState.Detecting;
        settings.ConnectionStateDetail = DescribeConnectionMode(initialMode);
        _ = DetectCustomOverlayConnectionAsync(
            name,
            window,
            webSocketUri,
            settings,
            attempt);
    }

    private async Task DetectCustomOverlayConnectionAsync(
        string name,
        IHtmlOverlayHost window,
        Uri webSocketUri,
        HtmlOverlayWindowSettings settings,
        OverlayConnectionAttempt attempt)
    {
        try
        {
            await Task.Delay(CustomOverlayConnectionTimeout, attempt.Token).ConfigureAwait(false);
            if (settings.ConnectionMode != OverlayConnectionMode.Auto)
            {
                settings.ConnectionState = OverlayConnectionState.Failed;
                settings.ConnectionStateDetail = "未检测到解析器连接";
                return;
            }

            var fallbackMode = GetFallbackConnectionMode(attempt.Mode);
            if (!TryBuildCustomOverlayUri(
                    settings.SourceUrl,
                    webSocketUri,
                    fallbackMode,
                    out var fallbackUri))
            {
                settings.ConnectionState = OverlayConnectionState.Failed;
                settings.ConnectionStateDetail = "网址无效";
                return;
            }

            attempt.Mode = fallbackMode;
            settings.ConnectionState = OverlayConnectionState.Retrying;
            settings.ConnectionStateDetail = $"正在尝试{DescribeConnectionMode(fallbackMode)}";
            if (!window.Navigate(fallbackUri))
            {
                settings.ConnectionState = OverlayConnectionState.Failed;
                settings.ConnectionStateDetail = "悬浮窗已经关闭";
                return;
            }

            await Task.Delay(CustomOverlayConnectionTimeout, attempt.Token).ConfigureAwait(false);
            settings.ConnectionState = OverlayConnectionState.Failed;
            settings.ConnectionStateDetail = "两种连接方式均未建立数据通道";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (overlayConnectionAttempts.TryGetValue(name, out var current) &&
                ReferenceEquals(current, attempt) &&
                settings.ConnectionState is OverlayConnectionState.Connected or
                    OverlayConnectionState.Failed)
            {
                overlayConnectionAttempts.TryRemove(name, out _);
                attempt.Dispose();
            }
        }
    }

    private void OnCustomOverlayWebSocketConnected(string name, Uri connectedUri)
    {
        if (overlayWebSocketUri is null ||
            !Uri.TryCreate(overlayWebSocketUri, UriKind.Absolute, out var expectedUri) ||
            !string.Equals(connectedUri.Host, expectedUri.Host, StringComparison.OrdinalIgnoreCase) ||
            connectedUri.Port != expectedUri.Port)
        {
            return;
        }

        var path = connectedUri.AbsolutePath.TrimEnd('/');
        var detectedMode = path.Equals("/ws", StringComparison.OrdinalIgnoreCase)
            ? OverlayConnectionMode.OverlayPlugin
            : path.Equals("/MiniParse", StringComparison.OrdinalIgnoreCase) ||
              path.Equals("/BeforeLogLineRead", StringComparison.OrdinalIgnoreCase)
                ? OverlayConnectionMode.ActWebSocket
                : (OverlayConnectionMode?)null;
        if (detectedMode is null)
        {
            return;
        }

        var settings = getOverlayWindowSettings(name);
        if (settings.ConnectionMode == OverlayConnectionMode.Auto)
        {
            if (settings.DetectedConnectionMode != detectedMode)
            {
                settings.DetectedConnectionMode = detectedMode;
                // Transient probe state is ignored; only a proven strategy is persisted.
                persistOverlaySettings();
            }
        }

        settings.ConnectionState = OverlayConnectionState.Connected;
        settings.ConnectionStateDetail = $"已连接（{DescribeConnectionMode(detectedMode.Value)}）";
        if (overlayConnectionAttempts.TryRemove(name, out var attempt))
        {
            attempt.Cancel();
            attempt.Dispose();
        }
    }

    private static string DescribeConnectionMode(OverlayConnectionMode mode)
        => mode switch
        {
            OverlayConnectionMode.OverlayPlugin => "现代悬浮窗协议",
            OverlayConnectionMode.ActWebSocket => "旧版 ACTWS 协议",
            OverlayConnectionMode.Original => "原样网址",
            _ => "自动检测",
        };

    public static bool TryNormalizeCustomOverlayUri(string sourceUrl, out Uri uri)
    {
        var trimmed = sourceUrl?.Trim();
        if (trimmed is { Length: >= 2 } && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri!) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase)))
        {
            uri = null!;
            return false;
        }

        return true;
    }

    private static bool HasOverlayParameter(Uri uri, string parameter)
    {
        var marker = parameter + "=";
        return uri.Query.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
               uri.Fragment.Contains(marker, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildCustomOverlayProfileName(string name)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        return $"custom-{SanitizePath(name)}-{hash}";
    }

    private static string SanitizePath(string value)
        => string.Concat(value.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));

    private static FileStream AcquireWebViewSessionLock(string path, TimeSpan timeout)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var timer = Stopwatch.StartNew();
        Exception? lastFailure = null;
        while (timer.Elapsed < timeout)
        {
            try
            {
                return new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException ex)
            {
                lastFailure = ex;
                Thread.Sleep(100);
            }
        }

        throw new TimeoutException(
            "The previous WebView2 overlay session did not finish shutting down within " +
            $"{timeout.TotalSeconds:0.#} seconds.",
            lastFailure);
    }

    private Task DisposeOverlayWindows()
    {
        foreach (var attempt in overlayConnectionAttempts.Values)
        {
            attempt.Cancel();
            attempt.Dispose();
        }
        overlayConnectionAttempts.Clear();

        var windows = new List<IHtmlOverlayHost>();
        if (cactbotOverlay is not null)
        {
            windows.Add(cactbotOverlay);
        }
        if (cactbotSettings is not null)
        {
            windows.Add(cactbotSettings);
        }
        windows.AddRange(htmlOverlays.Values);

        var browserProcessIds = windows
            .SelectMany(static window => window.BrowserProcessIds)
            .ToHashSet();
        foreach (var window in windows)
        {
            try
            {
                window.Dispose();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Failed to close an HTML overlay window cleanly.");
            }
            finally
            {
                browserProcessIds.UnionWith(window.BrowserProcessIds);
            }
        }

        cactbotOverlay = null;
        cactbotSettings = null;
        htmlOverlays.Clear();
        return CompleteOverlayWindowShutdownAsync(windows, browserProcessIds);
    }

    private async Task CompleteOverlayWindowShutdownAsync(
        IReadOnlyList<IHtmlOverlayHost> windows,
        HashSet<int> browserProcessIds)
    {
        await Task.WhenAll(windows.Select(static window => window.ShutdownCompletion))
            .ConfigureAwait(false);
        foreach (var window in windows)
        {
            browserProcessIds.UnionWith(window.BrowserProcessIds);
        }

        HtmlOverlayForm.WaitForBrowserProcessesExit(
            browserProcessIds,
            TimeSpan.FromSeconds(3),
            log);
    }

    private void ReleaseWebViewSessionLockWhenSafe(Task windowsShutdown)
    {
        var sessionLock = webViewSessionLock;
        webViewSessionLock = null;
        if (sessionLock is null)
        {
            return;
        }

        if (!windowsShutdown.IsCompleted)
        {
            log.Warning(
                "HTML overlay shutdown is still completing; retaining the WebView2 session lock " +
                "until every overlay UI thread has exited.");
        }

        _ = windowsShutdown.ContinueWith(
            static (_, state) => ((FileStream)state!).Dispose(),
            sessionLock,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void StopOverlay()
    {
        UnregisterCactbotRadarReload();
        externalPostNamazuEventSource?.SetAction(null);
        externalPostNamazuEventSource = null;
        var windowsShutdown = Task.CompletedTask;
        try
        {
            try
            {
                windowsShutdown = DisposeOverlayWindows();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Failed to finish HTML overlay browser shutdown cleanly.");
            }
            overlayTemplates = [];
            overlayTemplateSources = [];
            overlayWebSocketUri = null;
            overlayWebSocketServer = null;
            overlayPluginConfig = null;
            overlay?.DeInitPlugin();
        }
        finally
        {
            overlay = null;
            httpClient?.Dispose();
            httpClient = null;
            ReleaseWebViewSessionLockWhenSafe(windowsShutdown);
        }
    }

    public async Task<string?> CallOverlayHandlerAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        if (payload.Length > 65_536)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                "OverlayPlugin handler payload exceeds 65536 characters.");
        }

        var request = JObject.Parse(payload);
        if (request["call"]?.Type != JTokenType.String ||
            string.IsNullOrWhiteSpace(request.Value<string>("call")))
        {
            throw new InvalidDataException(
                "OverlayPlugin handler payload must contain a non-empty call name.");
        }

        return await framework
            .RunOnFrameworkThread(() =>
            {
                if (!IsOverlayRunning ||
                    ActGlobals.oFormActMain.OverlayPluginContainer is not
                        RainbowMage.OverlayPlugin.TinyIoCContainer container)
                {
                    throw new InvalidOperationException(
                        "The real game-side OverlayPlugin dispatcher is not running.");
                }

                var resolve = cachedResolveOverlayDispatcher;
                var callHandler = cachedCallOverlayHandler;
                if (resolve is null || callHandler is null)
                {
                    var dispatcherType = typeof(RainbowMage.OverlayPlugin.PluginMain)
                                             .Assembly
                                             .GetType(
                                                 "RainbowMage.OverlayPlugin.EventDispatcher",
                                                 throwOnError: true)!
                                         ?? throw new TypeLoadException(
                                             "RainbowMage.OverlayPlugin.EventDispatcher");
                    resolve = container.GetType()
                        .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                        .Single(method =>
                            method.Name == "Resolve" &&
                            method.IsGenericMethodDefinition &&
                            method.GetGenericArguments().Length == 1 &&
                            method.GetParameters().Length == 0)
                        .MakeGenericMethod(dispatcherType);
                    callHandler = dispatcherType.GetMethod(
                                      "CallHandler",
                                      BindingFlags.Instance | BindingFlags.Public,
                                      binder: null,
                                      [typeof(JObject)],
                                      modifiers: null)
                                  ?? throw new MissingMethodException(
                                      dispatcherType.FullName,
                                      "CallHandler");
                    cachedResolveOverlayDispatcher = resolve;
                    cachedCallOverlayHandler = callHandler;
                }
                var dispatcher = resolve.Invoke(container, null)
                                 ?? throw new InvalidOperationException(
                                     "OverlayPlugin EventDispatcher resolution returned null.");
                var response = callHandler.Invoke(dispatcher, [request]) as JToken;
                var serialized = response?.ToString(Newtonsoft.Json.Formatting.None);
                if (serialized is not null && Encoding.UTF8.GetByteCount(serialized) > 900_000)
                {
                    throw new InvalidOperationException(
                        "OverlayPlugin handler response exceeds the bounded IPC frame.");
                }

                return serialized;
            })
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private void RegisterNativeSoundAdapter(
        RainbowMage.OverlayPlugin.TinyIoCContainer container)
    {
        try
        {
            var dispatcherType = typeof(RainbowMage.OverlayPlugin.PluginMain).Assembly.GetType(
                "RainbowMage.OverlayPlugin.EventDispatcher");
            if (dispatcherType is null)
            {
                return;
            }

            var dispatcher = container.Resolve(dispatcherType);
            var handlersField = dispatcherType.GetField(
                "handlers",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (handlersField?.GetValue(dispatcher) is not Dictionary<string, Func<Newtonsoft.Json.Linq.JObject, Newtonsoft.Json.Linq.JToken>> handlers)
            {
                return;
            }

            handlers["playSound"] = msg =>
            {
                var file = msg["file"]?.ToString();
                if (string.IsNullOrWhiteSpace(file))
                {
                    return null!;
                }

                var volume = ParseOverlaySoundVolumePercent(msg["volume"]);
                var soundDispatcher = Volatile.Read(ref externalSoundDispatcher);
                // Same fallback as PlaySoundMethod: what the native router cannot play (a URL, a
                // file:/// path) goes to SoundPlayer as before.
                if (soundDispatcher is null || !soundDispatcher(file, volume))
                {
                    ActGlobals.oFormActMain.PlaySound(file);
                }

                return null!;
            };
        }
        catch (Exception ex)
        {
            log.Warning($"Could not attach native sound router to OverlayPlugin playSound handler: {ex.Message}");
        }
    }

    internal static int ParseOverlaySoundVolumePercent(Newtonsoft.Json.Linq.JToken? volumeToken)
    {
        if (volumeToken is null || volumeToken.Type == Newtonsoft.Json.Linq.JTokenType.Null)
        {
            return 100;
        }

        if (!double.TryParse(
                volumeToken.ToString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var raw) ||
            !double.IsFinite(raw))
        {
            return 100;
        }

        // OverlayPlugin / Cactbot callers pass either normalized 0.0..1.0 floats or 0..100 percentages.
        if (raw is > 0.0 and <= 1.0)
        {
            return Math.Clamp((int)Math.Round(raw * 100.0), 0, 100);
        }

        return Math.Clamp((int)Math.Round(raw), 0, 100);
    }

    private void RegisterExternalPostNamazuAdapter(
        RainbowMage.OverlayPlugin.TinyIoCContainer container)
    {
        if (Volatile.Read(ref externalPostNamazuDispatcher) is null)
        {
            return;
        }

        var registry = container.Resolve<RainbowMage.OverlayPlugin.Registry>();
        var existing = registry.EventSources.FirstOrDefault(source =>
            string.Equals(
                source.Name,
                PostNamazuEventSource.EventSourceName,
                StringComparison.Ordinal));
        if (existing is not null and not PostNamazuEventSource)
        {
            log.Information("PostNamazu upstream OverlayPlugin event source is already active.");
            return;
        }

        externalPostNamazuEventSource = existing as PostNamazuEventSource;
        if (externalPostNamazuEventSource is null)
        {
            externalPostNamazuEventSource = new PostNamazuEventSource(container);
            registry.StartEventSource(externalPostNamazuEventSource);
        }

        externalPostNamazuEventSource.SetAction((action, payload) =>
        {
            if (IsReplayOverlayGuardActive)
            {
                // Waymarks, markers and chat from a Cactbot trigger reacting to an old fight
                // would land in the player's real party.
                log.Warning($"PostNamazu action '{action}' from an overlay was refused during offline log replay.");
                throw new InvalidOperationException(
                    "PostNamazu actions from overlays are blocked while an offline log replay feeds them.");
            }

            var dispatcher = Volatile.Read(ref externalPostNamazuDispatcher);
            if (dispatcher?.Invoke(action, payload) != true)
            {
                throw new InvalidOperationException(
                    "Independent ACT Host rejected the PostNamazu OverlayPlugin action.");
            }
        });
        log.Information(
            "PostNamazu OverlayPlugin event source is bridged to the independent ACT Host.");
    }

    private void RegisterCactbotRadarReload(
        RainbowMage.OverlayPlugin.TinyIoCContainer container)
    {
        UnregisterCactbotRadarReload();
        var eventSource = container.Resolve<RainbowMage.OverlayPlugin.EventSources.CactbotEventSource>();
        lock (radarReloadSync)
        {
            cactbotEventSource = eventSource;
            eventSource.RadarOptionsChanged += OnCactbotRadarOptionsChanged;
        }
    }

    private void UnregisterCactbotRadarReload()
    {
        lock (radarReloadSync)
        {
            if (cactbotEventSource is not null)
            {
                cactbotEventSource.RadarOptionsChanged -= OnCactbotRadarOptionsChanged;
                cactbotEventSource = null;
            }

            radarOptionsReloadTimer?.Dispose();
            radarOptionsReloadTimer = null;
        }
    }

    private void OnCactbotRadarOptionsChanged(object? sender, EventArgs args)
    {
        lock (radarReloadSync)
        {
            if (cactbotEventSource is null)
            {
                return;
            }

            // The settings page can save several adjacent fields. A short debounce keeps
            // one user action from repeatedly rebuilding Radar's startup-only TTS state.
            radarOptionsReloadTimer ??= new System.Threading.Timer(
                _ => ReloadOpenCactbotRadar(),
                null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            radarOptionsReloadTimer.Change(
                TimeSpan.FromMilliseconds(150),
                Timeout.InfiniteTimeSpan);
        }
    }

    private void ReloadOpenCactbotRadar()
    {
        if (!htmlOverlays.TryGetValue(CactbotRadarOverlayName, out var radarWindow))
        {
            return;
        }

        if (radarWindow.Reload())
        {
            log.Information(
                "Reloading the existing Cactbot Radar window after its options changed.");
        }
    }

    private sealed record OverlayTemplateDocument(
        [property: JsonPropertyName("overlays")] IReadOnlyList<OverlayTemplateSource> Overlays);

    private sealed record OverlayTemplateSource(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("uri")] string Uri,
        [property: JsonPropertyName("plaintext_uri")] string? PlaintextUri,
        [property: JsonPropertyName("suggested_width")] int? SuggestedWidth,
        [property: JsonPropertyName("suggested_height")] int? SuggestedHeight,
        [property: JsonPropertyName("features")] IReadOnlyList<string> Features);

    private void DetachParserHandlers(IINACT.FfxivActPluginWrapper activeParser)
    {
        activeParser.Subscription.ZoneChanged -= OnZoneChangedForHost;
        activeParser.Subscription.NetworkReceived -= OnNetworkReceivedForHost;
    }

    internal void EndFrameProcessing()
    {
        framework.Update -= OnFrameworkUpdate;
        Interlocked.Exchange(ref frameWorker, null)?.Dispose();
        lastQueuedFrame = null;
        nextFrameCheck = 0;
    }

    public void StopParser()
    {
        if (Volatile.Read(ref frameWorker) != null) EndFrameProcessing();
        try
        {
            StopOverlay();
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to stop OverlayPlugin.");
        }

        try
        {
            RemovePluginData(parserPluginData);
            parserPluginData = null;
            effectiveDamageLedger.SetPeriodicEffects(null);
            if (parser is not null) DetachParserHandlers(parser);
            // Disable client/network hooks before disposing FFXIV_ACT_Plugin so active game-thread
            // detours cannot emit into a disposed log output.
            try
            {
                clientHookParserManager?.Dispose();
            }
            catch (Exception ex)
            {
                log.Error(ex, "Failed to stop the Day-0 client hook parser layer.");
            }

            clientHookParserManager = null;
            try
            {
                zoneDownHookManager?.Dispose();
            }
            catch (Exception ex)
            {
                log.Error(ex, "Failed to stop the Chinese-region packet unscrambler.");
            }

            zoneDownHookManager = null;
            parser?.Dispose();
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to stop FFXIV_ACT_Plugin.");
        }

        parser = null;
        // The lookup is a static that points back at this runtime; a stopped parser has no
        // overlay data to translate.
        RainbowMage.OverlayPlugin.OverlayZoneNames.Localizer = null;
        RainbowMage.OverlayPlugin.OverlayPrimaryPlayer.NameProvider = null;
        Volatile.Write(ref lastUnverifiedMarkerLocalDateTicks, 0);
        UpdateCaptureStatus(ParserCaptureStatus.Inactive(Day0ParserPolicy.Normalize(getParserCaptureMode())));
        if (actGlobalsInitialized)
        {
            try
            {
                ActGlobals.oFormActMain.AfterCombatAction -= OnAfterCombatAction;
                ActGlobals.oFormActMain.AfterCombatEnd -= OnAfterCombatEnd;
                ActGlobals.oFormActMain.BeforeLogLineRead -= OnBeforeLogLineRead;
                ActGlobals.Dispose();
            }
            finally
            {
                actGlobalsInitialized = false;
            }
        }

        gameStateProvider.Clear();
        lastObservedIdentitiesSource = null;
        Volatile.Write(ref observedPlayerSnapshot, []);
        lock (encounterSync)
        {
            raidDpsEstimator.Reset();
            effectiveDamageLedger.Reset();
            encounterDetailTracker.Reset();
            encounterDurationTracker.Reset();
            eventClock.Reset();
            statisticsResetTimer.Reset();
            statisticsSegments.Reset();
            effectiveDamageEventCursor = 0;
            ClearEncounterStateUnsafe();
        }
    }

    private void ClearEncounterStateUnsafe()
    {
        effectiveDamageEncounter = null;
        activeEncounter = null;
        activeEncounterId = Guid.Empty;
        activeEncounterMode = EncounterMode.OpenWorld;
        activeEncounterTerritoryId = 0;
        activeEncounterPartyCapacity = 0;
        activeEncounterIdentities.Clear();
        parsedPlayerIdentities.Clear();
        ownerRoster = null;
        ownersById.Clear();
        knownOwners.Clear();
        damageBatch.Clear();
        activeEncounterPublished = false;
        activeEncounterNamesLogged = false;
        activeEncounterRelevantStart = default;
        lastRelevantCombatAction = default;
        transitionStateDirty = false;
        livePublishPending = false;
        nextLivePublishAt = default;
        lastKnownDead.Clear();
        lastDeathTrackedIdentities = null;
        observedDeaths.Clear();
        ResetChatEncounterUnsafe();
    }

    private static ActPluginData RegisterSystemPlugin(IActPluginV1 plugin, string fileName)
    {
        var data = new ActPluginData(
            new FileInfo(string.IsNullOrEmpty(plugin.GetType().Assembly.Location)
                ? Path.Combine(AppContext.BaseDirectory, fileName) : plugin.GetType().Assembly.Location),
            plugin,
            new TabPage(fileName),
            new Label { Text = "FFXIV_ACT_Plugin Started." });
        ActGlobals.oFormActMain.ActPlugins.Add(data);
        return data;
    }

    private static void RemovePluginData(ActPluginData? data)
    {
        if (data is null)
        {
            return;
        }

        ActGlobals.oFormActMain.ActPlugins.Remove(data);
        data.tpPluginSpace.Dispose();
        data.lblPluginStatus.Dispose();
        data.lblPluginTitle.Dispose();
        data.cbEnabled.Dispose();
    }

    public void Dispose()
    {
        StopParser();
        NativePostNamazuBridge.Reset();
        CompatibilityPermissionBroker.Reset();
    }

    private void OnBeforeLogLineRead(bool isImport, LogLineEventArgs logInfo)
    {
        lock (statisticsLifecycleLock) OnBeforeLogLineReadSerialized(isImport, logInfo);
    }

    private void OnBeforeLogLineReadSerialized(bool isImport, LogLineEventArgs logInfo)
    {
        var now = new DateTimeOffset(logInfo.detectedTime);
        RawLogLineReceived?.Invoke(
            now,
            logInfo.originalLogLine,
            logInfo.logLine,
            isImport);
        if (isImport)
        {
            return;
        }

        if (clientHookParserManager is null &&
            captureStatus is { ActiveBackend: not ParserCaptureBackend.Inactive, IsRankingSafe: false } unverifiedStatus &&
            Volatile.Read(ref lastUnverifiedMarkerLocalDateTicks) != logInfo.detectedTime.Date.Ticks)
        {
            WriteUnverifiedOpcodeMarker(unverifiedStatus, logInfo.detectedTime);
        }

        if (EncounterEventClock.IsNetworkEvent(logInfo.originalLogLine)) eventClock.Observe(now);
        var identities = gameStateProvider.Identities;
        var combatInput = ParsedLogLine.IsCombatInput(logInfo.originalLogLine);
        if (logInfo.originalLogLine.StartsWith("38|", StringComparison.Ordinal) && !effectiveDamageLedger.NeedsStatusList(now))
        {
            effectiveDamageLedger.ObserveStatusHp(now, logInfo.originalLogLine);
            combatInput = false;
        }
        var phaseObserver = PhaseActionObserved;
        var line = combatInput || phaseObserver != null && logInfo.originalLogLine.StartsWith("20|", StringComparison.Ordinal)
            ? new ParsedLogLine(now, logInfo.originalLogLine) : new ParsedLogLine(now, Array.Empty<string>());
        if (phaseObserver != null && line.TryGetPhaseAction(out var phaseActionId))
            phaseObserver(phaseActionId);
        if (!combatInput)
        {
            if (effectiveDamageLedger.Advance(now))
            {
                lock (encounterSync) transitionStateDirty = true;
                ObserveCommittedDamageEvents(ObservedPlayers());
            }
            return;
        }

        var observed = ObservedPlayers();
        var changed = effectiveDamageLedger.Observe(line, observed);
        changed |= encounterDetailTracker.Observe(line, observed);
        if (encounterDurationTracker.Observe(line, observed) || changed)
        {
            lock (encounterSync) transitionStateDirty = true;
        }
        raidDpsEstimator.Observe(line);
        ObserveCommittedDamageEvents(observed);

        var zone = logInfo.detectedZone ?? ActGlobals.oFormActMain.CurrentZone ?? string.Empty;
        ActEncounterSnapshot? completedEncounter = null;
        if (NetworkDamageFallbackParser.TryParse(line, out var networkDamage) || line.Action is { HasCounter: true })
        {
            if (networkDamage.Damage > 0 && !IsLimitBreakAction(networkDamage.ActionId, networkDamage.ActionName))
                completedEncounter = ObserveNetworkDamage(now, identities, networkDamage, zone);
            if (NetworkDamageFallbackParser.TryParseCounter(line, out var counter))
            {
                var previous = ObserveNetworkDamage(now, identities, counter, zone);
                completedEncounter ??= previous;
            }
        }
        else
        {
            var fields = line.Fields;
            if (fields.Length < 5 || fields[0] != "00")
            {
                return;
            }

            lock (encounterSync)
            {
                if (!chatParser.TryParse(
                        fields[4],
                        now,
                        out var actor,
                        out var target,
                        out var damage,
                        out var action,
                        out var isCritical,
                        out var isDirectHit))
                {
                    return;
                }

                // Localized chat remains a compatibility fallback for missing network lines.
                // The structured path above is region-neutral and wins one-for-one on duplicates.
                var isLimitBreak = string.Equals(
                    actor,
                    ChineseCombatChatContext.LimitBreakActorName,
                    StringComparison.OrdinalIgnoreCase);
                var identity = isLimitBreak
                    ? null
                    : ActPlayerIdentityResolver.Resolve(identities, actor);
                if (!isLimitBreak && identity is null)
                {
                    return;
                }

                var canonicalActor = isLimitBreak
                    ? ChineseCombatChatContext.LimitBreakActorName
                    : identity!.DisplayName;
                if (!isLimitBreak && ConsumeMatchingNetworkDamageUnsafe(
                        now,
                        canonicalActor,
                        target,
                        damage))
                {
                    return;
                }

                completedEncounter = RecordFallbackDamageUnsafe(
                    now,
                    canonicalActor,
                    target,
                    damage,
                    action,
                    isCritical,
                    isDirectHit,
                    zone);
            }
        }

        if (completedEncounter is not null)
        {
            DispatchEncounter(completedEncounter, true);
        }
    }

    private ActEncounterSnapshot? ObserveNetworkDamage(DateTimeOffset now, IReadOnlyList<ActPlayerIdentity> identities,
        NetworkDamageFallbackEvent damage, string zone)
    {
        if (ResolveNetworkDamageActor(identities, damage) is not { } actor) return null;
        lock (encounterSync)
        {
            var previous = RecordFallbackDamageUnsafe(now, actor.DisplayName, damage.TargetName,
                damage.Damage, damage.ActionName, damage.IsCritical, damage.IsDirectHit, zone);
            recentNetworkDamage.Add(new RecentNetworkDamage(now, actor.DisplayName, damage.TargetName, damage.Damage));
            PruneRecentNetworkDamageUnsafe(now);
            return previous;
        }
    }

    private static ActPlayerIdentity? ResolveNetworkDamageActor(
        IReadOnlyList<ActPlayerIdentity> identities,
        NetworkDamageFallbackEvent damageEvent)
        => identities.FirstOrDefault(identity =>
               identity.EntityId != 0 && identity.EntityId == damageEvent.SourceId) ??
           ActPlayerIdentityResolver.Resolve(identities, damageEvent.SourceName);

    private bool IncludesParserEvent(string source, string target)
        => ParserScopePolicy.IncludesEvent(getParserScope(), source, target, gameStateProvider.Identities);

    private bool IncludesOutgoingDamage(string source, string target)
    {
        var roster = gameStateProvider.Identities;
        return ParserScopePolicy.IsHostileTarget(source, target, roster) &&
               ParserScopePolicy.IncludesEvent(getParserScope(), source, target, roster);
    }

    private ActEncounterSnapshot? RecordFallbackDamageUnsafe(
        DateTimeOffset now,
        string actor,
        string target,
        long damage,
        string action,
        bool isCritical,
        bool isDirectHit,
        string zone)
    {
        if (!IncludesParserEvent(actor, target)) return null;

        // Chat-only damage can create a fallback encounter without an ACT swing.
        eventClock.Observe(now);

        ActEncounterSnapshot? completedEncounter = null;
        if (chatEncounterId == Guid.Empty || now - chatLastDamage > TimeSpan.FromSeconds(30))
        {
            if (chatEncounterPublished && activeEncounter is null)
            {
                completedEncounter = CreateChatEncounterSnapshot(
                    finished: true,
                    gameStateProvider.Identities);
            }

            ResetChatEncounterUnsafe();
            if (activeEncounter is null)
            {
                lastKnownDead.Clear();
                foreach (var player in gameStateProvider.Identities) lastKnownDead[player.DisplayName] = player.IsDead;
                lastDeathTrackedIdentities = null;
                observedDeaths.Clear();
            }
            chatEncounterId = Guid.NewGuid();
            var gameState = encounterModeSnapshot();
            chatEncounterMode = gameState.Mode;
            chatEncounterTerritoryId = gameState.TerritoryId;
            chatEncounterObservedInCombat = gameState.InCombat;
            chatEncounterStart = now;
        }

        chatLastDamage = now;
        statisticsResetTimer.ObserveActivity();
        chatEnemy = target;
        chatZone = zone;
        chatDamageTotals[actor] = chatDamageTotals.GetValueOrDefault(actor) + damage;
        chatDamageHitTotals[actor] = chatDamageHitTotals.GetValueOrDefault(actor) + 1;
        // Equal hits intentionally keep the first action so the meter does not churn.
        if (damage > chatHighestDamageTotals.GetValueOrDefault(actor))
        {
            chatHighestDamageTotals[actor] = damage;
            chatHighestDamageActions[actor] = action;
        }
        if (isCritical)
        {
            chatCriticalHitTotals[actor] = chatCriticalHitTotals.GetValueOrDefault(actor) + 1;
        }
        if (isDirectHit)
        {
            chatDirectHitTotals[actor] = chatDirectHitTotals.GetValueOrDefault(actor) + 1;
        }
        if (isCritical && isDirectHit)
        {
            chatCriticalDirectHitTotals[actor] =
                chatCriticalDirectHitTotals.GetValueOrDefault(actor) + 1;
        }
        chatDetails.ObserveFallbackDamage(actor, action, damage, isCritical, isDirectHit);
        chatEncounterDirty = true;
        return completedEncounter;
    }

    private bool ConsumeMatchingNetworkDamageUnsafe(
        DateTimeOffset now,
        string actor,
        string target,
        long damage)
    {
        PruneRecentNetworkDamageUnsafe(now);
        var index = recentNetworkDamage.FindIndex(item =>
            string.Equals(item.Actor, actor, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.Target, target, StringComparison.OrdinalIgnoreCase) &&
            item.Damage == damage);
        if (index < 0)
        {
            return false;
        }

        recentNetworkDamage.RemoveAt(index);
        return true;
    }

    private void PruneRecentNetworkDamageUnsafe(DateTimeOffset now)
        => recentNetworkDamage.RemoveAll(item =>
            now - item.ObservedAt > TimeSpan.FromSeconds(3));

    private CombatFrameWorker? frameWorker;
    private CombatFrame? lastQueuedFrame;
    private long nextFrameCheck;
    internal event Action<EncounterModeSnapshot>? FrameProcessed;

    internal void BeginFrameProcessing()
    {
        frameWorker ??= new CombatFrameWorker(ProcessFrame, ex => log.Error(ex, "Combat frame processing failed."));
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (Volatile.Read(ref frameWorker) is not null) UpdateFrameworkState(null);
    }

    internal void UpdateFrameworkState(DateTimeOffset? frameTime)
    {
        var identities = playerIdentities();
        var observed = observedPlayerIdentities();
        if (!ReferenceEquals(observed, lastObservedIdentitiesSource))
        {
            Volatile.Write(
                ref observedPlayerSnapshot,
                observed is ActPlayerIdentity[] snapshot ? snapshot : observed.ToArray());
            lastObservedIdentitiesSource = observed;
        }
        var gameState = encounterModeSnapshot();
        var inCombat = gameState.InCombat;
        var combatChanged = frameworkInCombat != inCombat;
        // Publish first so a concurrently opened overlay also receives the new state.
        frameworkInCombat = inCombat;
        if (combatChanged)
        {
            cactbotOverlay?.SetCombatState(inCombat);
            foreach (var window in htmlOverlays.Values) window.SetCombatState(inCombat);
        }
        gameStateProvider.Update(
            identities,
            localPlayerPose(),
            inCombat);
        // Auto and the supplemental paths use the same current roster. ACT only
        // receives a native mode (0..3), including on joins, leaves and restores.
        // Sent every frame on purpose: the wrapper already returns early when the
        // mode is unchanged, and resending undoes any write made behind our back.
        parser?.SetParseFilterMode((FFXIV_ACT_Plugin.Config.ParseFilterMode)
            ParserScopePolicy.ResolveEffectiveScope(getParserScope(), identities));
        var frame = new CombatFrame(gameState, gameStateProvider.Identities,
            !inCombat && localDeathWhilePartyContinues(), frameTime);
        var worker = Volatile.Read(ref frameWorker);
        if (worker is null)
        {
            if (frameTime.HasValue) ProcessFrame(frame);
            return;
        }
        var ticks = Environment.TickCount64;
        if (ticks < nextFrameCheck && lastQueuedFrame is { } last && last == frame) return;
        nextFrameCheck = ticks + 50;
        lastQueuedFrame = frame;
        worker.Post(frame);
    }

    private void ProcessFrame(CombatFrame frame)
    {
        var (gameState, identities, partyContinues, frameTime) = frame;
        var inCombat = gameState.InCombat;
        TrackPlayerDeaths(identities);

        ActEncounterSnapshot? activeChatEncounter = null;
        ActEncounterSnapshot? completedChatEncounter = null;
        EncounterData? transitionEncounterToPublish = null;
        EncounterData? activeEncounterToEnd = null;
        var endingAtModeBoundary = false;
        lock (encounterSync)
        {
            // Production samples time after acquiring the encounter lock; replay tests
            // supply a frame time so grace boundaries do not depend on machine speed.
            var now = frameTime ?? eventClock.Now;
            if (chatEncounterId != Guid.Empty && chatLastDamage != default)
            {
                chatEncounterObservedInCombat |= inCombat;
                if (chatEncounterDirty &&
                    now - chatEncounterStart >= TimeSpan.FromMilliseconds(250))
                {
                    if (activeEncounter is null)
                    {
                        activeChatEncounter = CreateChatEncounterSnapshot(
                            finished: false,
                            identities);
                        chatEncounterPublished |= activeChatEncounter is not null;
                    }
                    else
                    {
                        // Rebuild ACT's current snapshot so fallback damage can be merged
                        // without replacing healing already published for the same player.
                        transitionEncounterToPublish = activeEncounter;
                    }
                    chatEncounterDirty = false;
                }

                // Damage callbacks can precede the framework's combat flag. Until this
                // fallback has observed combat, false means "not yet" as well as "ended".
                // Reuse the inactivity grace for party-only damage that never sets our
                // local flag, without delaying exits after combat has been confirmed.
                if (activeEncounter is null &&
                    !inCombat &&
                    !partyContinues &&
                    (chatEncounterObservedInCombat ||
                     now - chatLastDamage >= OpenWorldEncounterEndPolicy.InactivityGrace))
                {
                    completedChatEncounter = CreateChatEncounterSnapshot(
                        finished: true,
                        identities);
                    ResetChatEncounterUnsafe();
                    lastKnownDead.Clear();
                    lastDeathTrackedIdentities = null;
                    observedDeaths.Clear();
                }
            }

            endingAtModeBoundary = activeEncounter is not null &&
                                   activeEncounterMode != gameState.Mode;
            if (activeEncounter is not null &&
                (endingAtModeBoundary || OpenWorldEncounterEndPolicy.ShouldEnd(
                    gameState.Mode,
                    inCombat,
                    lastRelevantCombatAction,
                    now)))
            {
                activeEncounterToEnd = activeEncounter;
            }

            if (transitionStateDirty)
            {
                transitionEncounterToPublish = activeEncounter;
                transitionStateDirty = false;
            }

            // Actions that arrived inside the coalescing window are normally published by the
            // next action. When none follows, this frame delivers them; waiting a second
            // interval leaves the work to the parser thread for as long as combat continues.
            if (livePublishPending && activeEncounter is not null &&
                now >= nextLivePublishAt + LivePublishInterval)
            {
                transitionEncounterToPublish = activeEncounter;
            }
        }

        if (activeChatEncounter is not null)
        {
            DispatchEncounter(activeChatEncounter, false);
        }

        if (completedChatEncounter is not null)
        {
            DispatchEncounter(completedChatEncounter, true);
        }

        if (transitionEncounterToPublish is not null)
        {
            PublishEncounter(transitionEncounterToPublish, false);
        }

        if (activeEncounterToEnd is not null)
        {
            try
            {
                ActGlobals.oFormActMain.EndCombat(true);
            }
            catch (Exception ex)
            {
                log.Error(
                    ex,
                    endingAtModeBoundary
                        ? "Failed to end the ACT encounter at a mode boundary."
                        : "Failed to end the local open-world ACT encounter.");
                lock (encounterSync)
                {
                    lastRelevantCombatAction = eventClock.Now;
                }
            }
        }

        var resetAt = frameTime ?? eventClock.Now;
        lock (statisticsLifecycleLock)
        {
            // Serialize the expiry decision with ACT actions so a hit arriving at
            // the deadline cannot reopen the just-finalized statistics snapshot.
            if (statisticsResetTimer.Observe(getEncounterResetOptions(), inCombat || partyContinues, resetAt))
                CompleteStatisticsSegment(resetAt);
        }
        FrameProcessed?.Invoke(gameState);
    }

    private void CompleteStatisticsSegment(DateTimeOffset now)
    {
        lock (ActGlobals.oFormActMain.AfterCombatActionDataLock)
        lock (encounterSync)
        {
            if (activeEncounter is { } encounter)
            {
                statisticsSegments.Cut(encounter, now);
                PublishEncounter(encounter, finished: true, statisticsOnly: true);
            }
            else if (CreateChatEncounterSnapshot(true, gameStateProvider.Identities) is { } fallback)
            {
                DispatchEncounter(fallback, true, statisticsOnly: true);
                ResetChatEncounterUnsafe();
            }
        }
        StatisticsReset?.Invoke(now);
    }

    private ActEncounterSnapshot? CreateChatEncounterSnapshot(
        bool finished,
        IReadOnlyList<ActPlayerIdentity> identities)
    {
        if (chatEncounterId == Guid.Empty)
        {
            return null;
        }

        var elapsedSeconds = Math.Max(
            1,
            ((finished ? chatLastDamage : eventClock.Now) - chatEncounterStart).TotalSeconds);
        var combatants = chatDamageTotals
            .Select(pair =>
            {
                var identity = ActPlayerIdentityResolver.Resolve(identities, pair.Key);
                var isLimitBreak = string.Equals(
                    pair.Key,
                    ChineseCombatChatContext.LimitBreakActorName,
                    StringComparison.OrdinalIgnoreCase);
                if (identity is null && !isLimitBreak)
                {
                    return null;
                }

                var displayName = isLimitBreak
                    ? ChineseCombatChatContext.LimitBreakActorName
                    : identity!.DisplayName;
                return new ActCombatantSnapshot(
                    displayName,
                    displayName,
                    isLimitBreak ? string.Empty : identity!.Job,
                    !isLimitBreak && identity!.IsLocalPlayer,
                    pair.Value,
                    0,
                    isLimitBreak ? 0 : observedDeaths.GetValueOrDefault(displayName),
                    pair.Value / elapsedSeconds,
                    pair.Value / elapsedSeconds,
                    pair.Value / elapsedSeconds,
                    chatDamageHitTotals.GetValueOrDefault(pair.Key),
                    chatCriticalHitTotals.GetValueOrDefault(pair.Key),
                    chatCriticalDirectHitTotals.GetValueOrDefault(pair.Key),
                    DirectHits: chatDirectHitTotals.GetValueOrDefault(pair.Key),
                    HighestDamageAction: chatHighestDamageActions.GetValueOrDefault(pair.Key) ?? string.Empty,
                    HighestDamage: chatHighestDamageTotals.GetValueOrDefault(pair.Key),
                    PartyGroup: isLimitBreak ? 0 : identity!.PartyGroup);
            })
            .Where(static combatant => combatant is not null)
            .Select(static combatant => combatant!)
            .ToArray();
        var fallbackSummaries = chatDetails.BuildSnapshot(EncounterMode.OpenWorld).ActionSummaries
            .Filter(combatants.Select(static member => member.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
        return combatants.Length == 0
            ? null
            : new ActEncounterSnapshot(
                activeEncounterId == Guid.Empty ? chatEncounterId : activeEncounterId,
                chatEncounterStart,
                finished ? chatLastDamage : null,
                chatZone,
                string.IsNullOrWhiteSpace(chatEnemy) ? "Encounter" : chatEnemy,
                combatants)
            {
                EncounterMode = activeEncounterId == Guid.Empty
                    ? chatEncounterMode
                    : activeEncounterMode,
                TerritoryId = activeEncounterId == Guid.Empty
                    ? chatEncounterTerritoryId
                    : activeEncounterTerritoryId,
                CurrentPartyMemberIds = identities
                    .Select(static identity => identity.DisplayName)
                    .ToArray(),
                PartyCapacity = Math.Max(activeEncounterPartyCapacity, identities.Count),
                ParsedPlayers = combatants,
                ParserContext = CreateParserContext(identities),
                ActionSummaries = fallbackSummaries,
            };
    }

    private void OnAfterCombatAction(bool isImport, CombatActionEventArgs action)
    {
        lock (statisticsLifecycleLock) OnAfterCombatActionSerialized(isImport, action);
    }

    private void OnAfterCombatActionSerialized(bool isImport, CombatActionEventArgs action)
    {
        if (isImport)
        {
            return;
        }

        var swing = action.combatAction;
        lock (encounterSync)
        {
            swing = statisticsSegments.Map(swing);
            if (swing is null) return;
        }
        var identities = ObservedPlayers();
        var attackerIdentity = ActPlayerIdentityResolver.Resolve(identities, swing.Attacker)
            ?? raidDpsEstimator.ResolvePetOwner(swing.Attacker, identities);
        var encounter = swing.ParentEncounter;
        if (encounter is null)
        {
            return;
        }

        var victimIdentity = ActPlayerIdentityResolver.Resolve(identities, swing.Victim);
        var actionTime = swing.Time == default
            ? eventClock.Now
            : new DateTimeOffset(swing.Time);
        eventClock.Observe(actionTime);
        lock (encounterSync)
        {
            if (!ReferenceEquals(effectiveDamageEncounter, encounter))
            {
                raidDpsEstimator.StartEncounter(actionTime, identities);
                effectiveDamageEventCursor = 0;
                effectiveDamageLedger.StartEncounter(identities);
                encounterDetailTracker.StartEncounter(identities);
                encounterDurationTracker.StartEncounter(
                    actionTime,
                    identities,
                    confirmActionDamage: Day0ParserPolicy.ShouldConfirmActionDamageDirectly(
                        encounterModeSnapshot().Mode,
                        CaptureStatus.IsClientHookActive));
                effectiveDamageEncounter = encounter;
            }
        }
        effectiveDamageLedger.ObserveCombatAction(
            swing,
            identities,
            attackerIdentity,
            victimIdentity);
        encounterDetailTracker.ObserveCombatAction(
            swing,
            identities,
            attackerIdentity,
            victimIdentity);
        ObserveCommittedDamageEvents(identities);
        if (attackerIdentity is null && victimIdentity is null)
        {
            return;
        }

        var isDamageSwing = RaidDpsEstimator.IsDamageSwing(swing);
        if (!isDamageSwing)
        {
            lock (encounterSync)
            {
                if (!ReferenceEquals(activeEncounter, encounter))
                {
                    return;
                }
            }

            // Healing remains visible in ACT totals, but it must never create or extend
            // the damage window used by DPS/rDPS and FFLogs estimates.
            PublishLiveEncounter(encounter);
            return;
        }

        lock (encounterSync)
        {
            if (!ReferenceEquals(activeEncounter, encounter))
            {
                activeEncounterRelevantStart = actionTime;
            }
            lastRelevantCombatAction = actionTime;
            statisticsResetTimer.ObserveActivity();
        }

        PublishLiveEncounter(encounter);
    }

    private void PublishLiveEncounter(EncounterData encounter)
    {
        lock (encounterSync)
        {
            // The first action of an encounter always publishes: it creates the encounter
            // state and tells the extension Host that combat began. Later actions inside the
            // window only mark the snapshot stale; ACT's own totals already include them.
            if (ReferenceEquals(activeEncounter, encounter) && eventClock.Now < nextLivePublishAt)
            {
                livePublishPending = true;
                return;
            }
        }

        PublishEncounter(encounter, false);
    }

    private readonly List<EffectiveDamageEvent> damageBatch = [];
    private readonly Dictionary<uint, ActPlayerIdentity> ownersById = [];
    private readonly List<ActPlayerIdentity> knownOwners = [];
    private IReadOnlyList<ActPlayerIdentity>? ownerRoster;

    private void IndexOwner(ActPlayerIdentity identity)
    {
        if (identity.EntityId == 0)
        {
            if (!knownOwners.Any(known => IsSamePlayerIdentity(known, identity))) knownOwners.Add(identity);
        }
        else if (ownersById.TryAdd(identity.EntityId, identity))
            knownOwners.Add(identity);
    }

    private void ObserveCommittedDamageEvents(IReadOnlyList<ActPlayerIdentity> identities)
    {
        lock (encounterSync)
        {
            effectiveDamageEventCursor = effectiveDamageLedger.CopyCommittedEvents(effectiveDamageEventCursor, damageBatch);
            if (damageBatch.Count == 0) return;
            if (!ReferenceEquals(identities, ownerRoster))
            {
                ownersById.Clear();
                knownOwners.Clear();
                for (var i = 0; i < identities.Count; i++) IndexOwner(identities[i]);
                foreach (var identity in activeEncounterIdentities.Values) IndexOwner(identity);
                foreach (var identity in parsedPlayerIdentities.Values) IndexOwner(identity);
                raidDpsEstimator.ObserveRoster(knownOwners);
                ownerRoster = identities;
            }
            foreach (var item in damageBatch)
            {
                if (item.LateOwner) transitionStateDirty = true;
                if ((item.LateOwner || item.ConfirmsSharedDamageTime) && item.ConfirmedAt is { } time)
                    encounterDurationTracker.ObserveConfirmedDamage(time, item.SourceId, item.SourceName,
                        item.OwnerId, item.TargetId, item.TargetName, identities);
                if (item.IsLimitBreak)
                {
                    encounterDetailTracker.ObserveEffectiveDamage(item, null);
                    continue;
                }
                var id = ParsedLogLine.FullActorIdOrZero(item.OwnerId.Length > 0 ? item.OwnerId : item.SourceId);
                var owner = ownersById.GetValueOrDefault(id) ?? effectiveDamageLedger.ObservedPlayer(id);
                if (owner is null && !ActorOwnership.IsPlayer(id))
                {
                    owner = ActPlayerIdentityResolver.Resolve(knownOwners, item.SourceName)
                        ?? raidDpsEstimator.ResolvePetOwner(item.SourceName, knownOwners);
                }
                if (owner is not null)
                {
                    raidDpsEstimator.ObserveEffectiveDamage(item, owner);
                    encounterDetailTracker.ObserveEffectiveDamage(item, owner);
                }
            }
        }
    }

    private void OnAfterCombatEnd(EncounterData encounter)
    {
        lock (statisticsLifecycleLock) OnAfterCombatEndSerialized(encounter);
    }

    private void OnAfterCombatEndSerialized(EncounterData encounter)
    {
        // Finishing a private ACT view takes ActionDataLock internally. Keep the
        // same lock order as PublishEncounter so concurrent snapshots cannot deadlock.
        lock (ActGlobals.oFormActMain.AfterCombatActionDataLock)
        lock (encounterSync)
        {
            var statisticsEncounter = statisticsSegments.Finish(encounter);
            if (statisticsEncounter is null)
            {
                // The original ACT encounter may end after its statistics were
                // reset. Its real lifecycle still belongs to the extension Host.
                PluginCombatStateChanged?.Invoke(true);
                return;
            }
            encounter = statisticsEncounter;
            if (!ReferenceEquals(activeEncounter, encounter))
            {
                return;
            }
        }

        PublishEncounter(encounter, true);
    }

    private void OnZoneChangedForHost(uint territoryId, string zoneName)
    {
        clientHookParserManager?.ResetZoneState();
        if (clientHookParserManager is null &&
            captureStatus is { ActiveBackend: not ParserCaptureBackend.Inactive, IsRankingSafe: false })
        {
            WriteUnverifiedOpcodeMarker(captureStatus, DateTime.Now);
        }

        RememberOverlayZoneName(territoryId, zoneName);
        ZoneChanged?.Invoke(territoryId, zoneName);
    }

    private void UpdateCaptureStatus(ParserCaptureStatus nextStatus)
    {
        captureStatus = nextStatus;
        CaptureStatusChanged?.Invoke(nextStatus);
    }

    private void WriteUnverifiedOpcodeMarker(ParserCaptureStatus status, DateTime timestamp)
    {
        try
        {
            if (parser?.ActPluginInstance is FFXIV_ACT_Plugin.FFXIV_ACT_Plugin ffxivPlugin &&
                ffxivPlugin._dataCollection?._logOutput is { } logOutput)
            {
                var truncated = new DateTime(timestamp.Ticks - (timestamp.Ticks % TimeSpan.TicksPerMillisecond), timestamp.Kind);
                logOutput.WriteLine(
                    FFXIV_ACT_Plugin.Logfile.LogMessageType.Debug,
                    truncated,
                    FflogsCaptureGuard.FormatLogMarkerMessage(
                        "OpcodeUnverified",
                        status.GameVersion,
                        status.OpcodeProfileVerified));
                Volatile.Write(ref lastUnverifiedMarkerLocalDateTicks, truncated.Date.Ticks);
            }
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to write unverified opcode capture marker to log output.");
        }
    }

    private void StartCaptureBackend(bool chineseRegion)
    {
        var configuredMode = Day0ParserPolicy.Normalize(getParserCaptureMode());
        var gameVersion = Day0ParserPolicy.ReadRunningGameVersion();
        var region = chineseRegion ? Machina.FFXIV.GameRegion.Chinese : Machina.FFXIV.GameRegion.Global;
        var verified = Day0ParserPolicy.IsOpcodeProfileVerified(region, gameVersion);
        var (useClientHooks, plannedBackend, deucalionLoaded) = PacketCaptureGuard.Resolve(
            configuredMode, verified, PacketCaptureGuard.CurrentModules);

        if (!useClientHooks)
        {
            try
            {
                zoneDownHookManager = new IINACT.Network.ZoneDownHookManager(
                    notificationManager,
                    gameInteropProvider);
                var status = new ParserCaptureStatus(
                    configuredMode,
                    ParserCaptureBackend.OpcodePacket,
                    gameVersion,
                    verified,
                    ["ZoneDown"],
                    [],
                    verified
                        ? $"Using verified opcode/unscrambler pipeline for {gameVersion} ({region})."
                        : $"Using forced legacy ZoneDown opcode pipeline for {gameVersion} ({region}).");
                if (!verified)
                {
                    WriteUnverifiedOpcodeMarker(status, DateTime.Now);
                }

                UpdateCaptureStatus(status);
                return;
            }
            catch (Exception ex) when (configuredMode == ParserCaptureMode.Auto)
            {
                log.Warning(
                    ex,
                    $"ZoneDown opcode hook failed for {gameVersion} ({region}); automatically falling back to Day-0 client hook parser.");
                zoneDownHookManager?.Dispose();
                zoneDownHookManager = null;
                StartClientHookBackend(
                    configuredMode,
                    ParserCaptureBackend.ClientHookAutoFallback,
                    gameVersion,
                    opcodeProfileVerified: false,
                    fallbackReason: $"ZoneDown hook failed ({ex.Message})");
                return;
            }
        }

        var reason = plannedBackend switch
        {
            ParserCaptureBackend.ClientHookForced => "ClientHook mode explicitly selected",
            _ when deucalionLoaded => "Deucalion is already loaded in the game process",
            _ when verified => "Could not check for packet capture conflicts",
            _ => $"No verified opcode/unscrambler profile for {gameVersion} ({region})",
        };
        StartClientHookBackend(configuredMode, plannedBackend, gameVersion, verified, reason, deucalionLoaded);
    }

    private void StartClientHookBackend(
        ParserCaptureMode configuredMode,
        ParserCaptureBackend backend,
        string gameVersion,
        bool opcodeProfileVerified,
        string fallbackReason,
        bool deucalionLoaded = false)
    {
        if (parser?.ActPluginInstance is not FFXIV_ACT_Plugin.FFXIV_ACT_Plugin ffxivPlugin)
        {
            throw new InvalidOperationException("FFXIV_ACT_Plugin instance is unavailable for Day-0 client hooks.");
        }

        clientHookParserManager = new ClientHookParserManager(
            ffxivPlugin,
            dataManager,
            gameInteropProvider,
            log,
            backend.ToString(),
            gameVersion,
            opcodeProfileVerified);

        var detail = $"{fallbackReason}; active hooks: {string.Join(", ", clientHookParserManager.ActiveHooks)}.";
        var status = new ParserCaptureStatus(
            configuredMode,
            backend,
            gameVersion,
            opcodeProfileVerified,
            clientHookParserManager.ActiveHooks.ToArray(),
            clientHookParserManager.UnavailableHooks.ToArray(),
            detail) { DeucalionLoaded = deucalionLoaded };
        UpdateCaptureStatus(status);

        if (backend == ParserCaptureBackend.ClientHookAutoFallback)
        {
            log.Warning(
                $"[Day0ClientHook] Automatic fallback active for game version {gameVersion}: {fallbackReason}. " +
                "FFLogs uploads are blocked for logs created under non-opcode capture.");
        }
    }

    // Overlay data carries a zone by name only, and a name can only be translated through its
    // territory (the Chinese client has no English names to look it up by). The zone change is
    // the one moment both are known, so the pair is kept for the names seen this session.
    private void RememberOverlayZoneName(uint territoryId, string zoneName)
    {
        if (localizeZoneName is null || string.IsNullOrWhiteSpace(zoneName))
        {
            return;
        }

        try
        {
            overlayZoneNames[zoneName] = localizeZoneName(territoryId, zoneName);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "A zone name could not be localized for overlays; it stays as the parser reported it.");
        }
    }

    private string LocalizeOverlayZoneName(string zoneName)
    {
        if (overlayZoneNames.TryGetValue(zoneName, out var localized))
        {
            return localized;
        }

        // No zone change has been seen for this name: the parser was started with the
        // character already standing there. Combat data always belongs to the zone the player
        // is in, so the current territory names it. The answer is not kept, because during a
        // zone change the old name and the new territory can meet here for a moment.
        var territoryId = encounterModeSnapshot().TerritoryId;
        return territoryId == 0 || localizeZoneName is null ? zoneName : localizeZoneName(territoryId, zoneName);
    }

    private void OnNetworkReceivedForHost(string connection, long epoch, byte[] message)
        => NetworkReceived?.Invoke(connection, epoch, message);

    private void PublishEncounter(EncounterData encounter, bool finished, bool statisticsOnly = false)
    {
        try
        {
            ActEncounterSnapshot? snapshot = null;
            string? unmatchedNames = null;
            // NotACT exposes its internal ActionDataLock through this ACT-compatible
            // property. Keep every traversal of CombatantData/AttackType swings inside
            // it because the parser appends to those collections on another thread.
            lock (ActGlobals.oFormActMain.AfterCombatActionDataLock)
            {
                lock (encounterSync)
                {
                    if (!ReferenceEquals(activeEncounter, encounter))
                    {
                        var continuesChatEncounter = chatEncounterId != Guid.Empty;
                        damageHitCounters.Clear();
                        activeEncounterIdentities.Clear();
                        parsedPlayerIdentities.Clear();
                        ownerRoster = null;
                        ownersById.Clear();
                        knownOwners.Clear();
                        damageBatch.Clear();
                        activeEncounterPartyCapacity = 0;
                        activeEncounter = encounter;
                        activeEncounterId = continuesChatEncounter
                            ? chatEncounterId
                            : Guid.NewGuid();
                        if (continuesChatEncounter)
                        {
                            activeEncounterMode = chatEncounterMode;
                            activeEncounterTerritoryId = chatEncounterTerritoryId;
                        }
                        else
                        {
                            var gameState = encounterModeSnapshot();
                            activeEncounterMode = gameState.Mode;
                            activeEncounterTerritoryId = gameState.TerritoryId;
                        }
                        activeEncounterPublished = false;
                        activeEncounterNamesLogged = false;
                        if (activeEncounterRelevantStart == default)
                        {
                            activeEncounterRelevantStart = encounter.StartTime == DateTime.MaxValue
                                ? eventClock.Now
                                : new DateTimeOffset(encounter.StartTime);
                        }
                        if (!continuesChatEncounter)
                        {
                            lastKnownDead.Clear();
                            foreach (var player in gameStateProvider.Identities) lastKnownDead[player.DisplayName] = player.IsDead;
                            lastDeathTrackedIdentities = null;
                            observedDeaths.Clear();
                        }
                    }

                    // Every snapshot, whichever thread asked for it, restarts the coalescing
                    // window and covers the actions that were waiting for one.
                    livePublishPending = false;
                    nextLivePublishAt = eventClock.Now + LivePublishInterval;

                    var startTime = activeEncounterRelevantStart == default
                        ? encounter.StartTime == DateTime.MaxValue
                            ? eventClock.Now
                            : new DateTimeOffset(encounter.StartTime)
                        : activeEncounterRelevantStart;
                    DateTimeOffset? endTime = finished
                        ? lastRelevantCombatAction == default
                            ? encounter.EndTime == DateTime.MinValue
                                ? eventClock.Now
                                : new DateTimeOffset(encounter.EndTime)
                            : lastRelevantCombatAction
                        : null;
                    var measurementEndTime = endTime ?? eventClock.Now;
                    var identities = gameStateProvider.Identities;
                    // The largest live roster seen in this pull is the slot count. Cached
                    // identities only fill temporarily empty slots and never expand the party.
                    activeEncounterPartyCapacity = Math.Max(
                        activeEncounterPartyCapacity,
                        identities.Count);
                    ownerRoster = null;
                    CacheActiveEncounterIdentities(identities);
                    var cachedIdentities = activeEncounterIdentities.Values.ToArray();
                    var observed = ObservedPlayers();
                    foreach (var item in ResolveParsedPlayers(encounter, observed))
                        parsedPlayerIdentities[item.Identity.DisplayName] = item.Identity;
                    if (finished)
                    {
                        effectiveDamageLedger.PrepareFinalSnapshot(observed);
                        ObserveCommittedDamageEvents(observed);
                    }
                    var damageMetricDuration = encounterDurationTracker.ResolveDamageMetricDurationSeconds(
                        measurementEndTime, useObservedDamageEnd: finished);
                    var effectiveEncounterSeconds = Math.Max(1, damageMetricDuration);
                    var resolved = ResolveEncounterCombatants(encounter, identities, cachedIdentities,
                        activeEncounterPartyCapacity, activeEncounterMode);
                    // Without action IDs the ledger may assign an ACT Limit Break to the caster as well.
                    // Keep both rosters and skill details on the same damage source for this snapshot.
                    var useActAttribution = limitBreakActionIds.Count == 0 &&
                        resolved.Any(static row => row.Identity is null && row.Combatant.Damage > 0);
                    var useEffectResultDamage = !useActAttribution && (!finished || effectiveDamageLedger.HasActionConfirmation) &&
                        Day0ParserPolicy.ShouldUseEffectResultConfirmedDamage(activeEncounterMode, CaptureStatus.IsClientHookActive);
                    var confirmedDuty = useEffectResultDamage && effectiveDamageLedger.HasActionConfirmation;
                    var detailSnapshot = encounterDetailTracker.BuildSnapshot(activeEncounterMode, useActAttribution: !useEffectResultDamage);
                    HashSet<string>? noConfirmedDamage = null;
                    ActCombatantSnapshot ToSnapshot((CombatantData? Combatant, ActPlayerIdentity? Identity) item)
                    {
                        var name = item.Combatant?.Name ?? item.Identity?.DisplayName ?? ChineseCombatChatContext.LimitBreakActorName;
                        var displayName = item.Identity?.DisplayName ?? name;
                        var detailTotals = detailSnapshot.TotalsByCombatant.GetValueOrDefault(item.Identity?.CombatantId ?? displayName);
                        var effectiveDamage = 0L;
                        var isLimitBreakRow = item.Identity is null &&
                                              string.Equals(
                                                  name,
                                                  ChineseCombatChatContext.LimitBreakActorName,
                                                  StringComparison.OrdinalIgnoreCase);
                        var hasEffectiveDamage = item.Identity is { EntityId: not 0 } &&
                                                 effectiveDamageLedger.TryResolveDamage(
                                                     item.Identity,
                                                     out effectiveDamage);
                        var hasEffectiveLimitBreakDamage = isLimitBreakRow &&
                                                           effectiveDamageLedger.TryResolveLimitBreakDamage(
                                                               out effectiveDamage);
                        var confirmed = (hasEffectiveDamage || hasEffectiveLimitBreakDamage) && useEffectResultDamage;
                        var totalDamage = confirmed ? effectiveDamage : item.Combatant?.Damage ?? 0;
                        var hitCounts = confirmed || item.Combatant is null ? detailTotals.EffectiveHits : GetDamageHitCounts(item.Combatant);
                        if (confirmed && effectiveDamage == 0 && item.Combatant?.Damage > 0)
                            (noConfirmedDamage ??= new(StringComparer.OrdinalIgnoreCase)).Add(displayName);
                        var totalHealing = detailTotals.TotalHealing;
                        var isLocalPlayer = item.Identity?.IsLocalPlayer == true ||
                                            string.Equals(name, "YOU", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(name, playerName(), StringComparison.OrdinalIgnoreCase);
                        var totalOverheal = Math.Min(totalHealing, detailTotals.TotalOverheal);
                        var transfers = item.Identity != null && effectiveDamageLedger.HasActionConfirmation
                            ? raidDpsEstimator.ResolveTransfers(item.Identity, cachedIdentities) : new RaidTransfers([]);
                        var active = item.Identity == null ? 0 :
                            encounterDurationTracker.ResolveActorActiveTimeSeconds(item.Identity.EntityId.ToString("X8"));
                        return transfers.Apply(new ActCombatantSnapshot(
                            item.Identity?.CombatantId ?? displayName,
                            displayName,
                            item.Identity?.Job ?? string.Empty,
                            isLocalPlayer,
                            totalDamage,
                            totalHealing,
                            Math.Max(
                                item.Combatant?.Deaths ?? 0,
                                Math.Max(
                                    observedDeaths.GetValueOrDefault(displayName),
                                    observedDeaths.GetValueOrDefault(name))),
                            totalDamage / effectiveEncounterSeconds,
                            totalDamage / effectiveEncounterSeconds,
                            confirmed ? totalDamage / effectiveEncounterSeconds : item.Combatant?.ExtDPS ?? 0,
                            hitCounts.DamageHits,
                            hitCounts.CriticalHits,
                            hitCounts.CriticalDirectHits,
                            item.Identity is not null
                                ? raidDpsEstimator.ResolveLiveRate(
                                    item.Identity,
                                    totalDamage,
                                    effectiveEncounterSeconds, effectiveDamageLedger.HasActionConfirmation)
                                : 0,
                            hitCounts.DirectHits,
                            hitCounts.HighestDamageAction ?? string.Empty,
                            hitCounts.HighestDamage,
                            item.Identity?.PartyGroup ?? 0,
                            detailTotals.TotalDamageTaken,
                            detailTotals.TotalHealingTaken,
                            totalOverheal,
                            detailTotals.HealHits,
                            detailTotals.CriticalHeals), effectiveEncounterSeconds, active, (measurementEndTime - startTime).TotalSeconds);
                    }
                    var combatants = resolved.Select(item => ToSnapshot(item)).ToList();
                    var parsedPlayers = ResolveParsedPlayers(encounter, parsedPlayerIdentities.Values.ToArray())
                        .Select(item => ToSnapshot(item)).Concat(combatants.Where(item =>
                            string.Equals(item.Name, ChineseCombatChatContext.LimitBreakActorName, StringComparison.OrdinalIgnoreCase))).ToList();
                    var visibleIds = combatants.Concat(parsedPlayers)
                        .Select(static combatant => combatant.Id)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (confirmedDuty)
                    {
                        var (first, last) = encounterDurationTracker.ConfirmedDamageWindow;
                        if (first != default && first < startTime) startTime = first;
                        if (endTime is { } end && last > end) endTime = last;

                        // ACT may omit the entire caster row. Project only confirmed hits for missing actors.
                        IReadOnlyList<ActPlayerIdentity>? party = null;
                        foreach (var (id, totals) in detailSnapshot.TotalsByCombatant)
                        {
                            if (totals.EffectiveHits.DamageHits == 0 || visibleIds.Contains(id)) continue;
                            var limitBreak = id.Equals(ChineseCombatChatContext.LimitBreakActorName, StringComparison.OrdinalIgnoreCase);
                            var owner = limitBreak ? null : encounterDetailTracker.FindDamageOwner(id);
                            if (owner is null && !limitBreak) continue;
                            var row = ToSnapshot((null, owner));
                            if (row.TotalDamage <= 0) continue;
                            party ??= ResolvePartyIdentities(identities, cachedIdentities, activeEncounterPartyCapacity);
                            if (limitBreak || party.Any(member => member.EntityId == owner?.EntityId)) combatants.Add(row);
                            parsedPlayers.Add(row);
                            visibleIds.Add(row.Id);
                        }
                    }

                    if (visibleIds.Count > 0)
                    {
                        var visibleSummaries = detailSnapshot.ActionSummaries.Filter(visibleIds, noConfirmedDamage);
                        var visibleDeaths = detailSnapshot.DeathEvents
                            .Where(death => visibleIds.Contains(death.CombatantId))
                            .ToArray();
                        activeEncounterPublished |= parsedPlayers.Concat(combatants).Any(static combatant =>
                            combatant.TotalDamage > 0 || combatant.TotalHealing > 0);
                        snapshot = new ActEncounterSnapshot(
                            activeEncounterId,
                            startTime,
                            endTime,
                            encounter.ZoneName ?? ActGlobals.oFormActMain.CurrentZone ?? string.Empty,
                            encounter.Title ?? string.Empty,
                            combatants)
                        {
                            EncounterMode = activeEncounterMode,
                            TerritoryId = activeEncounterTerritoryId,
                            CombatDuration = TimeSpan.FromSeconds(effectiveEncounterSeconds),
                            IsTransitioning = !finished &&
                                              encounterDurationTracker.IsTransitioningAt(
                                                  measurementEndTime),
                            CurrentPartyMemberIds = identities
                                .Select(static identity => identity.DisplayName)
                                .ToArray(),
                            PartyCapacity = activeEncounterPartyCapacity,
                            ParsedPlayers = parsedPlayers,
                            ParserContext = CreateParserContext(identities),
                            ActionSummaries = visibleSummaries,
                            DeathEvents = visibleDeaths,
                        };
                    }
                    else if (!confirmedDuty && !activeEncounterNamesLogged)
                    {
                        activeEncounterNamesLogged = true;
                        unmatchedNames = string.Join(
                            ", ",
                            encounter.Items.Values.Select(item => item.Name));
                    }

                    // A confirmed zero is authoritative. Raw fallback includes tentative and excess damage.
                    if (!confirmedDuty)
                        snapshot = MergeFallbackDamage(snapshot, CreateChatEncounterSnapshot(finished, identities));
                    if (snapshot is not null)
                    {
                        activeEncounterPublished |= (snapshot.ParsedPlayers ?? snapshot.Combatants).Any(static combatant =>
                            combatant.TotalDamage > 0 || combatant.TotalHealing > 0);
                    }

                    if (finished)
                    {
                        raidDpsEstimator.FinishEncounter();
                        effectiveDamageLedger.FinishEncounter();
                        encounterDetailTracker.FinishEncounter();
                        encounterDurationTracker.FinishEncounter();
                        ClearEncounterStateUnsafe();
                    }
                }
            }

            if (unmatchedNames is not null)
            {
                log.Warning(
                    "ACT encounter has no combatants matching the current player or party. " +
                    $"Raw names: {unmatchedNames}. " +
                    "The network/chat damage fallback will be used for this encounter.");
            }

            if (snapshot is not null)
            {
                DispatchEncounter(snapshot, finished, statisticsOnly);
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to publish ACT encounter snapshot.");
        }
    }

    private static IReadOnlyList<ActActionSummarySnapshot> MergeActions(
        IReadOnlyList<ActActionSummarySnapshot> primary, IReadOnlyList<ActActionSummarySnapshot> fallback)
    {
        if (fallback.Count == 0) return primary;
        if (primary.Count == 0) return fallback;
        if (primary is ActionPages<ActActionSummarySnapshot> first &&
            fallback is ActionPages<ActActionSummarySnapshot> second)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var page in first.Pages)
                if (page.Kind == ActActionSummaryKind.OutgoingDamage) ids.Add(page.Actor);
            List<ActionPage<ActActionSummarySnapshot>>? merged = null;
            foreach (var page in second.Pages)
            {
                if (page.Kind == ActActionSummaryKind.OutgoingDamage && ids.Contains(page.Actor)) continue;
                (merged ??= new(first.Pages)).Add(page);
            }
            return merged is null ? first : new ActionPages<ActActionSummarySnapshot>(merged.ToArray());
        }

        var outgoing = primary.Where(row => row.Kind == ActActionSummaryKind.OutgoingDamage)
            .Select(row => row.CombatantId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return primary.Concat(fallback.Where(row => row.Kind != ActActionSummaryKind.OutgoingDamage ||
            !outgoing.Contains(row.CombatantId))).ToArray();
    }

    internal static ActEncounterSnapshot? MergeFallbackDamage(
        ActEncounterSnapshot? primary,
        ActEncounterSnapshot? fallback)
    {
        if (primary is null)
        {
            return fallback;
        }
        if (fallback is null)
        {
            return primary;
        }

        static IReadOnlyList<ActCombatantSnapshot> MergeRows(IReadOnlyList<ActCombatantSnapshot> primaryRows,
            IReadOnlyList<ActCombatantSnapshot> fallbackRows, IReadOnlyList<ActCombatantSnapshot>? parsed = null,
            IReadOnlyList<ActCombatantSnapshot>? originalParsed = null)
        {
            var merged = primaryRows.ToList();
            foreach (var raw in fallbackRows.Where(static combatant =>
                         combatant.TotalDamage > 0))
            {
                var index = merged.FindIndex(primaryCombatant =>
                    string.Equals(primaryCombatant.Id, raw.Id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(primaryCombatant.Name, raw.Name, StringComparison.OrdinalIgnoreCase));
                // A missing ally can still have a complete ACT row, including healing
                // and incoming damage. Only project players already in the fallback party.
                var parsedRow = parsed?.FirstOrDefault(row =>
                    string.Equals(row.Id, raw.Id, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    merged.Add(parsedRow ?? raw);
                    continue;
                }

                var primaryCombatant = merged[index];
                if (primaryCombatant == parsedRow) continue;
                // An incomplete party row must not retain stale healing or incoming totals
                // when ACT has the matching player. A raw-only row cannot replace ACT data.
                if (parsedRow is not null && string.Equals(parsedRow.Id, primaryCombatant.Id, StringComparison.OrdinalIgnoreCase) &&
                    originalParsed?.Any(row => string.Equals(row.Id, parsedRow.Id, StringComparison.OrdinalIgnoreCase) &&
                        (row.TotalDamage > 0 || primaryCombatant.TotalDamage == 0)) == true)
                {
                    merged[index] = parsedRow with
                    {
                        Name = primaryCombatant.Name,
                        Job = string.IsNullOrEmpty(primaryCombatant.Job) ? parsedRow.Job : primaryCombatant.Job,
                        IsLocalPlayer = primaryCombatant.IsLocalPlayer || parsedRow.IsLocalPlayer,
                        PartyGroup = primaryCombatant.PartyGroup,
                    };
                    continue;
                }
                if (primaryCombatant.TotalDamage > 0) continue;
                var fallbackCombatant = parsedRow ?? raw;
                merged[index] = primaryCombatant with
                {
                    TotalDamage = fallbackCombatant.TotalDamage,
                    Dps = fallbackCombatant.Dps,
                    EncDps = fallbackCombatant.EncDps,
                    ExtDps = fallbackCombatant.ExtDps,
                    DamageHits = fallbackCombatant.DamageHits,
                    CriticalHits = fallbackCombatant.CriticalHits,
                    CriticalDirectHits = fallbackCombatant.CriticalDirectHits,
                    Rdps = fallbackCombatant.Rdps,
                    Adps = fallbackCombatant.Adps,
                    Ndps = fallbackCombatant.Ndps,
                    RaidBuffGivenDamage = fallbackCombatant.RaidBuffGivenDamage,
                    RaidBuffReceivedDamage = fallbackCombatant.RaidBuffReceivedDamage,
                    RaidBuffBreakdown = fallbackCombatant.RaidBuffBreakdown,
                    ActiveTimeSeconds = fallbackCombatant.ActiveTimeSeconds,
                    ActiveUptimePercent = fallbackCombatant.ActiveUptimePercent,
                    DirectHits = fallbackCombatant.DirectHits,
                    HighestDamageAction = fallbackCombatant.HighestDamageAction,
                    HighestDamage = fallbackCombatant.HighestDamage,
                };
            }
            return merged;
        }

        // ACT can see only a late fragment when an opcode is stale while the structured
        // fallback still has the first and last damage lines. Keep the widest trustworthy
        // boundary so the header does not collapse a real pull to 00:00/00:01.
        var startTime = primary.StartTime <= fallback.StartTime
            ? primary.StartTime
            : fallback.StartTime;
        var endTime = primary.EndTime is null || fallback.EndTime is null
            ? null
            : primary.EndTime >= fallback.EndTime
                ? primary.EndTime
                : fallback.EndTime;
        var mergedSummaries = MergeActions(primary.ActionSummaries, fallback.ActionSummaries);
        var parsedPlayers = primary.ParsedPlayers is null && fallback.ParsedPlayers is null ? null
            : MergeRows(primary.ParsedPlayers ?? primary.Combatants, fallback.ParsedPlayers ?? fallback.Combatants);
        return primary with
        {
            StartTime = startTime,
            EndTime = endTime,
            Combatants = MergeRows(primary.Combatants, fallback.Combatants, parsedPlayers, primary.ParsedPlayers),
            ParsedPlayers = parsedPlayers,
            ActionSummaries = mergedSummaries,
            DeathEvents = primary.DeathEvents.Count > 0 ? primary.DeathEvents : fallback.DeathEvents,
        };
    }

    public string? ResolveStatusName(uint statusId) => statusNames.GetValueOrDefault(statusId);

    public bool IsLimitBreakAction(uint actionId, string actionName)
        => MatchesLimitBreak(actionId, actionName, limitBreakActionIds, limitBreakActionNames);

    // A PvP action may share the localized name of a PvE Limit Break.
    internal static bool MatchesLimitBreak(uint actionId, string actionName,
        IReadOnlySet<uint> ids, IReadOnlySet<string> names)
        => actionId != 0 ? ids.Contains(actionId) : !string.IsNullOrWhiteSpace(actionName) && names.Contains(actionName);

    private static (HashSet<uint> Ids, HashSet<string> Names) LoadLimitBreakActions(IDataManager dataManager)
    {
        var ids = new HashSet<uint>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in dataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>())
        {
            var categoryId = action.ActionCategory.RowId;
            if (action.IsPvP || categoryId is not (9 or 15))
            {
                continue;
            }

            ids.Add(action.RowId);
            if (!IsDamageDealingLimitBreakAction(
                    categoryId,
                    action.CanTargetHostile,
                    action.TargetArea))
            {
                continue;
            }

            var name = action.Name.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }
        return (ids, names);
    }

    internal static bool IsDamageDealingLimitBreakAction(
        uint actionCategoryId,
        bool canTargetHostile,
        bool targetArea = false)
    {
        // Tank and healer limit breaks share the LB action categories but emit no damage.
        // Treating them as damage context lets the next unrelated split combat line leak into
        // the synthetic LB row, so only hostile-targeting or ground-targeted LB actions may
        // own damage output.
        return actionCategoryId is 9 or 15 && (canTargetHostile || targetArea);
    }

    private static HashSet<uint> LoadWeaponskillActionIds(IDataManager dataManager)
        => dataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>()
            .Where(static action => action.ActionCategory.RowId == 3)
            .Select(static action => action.RowId)
            .ToHashSet();

    private static Dictionary<uint, string> LoadStatusNames(IDataManager dataManager)
    {
        var names = new Dictionary<uint, string>();
        foreach (var status in dataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>())
        {
            var name = status.Name.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names[status.RowId] = name;
            }
        }
        return names;
    }

    private void RestoreHtmlOverlays(bool cactbotOnly = false)
    {
        foreach (var name in SelectHtmlOverlaysToRestore(getOverlayWindowSettingsSnapshot()))
        {
            if (cactbotOnly && (!IsCactbotOverlayName(name) || name == CactbotOverlayName)) continue;
            try
            {
                if (ShowHtmlOverlay(name))
                {
                    log.Information($"Restored HTML overlay '{name}' from its saved open state.");
                }
                else
                {
                    log.Warning(
                        $"Saved HTML overlay '{name}' could not be restored. " +
                        "Its template or custom URL is unavailable.");
                }
            }
            catch (Exception ex)
            {
                log.Warning(ex, $"Saved HTML overlay '{name}' could not be restored.");
            }
        }
    }

    internal static IReadOnlyList<string> SelectHtmlOverlaysToRestore(
        IReadOnlyDictionary<string, HtmlOverlayWindowSettings> settings)
    {
        var names = settings
            .Where(pair =>
                pair.Value.OpenOnStartup &&
                !string.IsNullOrWhiteSpace(pair.Key))
            .Select(static pair => NormalizeCactbotOverlayName(pair.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Contains(CactbotAlertsOverlayName) ||
            names.Contains(CactbotTimelineOverlayName))
        {
            names.Remove(CactbotOverlayName);
        }

        return names
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void CacheActiveEncounterIdentities(IReadOnlyList<ActPlayerIdentity> identities)
    {
        foreach (var identity in identities)
        {
            var staleKeys = activeEncounterIdentities
                .Where(pair =>
                    (identity.ContentId != 0 && pair.Value.ContentId == identity.ContentId) ||
                    (identity.EntityId != 0 && pair.Value.EntityId == identity.EntityId) ||
                    string.Equals(
                        pair.Value.DisplayName,
                        identity.DisplayName,
                        StringComparison.OrdinalIgnoreCase))
                .Select(static pair => pair.Key)
                .ToArray();
            foreach (var staleKey in staleKeys)
            {
                activeEncounterIdentities.Remove(staleKey);
            }

            var key = identity.ContentId != 0
                ? $"content:{identity.ContentId}"
                : identity.DisplayName;
            activeEncounterIdentities[key] = identity;
        }
    }

    private IReadOnlyList<ActPlayerIdentity> ObservedPlayers()
    {
        // Both lists are only replaced by the frame update, while this is asked for on every
        // combat action. Merge once per replacement instead of once per action.
        var roster = gameStateProvider.Identities;
        var nearby = Volatile.Read(ref observedPlayerSnapshot);
        var cache = Volatile.Read(ref observedPlayerCache);
        if (cache is not null && ReferenceEquals(cache.Roster, roster) && ReferenceEquals(cache.Nearby, nearby))
        {
            return cache.Merged;
        }

        if (nearby.Count == 0) return roster;
        var seen = new HashSet<uint>();
        var unnamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<ActPlayerIdentity>(roster.Count + nearby.Count);
        void Append(IReadOnlyList<ActPlayerIdentity> players)
        {
            for (var i = 0; i < players.Count; i++)
            {
                var player = players[i];
                if (player.EntityId == 0 ? unnamed.Add(player.DisplayName) : seen.Add(player.EntityId)) merged.Add(player);
            }
        }
        Append(roster);
        Append(nearby);
        Volatile.Write(ref observedPlayerCache, new ObservedPlayerCache(roster, nearby, merged));
        return merged;
    }

    private static ParserScopeContext CreateParserContext(IReadOnlyList<ActPlayerIdentity> identities)
        => new(ParserScopePolicy.ResolveEffectiveScope(ParserScope.Auto, identities),
            identities.FirstOrDefault(identity => identity.IsLocalPlayer)?.PartyGroup ?? 0,
            identities.Select(identity => identity.DisplayName).ToArray());

    internal static IReadOnlyList<(CombatantData Combatant, ActPlayerIdentity Identity)> ResolveParsedPlayers(
        EncounterData encounter, IReadOnlyList<ActPlayerIdentity> observedPlayers)
    {
        // Only identities supplied by actual player-character objects qualify.
        // Friendly NPCs and pets can have jobs or belong to ACT's ally graph.
        var lookup = new ActPlayerIdentityResolver.Lookup(observedPlayers);
        return encounter.Items.Values.Select(combatant =>
                (Combatant: combatant, Identity: lookup.Resolve(combatant.Name)))
            .Where(item => item.Identity is not null)
            .Select(item => (item.Combatant, item.Identity!)).ToArray();
    }

    internal static IReadOnlyList<(CombatantData Combatant, ActPlayerIdentity? Identity)>
        ResolveEncounterCombatants(
            EncounterData encounter,
            IReadOnlyList<ActPlayerIdentity> liveIdentities,
            IReadOnlyList<ActPlayerIdentity> cachedIdentities,
            int partyCapacity,
            EncounterMode mode = EncounterMode.OpenWorld)
    {
        var partyIdentities = ResolvePartyIdentities(
            liveIdentities,
            cachedIdentities,
            partyCapacity);
        // Duty segments need all party slots even when ACT's ally graph is incomplete.
        // Open-world pulls keep ACT's relationship filter.
        var lookup = new ActPlayerIdentityResolver.Lookup(partyIdentities);
        var duty = EncounterModePolicy.AccumulatesSegments(mode);
        var combatants = duty && encounter.Items.Count > 0 ? encounter.Items.Values : encounter.GetAllies();
        if (combatants.Count == 0) combatants = encounter.Items.Values;
        return combatants
            .Select(combatant =>
            {
                var identity = lookup.Resolve(combatant.Name);
                if (duty && identity is not null && !string.IsNullOrWhiteSpace(identity.World) &&
                    combatant.Name.Contains('@') && !combatant.Name.Equals(identity.DisplayName, StringComparison.OrdinalIgnoreCase))
                    identity = null;
                return (Combatant: combatant, Identity: identity);
            })
            .Where(item =>
                item.Identity is not null ||
                string.Equals(
                    item.Combatant.Name,
                    ChineseCombatChatContext.LimitBreakActorName,
                    StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static IReadOnlyList<ActPlayerIdentity> ResolvePartyIdentities(
        IReadOnlyList<ActPlayerIdentity> liveIdentities,
        IReadOnlyList<ActPlayerIdentity> cachedIdentities,
        int partyCapacity)
    {
        var boundedCapacity = Math.Clamp(partyCapacity, 0, 24);
        if (boundedCapacity == 0)
        {
            return [];
        }

        var resolved = new List<ActPlayerIdentity>(boundedCapacity);
        foreach (var identity in liveIdentities.Concat(cachedIdentities))
        {
            if (resolved.Any(existing => IsSamePlayerIdentity(existing, identity)))
            {
                continue;
            }

            resolved.Add(identity);
            if (resolved.Count == boundedCapacity)
            {
                break;
            }
        }

        return resolved;
    }

    private static bool IsSamePlayerIdentity(
        ActPlayerIdentity left,
        ActPlayerIdentity right)
        => (left.ContentId != 0 && left.ContentId == right.ContentId) ||
           (left.EntityId != 0 && left.EntityId == right.EntityId) ||
           string.Equals(left.DisplayName, right.DisplayName, StringComparison.OrdinalIgnoreCase);

    private DamageHitSummary GetDamageHitCounts(CombatantData combatant)
    {
        var allDamage = GetAllOutgoingDamage(combatant);
        if (allDamage is null)
        {
            return new DamageHitSummary(
                Math.Max(0, combatant.Hits),
                Math.Max(0, combatant.CritHits),
                0,
                0,
                string.Empty,
                0);
        }

        if (!damageHitCounters.TryGetValue(combatant.Name, out var counter) ||
            !ReferenceEquals(counter.Source, allDamage) ||
            counter.ProcessedSwings > allDamage.Items.Count)
        {
            counter = new DamageHitCounter(allDamage);
        }

        var itemCount = allDamage.Items.Count;
        for (var index = counter.ProcessedSwings; index < itemCount; index++)
        {
            var swing = allDamage.Items[index];
            // Use one prefix for every rate, even if ACT's aggregate caches are stale.
            var damage = (long)swing.Damage;
            if (damage < 0 || (damage == 0 && !ActGlobals.blockIsHit)) continue;
            counter.Hits++;
            if (swing.Critical) counter.CriticalHits++;
            var isDirectHit = swing.Tags.TryGetValue("DirectHit", out var directHit) &&
                              string.Equals(directHit?.ToString(), "True", StringComparison.Ordinal);
            if (isDirectHit)
            {
                counter.DirectHits++;
            }
            if (swing.Critical && isDirectHit)
            {
                counter.CriticalDirectHits++;
            }

            // Same rule as GetHighestDamageHit (the first of equal hits wins), continued from
            // the swings already seen. Rescanning every combatant's whole history for each
            // snapshot made a long fight slower the longer it ran.
            if (damage > counter.HighestDamage)
            {
                counter.HighestDamage = damage;
                counter.HighestDamageAction = swing.AttackType ?? string.Empty;
            }
        }

        counter.ProcessedSwings = itemCount;
        damageHitCounters[combatant.Name] = counter;
        return new DamageHitSummary(
            counter.Hits,
            counter.CriticalHits,
            counter.DirectHits,
            counter.CriticalDirectHits,
            counter.HighestDamageAction,
            counter.HighestDamage);
    }

    internal static HighestDamageHit GetHighestDamageHit(CombatantData combatant)
    {
        // AllOut also contains outgoing healing. Restricting the aggregate here keeps a
        // healer's largest cure out of the damage column and binds the action to this combatant.
        var allDamage = GetAllOutgoingDamage(combatant);
        MasterSwing? swing = null;
        var highestDamage = 0L;
        var itemCount = allDamage?.Items.Count ?? 0;
        for (var index = 0; index < itemCount; index++)
        {
            // NotACT appends swings on its parser worker. Indexing the captured prefix avoids
            // List's versioned enumerator throwing while a live snapshot is published.
            var candidate = allDamage!.Items[index];
            var candidateDamage = (long)candidate.Damage;
            if (candidateDamage <= highestDamage)
            {
                continue;
            }

            swing = candidate;
            highestDamage = candidateDamage;
        }

        return swing is null
            ? new HighestDamageHit(string.Empty, 0)
            : new HighestDamageHit(swing.AttackType ?? string.Empty, highestDamage);
    }

    private static AttackType? GetAllOutgoingDamage(CombatantData combatant)
    {
        if (!combatant.Items.TryGetValue(
                CombatantData.DamageTypeDataOutgoingDamage,
                out var outgoingDamage))
        {
            return null;
        }

        // NotACT normally keeps this aggregate under "All". Localized forks may rename it,
        // so fall back to an index-based scan without a versioned enumerator while parsing.
        if (outgoingDamage.Items.TryGetValue("All", out var aggregate))
        {
            return aggregate;
        }

        AttackType? largest = null;
        var largestCount = -1;
        var itemCount = outgoingDamage.Items.Count;
        for (var index = 0; index < itemCount; index++)
        {
            AttackType candidate;
            try
            {
                candidate = outgoingDamage.Items.Values[index];
            }
            catch (ArgumentOutOfRangeException)
            {
                break;
            }

            if (candidate.Items.Count <= largestCount)
            {
                continue;
            }

            largest = candidate;
            largestCount = candidate.Items.Count;
        }

        return largest;
    }

    internal readonly record struct HighestDamageHit(string Action, long Amount);

    private sealed class DamageHitCounter(AttackType source)
    {
        public AttackType Source { get; } = source;

        public int ProcessedSwings { get; set; }

        public int Hits { get; set; }

        public int CriticalHits { get; set; }

        public int DirectHits { get; set; }

        public int CriticalDirectHits { get; set; }

        public long HighestDamage { get; set; }

        public string HighestDamageAction { get; set; } = string.Empty;
    }

    private sealed record ObservedPlayerCache(
        IReadOnlyList<ActPlayerIdentity> Roster,
        IReadOnlyList<ActPlayerIdentity> Nearby,
        IReadOnlyList<ActPlayerIdentity> Merged);

    private sealed class OverlayConnectionAttempt(
        OverlayConnectionMode mode) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();

        public OverlayConnectionMode Mode { get; set; } = mode;

        public CancellationToken Token => cancellation.Token;

        public void Cancel() => cancellation.Cancel();

        public void Dispose() => cancellation.Dispose();
    }

    private void TrackPlayerDeaths(IReadOnlyList<ActPlayerIdentity> identities)
    {
        EncounterData? encounterToPublish = null;
        lock (encounterSync)
        {
            if (activeEncounter is null && chatEncounterId == Guid.Empty)
            {
                return;
            }

            var scope = getParserScope();
            if (ReferenceEquals(identities, lastDeathTrackedIdentities) &&
                scope == lastDeathTrackedScope)
            {
                return;
            }

            lastDeathTrackedIdentities = identities;
            lastDeathTrackedScope = scope;

            var changed = false;
            foreach (var identity in identities)
            {
                if (!ParserScopePolicy.Includes(scope, identity, identities)) continue;
                var name = identity.DisplayName;
                if (lastKnownDead.TryGetValue(name, out var wasDead) && !wasDead && identity.IsDead)
                {
                    observedDeaths[name] = observedDeaths.GetValueOrDefault(name) + 1;
                    encounterDetailTracker.ObserveObservedDeath(eventClock.Now, identity);
                    changed = true;
                }

                lastKnownDead[name] = identity.IsDead;
            }

            if (changed)
            {
                if (activeEncounterPublished && activeEncounter is not null)
                {
                    encounterToPublish = activeEncounter;
                }
                else if (chatEncounterId != Guid.Empty)
                {
                    chatEncounterDirty = true;
                }
            }
        }

        if (encounterToPublish is not null)
        {
            PublishEncounter(encounterToPublish, false);
        }
    }

    private void ResetChatEncounterUnsafe()
    {
        chatEncounterId = Guid.Empty;
        chatEncounterMode = EncounterMode.OpenWorld;
        chatEncounterTerritoryId = 0;
        chatEncounterStart = default;
        chatLastDamage = default;
        chatEncounterDirty = false;
        chatEncounterPublished = false;
        chatEncounterObservedInCombat = false;
        chatDamageTotals.Clear();
        chatDamageHitTotals.Clear();
        chatCriticalHitTotals.Clear();
        chatDirectHitTotals.Clear();
        chatCriticalDirectHitTotals.Clear();
        chatHighestDamageActions.Clear();
        chatHighestDamageTotals.Clear();
        chatDetails.Reset();
        recentNetworkDamage.Clear();
        chatParser.Clear();
        chatEnemy = string.Empty;
        chatZone = string.Empty;
    }

    private readonly record struct RecentNetworkDamage(
        DateTimeOffset ObservedAt,
        string Actor,
        string Target,
        long Damage);

    private void SetUpstreamLogger()
    {
        var property = typeof(IINACT.Plugin).GetProperty(
            nameof(IINACT.Plugin.Log),
            BindingFlags.Public | BindingFlags.Static);
        property?.SetValue(null, log);
    }
}
