using TigerACT.Infrastructure.Resources;
using TigerACT.Infrastructure.Storage;
using Dalamud.Game.Command;
using TigerACT.Audio;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using TigerACT.Core.Interfaces;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Compatibility.Cactbot;
using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Encounters;
using TigerACT.Fflogs;
using TigerACT.Fflogs.Upload;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Processes;
using TigerACT.Meter;
using TigerACT.Overlay;
using TigerACT.Parser;
using TigerACT.Protocol;
using TigerACT.UI;
using System.Threading.Channels;
using System.Numerics;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using NativeFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TigerACT.Plugin;

public sealed partial class Plugin : IDalamudPlugin
{
    private const string CommandName = "/tigeract";
    internal static bool IsDutyPartyWiped(
        bool boundByDuty,
        bool localPlayerUnconscious,
        bool anyPartyMemberAlive)
        => boundByDuty && localPlayerUnconscious && !anyPartyMemberAlive;

    private readonly PluginServices services;
    private readonly string clientLanguageName;
    private readonly byte? nativeClientLanguageCode;
    private readonly PluginConfiguration configuration;
    private readonly PluginPaths paths;
    private readonly PluginLogger logger;
    private readonly ParserResources parserResources;
    private readonly ResourcePackManager resourcePackManager;
    private readonly UiText text;
    private readonly EncounterStateStore stateStore;
    private readonly IParserEngine parserEngine;
    private readonly IinactAdapter parserAdapter;
    private readonly SelfHostedActRuntime actRuntime;
    private readonly EncounterService encounterService;
    private readonly ProgressionStore progressionStore;
    private readonly ProgressionTracker progressionTracker;
    private readonly PluginLifecycle lifecycle;
    private readonly MeterService meterService;
    private readonly GameChatExportSender chatExportSender;
    private readonly LogReplayController logReplayController;
    private readonly Lazy<FflogsEstimateService> estimates;
    private readonly Lazy<FflogsUploadService> uploads;
    private FflogsUploadService Uploads => uploads.Value;
    private bool LiveUpload => uploads.IsValueCreated && Uploads.IsLiveLogging;
    private readonly ZoneNameLocalizer zoneNameLocalizer;
    private readonly EncounterModeStateProvider encounterModeStateProvider;
    private readonly Lazy<NativeAudioManager> audioOutput;
    private NativeAudioManager AudioOutput => audioOutput.Value;
    private readonly ITextureProvider textures;
    private readonly ActPluginPackageInstaller packageInstaller;
    private readonly BundledActPluginManager bundledPluginManager;
    private readonly BundledCactbotManager bundledCactbot;
    private int silverDasherEventsEnabled;
    private readonly Func<PictoActOverlayService> createPictoOverlay;
    private PictoActOverlayService? pictoActOverlay;
    private readonly Func<TriggernometryNativeBridgeService> createNativeBridge;
    private TriggernometryNativeBridgeService? triggernometryNativeBridge;
    private readonly IObjectTable objectTable;
    private readonly IPartyList partyList;
    private readonly IPlayerState playerState;
    private readonly IGameGui gameGui;
    private readonly object backgroundOperationLock = new();
    private readonly List<Task> backgroundOperations = [];
    private bool backgroundOperationShutdownStarted;
    private DateTimeOffset nextHostEntitySnapshotAt;
    private DateTimeOffset nextHostEntityDeltaAt;
    private readonly HostEntityEpochClock hostEntityEpochClock = new();
    private DateTimeOffset nextHostEntitySnapshotFailureLogAt;
    private HostFfxivEntitySnapshot? hostEntitySnapshotBaseline;
    private Dictionary<uint, HostFfxivCombatant>? hostEntityBaselineById;
    private readonly Dictionary<uint, int> hostEntityPartyTypesBuffer = new(24);
    private readonly HashSet<uint> hostEntitySeenIdsBuffer = new(256);
    private IReadOnlyList<ActPlayerIdentity> playerIdentitySnapshot = [];
    private IReadOnlyList<ActPlayerIdentity> observedPlayerIdentitySnapshot = [];
    private readonly object hostStateLock = new();
    private HostZoneEvent? hostZone;
    private bool? hostCombatFinished;
    private ActPlayerPose? localPlayerPoseSnapshot;
    private HostHeadingInvocation? pendingPostNamazuHeading;
    private DateTimeOffset nextForegroundCheckAt;

