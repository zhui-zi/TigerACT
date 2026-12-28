using System.Diagnostics;
using System.Text.Json;
using System.Reflection;
using System.Runtime.Loader;
using TigerACT.Host;
using TigerACT.Protocol;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Newtonsoft.Json.Linq;

internal sealed partial class HostScenarios
{
    void ValidateSilverDasherAssemblyRewrite(string sourceRoot)
    {
        var loaderPath = Directory.EnumerateFiles(
                sourceRoot,
                "SilverDasher.dll",
                SearchOption.AllDirectories)
            .Single();
        var corePath = Directory.EnumerateFiles(
                sourceRoot,
                "SilverDasher.Core.dll",
                SearchOption.AllDirectories)
            .Single();
        var zodiarkPath = Directory.EnumerateFiles(
                sourceRoot,
                "SilverDasher.ManagedZodiark.dll",
                SearchOption.AllDirectories)
            .Single();
        var weaverPath = Directory.EnumerateFiles(
                sourceRoot,
                "SilverDasher.Weaver.dll",
                SearchOption.AllDirectories)
            .Single();
        var loaderHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(loaderPath)));
        var coreHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(corePath)));
        var zodiarkHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(zodiarkPath)));
        var weaverHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(weaverPath)));

        _ = LegacyAssemblyRewriter.LoadSilverDasher(loaderPath, AssemblyLoadContext.Default);
        var rewrittenCore = LegacyAssemblyRewriter.LoadSilverDasherCore(corePath);
        _ = LegacyAssemblyRewriter.LoadSilverDasherManagedZodiark(zodiarkPath);
        var originalZodiark = zodiarkHash == "A7320B1EE1A868D9B7349B15FD003869189B90C107E970D48463DEBE721694CD";
        var image = LegacyAssemblyRewriter.RewriteSilverDasherManagedZodiark(zodiarkPath);
        if (originalZodiark)
            Assert(image.SequenceEqual(File.ReadAllBytes(zodiarkPath)), "Read-only Zodiark must load unchanged.");
        else
            ValidateSilverDasherZodiarkOpenProcess(image);

        var configurePermissions = typeof(HostPluginBridge).GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       typeof(HostPluginBridge).FullName,
                                       "ConfigurePermissions");
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["silverdasher"] =
                        [
                            "NativeGameMemory",
                            "ReadCombatLogs",
                            "ReadLocalConfiguration",
                            "NetworkRequest",
                        ],
                    },
                    ["silverdasher"]),
            ]);
        ValidateSilverDasherNotificationRouting();
        var normalizedPayload = JObject.Parse(
            HostPluginBridge.NormalizeSilverDasherMqttPayload(
                "{\"i\":\"0\",\"hp\":\"100\",\"m\":\"816\",\"c\":{\"x\":\"958\",\"y\":\"3112\"}}"));
        Assert(
            normalizedPayload["i"]?.Type == JTokenType.Integer &&
            normalizedPayload["hp"]?.Type == JTokenType.Integer &&
            normalizedPayload["m"]?.Type == JTokenType.Integer &&
            normalizedPayload["c"]?["x"]?.Type == JTokenType.Integer &&
            normalizedPayload["c"]?["y"]?.Type == JTokenType.Integer,
            "SilverDasher MQTT integer-string compatibility did not normalize the exact known fields.");
        var normalizedOpcodePayload = JObject.Parse(
            HostPluginBridge.NormalizeSilverDasherOpcodePayload(
                "{\"version\":\"1\",\"data\":[" +
                "{\"name\":\"InitZone\",\"cn\":\"0x1\",\"global\":\"0x2\"}," +
                "{\"name\":\"FateInfo\",\"cn\":\"0x3\",\"global\":\"0x4\"}," +
                "{\"name\":\"ActorControlSelf\",\"cn\":\"0x5\",\"global\":\"0x6\"}]}"));
        var normalizedOpcodes = normalizedOpcodePayload["data"]!
            .Children<JObject>()
            .ToDictionary(item => item.Value<string>("name")!, StringComparer.Ordinal);
        Assert(
            normalizedOpcodePayload.Value<string>("version") == "20261125" &&
            normalizedOpcodes["InitZone"].Value<string>("cn") == "0x00CA" &&
            normalizedOpcodes["InitZone"].Value<string>("global") == "0x00CA" &&
            normalizedOpcodes["FateInfo"].Value<string>("cn") == "0x031D" &&
            normalizedOpcodes["FateInfo"].Value<string>("global") == "0x031D" &&
            normalizedOpcodes["ActorControlSelf"].Value<string>("cn") == "0x034E" &&
            normalizedOpcodes["ActorControlSelf"].Value<string>("global") == "0x034E",
            "SilverDasher opcode data was not normalized to 2026.11.25.");
        var normalizedCeOpcodePayload = JObject.Parse(
            HostPluginBridge.NormalizeSilverDasherOpcodePayload(
                "{\"version\":\"1\",\"data\":[" +
                "{\"name\":\"InitZone\",\"cn\":\"0x1\",\"global\":\"0x2\"}," +
                "{\"name\":\"FateInfo\",\"cn\":\"0x3\",\"global\":\"0x4\"}," +
                "{\"name\":\"ActorControlSelf\",\"cn\":\"0x5\",\"global\":\"0x6\"}," +
                "{\"name\":\"CEDirector\",\"cn\":\"0x7\",\"cnl\":48,\"global\":\"0xFFFF\",\"globall\":-1}]}"));
        var normalizedCeOpcodes = normalizedCeOpcodePayload["data"]!
            .Children<JObject>()
            .ToDictionary(item => item.Value<string>("name")!, StringComparer.Ordinal);
        Assert(
            normalizedCeOpcodePayload.Value<string>("version") == "20261206" &&
            normalizedCeOpcodes["InitZone"].Value<string>("cn") == "0x00CA" &&
            normalizedCeOpcodes["InitZone"].Value<string>("global") == "0x00CA" &&
            normalizedCeOpcodes["FateInfo"].Value<string>("cn") == "0x031D" &&
            normalizedCeOpcodes["FateInfo"].Value<string>("global") == "0x031D" &&
            normalizedCeOpcodes["ActorControlSelf"].Value<string>("cn") == "0x034E" &&
            normalizedCeOpcodes["ActorControlSelf"].Value<string>("global") == "0x034E" &&
            normalizedCeOpcodes["CEDirector"].Value<string>("cn") == "0x0304" &&
            normalizedCeOpcodes["CEDirector"].Value<string>("global") == "0x0304" &&
            normalizedCeOpcodes["CEDirector"].Value<int>("globall") == 48,
            "SilverDasher 0.7 opcode data was not normalized with CEDirector.");

        var cacheRoot = Path.Combine(Path.GetTempPath(), "TigerACT", "silverdasher");
        var patchedLoader = new DirectoryInfo(cacheRoot)
            .EnumerateFiles("SilverDasher.Loader-*.dll")
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault()
            ?? throw new FileNotFoundException("No patched SilverDasher loader was produced.", cacheRoot);
        var patchedCore = new DirectoryInfo(cacheRoot)
            .EnumerateFiles("SilverDasher.Core-*.dll")
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault(file =>
            {
                using var candidate = AssemblyDefinition.ReadAssembly(file.FullName);
                return candidate.Name.Version == rewrittenCore.GetName().Version;
            })
            ?? throw new FileNotFoundException("No patched SilverDasher core was produced.", cacheRoot);
        var patchedZodiark = new DirectoryInfo(cacheRoot)
            .EnumerateFiles("SilverDasher.ManagedZodiark-*.dll")
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault()
            ?? throw new FileNotFoundException("No patched SilverDasher Zodiark was produced.", cacheRoot);
        if (weaverHash != "188BCBB020966A37BA0C6F101D774C16377BF3FD5E242715046C1E40AC8BD62D")
        {
            var patchedWeaver = new FileInfo(Path.Combine(
                cacheRoot,
                "SilverDasher.Weaver-9959074A7D3821714820CCE5E40BDCE8E6DEABF6F5599AAAAD641361157C43BF.dll"));
            if (!patchedWeaver.Exists)
            {
                throw new FileNotFoundException(
                    "No exact hash-pinned SilverDasher Weaver compatibility copy was produced.",
                    patchedWeaver.FullName);
            }

            var originalWeaverImage = File.ReadAllBytes(weaverPath);
            var patchedWeaverImage = File.ReadAllBytes(patchedWeaver.FullName);
            Assert(
                originalWeaverImage.Length == patchedWeaverImage.Length,
                "SilverDasher Weaver compatibility changed the native image length.");
            var changedWeaverOffsets = originalWeaverImage
                .Select((value, index) => (value, index))
                .Where(pair => pair.value != patchedWeaverImage[pair.index])
                .Select(pair => pair.index)
                .ToArray();
            Assert(
                changedWeaverOffsets.SequenceEqual([0x3044]) &&
                originalWeaverImage[0x3044] == 0x0B &&
                patchedWeaverImage[0x3044] == 0x05 &&
                Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(patchedWeaverImage)) ==
                "9959074A7D3821714820CCE5E40BDCE8E6DEABF6F5599AAAAD641361157C43BF",
                "SilverDasher Weaver compatibility changed more than its exact process-attach branch.");
        }

        using (var loader = AssemblyDefinition.ReadAssembly(patchedLoader.FullName))
        {
            var load = loader.MainModule.GetType("SilverDasher.Loader.Loader")
                           ?.Methods.Single(method =>
                               method.Name == "Load" &&
                               !method.IsStatic &&
                               method.Parameters.Count == 1)
                       ?? throw new MissingMethodException("SilverDasher.Loader.Loader", "Load(string)");
            var bridgeCalls = load.Body.Instructions.Count(instruction =>
                instruction.Operand is MethodReference called &&
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.LoadSilverDasherAssembly));
            var directLoads = load.Body.Instructions.Count(instruction =>
                instruction.Operand is MethodReference called &&
                called.DeclaringType.FullName == typeof(Assembly).FullName &&
                called.Name == nameof(Assembly.Load));
            Assert(
                bridgeCalls == 1 && directLoads == 0,
                $"SilverDasher dependency loader did not route through its scoped bridge: bridge={bridgeCalls}, direct={directLoads}.");
        }

        using (var core = AssemblyDefinition.ReadAssembly(patchedCore.FullName))
        {
            var methods = core.MainModule.Types
                .SelectMany(EnumerateCecilTypes)
                .SelectMany(type => type.Methods)
                .Where(method => method.HasBody)
                .ToArray();
            var calls = methods
                .SelectMany(method => method.Body.Instructions)
                .Select(instruction => instruction.Operand)
                .OfType<MethodReference>()
                .ToArray();
            var processBridgeCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.GetSilverDasherGameProcess));
            var legacyProcessCalls = calls.Count(called =>
                called.DeclaringType.FullName == "FFXIV_ACT_Plugin.Common.IDataRepository" &&
                called.Name == "GetCurrentFFXIVProcess");
            var ttsBridgeCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.SendSilverDasherTts));
            var legacyTtsCalls = calls.Count(called =>
                called.DeclaringType.FullName == "Advanced_Combat_Tracker.FormActMain" &&
                called.Name == "TTS");
            var notificationBridgeCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.SendSilverDasherNotification));
            var nativeNotificationCalls = calls.Count(called =>
                called.DeclaringType.FullName is
                    "Windows.UI.Notifications.ToastNotificationManager" or
                    "Windows.UI.Notifications.ToastNotifier" or
                    "Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder");
            var scanMobs = core.MainModule
                .GetType("SilverDasher.ACT.Doppelgangers.Negotiator")
                .Methods.Single(method => method.Name == "ScanMobs" && method.Parameters.Count == 0);
            var combatantRepositoryCalls = scanMobs.Body.Instructions.Count(instruction =>
                instruction.Operand is MethodReference called &&
                called.DeclaringType.FullName == "FFXIV_ACT_Plugin.Common.IDataRepository" &&
                called.Name == "GetCombatantList" &&
                called.Parameters.Count == 0);
            var mqttNormalizationCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.NormalizeSilverDasherMqttPayload));
            var opcodeDataBridgeCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.ReadSilverDasherDataFile));
            var tailorUtf8ZCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.EncodeSilverDasherUtf8Z));
            var tailorSealReadCalls = calls.Count(called =>
                called.DeclaringType.FullName == typeof(HostPluginBridge).FullName &&
                called.Name == nameof(HostPluginBridge.ReadSilverDasherSealResult));
            var dynamicCombatantNames = scanMobs.Body.Instructions.Count(instruction =>
                    instruction.OpCode.Code == Code.Ldstr &&
                    instruction.Operand is string name &&
                    name is "DataRepository" or "GetCombatantList");
            var wpfDispatchCalls = calls.Count(called =>
                called.DeclaringType.FullName == "System.Windows.Threading.Dispatcher" &&
                called.Name == "Invoke" &&
                called.Parameters.Count == 1);
            var winFormsUiDispatchCalls = calls.Count(called =>
                called.DeclaringType.FullName == "System.Windows.Forms.Control" &&
                called.Name is "get_InvokeRequired" or "Invoke");
            var networkReceive = core.MainModule
                .GetType("SilverDasher.ACT.Doppelgangers.Overseer")
                .Methods.Single(method => method.Name == "OnNetworkReceive");
            var opcodeVar = networkReceive.Body.Variables.Single(variable =>
                variable.VariableType.FullName == "SilverDasher.ACT.Enums.OpcodeType");
            var opcodeStoreIndex = networkReceive.Body.Instructions
                .Select((instruction, index) => (instruction, index))
                .Single(pair => pair.instruction.OpCode.Code switch
                {
                    Code.Stloc_0 => opcodeVar.Index == 0,
                    Code.Stloc_1 => opcodeVar.Index == 1,
                    Code.Stloc_2 => opcodeVar.Index == 2,
                    Code.Stloc_3 => opcodeVar.Index == 3,
                    Code.Stloc_S or Code.Stloc => pair.instruction.Operand is VariableDefinition v && v.Index == opcodeVar.Index,
                    _ => false,
                })
                .index;
            var unknownOpcodeGuard =
                networkReceive.Body.Instructions[opcodeStoreIndex + 1].OpCode.Code is Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 &&
                networkReceive.Body.Instructions[opcodeStoreIndex + 2].OpCode.FlowControl == FlowControl.Cond_Branch &&
                networkReceive.Body.Instructions[opcodeStoreIndex + 3].OpCode.Code == Code.Ret;
            Assert(
                processBridgeCalls == 2 && legacyProcessCalls == 0 &&
                ttsBridgeCalls == 3 && legacyTtsCalls == 0 &&
                notificationBridgeCalls == 1 && nativeNotificationCalls == 0 &&
                combatantRepositoryCalls == 1 && dynamicCombatantNames == 0 &&
                mqttNormalizationCalls == 1 && opcodeDataBridgeCalls == 1 &&
                tailorUtf8ZCalls == 4 && tailorSealReadCalls == 1 &&
                wpfDispatchCalls >= 4 && winFormsUiDispatchCalls == 0 &&
                unknownOpcodeGuard,
                "SilverDasher core did not isolate its exact process/TTS/notification/data call sites: " +
                $"processBridge={processBridgeCalls}, processLegacy={legacyProcessCalls}, " +
                $"ttsBridge={ttsBridgeCalls}, ttsLegacy={legacyTtsCalls}, " +
                $"notificationBridge={notificationBridgeCalls}, notificationNative={nativeNotificationCalls}, " +
                $"combatantRepository={combatantRepositoryCalls}, dynamicCombatant={dynamicCombatantNames}, " +
                $"mqttNormalization={mqttNormalizationCalls}, opcodeDataBridge={opcodeDataBridgeCalls}, " +
                $"tailorUtf8Z={tailorUtf8ZCalls}, tailorSealRead={tailorSealReadCalls}, " +
                $"wpfDispatch={wpfDispatchCalls}, winFormsDispatch={winFormsUiDispatchCalls}, " +
                $"unknownOpcodeGuard={unknownOpcodeGuard}.");
        }

        if (!originalZodiark)
        {
            using (var zodiark = AssemblyDefinition.ReadAssembly(patchedZodiark.FullName))
            {
                var processType = zodiark.MainModule.GetType("Zodiark.ZodiarkProcess");
                var openProcess = processType.Methods.Single(method =>
                    method.Name == "OpenProcess" && method.Parameters.Count == 1);
                var privilegeCheck = processType.Methods.Single(method =>
                    method.Name == "CheckSeDebugPrivilege" && method.Parameters.Count == 1);
                var enterDebugModeCalls = openProcess.Body.Instructions.Count(instruction =>
                    instruction.Operand is MethodReference called &&
                    called.DeclaringType.FullName == typeof(Process).FullName &&
                    called.Name == nameof(Process.EnterDebugMode));
                var readOnlyAccessConstants = openProcess.Body.Instructions.Count(instruction =>
                    instruction.OpCode.Code == Code.Ldc_I4 &&
                    instruction.Operand is int value &&
                    value == 0x0410);
                var allAccessConstants = openProcess.Body.Instructions.Count(instruction =>
                    instruction.OpCode.Code == Code.Ldc_I4 &&
                    instruction.Operand is int value &&
                    value == 0x001F0FFF);
                var privilegeInstructions = privilegeCheck.Body.Instructions;
                Assert(
                    enterDebugModeCalls == 0 &&
                    readOnlyAccessConstants == 1 &&
                    allAccessConstants == 0 &&
                    privilegeInstructions.Count == 5 &&
                    privilegeInstructions[0].OpCode.Code == Code.Ldarg_1 &&
                    privilegeInstructions[1].OpCode.Code == Code.Ldc_I4_1 &&
                    privilegeInstructions[2].OpCode.Code == Code.Stind_I1 &&
                    privilegeInstructions[3].OpCode.Code == Code.Ldc_I4_0 &&
                    privilegeInstructions[4].OpCode.Code == Code.Ret,
                    "SilverDasher Zodiark retained debug privilege or process-all-access requirements.");
            }
        }

        Assert(
            Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(loaderPath))) == loaderHash &&
            Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(corePath))) == coreHash &&
            Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(zodiarkPath))) == zodiarkHash &&
            Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(weaverPath))) == weaverHash,
            "SilverDasher runtime rewriting changed the user's original DLL files.");
    }

    // Weaver must run against the core loaded by the packaged ACT host.
    internal static void ValidateSilverDasherWeaver()
    {
        var rewrittenCore = AppDomain.CurrentDomain.GetAssemblies()
            .Single(assembly => assembly.GetName().Name == "SilverDasher.Core");
        var tailorType = rewrittenCore.GetType("SilverDasher.ACT.Doppelgangers.Tailor", throwOnError: true)!;
        var judge = tailorType.GetMethod(
                        "Judge",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? throw new MissingMethodException(
                        "SilverDasher.ACT.Doppelgangers.Tailor",
                        "Judge");
        Assert(
            judge.Invoke(null, null) is string { Length: > 0 },
            "SilverDasher Weaver loaded but did not complete its managed authentication-seal entry point.");
        var seal = tailorType.GetMethod(
                       "Seal",
                       BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                       null,
                       [typeof(string), typeof(string)],
                       null)
                   ?? throw new MissingMethodException(
                       "SilverDasher.ACT.Doppelgangers.Tailor",
                       "Seal(string,string)");
        var weave = tailorType.GetMethod(
                        "Weave",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        [typeof(string), typeof(string)],
                        null)
                    ?? throw new MissingMethodException(
                        "SilverDasher.ACT.Doppelgangers.Tailor",
                        "Weave(string,string)");
        string? baselineSeal = null;
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var sealedValue = (string?)seal.Invoke(null, ["0123456789abcdef", "测试角色拉诺西亚"]);
            Assert(
                sealedValue is { Length: 44 } && Convert.FromBase64String(sealedValue).Length == 32,
                $"SilverDasher Tailor.Seal returned corrupted or non-44-char Base64 output: '{sealedValue}'.");
            baselineSeal ??= sealedValue;
            Assert(
                sealedValue == baselineSeal,
                $"SilverDasher Tailor.Seal was non-deterministic across repeated calls: '{baselineSeal}' vs '{sealedValue}'.");
        }

        var longSeal = (string?)seal.Invoke(null, ["0123456789abcdef", new string('B', 40)]);
        Assert(
            longSeal is { Length: 56 } && Convert.FromBase64String(longSeal).Length == 40,
            $"SilverDasher Tailor.Seal did not preserve >32-byte Base64 length: '{longSeal}'.");
        var woven = (string?)weave.Invoke(null, ["{\"id\":100,\"hp\":100,\"map\":1278}", "0123456789abcdef"]);
        Assert(
            woven is { Length: > 0 } && Convert.FromBase64String(woven).Length > 0,
            $"SilverDasher Tailor.Weave did not return valid Base64 output: '{woven}'.");
    }

    static void ValidateSilverDasherZodiarkOpenProcess(byte[] rewrittenImage)
    {
        // DACT starts SilverDasher while the game is still loading. A plugin that blocked the
        // game window for 10 s made Process.Responding false, SilverDasher failed its only
        // initialization and stayed silent until re-enabled. Reading memory needs no window.
        using var definition = AssemblyDefinition.ReadAssembly(new MemoryStream(rewrittenImage));
        var openProcess = definition.MainModule.GetType("Zodiark.ZodiarkProcess")!.Methods.Single(method =>
            method.Name == "OpenProcess" && method.Parameters.Count == 1);
        var processCalls = openProcess.Body.Instructions
            .Select(instruction => instruction.Operand as MethodReference)
            .Where(method => method?.DeclaringType.FullName == typeof(Process).FullName)
            .Select(method => method!.Name)
            .ToArray();
        Assert(
            !processCalls.Contains("get_Responding") &&
            !processCalls.Contains(nameof(Process.EnterDebugMode)) &&
            processCalls.Contains("get_MainModule"),
            "SilverDasher Zodiark still requires a responsive game window or regained debug mode.");
        Assert(
            openProcess.Body.Instructions.Any(instruction =>
                instruction.OpCode.Code == Code.Ldc_I4 && instruction.Operand is 0x0410) &&
            !openProcess.Body.Instructions.Any(instruction =>
                instruction.OpCode.Code == Code.Ldc_I4 && instruction.Operand is 0x001F0FFF),
            "SilverDasher Zodiark process access widened beyond query information and VM read.");
    }

    void ValidateSilverDasherNotificationRouting()
    {
        var configureWindowsWriter = typeof(HostPluginBridge).GetMethod(
                                         "ConfigureSilverDasherNotificationWriter",
                                         BindingFlags.Static | BindingFlags.NonPublic)
                                     ?? throw new MissingMethodException(
                                         typeof(HostPluginBridge).FullName,
                                         "ConfigureSilverDasherNotificationWriter");
        var configureSender = typeof(HostPluginBridge).GetMethod(
                                  "Configure",
                                  BindingFlags.Static | BindingFlags.NonPublic)
                              ?? throw new MissingMethodException(
                                  typeof(HostPluginBridge).FullName,
                                  "Configure");
        var windowsCalls = 0;
        var fallbackCalls = 0;
        string? fallbackType = null;
        HostSilverDasherNotification? fallbackPayload = null;
        Func<string, HostMessagePriority, object, string?, DateTimeOffset?, bool> fallback =
            (type, _, payload, _, _) =>
            {
                fallbackCalls++;
                fallbackType = type;
                fallbackPayload = payload as HostSilverDasherNotification;
                return true;
            };

        try
        {
            configureSender.Invoke(null, [fallback]);
            configureWindowsWriter.Invoke(
                null,
                [
                    (Func<string, string, bool>)((message, detail) =>
                    {
                        windowsCalls++;
                        return message == "Windows first" && detail == "detail";
                    }),
                ]);
            Assert(
                HostPluginBridge.SendSilverDasherNotification("Windows first", "detail") &&
                windowsCalls == 1 &&
                fallbackCalls == 0,
                "SilverDasher notification did not prefer its Host-only Windows notification writer.");

            configureWindowsWriter.Invoke(
                null,
                [(Func<string, string, bool>)((_, _) => false)]);
            Assert(
                HostPluginBridge.SendSilverDasherNotification("Fallback", "game") &&
                fallbackCalls == 1 &&
                fallbackType == HostMessageTypes.SilverDasherNotification &&
                fallbackPayload is { Message: "Fallback", Detail: "game" },
                "SilverDasher notification did not preserve its typed game-side fallback channel.");
        }
        finally
        {
            configureWindowsWriter.Invoke(null, [null]);
            configureSender.Invoke(null, [null]);
        }
    }

    void ValidateSilverDasherReplaySkipsProcessChanged()
    {
        var hostAssembly = typeof(HostPluginBridge).Assembly;
        var subscriptionType = hostAssembly.GetType(
                                   "TigerACT.Host.SilverDasherDataSubscription",
                                   throwOnError: true)!;
        var configurePermissions = typeof(HostPluginBridge).GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       typeof(HostPluginBridge).FullName,
                                       "ConfigurePermissions");
        var configureGameProcess = typeof(HostPluginBridge).GetMethod(
                                       "ConfigureGameProcess",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       typeof(HostPluginBridge).FullName,
                                       "ConfigureGameProcess");
        var configureSubscription = typeof(HostPluginBridge).GetMethod(
                                        "ConfigureSilverDasherSubscription",
                                        BindingFlags.Static | BindingFlags.NonPublic)
                                    ?? throw new MissingMethodException(
                                        typeof(HostPluginBridge).FullName,
                                        "ConfigureSilverDasherSubscription");
        var publishZone = typeof(HostPluginBridge).GetMethod(
                              "PublishSilverDasherZone",
                              BindingFlags.Static | BindingFlags.NonPublic)
                          ?? throw new MissingMethodException(
                              typeof(HostPluginBridge).FullName,
                              "PublishSilverDasherZone");
        var replayState = typeof(HostPluginBridge).GetMethod(
                              "ReplaySilverDasherState",
                              BindingFlags.Static | BindingFlags.NonPublic)
                          ?? throw new MissingMethodException(
                              typeof(HostPluginBridge).FullName,
                              "ReplaySilverDasherState");
        var permissionsField = typeof(HostPluginBridge).GetField(
                                   "permissions",
                                   BindingFlags.Static | BindingFlags.NonPublic)
                               ?? throw new MissingFieldException(
                                   typeof(HostPluginBridge).FullName,
                                   "permissions");
        var previousPermissions = permissionsField.GetValue(null);
        var subscription = (IDisposable)Activator.CreateInstance(subscriptionType)!;
        var zoneField = subscriptionType.GetField(
                            "zoneChanged",
                            BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new MissingFieldException(subscriptionType.FullName, "zoneChanged");
        var processField = subscriptionType.GetField(
                               "processChanged",
                               BindingFlags.Instance | BindingFlags.NonPublic)
                           ?? throw new MissingFieldException(subscriptionType.FullName, "processChanged");
        var subscriptionPublishZone = subscriptionType.GetMethod(
                                          "PublishZone",
                                          BindingFlags.Instance | BindingFlags.Public)
                                      ?? throw new MissingMethodException(
                                          subscriptionType.FullName,
                                          "PublishZone");
        var replayedZones = new List<(uint TerritoryId, string ZoneName)>();
        var processChangedCalls = 0;
        using var sentinelObserved = new ManualResetEventSlim();
        zoneField.SetValue(
            subscription,
            (FFXIV_ACT_Plugin.Common.ZoneChangedDelegate)((territoryId, zoneName) =>
            {
                if (territoryId == uint.MaxValue)
                {
                    sentinelObserved.Set();
                    return;
                }

                replayedZones.Add((territoryId, zoneName));
            }));
        processField.SetValue(
            subscription,
            (FFXIV_ACT_Plugin.Common.ProcessChangedDelegate)(_ =>
                Interlocked.Increment(ref processChangedCalls)));

        try
        {
            configurePermissions.Invoke(
                null,
                [
                    new HostPermissionSnapshot(
                        new Dictionary<string, IReadOnlyList<string>>
                        {
                            ["silverdasher"] = ["ReadCombatLogs", "NativeGameMemory"],
                        },
                        ["silverdasher"]),
                ]);
            configureGameProcess.Invoke(null, [Environment.ProcessId]);
            configureSubscription.Invoke(null, [null]);
            publishZone.Invoke(null, [new HostZoneEvent(129, "Limsa", DateTimeOffset.UtcNow)]);
            configureSubscription.Invoke(null, [subscription]);
            replayState.Invoke(null, null);
            // The dispatcher is single-threaded FIFO, so observing a sentinel zone guarantees
            // every event enqueued by ReplaySilverDasherState has already been dispatched.
            subscriptionPublishZone.Invoke(subscription, [uint.MaxValue, "sentinel"]);
            Assert(
                sentinelObserved.Wait(TimeSpan.FromSeconds(2)),
                "SilverDasher isolated dispatcher did not flush replayed startup events.");
            Assert(
                replayedZones.Count == 1 &&
                replayedZones[0] == (129u, "Limsa") &&
                Volatile.Read(ref processChangedCalls) == 0,
                "ReplaySilverDasherState must replay the latest zone without firing a duplicate ProcessChanged event: " +
                $"zones={replayedZones.Count}, processChanged={Volatile.Read(ref processChangedCalls)}.");
        }
        finally
        {
            configureSubscription.Invoke(null, [null]);
            subscription.Dispose();
            permissionsField.SetValue(null, previousPermissions);
        }
    }

    async Task ValidateSilverDasherLoadsOutOfProcessAsync(string sourceRoot)
    {
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            $"TigerACT-SilverDasher-Host-{Guid.NewGuid():N}");
        var temporaryPluginRoot = Path.Combine(temporaryRoot, "plugins");
        var temporaryConfigRoot = Path.Combine(temporaryRoot, "config");
        var silverInstallRoot = Path.Combine(temporaryPluginRoot, "silverdasher");
        var probeInstallRoot = Path.Combine(temporaryPluginRoot, "zz-load-order-probe");
        Directory.CreateDirectory(silverInstallRoot);
        Directory.CreateDirectory(probeInstallRoot);
        Directory.CreateDirectory(temporaryConfigRoot);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(
                         sourceRoot,
                         "*",
                         SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(
                    silverInstallRoot,
                    Path.GetRelativePath(sourceRoot, directory)));
            }
            foreach (var file in Directory.EnumerateFiles(
                         sourceRoot,
                         "*",
                         SearchOption.AllDirectories))
            {
                var destination = Path.Combine(
                    silverInstallRoot,
                    Path.GetRelativePath(sourceRoot, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }

            var installedLoader = Directory.EnumerateFiles(
                    silverInstallRoot,
                    "SilverDasher.dll",
                    SearchOption.AllDirectories)
                .Single();
            await File.WriteAllTextAsync(
                Path.Combine(silverInstallRoot, "actcompat.plugin.json"),
                JsonSerializer.Serialize(new
                {
                    id = "silverdasher",
                    name = "SilverDasher",
                    version = FileVersionInfo.GetVersionInfo(Path.Combine(Path.GetDirectoryName(installedLoader)!, "libs", "SilverDasher.Core.dll")).FileVersion,
                    entryAssembly = Path.GetRelativePath(silverInstallRoot, installedLoader),
                    entryType = "SilverDasher.Loader.Loader",
                    hostApiVersion = 1,
                }));
            var probeAssembly = Assembly.GetExecutingAssembly().Location;
            var installedProbe = Path.Combine(probeInstallRoot, Path.GetFileName(probeAssembly));
            File.Copy(probeAssembly, installedProbe);
            await File.WriteAllTextAsync(
                Path.Combine(probeInstallRoot, "actcompat.plugin.json"),
                JsonSerializer.Serialize(new
                {
                    id = "zz-load-order-probe",
                    name = "ZZ load order probe",
                    version = "1.0.0",
                    entryAssembly = Path.GetFileName(installedProbe),
                    entryType = typeof(SilverDasherHostProbe).FullName,
                    hostApiVersion = 1,
                }));

            var (host, pipe, session) = await StartConnectedHostAsync(
                loadPlugins: true,
                pluginRootOverride: temporaryPluginRoot,
                configRootOverride: temporaryConfigRoot);
            await using (pipe)
            using (host)
            {
                try
                {
                    _ = await ReadWithTimeoutAsync(pipe);
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            1,
                            HostMessageTypes.Hello,
                            HostMessagePriority.Control,
                            new HostHello("test", "1", Environment.ProcessId, [HostProtocol.CurrentVersion])),
                        CancellationToken.None);
                    await ReadUntilAsync(pipe, HostMessageTypes.HelloAck);
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            2,
                            HostMessageTypes.Permissions,
                            HostMessagePriority.Control,
                            new HostPermissionSnapshot(
                                new Dictionary<string, IReadOnlyList<string>>
                                {
                                    ["zz-load-order-probe"] = ["ReadCombatLogs"],
                                    ["silverdasher"] =
                                    [
                                        "ReadCombatLogs",
                                        "ReadLocalConfiguration",
                                        "TextToSpeech",
                                        "NetworkRequest",
                                        "WriteFiles",
                                        "NativeGameMemory",
                                    ],
                                },
                                ["zz-load-order-probe", "silverdasher"])),
                        CancellationToken.None);
                    var healthEnvelope = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90);
                    var health = healthEnvelope.Payload.Deserialize<HostHealth>()
                                 ?? throw new InvalidDataException("SilverDasher Host returned no health state.");
                    Assert(
                        health.Detail.Contains(
                            "zz-load-order-probe, silverdasher",
                            StringComparison.OrdinalIgnoreCase),
                        $"SilverDasher did not initialize in the isolated Host: {health.State}: {health.Detail}");

                    var message = new byte[64];
                    message[18] = 0xff;
                    message[19] = 0xff;
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            3,
                            HostMessageTypes.SilverDasherNetworkReceived,
                            HostMessagePriority.SilverDasherData,
                            new HostSilverDasherNetworkEvent("down", 1, message)),
                        CancellationToken.None);
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            4,
                            HostMessageTypes.SilverDasherZoneChanged,
                            HostMessagePriority.SilverDasherState,
                            new HostZoneEvent(777, "SilverDasher smoke", DateTimeOffset.UtcNow)),
                        CancellationToken.None);
                    var heartbeat = await ReadUntilAsync(pipe, HostMessageTypes.Heartbeat);
                    var heartbeatState = heartbeat.Payload.Deserialize<HostHeartbeat>()
                                         ?? throw new InvalidDataException(
                                             "SilverDasher Host returned no heartbeat state.");
                    Assert(
                        heartbeatState.LastReceivedSequence >= 4 &&
                        heartbeatState.Stages.Any(stage =>
                            stage.PluginId == "silverdasher" &&
                            stage.Stage == "InitPlugin" &&
                            stage.State == "success") &&
                        heartbeatState.Stages.Any(stage =>
                            stage.PluginId == "silverdasher" &&
                            stage.Stage == "Isolated event channel" &&
                            stage.State == "success") &&
                        heartbeatState.Stages.All(stage =>
                            stage.PluginId != "silverdasher" || stage.State != "failed"),
                        "SilverDasher dedicated event frames did not reach the isolated Host.");
                    const string request = SilverDasherHostProbe.WeaverRequest;
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            5,
                            HostMessageTypes.LogBatch,
                            HostMessagePriority.Data,
                            new[] { new HostLogEvent(DateTimeOffset.UtcNow, request, false, request) }),
                        CancellationToken.None);
                    await WaitForProcessOutputAsync(host, SilverDasherHostProbe.WeaverResult, TimeSpan.FromSeconds(5));
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            6,
                            HostMessageTypes.Shutdown,
                            HostMessagePriority.Control,
                            new HostHealth("stopping", "SilverDasher smoke", DateTimeOffset.UtcNow)),
                        CancellationToken.None);
                    await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert(host.ExitCode == 0, $"SilverDasher Host exited with code {host.ExitCode}.");
                    var result = ReadProcessLog(host).Output.Split('\n', StringSplitOptions.TrimEntries)
                        .Single(line => line.StartsWith(SilverDasherHostProbe.WeaverResult, StringComparison.Ordinal));
                    Assert(result == SilverDasherHostProbe.WeaverPassed, result);
                    Console.WriteLine(result);
                }
                catch (Exception ex)
                {
                    if (!host.HasExited)
                    {
                        host.Kill(entireProcessTree: true);
                    }
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    var (output, errors) = ReadProcessLog(host);
                    throw new InvalidOperationException(
                        $"SilverDasher isolated Host load failed.{Environment.NewLine}" +
                        $"stdout:{Environment.NewLine}{output}{Environment.NewLine}" +
                        $"stderr:{Environment.NewLine}{errors}",
                        ex);
                }
            }
        }
        finally
        {
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, recursive: true);
            }
        }
    }
}
