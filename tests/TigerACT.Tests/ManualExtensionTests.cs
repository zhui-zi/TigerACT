using System.Reflection;
using System.Windows.Forms;
using Advanced_Combat_Tracker;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Processes;
using TigerACT.Infrastructure.Resources;
using TigerACT.Infrastructure.Storage;
using TigerACT.Plugin;
using TigerACT.Protocol;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class ManualExtensionTests
{
    internal static async Task RunAsync(string root, bool testHost, bool recovery = false)
    {
        var scope = Path.Combine(root, recovery ? "recovery" : testHost ? "manual-extensions" : "manual-policy");
        var paths = new PluginPaths(Path.Combine(scope, "profile"));
        paths.EnsureCreated();
        var logger = new PluginLogger(DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>());
        using var resources = new ResourcePackManager(
            TestPaths.Package, paths.ResourcePackCacheDirectory, logger);
        var installer = new ActPluginPackageInstaller(paths);
        var config = new PluginConfiguration();
        var bundles = new BundledActPluginManager(installer, config, resources);
        bundles.LoadBundle();

        var sourceDir = Path.Combine(scope, "source");
        Directory.CreateDirectory(sourceDir);
        var companionPath = Path.Combine(sourceDir, "ManualCompanion.dll");
        var pluginPath = Path.Combine(sourceDir, "SampleThirdPartyAct.dll");
        BuildCompanionAssembly(companionPath);
        BuildSampleActPluginAssembly(pluginPath, companionPath);

        // 1. Import loose .dll with sibling dependency and verify policy/config state.
        var imported = await ExtensionPolicy.ImportManualAsync(
            config, installer, pluginPath, CancellationToken.None);
        Check(imported.Manifest.UserInstalled, "Manual plugin must be stamped as UserInstalled.");
        Check(imported.Manifest.Id == "samplethirdpartyact", $"Unexpected plugin id: {imported.Manifest.Id}");
        Check(File.Exists(Path.Combine(imported.InstallDirectory, "ManualCompanion.dll")),
            "Sibling managed dependency was not copied during loose DLL import.");
        Check(config.ManualActPluginIds.Contains(imported.Manifest.Id),
            "ManualActPluginIds did not record imported plugin.");

        // 2. Config normalization keeps manual plugin state while pruning unknown IDs.
        config.SetActCapability(imported.Manifest.Id, ActCapability.GameCommand, true);
        config.DisabledActPluginIds.Add("unknown-stale");
        config.Normalize();
        Check(config.ManualActPluginIds.Contains(imported.Manifest.Id), "Normalize dropped manual plugin ID.");
        Check(config.GetActPreference(imported.Manifest.Id, ActCapability.GameCommand),
            "Normalize dropped manual plugin capability override.");
        Check(!config.DisabledActPluginIds.Contains("unknown-stale"), "Normalize kept unrelated disabled ID.");
        config.SetActCapability(imported.Manifest.Id, ActCapability.GameCommand, false);

        var plan = ExtensionPolicy.Resolve(config, installer, bundles);
        Check(plan.Manual.Count == 1 && plan.Manual[0].Manifest.Id == imported.Manifest.Id,
            "ExtensionPolicy.Resolve did not surface imported manual plugin.");
        Check(plan.Enabled(imported.Manifest.Id), "Imported manual plugin should be enabled.");
        Check(config.IsActCapabilityAllowed(imported.Manifest.Id, ActCapability.TextToSpeech),
            "Manual plugin should have default TTS capability.");
        Check(!config.IsActCapabilityAllowed(imported.Manifest.Id, ActCapability.GameCommand),
            "Manual plugin optional GameCommand capability should default to off.");

        // 3. Built-in specialized plugin IDs cannot be overwritten via manual import.
        var collidingPath = Path.Combine(sourceDir, "PostNamazu.dll");
        BuildCollidingBundledAssembly(collidingPath);
        try
        {
            await ExtensionPolicy.ImportManualAsync(config, installer, collidingPath, CancellationToken.None);
            throw new InvalidOperationException("Manual import unexpectedly accepted a bundled specialized plugin.");
        }
        catch (InvalidDataException) { }

        // 4. Disable and re-enable preserve installation and toggle Shared allowed list.
        await ExtensionPolicy.SetManualEnabledAsync(config, imported.Manifest.Id, false);
        var disabledPlan = ExtensionPolicy.Resolve(config, installer, bundles);
        Check(disabledPlan.Manual.Count == 1 && !disabledPlan.Enabled(imported.Manifest.Id),
            "Disabled manual plugin remained in AllowedPluginIds.");
        await ExtensionPolicy.SetManualEnabledAsync(config, imported.Manifest.Id, true);
        plan = ExtensionPolicy.Resolve(config, installer, bundles);
        Check(plan.Enabled(imported.Manifest.Id), "Re-enabled manual plugin did not return to AllowedPluginIds.");

        // 5. Real out-of-process Host execution: load DLL, resolve companion, receive OnLogLineRead, emit TTS.
        if (testHost)
        {
            var package = TestPaths.Package;
            using var parserCache = new ResourcePackManager(package, TestPaths.Cache, logger);
            var parser = new ParserResources(parserCache);
            await parser.EnsureAsync(CancellationToken.None);
            var speech = System.Threading.Channels.Channel.CreateUnbounded<HostTtsRequest>();
            var ipc = new HostIpcClient(
                logger,
                () => plan.Shared,
                () => new HostGameContext(HostGameRegion.Chinese, HostClientLanguage.Chinese),
                () => paths.CombatLogDirectory);
            await using var supervisor = new ActHostSupervisor(
                paths.HostDirectory,
                paths.ActPluginDirectory,
                paths.ConfigDirectory,
                ipc,
                logger,
                packagedHostDirectory: Path.Combine(package, "host"),
                sharedAssemblyDirectory: package,
                parserAssemblyDirectory: parser.DirectoryPath);
            supervisor.GenericTtsRequested += (_, request) => speech.Writer.TryWrite(request);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(recovery ? 100 : 45));
            await supervisor.StartAsync(timeout.Token);
            await supervisor.WaitForPluginStartupAsync(timeout.Token);

            HostPluginStage? initStage = null;
            var stageDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < stageDeadline)
            {
                initStage = supervisor.Snapshot.PluginStages.LastOrDefault(stage =>
                    stage.PluginId.Equals(imported.Manifest.Id, StringComparison.OrdinalIgnoreCase) &&
                    stage.Stage == "InitPlugin");
                if (initStage is not null && initStage.State != "pending")
                {
                    break;
                }

                await Task.Delay(50, timeout.Token);
            }
            Check(initStage?.State == "success",
                $"Manual plugin InitPlugin failed in Host: {initStage?.State} / {initStage?.Detail}");
            Check(supervisor.OpenPluginUi(imported.Manifest.Id),
                "Host rejected OpenPluginUi for running manual plugin.");

            await HostRecoveryTests.CheckSpeechAsync(supervisor, speech.Reader, timeout.Token);
            if (recovery)
            {
                var assets = new CompatibilityHostAssets(paths.HostDirectory, logger);
                await HostRecoveryTests.RunAsync(supervisor, speech.Reader,
                    Path.Combine(assets.TargetDirectory, CompatibilityHostAssets.ExecutableName), timeout.Token);
            }
        }

        // 6. Uninstall removes plugin from discovery and cleans config state.
        await ExtensionPolicy.UninstallManualAsync(config, installer, imported.Manifest.Id, CancellationToken.None);
        var afterUninstall = ExtensionPolicy.Resolve(config, installer, bundles);
        Check(afterUninstall.Manual.Count == 0 && !afterUninstall.Enabled(imported.Manifest.Id),
            "Uninstalled manual plugin remained in ExtensionPolicy.Resolve.");
        Check(!config.ManualActPluginIds.Contains(imported.Manifest.Id),
            "Uninstalled manual plugin remained in ManualActPluginIds.");

        Console.WriteLine(testHost
            ? "PASS  Manual third-party ACT DLL import, companion dependency, out-of-process Host log/TTS, and uninstall"
            : "PASS  Manual third-party ACT DLL import, policy, permissions, and uninstall");
    }

    private static void BuildCompanionAssembly(string outputPath)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("ManualCompanion", new Version(1, 0, 0, 0)),
            "ManualCompanion.dll",
            ModuleKind.Dll);
        var module = assembly.MainModule;
        var helperType = new TypeDefinition(
            "ManualCompanion",
            "Greeting",
            Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed,
            module.TypeSystem.Object);
        var getText = new MethodDefinition(
            "GetText",
            Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
            module.TypeSystem.String);
        var il = getText.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, "manual-companion-ok");
        il.Emit(OpCodes.Ret);
        helperType.Methods.Add(getText);
        module.Types.Add(helperType);
        assembly.Write(outputPath);
    }

    private static void BuildSampleActPluginAssembly(string outputPath, string companionPath)
    {
        using var companion = AssemblyDefinition.ReadAssembly(companionPath);
        var getTextDef = companion.MainModule.GetType("ManualCompanion.Greeting")
            .Methods.Single(m => m.Name == "GetText");

        using var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("SampleThirdPartyAct", new Version(1, 2, 3, 0)),
            "SampleThirdPartyAct.dll",
            ModuleKind.Dll);
        var module = assembly.MainModule;

        var pluginType = new TypeDefinition(
            "SampleThirdPartyAct",
            "SamplePlugin",
            Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Sealed,
            module.TypeSystem.Object);
        pluginType.Interfaces.Add(new InterfaceImplementation(module.ImportReference(typeof(IActPluginV1))));

        // Default constructor
        var ctor = new MethodDefinition(
            ".ctor",
            Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.HideBySig |
            Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName,
            module.TypeSystem.Void);
        var ctorIl = ctor.Body.GetILProcessor();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!));
        ctorIl.Emit(OpCodes.Ret);
        pluginType.Methods.Add(ctor);

        // OnLogLine(bool isImport, LogLineEventArgs logInfo)
        var onLogLine = new MethodDefinition(
            "OnLogLine",
            Mono.Cecil.MethodAttributes.Private | Mono.Cecil.MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        onLogLine.Parameters.Add(new ParameterDefinition("isImport", Mono.Cecil.ParameterAttributes.None, module.TypeSystem.Boolean));
        onLogLine.Parameters.Add(new ParameterDefinition("logInfo", Mono.Cecil.ParameterAttributes.None, module.ImportReference(typeof(LogLineEventArgs))));
        var logIl = onLogLine.Body.GetILProcessor();
        var ret = logIl.Create(OpCodes.Ret);
        logIl.Emit(OpCodes.Ldarg_1);
        logIl.Emit(OpCodes.Brtrue_S, ret);
        logIl.Emit(OpCodes.Ldarg_2);
        logIl.Emit(OpCodes.Ldfld, module.ImportReference(typeof(LogLineEventArgs).GetField(nameof(LogLineEventArgs.logLine))!));
        logIl.Emit(OpCodes.Ldstr, "TIGERACT_MANUAL_TRIGGER");
        logIl.Emit(OpCodes.Callvirt, module.ImportReference(typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!));
        logIl.Emit(OpCodes.Brfalse_S, ret);
        logIl.Emit(OpCodes.Ldsfld, module.ImportReference(typeof(ActGlobals).GetField(nameof(ActGlobals.oFormActMain))!));
        logIl.Emit(OpCodes.Call, module.ImportReference(getTextDef));
        logIl.Emit(OpCodes.Callvirt, module.ImportReference(typeof(FormActMain).GetMethod(nameof(FormActMain.TTS), [typeof(string)])!));
        logIl.Append(ret);
        pluginType.Methods.Add(onLogLine);

        // InitPlugin(TabPage pluginScreenSpace, Label pluginStatusText)
        var init = new MethodDefinition(
            nameof(IActPluginV1.InitPlugin),
            Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Virtual |
            Mono.Cecil.MethodAttributes.Final | Mono.Cecil.MethodAttributes.NewSlot |
            Mono.Cecil.MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        init.Parameters.Add(new ParameterDefinition("pluginScreenSpace", Mono.Cecil.ParameterAttributes.None, module.ImportReference(typeof(TabPage))));
        init.Parameters.Add(new ParameterDefinition("pluginStatusText", Mono.Cecil.ParameterAttributes.None, module.ImportReference(typeof(Label))));
        var initIl = init.Body.GetILProcessor();
        initIl.Emit(OpCodes.Ldarg_2);
        initIl.Emit(OpCodes.Ldstr, "Sample third-party plugin started");
        initIl.Emit(OpCodes.Callvirt, module.ImportReference(typeof(Control).GetProperty(nameof(Control.Text))!.SetMethod!));
        initIl.Emit(OpCodes.Ldsfld, module.ImportReference(typeof(ActGlobals).GetField(nameof(ActGlobals.oFormActMain))!));
        initIl.Emit(OpCodes.Ldarg_0);
        initIl.Emit(OpCodes.Ldftn, onLogLine);
        initIl.Emit(OpCodes.Newobj, module.ImportReference(typeof(LogLineEventDelegate).GetConstructor([typeof(object), typeof(nint)])!));
        initIl.Emit(OpCodes.Callvirt, module.ImportReference(typeof(FormActMain).GetEvent(nameof(FormActMain.OnLogLineRead))!.AddMethod!));
        initIl.Emit(OpCodes.Ret);
        pluginType.Methods.Add(init);

        // DeInitPlugin()
        var deInit = new MethodDefinition(
            nameof(IActPluginV1.DeInitPlugin),
            Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Virtual |
            Mono.Cecil.MethodAttributes.Final | Mono.Cecil.MethodAttributes.NewSlot |
            Mono.Cecil.MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        deInit.Body.GetILProcessor().Emit(OpCodes.Ret);
        pluginType.Methods.Add(deInit);

        module.Types.Add(pluginType);
        assembly.Write(outputPath);
    }

    private static void BuildCollidingBundledAssembly(string outputPath)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("PostNamazu", new Version(1, 0, 0, 0)),
            "PostNamazu.dll",
            ModuleKind.Dll);
        var module = assembly.MainModule;
        var type = new TypeDefinition(
            "PostNamazu",
            "PostNamazu",
            Mono.Cecil.TypeAttributes.Public,
            module.TypeSystem.Object);
        type.Interfaces.Add(new InterfaceImplementation(module.ImportReference(typeof(IActPluginV1))));
        module.Types.Add(type);
        assembly.Write(outputPath);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
