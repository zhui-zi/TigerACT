using System.Reflection;
using System.Text.RegularExpressions;
using TigerACT.ActRuntime;
using TigerACT.Protocol;
using Mono.Cecil;

var overlayTemplates = SelfHostedActRuntime.ProbeOverlayTemplates();
if (!overlayTemplates.Any(template => template.Name == "Kagerou" && !template.IsCactbot) ||
    !overlayTemplates.Any(template =>
        template.Name.Contains("Cactbot DPS", StringComparison.Ordinal) &&
        template.IsCactbot))
{
    throw new InvalidOperationException(
        "OverlayPlugin built-in HTML templates were not exposed by the runtime.");
}
AssertActorCastExtraRotationCompatibility();
AssertOverlayRepositoryLifecycleCompatibility();
AssertUltimateExtraLogCompatibility();
AssertLegacyJavaScriptSerializerCompatibility();
AssertPostNamazuSemanticPayloads();
AssertPostNamazuSemanticCallSafety();

Console.WriteLine(
    "Overlay templates, OverlayPlugin compatibility, LegacyJavaScriptSerializer, and PostNamazu semantic bridge probes passed.");

static void AssertLegacyJavaScriptSerializerCompatibility()
{
    var serializer = new LegacyJavaScriptSerializer();
    var untyped = serializer.Deserialize<object>(
        "{\"actor\":{\"id\":3758096384,\"position\":[1.25,true,null]}}")
        as Dictionary<string, object?>
        ?? throw new InvalidOperationException("Untyped JSON root was not converted to a dictionary.");
    var actor = untyped["actor"] as Dictionary<string, object?>
                ?? throw new InvalidOperationException("Nested JSON object conversion failed.");
    if (Convert.ToInt64(actor["id"]) != 3_758_096_384L)
    {
        throw new InvalidOperationException("Large untyped JSON integer conversion failed.");
    }

    var typed = serializer.Deserialize<SerializerProbe>("{\"name\":\"compat\",\"count\":17}")
                ?? throw new InvalidOperationException("Typed JSON conversion returned null.");
    if (typed.Name != "compat" || typed.Count != 17)
    {
        throw new InvalidOperationException("Typed JSON conversion lost properties.");
    }

    var roundTrip = serializer.Serialize(typed);
    if (!roundTrip.Contains("compat", StringComparison.Ordinal) ||
        !roundTrip.Contains("17", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("Legacy JSON serialization lost values.");
    }
}

static void AssertActorCastExtraRotationCompatibility()
{
    var packetType = typeof(RainbowMage.OverlayPlugin.PluginMain).Assembly.GetType(
                         "RainbowMage.OverlayPlugin.NetworkProcessors.LineActorCastExtra+ActorCastExtraPacket",
                         throwOnError: true)!
                     ?? throw new InvalidOperationException(
                         "OverlayPlugin ActorCastExtra packet formatter was not found.");
    var convert = packetType.GetMethod(
                      "ConvertRotation",
                      BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                  ?? throw new MissingMethodException(packetType.FullName, "ConvertRotation");

    ushort[] encodedHeadings = [0x0000, 0x1234, 0x4000, 0x8000, 0xC000, 0xFFFF];
    foreach (var encodedHeading in encodedHeadings)
    {
        // Regional Machina declares the raw four-byte field as Single even though its low
        // 16 bits retain the same heading encoding used by the global UInt16 layout.
        var regionalField = BitConverter.Int32BitsToSingle(encodedHeading);
        var regional = Convert.ToDouble(convert.Invoke(null, [regionalField]));
        var global = Convert.ToDouble(convert.Invoke(null, [encodedHeading]));
        var expected = encodedHeading * 0.009587526d * 0.0099999998d - Math.PI;
        if (Math.Abs(regional - expected) > 0.0001d ||
            Math.Abs(global - expected) > 0.0001d)
        {
            throw new InvalidOperationException(
                $"OverlayPlugin ActorCastExtra rotation conversion lost compatibility for 0x{encodedHeading:X4}.");
        }
    }

    try
    {
        _ = convert.Invoke(null, [(byte)1]);
        throw new InvalidOperationException(
            "OverlayPlugin ActorCastExtra accepted an unknown rotation field type.");
    }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
    {
        // Expected: unknown packet layouts must fail closed instead of emitting corrupt 0x107 logs.
    }
}

static void AssertOverlayRepositoryLifecycleCompatibility()
{
    var overlayPlugin = typeof(RainbowMage.OverlayPlugin.PluginMain).Assembly;
    string[] processorTypes =
    [
        "RainbowMage.OverlayPlugin.NetworkProcessors.NetworkParser",
        "RainbowMage.OverlayPlugin.NetworkProcessors.LineActorCastExtra",
        "RainbowMage.OverlayPlugin.NetworkProcessors.LineActorMove",
        "RainbowMage.OverlayPlugin.NetworkProcessors.LineSpawnNpcExtra",
    ];
    foreach (var typeName in processorTypes)
    {
        var processorType = overlayPlugin.GetType(typeName, throwOnError: true)!
                            ?? throw new InvalidOperationException(
                                $"OverlayPlugin network processor {typeName} was not found.");
        var ownerType = processorType;
        FieldInfo? repositoryField = null;
        while (ownerType is not null && repositoryField is null)
        {
            repositoryField = ownerType.GetField(
                "ffxiv",
                BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic);
            ownerType = ownerType.BaseType;
        }

        // OverlayPlugin may be initialized again in the same assembly load context. A static
        // field would preserve a disposed repository and silently stop its network subscriptions.
        if (repositoryField is null || repositoryField.IsStatic || !repositoryField.IsInitOnly)
        {
            throw new InvalidOperationException(
                $"OverlayPlugin network processor {typeName} does not bind an immutable repository per instance.");
        }
    }
}

static void AssertUltimateExtraLogCompatibility()
{
    var overlayPlugin = typeof(RainbowMage.OverlayPlugin.PluginMain).Assembly;
    Dictionary<string, uint> expectedExtraLogIds = new(StringComparer.Ordinal)
    {
        ["LineActorCastExtra"] = 263,
        ["LineAbilityExtra"] = 264,
        ["LineSpawnNpcExtra"] = 272,
        ["LineActorControlExtra"] = 273,
    };
    foreach (var (typeName, expectedId) in expectedExtraLogIds)
    {
        var processorType = overlayPlugin.GetType(
            $"RainbowMage.OverlayPlugin.NetworkProcessors.{typeName}",
            throwOnError: true)!;
        var actualId = Convert.ToUInt32(
            processorType.GetField(
                    "LogFileLineID",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .GetRawConstantValue());
        if (actualId != expectedId)
        {
            throw new InvalidOperationException(
                $"OverlayPlugin {typeName} line ID changed from {expectedId} to {actualId}.");
        }
    }

    var actorControlType = overlayPlugin.GetType(
        "RainbowMage.OverlayPlugin.NetworkProcessors.LineActorControlExtra",
        throwOnError: true)!;
    var allowedCategories = actorControlType.GetField(
            "AllowedActorControlCategories",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
        .GetValue(null) as Array;
    if (allowedCategories is null ||
        !allowedCategories.Cast<object>().Any(category =>
            string.Equals(category.ToString(), "EObjAnimation", StringComparison.Ordinal)))
    {
        throw new InvalidOperationException(
            "OverlayPlugin no longer emits the EObjAnimation event required by U7b.");
    }

    var halfRoomTrigger = new Regex(
        @"^.{15}\S+ AAA:204:[^:]*:80:4.{7}:[^:]*:[^:]*:(?<baseId>201516[45])",
        RegexOptions.CultureInvariant);
    const string u7bSample =
        "[21:40:07.677] _EObjAnimation AAA:204:40:80:40018959::0:2015164:92:27:15:0";
    if (!halfRoomTrigger.IsMatch(u7bSample))
    {
        throw new InvalidOperationException(
            "The OverlayPlugin AAA compatibility format no longer satisfies U7b's half-room trigger.");
    }
}

static void AssertPostNamazuSemanticPayloads()
{
    var mark = PostNamazuSemanticActions.ParseMark(
        "{\"ActorID\":0xE0000000,\"MarkType\":\"attack8\",\"LocalOnly\":true}");
    if (mark.ActorId != PostNamazuSemanticActions.ClearActorId ||
        mark.ActorName is not null ||
        mark.MarkerIndex != 16 ||
        !mark.LocalOnly)
    {
        throw new InvalidOperationException(
            "PostNamazu hexadecimal ActorID or marker mapping compatibility failed.");
    }

    var waymarks = PostNamazuSemanticActions.ParseWaymarks(
        "{\"LocalOnly\":true,\"A\":{\"X\":1.25,\"Y\":2.5,\"Z\":-3.75,\"Active\":true},\"B\":{}}");
    if (waymarks.Operation != PostNamazuWaymarkOperation.Apply ||
        !waymarks.LocalOnly || waymarks.Updates.Count != 2 ||
        !waymarks.Updates[0].Active || waymarks.Updates[1].Active ||
        waymarks.Updates[0].Position.X != 1.25f ||
        waymarks.Updates[0].Position.Y != 2.5f ||
        waymarks.Updates[0].Position.Z != -3.75f)
    {
        throw new InvalidOperationException("PostNamazu waymark JSON compatibility failed.");
    }

    if (NativePostNamazuBridge.RequiresNativeGameMemory(waymarks) ||
        NativePostNamazuBridge.RequiresNativeGameMemory(
            PostNamazuSemanticActions.ParseWaymarks("clear")) ||
        NativePostNamazuBridge.RequiresNativeGameMemory(
            PostNamazuSemanticActions.ParseWaymarks("reset")) ||
        !NativePostNamazuBridge.RequiresNativeGameMemory(
            PostNamazuSemanticActions.ParseWaymarks(
                "{\"LocalOnly\":false,\"A\":{\"X\":1,\"Y\":2,\"Z\":3,\"Active\":true}}")) ||
        !NativePostNamazuBridge.RequiresNativeGameMemory(
            PostNamazuSemanticActions.ParseWaymarks("save")) ||
        !NativePostNamazuBridge.RequiresNativeGameMemory(
            PostNamazuSemanticActions.ParseWaymarks("load")) ||
        !NativePostNamazuBridge.RequiresNativeGameMemory(
            PostNamazuSemanticActions.ParseWaymarks("public")))
    {
        throw new InvalidOperationException(
            "PostNamazu local/native waymark permission compatibility failed.");
    }

    if (NativePostNamazuBridge.IsPublicWaymarkOperation(waymarks) ||
        !NativePostNamazuBridge.IsPublicWaymarkOperation(
            PostNamazuSemanticActions.ParseWaymarks("public")) ||
        !NativePostNamazuBridge.IsPublicWaymarkOperation(
            PostNamazuSemanticActions.ParseWaymarks(
                "{\"LocalOnly\":false,\"A\":{\"X\":1,\"Y\":2,\"Z\":3,\"Active\":true}}")))
    {
        throw new InvalidOperationException(
            "PostNamazu public waymark combat-guard classification is incorrect.");
    }

    if (PostNamazuSemanticActions.ParseWaymarks("clear").Operation !=
        PostNamazuWaymarkOperation.ClearLocal ||
        PostNamazuSemanticActions.ParseWaymarks("public").Operation !=
        PostNamazuWaymarkOperation.Publicize ||
        PostNamazuSemanticActions.ParseWaymarks("save").Operation !=
        PostNamazuWaymarkOperation.Save ||
        PostNamazuSemanticActions.ParseWaymarks("restore").Operation !=
        PostNamazuWaymarkOperation.Load)
    {
        throw new InvalidOperationException("PostNamazu waymark command compatibility failed.");
    }

    var byName = PostNamazuSemanticActions.ParseMark(
        "{\"Name\":\"Actor Name\",\"MarkType\":\"circle\"}");
    if (byName.ActorId is not null || byName.ActorName != "Actor Name" ||
        byName.MarkerIndex != 11 || byName.LocalOnly)
    {
        throw new InvalidOperationException("PostNamazu name-based marking compatibility failed.");
    }

    var preset = PostNamazuSemanticActions.ParsePreset(
        "{\"Name\":\"Slot 30\",\"MapID\":777,\"A\":{\"X\":1.25,\"Y\":2.5,\"Z\":-3.75,\"Active\":true}}");
    if (preset.Slot != 30 || preset.MapId != 777 || preset.Markers.Count != 8 ||
        !preset.Markers[0].Active || preset.Markers[0].Position.Z != -3.75f ||
        preset.Markers[1].Active || PostNamazuSemanticActions.ParseKeyCode("65") != 65)
    {
        throw new InvalidOperationException("PostNamazu preset/sendkey compatibility failed.");
    }
}

static void AssertPostNamazuSemanticCallSafety()
{
    using var assembly = AssemblyDefinition.ReadAssembly(
        typeof(NativePostNamazuBridge).Assembly.Location);
    var bridge = assembly.MainModule.Types.Single(type =>
        type.FullName == typeof(NativePostNamazuBridge).FullName);
    string[] semanticMethods =
    [
        "ApplyMark",
        "ApplyWaymarks",
        "ApplyPublicWaymark",
        "ApplyPreset",
        "SendCommandAsync",
        "SendKeyCode",
    ];

    foreach (var methodName in semanticMethods)
    {
        var methods = bridge.Methods
            .Where(method => method.Name == methodName && method.HasBody)
            .ToArray();
        if (methods.Length == 0)
        {
            throw new MissingMethodException(bridge.FullName, methodName);
        }

        foreach (var method in methods)
        {
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode == Mono.Cecil.Cil.OpCodes.Calli)
                {
                    throw new InvalidOperationException(
                        $"Semantic PostNamazu action {method.FullName} contains an indirect native call.");
                }

                if (instruction.Operand is MethodReference called &&
                    called.DeclaringType.FullName == bridge.FullName &&
                    called.Name is "Call" or "GetNativeCall")
                {
                    throw new InvalidOperationException(
                        $"Semantic PostNamazu action {method.FullName} reaches unsafe native helper " +
                        $"{called.Name}.");
                }
            }
        }
    }

    var publicWaymark = bridge.Methods.Single(method =>
        method.Name == "ApplyPublicWaymark" && method.HasBody);
    if (!publicWaymark.Body.Instructions.Any(instruction =>
            instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName ==
            "FFXIVClientStructs.FFXIV.Client.Game.GameMain" &&
            called.Name == "ExecuteCommand"))
    {
        throw new InvalidOperationException(
            "Public waymarks are not routed through GameMain.ExecuteCommand.");
    }
}

internal sealed class SerializerProbe
{
    public string Name { get; set; } = string.Empty;

    public int Count { get; set; }
}
