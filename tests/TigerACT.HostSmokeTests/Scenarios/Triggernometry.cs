using System.Collections;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using TigerACT.Host;
using TigerACT.Protocol;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal sealed partial class HostScenarios
{
    void ValidateTriggernometryCompatibilityNoticeFilter()
    {
        Assert(
            HostPluginBridge.CheckTriggernometryPostNamazuAdministratorRequirement(),
            "Triggernometry's PostNamazu compatibility-only administrator notice was not suppressed.");
        Assert(
            HostPluginBridge.IsExpectedTriggernometryCompatibilityNotice(
                "[鲶鱼精邮差扩展] 警告：ACT 未以管理员权限运行。如果遇到游戏崩溃，请尝试右键 ACT 程序 - 属性 - 兼容性，开启管理员身份运行。"),
            "Triggernometry's known compatibility-only administrator notice was not recognized.");
        Assert(
            !HostPluginBridge.IsExpectedTriggernometryCompatibilityNotice(
                "脚本启动失败：此操作需要管理员权限。"),
            "A real administrator-related failure was incorrectly suppressed.");
    }

    void ValidateTriggernometryWebAddressLaunchUsesShell()
    {
        var prepare = typeof(HostPluginBridge).GetMethod(
                          "PrepareTriggernometryStartInfo",
                          BindingFlags.Static | BindingFlags.NonPublic)
                      ?? throw new MissingMethodException(
                          typeof(HostPluginBridge).FullName,
                          "PrepareTriggernometryStartInfo");
        var webStartInfo = new ProcessStartInfo(
            "https://space.bilibili.com/83429972/channel/collectiondetail?sid=2967544")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var normalizedWeb = (ProcessStartInfo?)prepare.Invoke(null, [webStartInfo])
                            ?? throw new InvalidOperationException(
                                "Triggernometry web launch normalization returned null.");
        Assert(
            normalizedWeb.UseShellExecute &&
            !normalizedWeb.RedirectStandardInput &&
            !normalizedWeb.RedirectStandardOutput &&
            !normalizedWeb.RedirectStandardError &&
            !normalizedWeb.CreateNoWindow,
            "Triggernometry web actions are not routed through the Windows browser shell.");

        var executableStartInfo = new ProcessStartInfo("notepad.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var normalizedExecutable = (ProcessStartInfo?)prepare.Invoke(null, [executableStartInfo]);
        Assert(
            ReferenceEquals(executableStartInfo, normalizedExecutable) &&
            !executableStartInfo.UseShellExecute &&
            executableStartInfo.CreateNoWindow,
            "Triggernometry executable actions were unexpectedly changed by URL normalization.");
    }

    void ValidateTriggernometryPlaceholderProcessTestIsSkipped()
    {
        var shouldSkip = typeof(HostPluginBridge).GetMethod(
                             "ShouldSkipTriggernometryPlaceholderProcess",
                             BindingFlags.Static | BindingFlags.NonPublic)
                         ?? throw new MissingMethodException(
                             typeof(HostPluginBridge).FullName,
                             "ShouldSkipTriggernometryPlaceholderProcess");
        Assert(
            (bool)shouldSkip.Invoke(null, [new ProcessStartInfo("test")])!,
            "Triggernometry's conventional placeholder process target was not skipped.");
        Assert(
            !(bool)shouldSkip.Invoke(
                null,
                [new ProcessStartInfo("test") { Arguments = "real-argument" }])!,
            "A process target with real arguments was mistaken for a placeholder test.");
        Assert(
            !(bool)shouldSkip.Invoke(
                null,
                [new ProcessStartInfo(
                    "https://space.bilibili.com/83429972/channel/collectiondetail?sid=2967544")])!,
            "A real web target was mistaken for a placeholder test.");
    }

    void ValidateTriggernometryAndPostNamazuPermissionGates()
    {
        var bridgeType = typeof(HostPluginBridge);
        var configurePermissions = bridgeType.GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       bridgeType.FullName,
                                       "ConfigurePermissions");
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = [],
                        ["postnamazu"] = [],
                    },
                    ["triggernometry", "postnamazu"]),
            ]);

        Assert(
            !HostPluginBridge.IsTriggernometryNetworkAllowed() &&
            !HostPluginBridge.IsTriggernometryHighRiskScriptAllowed(),
            "Triggernometry network or high-risk script execution bypassed a denied capability.");
        AssertThrows<UnauthorizedAccessException>(
            () => HostPluginBridge.StartTriggernometryProcess(new ProcessStartInfo("test")),
            "Triggernometry launched a process without LaunchExternalProcess permission.");
        AssertThrows<UnauthorizedAccessException>(
            () => HostPluginBridge.SendPostNamazuQueue(
                new RecordingPostNamazuModule(),
                "[{\"C\":\"command\",\"P\":\"denied\",\"D\":0}]"),
            "PostNamazu started a compatibility queue without GameCommand permission.");
        AssertThrows<UnauthorizedAccessException>(
            () => HostPluginBridge.SendPostNamazuSetHeading((IntPtr)0x12345678, 1.25f),
            "PostNamazu requested a player heading without NativeGameMemory permission.");
        AssertThrows<UnauthorizedAccessException>(
            () => HostPluginBridge.SendPostNamazuHint("3\nSpread"),
            "Triggernometry requested a native Hint without NativeGameMemory permission.");
        AssertThrows<UnauthorizedAccessException>(
            () => HostPluginBridge.SendPostNamazuWarning("3\nStack"),
            "Triggernometry requested a native Warn without NativeGameMemory permission.");
        AssertThrows<UnauthorizedAccessException>(
            () => HostPluginBridge.SendPostNamazuLockOn("0x12345678, loc05sp_05af, 4.5"),
            "Triggernometry requested a native LockOn without NativeGameMemory permission.");

        var configureSender = bridgeType.GetMethod(
                                  "Configure",
                                  BindingFlags.Static | BindingFlags.NonPublic)
                              ?? throw new MissingMethodException(bridgeType.FullName, "Configure");
        string? capturedType = null;
        HostMessagePriority? capturedPriority = null;
        object? capturedPayload = null;
        var capturedHeadingCount = 0;
        Func<string, HostMessagePriority, object, string?, DateTimeOffset?, bool> capture =
            (type, priority, payload, _, _) =>
            {
                capturedType = type;
                capturedPriority = priority;
                capturedPayload = payload;
                Interlocked.Increment(ref capturedHeadingCount);
                return true;
            };
        configureSender.Invoke(null, [capture]);
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["NativeGameMemory"],
                    },
                    ["postnamazu"]),
            ]);
        HostPluginBridge.SendPostNamazuSetHeading((IntPtr)0x12345678, 1.25f);
        Assert(
            SpinWait.SpinUntil(
                () => capturedPayload is HostPostNamazuHeading,
                TimeSpan.FromSeconds(1)),
            "PostNamazu heading dispatcher did not flush its latest state.");
        var capturedHeading = capturedPayload as HostPostNamazuHeading;
        Assert(
            capturedType == HostMessageTypes.PostNamazuSetHeading &&
            capturedPriority == HostMessagePriority.State &&
            capturedHeading is
            {
                Address: 0x12345678,
                Heading: 1.25f,
            },
            "PostNamazu heading did not use the coalesced, typed state bridge.");

        Thread.Sleep(40);
        capturedPayload = null;
        Interlocked.Exchange(ref capturedHeadingCount, 0);
        for (var headingIndex = 0; headingIndex < 100; headingIndex++)
        {
            HostPluginBridge.SendPostNamazuSetHeading(
                (IntPtr)0x12345678,
                headingIndex);
        }

        Assert(
            SpinWait.SpinUntil(
                () => capturedPayload is HostPostNamazuHeading { Heading: 99f },
                TimeSpan.FromSeconds(1)) &&
            Volatile.Read(ref capturedHeadingCount) < 10,
            "PostNamazu's 10 ms U6b heading loop was not coalesced to the latest frame state.");

        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["GameCommand", "NativeGameMemory"],
                    },
                    ["postnamazu"]),
            ]);
        ValidateNativeSemanticRequest(
            "postnamazu.hint",
            "3\nSpread",
            HostPluginBridge.SendPostNamazuHint);
        ValidateNativeSemanticRequest(
            "postnamazu.warn",
            "3\nStack",
            HostPluginBridge.SendPostNamazuWarning);
        ValidateNativeSemanticRequest(
            "postnamazu.lockon",
            "0x12345678, loc05sp_05af, 4.5",
            HostPluginBridge.SendPostNamazuLockOn);

        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = ["NetworkRequest", "HighRiskScript"],
                        ["postnamazu"] = ["GameCommand"],
                    },
                    ["triggernometry", "postnamazu"]),
            ]);
        Assert(
            HostPluginBridge.IsTriggernometryNetworkAllowed() &&
            HostPluginBridge.IsTriggernometryHighRiskScriptAllowed(),
            "Triggernometry explicit network or high-risk script permission was not honored.");

        void ValidateNativeSemanticRequest(
            string expectedAction,
            string expectedPayload,
            Action<string> send)
        {
            capturedType = null;
            capturedPriority = null;
            capturedPayload = null;
            send(expectedPayload);
            Assert(
                capturedType == HostMessageTypes.CommandRequest &&
                capturedPriority == HostMessagePriority.Critical &&
                capturedPayload is HostCommandRequest request &&
                request.PluginId == "postnamazu" &&
                request.Command == expectedAction &&
                request.Arguments.GetValueOrDefault("payload") == expectedPayload,
                $"Triggernometry native callback '{expectedAction}' did not use the guarded semantic broker.");
        }
    }

    void ValidateTriggernometryU6bCompatibilityPatch()
    {
        const string p1Condition =
            "<Condition Enabled=\"true\" Grouping=\"Or\">" +
            "<ConditionSingle Enabled=\"true\" ExpressionL=\"${_entity[${tid}].HP}\" " +
            "ExpressionTypeL=\"String\" ExpressionR=\"0\" ExpressionTypeR=\"String\" " +
            "ConditionType=\"NumericGreater\" /></Condition>";
        var source =
            "<TriggernometryExport>" +
            "<RepositoryItem Id=\"0b7c968a-c565-49ca-a02e-6ac25e096be1\" />" +
            "<Trigger Id=\"0b7c968a-c565-49ca-a02e-6ac25e096be1\">" +
            "<Actions><Action ActionType=\"Loop\"><LoopActions />" + p1Condition +
            "</Action></Actions></Trigger>" +
            "<Trigger Id=\"df719e7c-6138-4c4e-9d15-bacbf41d88c9\" " +
            "RegularExpression=\"^101:.{8}:0002....:$\"></Trigger>" +
            "<Trigger Id=\"unrelated\" RegularExpression=\"101:.{8}:0002\">" +
            p1Condition + "</Trigger></TriggernometryExport>";

        var patched = HostPluginBridge.PatchTriggernometryExportXml(source);
        Assert(
            !patched.Contains(
                "Id=\"0b7c968a-c565-49ca-a02e-6ac25e096be1\"><Actions>" +
                "<Action ActionType=\"Loop\"><LoopActions />" + p1Condition,
                StringComparison.Ordinal) &&
            patched.Contains(
                "Id=\"df719e7c-6138-4c4e-9d15-bacbf41d88c9\" " +
                "RegularExpression=\"^101:[^:]*:0002....:$\"",
                StringComparison.Ordinal) &&
            patched.Contains(
                "Id=\"unrelated\" RegularExpression=\"101:.{8}:0002\">" + p1Condition,
                StringComparison.Ordinal),
            "The U6b compatibility patch changed the wrong trigger or missed a targeted assumption.");
        Assert(
            string.Equals(
                patched,
                HostPluginBridge.PatchTriggernometryExportXml(patched),
                StringComparison.Ordinal),
            "The U6b compatibility patch is not idempotent.");
    }

    void ValidateTriggernometryAssemblyRewrite(string assemblyPath)
    {
        if (!File.Exists(assemblyPath))
        {
            throw new FileNotFoundException(
                "The Triggernometry assembly for patch validation was not found.",
                assemblyPath);
        }

        var loadContext = new AssemblyLoadContext(
            $"Triggernometry patch smoke {Guid.NewGuid():N}",
            isCollectible: true);
        try
        {
            _ = LegacyAssemblyRewriter.LoadTriggernometry(assemblyPath, loadContext);
            patchedTriggernometryAssemblyPath = loadContext.Assemblies
                .Single(assembly => assembly.GetName().Name == "TriggernometryPlugin").Location;
            ValidateTriggernometryLaunchProcessPatch();
            var implementation = loadContext.Assemblies.Single(assembly => assembly.GetName().Name == "TriggernometryPlugin");
            DrawingDiagnosticTests.ValidateRewrittenAssembly(implementation);
            ValidateTriggernometryStartupReads(patchedTriggernometryAssemblyPath);
            ValidateTriggernometryEventTimePatch(patchedTriggernometryAssemblyPath);
            ValidateTriggernometryFallbackDnsPatch(patchedTriggernometryAssemblyPath);
            ValidateTriggernometryDrawingObserverIsOptional(assemblyPath);
            // Run one rewritten constructor for real: TN references the .NET Framework System.Net.Http,
            // the factory returns the runtime's; the static field must accept it.
            var httpHelper = implementation.GetType("Triggernometry.Utilities.HttpHelper", throwOnError: true)!;
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(httpHelper.TypeHandle);
            var helperClient = httpHelper.GetField("client", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
            Assert(helperClient is System.Net.Http.HttpClient { Timeout.TotalSeconds: 10 },
                "Triggernometry's rewritten HttpHelper client did not initialize through the DNS fallback factory.");
            var transcriber = implementation.GetType("Triggernometry.FFXIV.LogTranscribe.LogTranscriber");
            if (transcriber is not null)
            {
                var generation = transcriber.GetField("_generation", BindingFlags.NonPublic | BindingFlags.Static)!;
                var seen = (IDictionary)transcriber.GetField("CombatantSeenUntil", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                var realPluginType = implementation.GetType("Triggernometry.Core.RealPlugin", throwOnError: true)!;
                // Exercise subscription ownership and the internal cache reset without starting
                // a second plugin, audio engine, or endpoint in this test process.
                var owner = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(realPluginType);
                var callbackMethod = realPluginType.GetMethod("ZoneChangeDelegate")!;
                var callback = (Action<uint, string>)callbackMethod.CreateDelegate(typeof(Action<uint, string>), owner);
                var publish = typeof(HostPluginBridge).GetMethod("PublishTriggernometryZoneChange", BindingFlags.NonPublic | BindingFlags.Static)!;
                var before = (int)generation.GetValue(null)!;
                seen["40000001"] = DateTime.UtcNow.AddMinutes(1);
                HostPluginBridge.SubscribeTriggernometryZoneChanges(callback);
                try
                {
                    publish.Invoke(null, [1U, "ACTCOMPAT_CACHE_RESET"]);
                    Assert((int)generation.GetValue(null)! == unchecked(before + 1) && seen.Count == 0,
                        "Triggernometry 2.2 retained log-derived entities across a Host zone change.");
                }
                finally
                {
                    // Event removal creates a fresh delegate; it must still remove the owner.
                    HostPluginBridge.UnsubscribeTriggernometryZoneChanges(
                        callbackMethod.CreateDelegate(typeof(Action<uint, string>), owner));
                }
                publish.Invoke(null, [2U, "ACTCOMPAT_AFTER_UNSUBSCRIBE"]);
                Assert((int)generation.GetValue(null)! == unchecked(before + 1),
                    "Triggernometry 2.2 continued receiving zone changes after unsubscribe.");
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }

    void ValidateTriggernometryStartupReads(string assemblyPath)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);
        var plugin = module.GetType("Triggernometry.Core.RealPlugin");
        bool Routes(string method, string target) => plugin.Methods
            .Where(m => m.Name == method && m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference call &&
                      call.Name == target && call.DeclaringType.FullName == typeof(HostPluginBridge).FullName);
        Assert(Routes("LoadLanguage", nameof(HostPluginBridge.OpenTriggernometryInput)) &&
               Routes("ReadConfigFile", nameof(HostPluginBridge.OpenTriggernometryInput)) &&
               Routes("HasConfigurationEndTag", nameof(HostPluginBridge.ReadTriggernometryInput)) &&
               Routes("GenericExceptionHandler", nameof(HostPluginBridge.ShowTriggernometryReadError)) &&
               !Routes("WriteConfigTempFile", nameof(HostPluginBridge.OpenTriggernometryInput)),
            "Triggernometry startup read compatibility does not match the installed build.");
    }

    void ValidateTriggernometryEventTimePatch(string assemblyPath)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);
        bool CallsNow(MethodDefinition method) => method.Body.Instructions.Any(instruction =>
            instruction.Operand is MethodReference { Name: "get_Now", DeclaringType.FullName: "System.DateTime" });
        bool CallsBridge(MethodDefinition method, string name) => method.Body.Instructions.Any(instruction =>
            instruction.Operand is MethodReference reference &&
            reference.Name == name &&
            reference.DeclaringType.Name == nameof(HostPluginBridge));
        var plugin = module.GetType("Triggernometry.Core.RealPlugin");
        var trigger = module.Types.SelectMany(EnumerateCecilTypes).Single(type =>
            type.Name == "Trigger" && type.Methods.Any(method => method.Name == "UpdateFireTiming"));
        var queuer = plugin.Methods.Single(method => method.Name == "LogLineQueuer" && method.Parameters.Count == 3);
        var testTrigger = plugin.Methods.Single(method => method.Name == "TestTrigger" && method.Parameters.Count == 3);
        var fireTiming = trigger.Methods
            .Where(method => method.Name is "UpdateFireTiming" or "ComputeScheduleBaseTime")
            .ToArray();
        Assert(
            !CallsNow(queuer) && CallsBridge(queuer, nameof(HostPluginBridge.ResolveTriggernometryLogTime)) &&
            !CallsNow(testTrigger) && CallsBridge(testTrigger, nameof(HostPluginBridge.BeginTriggernometryFire)) &&
            fireTiming.Length == 2 &&
            fireTiming.All(method => !CallsNow(method) && CallsBridge(method, nameof(HostPluginBridge.TriggernometryFireNow))),
            "The bundled Triggernometry still measures refire windows and action delays with Host receipt time.");
    }

    // The drawing observers are diagnostics only. Before 0.4.5.20, TN 2.4.3's extra InternalExecute
    // parameter made them throw and Triggernometry failed to load (players updated TN through the
    // extension updater before DACT). A future layout is simulated by moving InternalExecute in TN's
    // own, not yet rewritten implementation (the rewritten one no longer calls InvokeNamedCallback,
    // so it would be skipped for that alone): the observer must neither throw nor change any method,
    // and must name exactly what it could not find.
    void ValidateTriggernometryDrawingObserverIsOptional(string triggernometryPath)
    {
        using var outer = ModuleDefinition.ReadModule(triggernometryPath);
        var packed = outer.Resources.OfType<EmbeddedResource>().Single(resource => resource.Name == "costura.triggernometryplugin.dll.compressed");
        var implementation = new MemoryStream();
        using (var deflate = new DeflateStream(packed.GetResourceStream(), CompressionMode.Decompress)) deflate.CopyTo(implementation);
        implementation.Position = 0;
        using var module = ModuleDefinition.ReadModule(implementation);
        var moved = module.GetType("Triggernometry.Core.ActionBase").Methods.Where(method => method.Name == "InternalExecute").ToArray();
        Assert(moved.Length == 1, "The bundled Triggernometry no longer has exactly one ActionBase.InternalExecute to move.");
        moved[0].Name = "InternalExecuteMoved";
        Dictionary<string, int> Sizes() => module.Types.SelectMany(EnumerateCecilTypes).SelectMany(type => type.Methods)
            .Where(method => method.HasBody).ToDictionary(method => method.FullName, method => method.Body.Instructions.Count);
        var before = Sizes();
        var observe = typeof(LegacyAssemblyRewriter).GetMethod("ObserveTriggernometryDrawingPipeline", BindingFlags.NonPublic | BindingFlags.Static)!;
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(output);
        try { observe.Invoke(null, [module]); }
        finally { Console.SetOut(console); }
        var after = Sizes();
        Assert(before.Count == after.Count && before.All(pair => after[pair.Key] == pair.Value) &&
               output.ToString().Contains("DACT_DRAW_DIAG_UNAVAILABLE: this Triggernometry build changed ActionBase.InternalExecute;", StringComparison.Ordinal),
            "A Triggernometry layout the drawing observers do not know changed TN or stopped it from loading: " + output.ToString().Trim());
        Console.WriteLine("Triggernometry drawing observers stay optional for an unknown layout.");
    }

    // TN's own downloads (update manifest, translations, PostNamazu, trigger repositories) must use
    // the Host's client that retries failed DNS lookups through Cloudflare / Google.
    void ValidateTriggernometryFallbackDnsPatch(string assemblyPath)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);
        var instructions = module.Types.SelectMany(EnumerateCecilTypes)
            .SelectMany(type => type.Methods)
            .Where(method => method.HasBody)
            .SelectMany(method => method.Body.Instructions)
            .ToArray();
        var plainClients = instructions.Count(instruction =>
            instruction.OpCode == Mono.Cecil.Cil.OpCodes.Newobj &&
            instruction.Operand is MethodReference { Name: ".ctor", HasParameters: false, DeclaringType.FullName: "System.Net.Http.HttpClient" });
        var fallbackClients = instructions.Count(instruction =>
            instruction.Operand is MethodReference
            {
                Name: nameof(HostPluginBridge.CreateTriggernometryHttpClient),
                DeclaringType.Name: nameof(HostPluginBridge),
            });
        Assert(plainClients == 0 && fallbackClients >= 3,
            $"Triggernometry still creates {plainClients} HttpClient(s) with the system resolver only ({fallbackClients} use the fallback).");
        Console.WriteLine($"Triggernometry HTTP clients use the DNS fallback: {fallbackClients}.");
    }

    void ValidateTriggernometryLaunchProcessPatch()
    {
        // Resource-only conversion tests share this cache but intentionally omit Host patches.
        // Inspect the exact implementation loaded in this run, never whichever file is newest.
        using var definition = AssemblyDefinition.ReadAssembly(patchedTriggernometryAssemblyPath
            ?? throw new InvalidOperationException("No Triggernometry implementation was loaded by this test."));
        var repositoryType = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName == "Triggernometry.Core.Repository");
        var realPluginType = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName == "Triggernometry.Core.RealPlugin");
        var loadDefaultRepository = realPluginType.Methods.Single(method =>
            method.Name == "LoadDefaultRepoCN" && method.Parameters.Count == 1);
        var tryLoadLocalBackup = repositoryType.Methods.Single(method =>
            method.Name == "TryLoadLocalBackup" && method.Parameters.Count == 0);
        var saveLocalBackup = repositoryType.Methods.Single(method =>
            method.Name == "SaveLocalBackup" && method.Parameters.Count == 1);
        var repositoryUpdateMoveNext = repositoryType.NestedTypes
            .Single(type => type.Name.StartsWith("<CheckAndUpdateAsync>d__", StringComparison.Ordinal))
            .Methods
            .Single(method => method.Name == "MoveNext");
        static int CountCalls(MethodDefinition method, string declaringType, string methodName)
            => method.Body.Instructions.Count(instruction =>
                instruction.Operand is MethodReference called &&
                called.DeclaringType.FullName == declaringType &&
                called.Name == methodName);

        Assert(
            CountCalls(
                loadDefaultRepository,
                typeof(HostPluginBridge).FullName!,
                nameof(HostPluginBridge.IsTriggernometryNetworkAllowed)) == 1 &&
            CountCalls(tryLoadLocalBackup, typeof(File).FullName!, nameof(File.Exists)) == 1 &&
            CountCalls(tryLoadLocalBackup, typeof(File).FullName!, nameof(File.ReadAllBytes)) == 1 &&
            CountCalls(
                tryLoadLocalBackup,
                "Triggernometry.Core.TriggernometryExport",
                "Unserialize") == 1 &&
            CountCalls(
                tryLoadLocalBackup,
                "Triggernometry.Core.Repository",
                "AddContentFromExport") == 1 &&
            CountCalls(saveLocalBackup, typeof(Directory).FullName!, nameof(Directory.CreateDirectory)) == 1 &&
            CountCalls(saveLocalBackup, typeof(File).FullName!, nameof(File.WriteAllBytes)) == 1 &&
            CountCalls(
                repositoryUpdateMoveNext,
                "Triggernometry.Core.Repository",
                "get_KeepLocalBackup") >= 2 &&
            CountCalls(
                repositoryUpdateMoveNext,
                "Triggernometry.Core.Repository",
                "TryLoadLocalBackup") >= 2,
            "Triggernometry's repository path bypassed the network gate or no longer preserves its local XML backup on startup/update failure.");

        var exportUnserialize = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName == "Triggernometry.Core.TriggernometryExport")
            .Methods
            .Single(method =>
                method.Name == "Unserialize" &&
                method.Parameters.Count == 1 &&
                method.Parameters[0].ParameterType.MetadataType == MetadataType.String);
        var entitySetHeading = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName ==
                "Triggernometry.PluginBridges.BridgeNamazu.Modules.EntityModule")
            .Methods
            .Single(method =>
                method.Name == "SetHeading" &&
                method.Parameters.Count == 2 &&
                method.Parameters[0].ParameterType.FullName == typeof(IntPtr).FullName &&
                method.Parameters[1].ParameterType.MetadataType == MetadataType.Single);
        var gimmickHintModule = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName ==
                "Triggernometry.PluginBridges.BridgeNamazu.Modules.ShowTextGimmickHintModule");
        var hintCallback = gimmickHintModule.Methods.Single(method =>
            method.Name == "CbHint" && method.Parameters.Count == 1);
        var warningCallback = gimmickHintModule.Methods.Single(method =>
            method.Name == "CbWarn" && method.Parameters.Count == 1);
        var lockOnCallback = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName ==
                "Triggernometry.PluginBridges.BridgeNamazu.Modules.VfxModule")
            .Methods
            .Single(method => method.Name == "CbLockOn" && method.Parameters.Count == 1);
        Assert(
            CountCalls(
                exportUnserialize,
                typeof(HostPluginBridge).FullName!,
                nameof(HostPluginBridge.PatchTriggernometryExportXml)) == 1 &&
            CountCalls(
                entitySetHeading,
                typeof(HostPluginBridge).FullName!,
                nameof(HostPluginBridge.SendPostNamazuSetHeading)) == 1 &&
            entitySetHeading.Body.Instructions.Count == 4 &&
            CountCalls(
                hintCallback,
                typeof(HostPluginBridge).FullName!,
                nameof(HostPluginBridge.SendPostNamazuHint)) == 1 &&
            CountCalls(
                warningCallback,
                typeof(HostPluginBridge).FullName!,
                nameof(HostPluginBridge.SendPostNamazuWarning)) == 1 &&
            CountCalls(
                lockOnCallback,
                typeof(HostPluginBridge).FullName!,
                nameof(HostPluginBridge.SendPostNamazuLockOn)) == 1 &&
            hintCallback.Body.Instructions.Count == 3 &&
            warningCallback.Body.Instructions.Count == 3 &&
            lockOnCallback.Body.Instructions.Count == 3,
            "Triggernometry did not route U6b import, heading, Hint, Warn, and LockOn through the guarded compatibility bridge.");

        var launchMethod = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type =>
                type.FullName == "Triggernometry.Core.Actions.ActionLaunchProcess")
            .Methods
            .Single(method =>
                method.Name == "ExecuteImplementation" &&
                method.Parameters.Count == 1);
        var bridgeCalls = launchMethod.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
            called.Name == nameof(HostPluginBridge.StartTriggernometryProcess) &&
            called.Parameters.Count == 1 &&
            called.Parameters[0].ParameterType.FullName == typeof(ProcessStartInfo).FullName);
        var legacyInstanceStarts = launchMethod.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == typeof(Process).FullName &&
            called.Name == nameof(Process.Start) &&
            called.HasThis &&
            called.Parameters.Count == 0);
        // TN 2.4 starts the process inside `using`, so the guard leaves that try block.
        var hasNullGuard = launchMethod.Body.Instructions.Any(instruction =>
            instruction.OpCode.Code is Code.Brfalse or Code.Brfalse_S &&
            instruction.Operand is Instruction target &&
            target.OpCode.Code is Code.Ret or Code.Leave or Code.Leave_S);
        Assert(
            bridgeCalls == 1 && legacyInstanceStarts == 0 && hasNullGuard,
            "Triggernometry LaunchProcess did not route its instance Start path through " +
            $"the guarded Host bridge: bridge={bridgeCalls}, legacy={legacyInstanceStarts}, " +
            $"nullGuard={hasNullGuard}.");

        var bridgeNamazuInitializer = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type =>
                type.FullName == "Triggernometry.PluginBridges.BridgeNamazu.BridgeNamazu")
            .Methods
            .Single(method => method.IsConstructor && method.IsStatic);
        var noticeBridgeCalls = bridgeNamazuInitializer.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
            called.Name == nameof(
                HostPluginBridge.CheckTriggernometryPostNamazuAdministratorRequirement));
        var realAdministratorChecks = bridgeNamazuInitializer.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == "Triggernometry.Core.RealPlugin" &&
            called.Name == "IsAdmin" &&
            called.Parameters.Count == 0);
        Assert(
            noticeBridgeCalls == 1 && realAdministratorChecks == 0,
            "The Triggernometry/PostNamazu administrator notice did not route through " +
            $"the native-runtime-aware token check: bridge={noticeBridgeCalls}, " +
            $"realChecks={realAdministratorChecks}.");

        var bridgeNamazu = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type =>
                type.FullName == "Triggernometry.PluginBridges.BridgeNamazu.BridgeNamazu");
        var wrappedPluginGetter = bridgeNamazu.Methods.Single(method =>
            method.Name == "get_WrappedPlugin" && method.Parameters.Count == 0);
        var pluginObjectReads = wrappedPluginGetter.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == "Triggernometry.Core.RealPlugin/PluginWrapper" &&
            called.Name == "get_pluginObj");
        var instanceHookCalls = wrappedPluginGetter.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == "Triggernometry.Core.RealPlugin/InstanceDelegate" &&
            called.Name == "Invoke");
        var correctedPluginNames = wrappedPluginGetter.Body.Instructions.Count(instruction =>
            instruction.OpCode.Code == Code.Ldstr &&
            string.Equals(instruction.Operand as string, "PostNamazu.dll", StringComparison.Ordinal));
        var misspelledPluginNames = wrappedPluginGetter.Body.Instructions.Count(instruction =>
            instruction.OpCode.Code == Code.Ldstr &&
            string.Equals(instruction.Operand as string, "PostNamzu.dll", StringComparison.Ordinal));
        Assert(
            pluginObjectReads == 1 &&
            instanceHookCalls == 1 &&
            correctedPluginNames == 1 &&
            misspelledPluginNames == 0,
            "Triggernometry did not retry the PostNamazu wrapper after an early empty lookup: " +
            $"pluginObjectReads={pluginObjectReads}, hooks={instanceHookCalls}, " +
            $"correctNames={correctedPluginNames}, misspelledNames={misspelledPluginNames}.");

        var disableCactbotTriggerSetTts = definition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName == "Triggernometry.PluginBridges.BridgeCactbot")
            .Methods
            .Single(method =>
                method.Name == "DisableTriggerSetTts" && method.Parameters.Count == 2);
        var compatibilityBridgeCalls = disableCactbotTriggerSetTts.Body.Instructions.Count(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == typeof(HostPluginBridge).FullName);

        // U7b intentionally delegates duplicate-suppression to Triggernometry. Comparing the real
        // upstream and rewritten method bodies ensures the compatibility layer preserves that behavior.
        using var outerDefinition = AssemblyDefinition.ReadAssembly(triggernometryAssembly!);
        var implementationResource = outerDefinition.MainModule.Resources
                                         .OfType<EmbeddedResource>()
                                         .Single(resource => resource.Name ==
                                             "costura.triggernometryplugin.dll.compressed");
        using var compressedImplementation = implementationResource.GetResourceStream();
        using var decompressor = new DeflateStream(
            compressedImplementation,
            CompressionMode.Decompress);
        using var originalImage = new MemoryStream();
        decompressor.CopyTo(originalImage);
        originalImage.Position = 0;
        using var originalDefinition = AssemblyDefinition.ReadAssembly(originalImage);
        var originalDisableCactbotTriggerSetTts = originalDefinition.MainModule.Types
            .SelectMany(EnumerateCecilTypes)
            .Single(type => type.FullName == "Triggernometry.PluginBridges.BridgeCactbot")
            .Methods
            .Single(method =>
                method.Name == "DisableTriggerSetTts" && method.Parameters.Count == 2);
        var originalBody = string.Join(
            '\n',
            originalDisableCactbotTriggerSetTts.Body.Instructions.Select(static instruction =>
                instruction.ToString()));
        var rewrittenBody = string.Join(
            '\n',
            disableCactbotTriggerSetTts.Body.Instructions.Select(static instruction =>
                instruction.ToString()));
        Assert(
            compatibilityBridgeCalls == 0 &&
            string.Equals(originalBody, rewrittenBody, StringComparison.Ordinal),
            "Triggernometry's Cactbot TTS control was changed by the compatibility rewrite.");
    }
}
