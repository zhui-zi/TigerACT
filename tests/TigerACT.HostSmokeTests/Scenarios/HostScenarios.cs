using System.Collections.Concurrent;

internal sealed partial class HostScenarios(string[] paths)
{
    private readonly string hostExecutable = Path.GetFullPath(paths[0]);
    private readonly ConcurrentDictionary<int, ProcessLog> processLogs = new();
    private readonly string? pluginRoot = paths.Length == 3 ? Path.GetFullPath(paths[1]) : null;
    private readonly string? configRoot = paths.Length == 3 ? Path.GetFullPath(paths[2]) : null;
    private readonly string? triggernometryAssembly = paths.Length switch
    {
        2 => Path.GetFullPath(paths[1]),
        3 => Path.Combine(Path.GetFullPath(paths[1]), "triggernometry", "Triggernometry.dll"),
        _ => null,
    };
    private int postNamazuSmokePort;
    private string? patchedTriggernometryAssemblyPath;

    internal async Task RunAsync(string? probe)
    {
        if (!File.Exists(hostExecutable))
            throw new FileNotFoundException("ACT Host executable was not found.", hostExecutable);

        ValidateFfxivEntityDeltaRepository();
        ValidateFfxivRegionContext();
        TriggernometryActorControlTests.Run();
        TriggernometryEntityFreshnessTests.Run();
        DrawingDiagnosticTests.Run();

        if (probe is not null)
        {
            await (probe switch
            {
                "--probe-u7b-clear-effects" => ValidateU7bClearEffectsAsync(),
                "--probe-triggernometry-shutdown-save" => ValidateTriggernometryShutdownSaveAsync(),
                "--probe-drawing-soak" => ValidateDrawingSoakAsync(),
                "--probe-drawing-diagnostics" => ValidateDrawingDiagnosticProbeAsync(),
                "--probe-triggernometry-entity-timing" => ValidateTriggernometryEntityTimingProbeAsync(),
                "--probe-triggernometry-mapeffect" => ValidateTriggernometryMapEffectProbeAsync(),
                "--probe-triggernometry-u7b" => ValidateTriggernometryU7bProbeAsync(),
                "--probe-triggernometry-u7b-ordering" => ValidateTriggernometryU7bProbeAsync(validateOrdering: true),
                "--probe-triggernometry-u7b-tether" => ValidateTriggernometryU7bTetherProbeAsync(),
                "--probe-triggernometry-timing" => ValidateTriggernometryTimingProbeAsync(),
                _ => throw new ArgumentException($"Unknown probe '{probe}'."),
            });
            return;
        }

        var reliabilityFailures = await TriggerReliabilityTests.RunAsync();
        Assert(
            reliabilityFailures.Count == 0,
            "Trigger reliability regressions failed: " + string.Join("; ", reliabilityFailures));
        await ValidateHandshakeCommandBoundaryAndShutdownAsync();
        ValidateForegroundNotificationRouting();
        ValidateTriggernometryConfigurationRecovery();
        await ValidateSequenceRegressionTerminatesHostAsync();
        await ValidateExpiredMessageIsDroppedAsync();
        await ValidateHostCrashBreaksOnlyPipeAsync();
        await ValidateDedicatedHostCrashDoesNotAffectSharedHostAsync();
        await ValidateAbruptClientDisconnectAsync();
        await ValidateBlockedReaderRemainsOutOfProcessAsync();
        await ValidateGenericPluginLoadsOnlyAfterConsentAsync();
        ValidateLargePostNamazuCopyReturnsQuickly();
        ValidatePostNamazuNativeProcessPermissionGate();
        SimulantSmokeTests.RunGuards();
        ValidatePostNamazuMarkPayloadNormalization();
        ValidatePictoActActorRemovalExtraction();
        ValidatePostNamazuQueueBreakAllCompatibility();
        await ValidatePostNamazuQueueExecutionLifecycleAsync();
        ValidatePostNamazu1366And1367SurfaceCompatibility();
        ValidateOverlayPluginCompatibilityTypeName();
        ValidateTriggernometryCompatibilityNoticeFilter();
        ValidateTriggernometryWebAddressLaunchUsesShell();
        ValidateTriggernometryPlaceholderProcessTestIsSkipped();
        ValidateTriggernometryU6bCompatibilityPatch();
        ValidateTriggernometryAndPostNamazuPermissionGates();
        ValidateSilverDasherReplaySkipsProcessChanged();
        if (triggernometryAssembly is not null)
        {
            ValidateTriggernometryAssemblyRewrite(triggernometryAssembly);
        }
        var silverDasherRoot = Environment.GetEnvironmentVariable("TIGERACT_SILVERDASHER_ROOT");
        if (!string.IsNullOrWhiteSpace(silverDasherRoot))
        {
            if (!Directory.Exists(silverDasherRoot))
                throw new DirectoryNotFoundException("TIGERACT_SILVERDASHER_ROOT does not exist.");
            await ValidateSilverDasherLoadsOutOfProcessAsync(silverDasherRoot);
            Console.WriteLine("SilverDasher loaded and received events in the isolated Host.");
            ValidateSilverDasherAssemblyRewrite(silverDasherRoot);
        }
        if (pluginRoot is not null && configRoot is not null)
        {
            await ValidateLegacyPluginsLoadOutOfProcessAsync();
            await ValidateTriggernometryU7bProbeAsync();
            await ValidateTriggernometryU7bProbeAsync(validateOrdering: true);
        }
        await ValidatePostNamazuQueueShutdownLifecycleAsync();
        var completion =
            "Host handshake, sequence/deadline validation, bounded IPC, command denial, " +
            "crash isolation, disconnect, and 100k-line PostNamazu copy tests passed.";
        if (triggernometryAssembly is not null)
        {
            completion += " The real Triggernometry assembly rewrite test passed.";
        }
        if (!string.IsNullOrWhiteSpace(silverDasherRoot))
        {
            completion += " The original SilverDasher loader/core rewrite test passed without changing its DLLs.";
        }
        if (pluginRoot is not null)
        {
            completion +=
                " Real Triggernometry log/network/zone/combat/TTS/_me entity and ACT-legacy " +
                "log paths, plus PostNamazu mark/waymark/preset/sendkey/original queue/PictoACT " +
                "closed-loop tests passed.";
        }
        Console.WriteLine(completion);
    }
}