    private readonly string pluginAssemblyDirectory;
    private readonly string? mcpExecutable;
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task startup = Task.CompletedTask;
    private readonly Task mcpListener = Task.CompletedTask;
    private string? conflictingParser;
    private long nextConflictCheck;
    private int pluginInitialized;
    private int pluginDisposing;

    public string Name => "TigerACT";

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IPluginLog log,
        IClientState clientState,
        IPlayerState playerState,
        IDataManager dataManager,
        IChatGui chatGui,
        IFramework framework,
        ICondition condition,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        IGameGui gameGui,
        INotificationManager notificationManager,
        IPartyList partyList,
        IObjectTable objectTable,
        ITextureProvider textureProvider,
        IDutyState dutyState)
    {
        textures = textureProvider;
        this.objectTable = objectTable;
        this.partyList = partyList;
        this.playerState = playerState;
        this.gameGui = gameGui;
        services = new PluginServices(
            pluginInterface,
            commandManager,
            log,
            clientState,
            dataManager,
            chatGui,
            framework,
            condition,
            gameInteropProvider,
            notificationManager);
        // Client language is fixed for this plugin lifetime. Capturing the primitive name
        // keeps parser/FFLogs worker callbacks from reading a Dalamud service off-thread.
        clientLanguageName = dataManager.Language.ToString();
        nativeClientLanguageCode = ReadNativeClientLanguageCode(log);
        createPictoOverlay = () => new PictoActOverlayService(
            gameGui,
            sigScanner,
            gameInteropProvider,
            log,
            objectTable);
        createNativeBridge = () => new TriggernometryNativeBridgeService(
            sigScanner,
            gameInteropProvider,
            objectTable,
            log);
        var localDeathWhilePartyContinues = () =>
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Unconscious] &&
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty] &&
            partyList.Count > 1 &&
            partyList.Any(member => member.CurrentHP > 0);
        var dutyPartyWiped = () =>
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty] &&
            condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Unconscious] &&
            IsDutyPartyWiped(
                boundByDuty: true,
                localPlayerUnconscious: true,
                anyPartyMemberAlive: partyList.Any(static member => member.CurrentHP > 0));
        encounterModeStateProvider = new EncounterModeStateProvider(
            dataManager,
            clientState,
            condition,
            dutyPartyWiped,
            log);
        configuration = PluginConfiguration.Load(pluginInterface.ConfigFile,
            pluginInterface.GetPluginConfig() as PluginConfiguration);
        configuration.Normalize();
        pluginAssemblyDirectory = pluginInterface.AssemblyLocation.Directory!.FullName;
        var mcpPath = Path.Combine(pluginAssemblyDirectory, "mcp", "TigerACT.Mcp.exe");
        mcpExecutable = File.Exists(mcpPath) ? mcpPath : null;
        conflictingParser = FindConflict();
        text = new UiText();
        logger = new PluginLogger(log);
        paths = new PluginPaths(pluginInterface.ConfigDirectory.FullName, configuration.ActPluginDirectory);
        paths.EnsureCreated();

        resourcePackManager = new ResourcePackManager(pluginAssemblyDirectory, paths.ResourcePackCacheDirectory, logger);
        parserResources = new ParserResources(resourcePackManager);
        var packagedHostDirectory = Path.Combine(pluginAssemblyDirectory, "host");
        packageInstaller = new ActPluginPackageInstaller(paths);
        bundledPluginManager = new BundledActPluginManager(packageInstaller, configuration, resourcePackManager);
        bundledCactbot = new BundledCactbotManager(resourcePackManager, new CactbotPackageInstaller(paths, logger));
        stateStore = new EncounterStateStore();
        var jsonStore = new JsonFileStore();
        var repository = new EncounterRepository(jsonStore, paths);
        encounterService = new EncounterService(
            repository,
            stateStore,
            configuration,
            logger,
            paths);
        zoneNameLocalizer = new ZoneNameLocalizer(dataManager, log);

        var bossNames = dataManager.GetExcelSheet<Lumina.Excel.Sheets.BNpcName>();
        progressionStore = new ProgressionStore(jsonStore, paths.ProgressionFile,
            pull => FflogsPhases.Restore(pull, id => bossNames.GetRowOrDefault(id)?.Singular.ToString()));
        _ = progressionStore.LoadAsync(CancellationToken.None).ContinueWith(
            task => log.Warning(task.Exception!, "Progression history could not be loaded."),
            TaskContinuationOptions.OnlyOnFaulted);
        progressionTracker = new ProgressionTracker(
            framework, dutyState, condition, clientState, objectTable, partyList, dataManager,
            progressionStore, zoneNameLocalizer.Localize, log,
            () => IsSessionActive() && actRuntime?.IsParserRunning == true);
        estimates = new(() => new FflogsEstimateService(
            () => configuration.Fflogs,
            paths.FflogsCacheFile,
            logger,
            () => ResolveGameRegionSelection().EffectiveRegion == HostGameRegion.Chinese));
        uploads = new(() => new FflogsUploadService(
            logger,
            () => Path.Combine(packagedHostDirectory, CompatibilityHostAssets.ExecutableName),
            paths.FflogsUploadCredentialFile,
            paths.FflogsParserCacheDirectory,
            (cancellationToken, reportPercent) =>
                FflogsUploadEngineFiles.ResolveAsync(resourcePackManager, cancellationToken, reportPercent),
            getCaptureStatus: () => actRuntime?.CaptureStatus ?? ParserCaptureStatus.Inactive()));
        actRuntime = new SelfHostedActRuntime(
            pluginInterface,
            log,
            dataManager,
            () => ResolveGameRegionSelection().EffectiveRegion == HostGameRegion.Chinese,
            // ACT publishes encounters from worker threads, so resolve the local name from the
            // immutable identity snapshot instead of reading IPlayerState in that callback.
            () => Volatile.Read(ref playerIdentitySnapshot)
                .FirstOrDefault(static identity => identity.IsLocalPlayer)?.Name ?? string.Empty,
            () => Volatile.Read(ref playerIdentitySnapshot),
            () => Volatile.Read(ref localPlayerPoseSnapshot),
            chatGui,
            framework,
            condition,
            encounterModeStateProvider.Read,
            gameInteropProvider,
            sigScanner,
            notificationManager,
            name => objectTable
                .FirstOrDefault(gameObject =>
                    gameObject.EntityId != 0 &&
                    string.Equals(
                        gameObject.Name.TextValue,
                        name,
                        StringComparison.OrdinalIgnoreCase))
                ?.EntityId,
            localDeathWhilePartyContinues,
            configuration.GetOverlayWindowSettings,
            OverlayWindowsToRestore,
            () => _ = framework.RunOnFrameworkThread(SaveConfiguration),
            () => configuration.DebugMode,
            configuration.IsActCapabilityAllowed,
            () => configuration.ParserScope,
            () => Volatile.Read(ref observedPlayerIdentitySnapshot),
            () => new(configuration.EncounterResetMode, configuration.EncounterResetSeconds),
            zoneNameLocalizer.LocalizeAsAct,
            () => configuration.ParserCaptureMode,
            () => configuration.OverlayFusion,
            new DirectoryInfo(paths.ConfigDirectory));
        audioOutput = new(() => new NativeAudioManager(
            () => configuration.Audio,
            new EdgeTtsDalamudClient(pluginInterface, commandManager),
            Path.Combine(paths.ConfigDirectory, "AudioCache", "EdgeTTS"),
            logger,
            () => configuration.UiLanguage));
        actRuntime.ConfigureExternalPluginBridges(
            text => AudioOutput.Speak(text, "game-side-act"),
            (action, payload) => hostSupervisor?.InvokePluginAction(
                "postnamazu",
                "overlay",
                new Dictionary<string, string>
                {
                    ["command"] = action,
                    ["payload"] = payload,
                }) == true,
            (file, volume) => AudioOutput.PlaySoundFile(file, volume, "game-side-act"));
        actRuntime.RawLogLineReceived += OnRawLogLineForHost;
        actRuntime.ReplayLogLineForHost += OnReplayLogLineForHost;
        actRuntime.ZoneChanged += OnZoneChangedForHost;
        actRuntime.NetworkReceived += OnNetworkReceivedForHost;
        actRuntime.PluginCombatStateChanged += OnEncounterChangedForHost;
        actRuntime.CaptureStatusChanged += OnParserCaptureStatusChanged;
        parserAdapter = new IinactAdapter(
            actRuntime,
            logger,
            stateStore,
            encounterService,
            ResolveCombatLogDirectory,
            framework,
            encounterModeStateProvider.Read,
            () => IsSessionActive() && configuration.EnableParsing,
            NeedsOverlay,
            encounter => configuration.Fflogs.Enabled ? estimates.Value.CaptureAvailableEstimates(encounter) : encounter,
            () => new(configuration.EncounterResetMode, configuration.EncounterResetSeconds),
            parserResources.EnsureAsync);
        parserEngine = parserAdapter;
        meterService = new MeterService(stateStore, () => configuration.Meter, () => configuration.ParserScope);
        chatExportSender = new GameChatExportSender(framework, logger);
        logReplayController = new LogReplayController(
            actRuntime.DispatchReplayLogLine,
            snapshot => meterService.PinExternalEncounter(ActEncounterMapper.Map(snapshot), isReplay: true),
            meterService.ClearReplayEncounter,
            actRuntime.ResolveStatusName,
            actRuntime.RestoreLiveOverlayState,
            actRuntime.IsLimitBreakAction,
            OnHostReplayEnded);
        GameUiFusionPolicy.SyncDalamudUiHideFlags(pluginInterface.UiBuilder, configuration.OverlayFusion);
        lifecycle = new PluginLifecycle(parserEngine, encounterService, paths, configuration, logger,
            canStartParser: IsSessionActive);
        mainWindow = new MainWindow(this);
        windows.AddWindow(mainWindow);
        framework.Update += OnFrameworkUpdateForHost;
        pluginInterface.UiBuilder.Draw += Draw;
        pluginInterface.UiBuilder.OpenConfigUi += OpenSettingsUi;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 TigerACT。可用参数 meter、history、logs、fflogs、cactbot、overlays、tts、plugins、clear。",
        });
        Volatile.Write(ref pluginInitialized, 1);
        if (configuration.Fflogs.Enabled) StartFflogsEstimates();
        startup = Task.Run(InitializeAsync);
        mcpListener = Task.Run(ServeMcpAsync);
    }

    private string? FindConflict()
    {
        try
        {
            return services.PluginInterface.InstalledPlugins.FirstOrDefault(plugin =>
                plugin.IsLoaded && plugin.InternalName.Equals("IINACT", StringComparison.OrdinalIgnoreCase))?.InternalName;
        }
        catch (Exception ex)
        {
            services.Log.Warning(ex, "Could not query active parsers.");
            return "未知解析器";
        }
    }

    private bool IsSessionActive() => Volatile.Read(ref pluginInitialized) == 1 &&
        Volatile.Read(ref pluginDisposing) == 0 && Volatile.Read(ref conflictingParser) is null;

    private async Task PrepareCactbotAsync(CancellationToken token)
    {
        if (!configuration.EnableCactbot || !IsSessionActive()) return;
        var operation = new ExtensionOperation();
        if (!BeginExtensionOperation("cactbot", operation)) return;
        try
        {
            await bundledCactbot.EnsureCurrentAsync(token, operation).ConfigureAwait(false);
            RecordUpdate("cactbot", operation.UpdateWarning);
            PrepareCactbotWindows();
            extensionOperations.TryRemove("cactbot", out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            operation.Status = new("失败", Error: ex.Message);
            ReportFailure(ex, "Cactbot");
        }
    }

    private async Task InitializeAsync()
    {
        var token = shutdown.Token;
        try
        {
            bundledPluginManager.LoadBundle();
            extensions = ExtensionPolicy.Resolve(configuration, packageInstaller, bundledPluginManager);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Failed to read the ACT extensions bundle.");
            bundleError = "扩展清单读取失败。";
        }

        try
        {
            lifecycle.Start();
            var updates = RefreshInstalledAsync(token);
            await Task.WhenAll(lifecycle.WaitForStartupAsync(token), PrepareCactbotAsync(token), updates).ConfigureAwait(false);
            if (IsSessionActive() && configuration.Fflogs.UploadAutoLogin)
                RunUpload(StartFflogsUploadStartupAsync);
            await StartUpdatedExtensionsAsync(await updates.ConfigureAwait(false), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { ReportFailure(ex, "启动"); }
        finally { Volatile.Write(ref ready, 1); }
    }

    private void SaveConfiguration()
    {
        try { services.PluginInterface.SavePluginConfig(configuration); }
        catch (Exception ex) { ReportFailure(ex, "保存配置"); }
    }

    private void ReportFailure(Exception ex, string title)
    {
        logger.Error(ex, $"{title} failed.");
        ShowMessage($"{title} · {ex.GetBaseException().Message}", true);
    }

    private Task? StartBackgroundOperation(Func<Task> operation, Action? onCompleted = null)
    {
        lock (backgroundOperationLock)
        {
            if (backgroundOperationShutdownStarted) return null;
            backgroundOperations.RemoveAll(static existing => existing.IsCompleted);
            var task = Task.Run(async () =>
            {
                try
                {
                    if (!shutdown.IsCancellationRequested)
                        await operation().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
                catch (Exception ex) { ReportFailure(ex, "操作失败"); }
                finally { onCompleted?.Invoke(); }
            });
            backgroundOperations.Add(task);
            return task;
        }
    }

    private async Task ShutdownBackgroundOperationsAsync()
    {
        Task[] tasks;
        lock (backgroundOperationLock)
        {
            backgroundOperationShutdownStarted = true;
            tasks = backgroundOperations.ToArray();
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Error(ex.GetBaseException(), "A tracked plugin operation failed during shutdown.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref pluginDisposing, 1) != 0) return;
        lock (backgroundOperationLock) backgroundOperationShutdownStarted = true;
        lifecycle.BeginShutdown();
        shutdown.Cancel();
        if (estimates.IsValueCreated) estimates.Value.BeginShutdown();
        try
        {
            services.Framework.RunOnFrameworkThread(DetachDalamudResources).GetAwaiter().GetResult();
        }
        catch (Exception ex) { logger.Error(ex, "Failed to detach event subscriptions."); }
        DisposeComponentsAsync().GetAwaiter().GetResult();
    }

    private void DetachDalamudResources()
    {
        services.CommandManager.RemoveHandler(CommandName);
        services.PluginInterface.UiBuilder.Draw -= Draw;
        windows.RemoveAllWindows();
        services.PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        ReleaseHostOverlays();
        ReleaseOverlayRenderer();
        jobIcons.Clear();
        progressionTracker.Dispose();
        actRuntime.RawLogLineReceived -= OnRawLogLineForHost;
        actRuntime.PhaseActionObserved -= OnPhaseAction;
        actRuntime.ReplayLogLineForHost -= OnReplayLogLineForHost;
        actRuntime.ZoneChanged -= OnZoneChangedForHost;
        actRuntime.NetworkReceived -= OnNetworkReceivedForHost;
        actRuntime.PluginCombatStateChanged -= OnEncounterChangedForHost;
        actRuntime.CaptureStatusChanged -= OnParserCaptureStatusChanged;
        services.Framework.Update -= OnFrameworkUpdateForHost;
        services.PluginInterface.UiBuilder.OpenConfigUi -= OpenSettingsUi;
    }

    private async Task DisposeComponentsAsync()
    {
        await startup.ConfigureAwait(false);
        await mcpListener.ConfigureAwait(false);
        await ShutdownBackgroundOperationsAsync().ConfigureAwait(false);
        importCancellation?.Dispose();
        changes.Dispose();
        logReplayController.Dispose();
        chatExportSender.Dispose();
        await StopExtensionsAsync(CancellationToken.None).ConfigureAwait(false);
        await lifecycle.DisposeAsync().ConfigureAwait(false);
        await parserEngine.DisposeAsync().ConfigureAwait(false);
        await encounterService.DisposeAsync().ConfigureAwait(false);
        try { await progressionStore.FlushAsync().ConfigureAwait(false); }
        catch (Exception ex) { logger.Error(ex, "Failed to flush progression history."); }
        if (estimates.IsValueCreated) await estimates.Value.DisposeAsync().ConfigureAwait(false);
        if (uploads.IsValueCreated) Uploads.Dispose();
        if (audioOutput.IsValueCreated) AudioOutput.Dispose();
        resourcePackManager.Dispose();
        shutdown.Dispose();
        SaveConfiguration();
    }
}
