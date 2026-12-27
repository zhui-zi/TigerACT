using System.Diagnostics;
using System.Text.Json;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    async Task ValidateLegacyPluginsLoadOutOfProcessAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        await AddFieldInstanceFixtureAsync();
        var (host, pipe, session) = await StartConnectedHostAsync(
            loadPlugins: true,
            faultInjection: true);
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
                    new HostHello("test", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]),
                    "legacy-hello"),
                CancellationToken.None);
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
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
                                ["triggernometry"] =
                                [
                                    "ReadCombatLogs",
                                    "ReadLocalConfiguration",
                                    "TextToSpeech",
                                    "Clipboard",
                                    "HighRiskScript",
                                ],
                                ["postnamazu"] =
                                [
                                    "ReadCombatLogs",
                                    "ReadLocalConfiguration",
                                    "Clipboard",
                                    "NetworkRequest",
                                    "GameCommand",
                                ],
                            },
                            ["triggernometry", "postnamazu"]),
                        "legacy-permissions"),
                    CancellationToken.None);
                // Reproduce the real startup race: combat may arrive before both plugin
                // initialization and the first zone, but neither state may be discarded.
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        3,
                        HostMessageTypes.CombatStarted,
                        HostMessagePriority.Critical,
                        new HostCombatEvent(true, DateTimeOffset.UtcNow)),
                    CancellationToken.None);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        4,
                        HostMessageTypes.ZoneChanged,
                        HostMessagePriority.Critical,
                        new HostZoneEvent(1, "Host Smoke Zone", DateTimeOffset.UtcNow)),
                    CancellationToken.None);
                var healthEnvelope = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90);
                var health = healthEnvelope.Payload.Deserialize<HostHealth>()
                             ?? throw new InvalidDataException("Host returned no plugin health.");
                Assert(
                    health.State == "plugins.ready",
                    $"Legacy plugin runtime did not become ready: {health.Detail}");
                // Keep the early combat and zone race. A live log sent before a cold start
                // may legitimately expire in the two-second startup buffer.
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        5,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.9000000+08:00|0000|ACTCOMPAT_ZONE_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                var clientSequence = 6L;
                await ReadAndCompleteExpectedTtsSetAsync(
                    "ACTCOMPAT_COMBAT_START",
                    "ACTCOMPAT_ZONE_MATCH");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.CombatEnded,
                        HostMessagePriority.Critical,
                        new HostCombatEvent(false, DateTimeOffset.UtcNow)),
                    CancellationToken.None);
                await ReadAndCompleteExpectedTtsAsync("ACTCOMPAT_COMBAT_END");
                await HostFrameCodec.WriteAsync(pipe.Writer, HostEnvelope.Create(
                    session, clientSequence++, HostMessageTypes.FieldInstance, HostMessagePriority.Data,
                    new HostFieldInstance(1346, 42, 0, DateTimeOffset.UtcNow)), CancellationToken.None);
                await HostFrameCodec.WriteAsync(pipe.Writer, HostEnvelope.Create(
                    session, clientSequence++, HostMessageTypes.ZoneChanged, HostMessagePriority.Data,
                    new HostZoneEvent(1346, "Field Smoke Zone", DateTimeOffset.UtcNow)), CancellationToken.None);
                await ReadAndCompleteExpectedTtsAsync("ACTCOMPAT_FIELD_7b:42:0");
                await HostFrameCodec.WriteAsync(pipe.Writer, HostEnvelope.Create(
                    session, clientSequence++, HostMessageTypes.ZoneChanged, HostMessagePriority.Data,
                    new HostZoneEvent(1, "Host Smoke Zone", DateTimeOffset.UtcNow)), CancellationToken.None);
                ValidateTriggernometryLaunchProcessPatch();
                var persistedConfiguration = new System.Xml.XmlDocument();
                persistedConfiguration.Load(Path.Combine(
                    configRoot!,
                    "Config",
                    "Triggernometry.config.xml"));
                var persistedRoot = persistedConfiguration.DocumentElement
                                    ?? throw new InvalidDataException(
                                        "Triggernometry persisted configuration has no root element.");
                Assert(
                    persistedRoot.GetAttribute("PreviousNotifiedPluginVersion") == FileVersionInfo.GetVersionInfo(triggernometryAssembly!).FileVersion &&
                    persistedRoot.GetAttribute("PluginVersion") == FileVersionInfo.GetVersionInfo(triggernometryAssembly!).FileVersion,
                    "Triggernometry did not persist its acknowledged version state during startup.");
                var httpPayload = await WaitForPostNamazuListenerAsync();
                Assert(
                    httpPayload == "ACTCOMPAT_HTTP_BRIDGE",
                    $"PostNamazu loopback HTTP endpoint returned '{httpPayload}'.");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.FfxivEntities,
                        HostMessagePriority.State,
                        CreateTestFfxivSnapshot()),
                    CancellationToken.None);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.0000000+08:00|0000|ACTCOMPAT_SMOKE_LINE|",
                                false),
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.1000000+08:00|0038||echo test <se.10>|",
                                false,
                                "2026-07-31 00:00:00.100 00:0038::echo test <se.10>"),
                        }),
                    CancellationToken.None);
                var ttsRequests = new List<(string CorrelationId, HostCommandRequest Request)>();
                while (ttsRequests.Count < 3)
                {
                    var requestEnvelope = await ReadTriggerCommandAsync(pipe);
                    var request = requestEnvelope.Payload.Deserialize<HostCommandRequest>()
                                  ?? throw new InvalidDataException(
                                      "Triggernometry sent an invalid TTS request.");
                    Assert(
                        request.PluginId == "triggernometry" && request.Command == "tts",
                        "Triggernometry closed-loop request did not retain plugin identity and TTS semantics.");
                    Assert(
                        !string.IsNullOrWhiteSpace(requestEnvelope.CorrelationId),
                        "Triggernometry TTS request had no correlation identifier.");
                    ttsRequests.Add((requestEnvelope.CorrelationId!, request));
                }

                var ttsTexts = ttsRequests
                    .Select(item => item.Request.Arguments["text"])
                    .ToHashSet(StringComparer.Ordinal);
                Assert(
                    ttsTexts.SetEquals([
                        "ACTCOMPAT_LOG_MATCH",
                        "ACTCOMPAT_NETWORK_MATCH",
                        "ACTCOMPAT_LEGACY_ECHO_MATCH",
                    ]),
                    "Triggernometry did not complete standard-log, ACT-legacy-log, and FFXIV-network-equivalent regex/TTS paths.");
                foreach (var request in ttsRequests)
                {
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.CommandResult,
                            HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "smoke"),
                            request.CorrelationId),
                        CancellationToken.None);
                }

                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.5000000+08:00|0000|ACTCOMPAT_SCRIPT_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await WaitForProcessOutputAsync(
                    host,
                    "ACTCOMPAT_SCRIPT_REFERENCE_OK",
                    TimeSpan.FromSeconds(15));
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.6250000+08:00|0000|ACTCOMPAT_OVERLAY_HANDLER_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                var overlayEnvelope = await ReadTriggerCommandAsync(pipe);
                var overlayRequest = overlayEnvelope.Payload.Deserialize<HostCommandRequest>()
                                     ?? throw new InvalidDataException(
                                         "Triggernometry sent an invalid OverlayPlugin request.");
                Assert(
                    overlayRequest.PluginId == "triggernometry" &&
                    overlayRequest.Command == "triggernometry.overlay" &&
                    overlayRequest.Arguments.TryGetValue("payload", out var overlayPayload) &&
                    overlayPayload.Contains("\"call\":\"getLanguage\"", StringComparison.Ordinal),
                    "Triggernometry OverlayPlugin handler call did not retain its JSON semantics.");
                Assert(
                    !string.IsNullOrWhiteSpace(overlayEnvelope.CorrelationId),
                    "Triggernometry OverlayPlugin request had no correlation identifier.");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.CommandResult,
                        HostMessagePriority.Control,
                        new HostCommandResult(
                            true,
                            "completed",
                            "{\"language\":\"ACTCOMPAT_OVERLAY_OK\"}"),
                        overlayEnvelope.CorrelationId),
                    CancellationToken.None);
                await WaitForProcessOutputAsync(
                    host,
                    "ACTCOMPAT_OVERLAY_HANDLER_OK:ACTCOMPAT_OVERLAY_OK",
                    TimeSpan.FromSeconds(15));
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.7000000+08:00|0000|ACTCOMPAT_PLUGIN_ORDER_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await WaitForProcessOutputAsync(
                    host,
                    "ACTCOMPAT_PLUGIN_ORDER:FFXIV_ACT_Plugin.dll>OverlayPlugin.dll>Triggernometry.dll>PostNamazu.dll",
                    TimeSpan.FromSeconds(15));
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:00.7500000+08:00|0000|ACTCOMPAT_PICTO_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await ReadAndCompleteExpectedPostNamazuAsync(
                    "postnamazu.pictoact",
                    "Omen: Rect",
                    "Delay: 2.5",
                    "Angle: 0 + pi/2",
                    "Pos: 1.25, -3.75, 2.5");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:01.5000000+08:00|0000|ACTCOMPAT_MARK_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await ReadAndCompleteExpectedPostNamazuAsync(
                    "postnamazu.mark",
                    "\"ActorID\":\"0x10001234\"");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:01.7500000+08:00|0000|ACTCOMPAT_PLACE_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await ReadAndCompleteExpectedPostNamazuAsync(
                    "postnamazu.place",
                    "\"X\":1.25,\"Y\":2.5,\"Z\":-3.75");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:02.0000000+08:00|0000|ACTCOMPAT_PRESET_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await ReadAndCompleteExpectedPostNamazuAsync(
                    "postnamazu.preset",
                    "\"Name\":\"Slot 30\"",
                    "\"MapID\":777");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:02.2500000+08:00|0000|ACTCOMPAT_SENDKEY_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await ReadAndCompleteExpectedPostNamazuAsync(
                    "postnamazu.sendkey",
                    "65");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.LogBatch,
                        HostMessagePriority.Data,
                        new[]
                        {
                            new HostLogEvent(
                                DateTimeOffset.UtcNow,
                                "00|2026-07-31T00:00:02.5000000+08:00|0000|ACTCOMPAT_QUEUE_LINE|",
                                false),
                        }),
                    CancellationToken.None);
                await ReadAndCompleteExpectedPostNamazuCommandAsync("//e ACTCOMPAT_QUEUE");
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.PluginInvoke,
                        HostMessagePriority.Control,
                        new HostPluginInvocation(
                            "postnamazu",
                            "overlay",
                            new Dictionary<string, string>
                            {
                                ["command"] = "NamazuLog",
                                ["payload"] = "ACTCOMPAT_OVERLAY_BRIDGE",
                            })),
                    CancellationToken.None);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.Shutdown,
                        HostMessagePriority.Control,
                        new HostHealth("stopping", "legacy test", DateTimeOffset.UtcNow),
                        "legacy-shutdown"),
                    CancellationToken.None);
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var (output, errors) = ReadProcessLog(host);
                Assert(
                    output.Contains(
                        "Legacy plugin 'triggernometry' loaded out-of-process.",
                        StringComparison.Ordinal),
                    $"Triggernometry did not load out-of-process." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "Triggernometry startup update check delegated to the managed bundled-plugin updater.",
                        StringComparison.Ordinal),
                    "Triggernometry still ran its competing startup self-update check." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains("ACTCOMPAT_SCRIPT_REFERENCE_OK", StringComparison.Ordinal),
                    "Triggernometry could not compile and execute a C# action that references its " +
                    $"own assembly.{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "Triggernometry PictoACT callback registered through the game-side drawing broker.",
                        StringComparison.Ordinal),
                    "Triggernometry did not register PictoACT automatically during normal startup." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "OverlayPlugin compatibility identity registered before Triggernometry.",
                        StringComparison.Ordinal),
                    "OverlayPlugin compatibility identity was not registered in ACT plugin order." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "PostNamazu GreyMagic EventWaitHandle ACL compatibility shim loaded.",
                        StringComparison.Ordinal),
                    "PostNamazu GreyMagic compatibility shim was not loaded." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "ACTCOMPAT_OVERLAY_HANDLER_OK:ACTCOMPAT_OVERLAY_OK",
                        StringComparison.Ordinal),
                    "Triggernometry OverlayPlugin handler response did not close the Host IPC loop." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "ACTCOMPAT_PLUGIN_ORDER:FFXIV_ACT_Plugin.dll>OverlayPlugin.dll>Triggernometry.dll>PostNamazu.dll",
                        StringComparison.Ordinal),
                    "ACT plugin list order did not match Triggernometry's required first three entries." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    !output.Contains("OverlayPlugin not found", StringComparison.OrdinalIgnoreCase) &&
                    !errors.Contains("OverlayPlugin not found", StringComparison.OrdinalIgnoreCase) &&
                    !output.Contains("ReflectionNotFoundException", StringComparison.Ordinal) &&
                    !errors.Contains("ReflectionNotFoundException", StringComparison.Ordinal),
                    "Triggernometry still reported the removed in-process OverlayPlugin reflection path." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    !output.Contains("ICombatantMemory", StringComparison.Ordinal) &&
                    !errors.Contains("ICombatantMemory", StringComparison.Ordinal),
                    "Triggernometry still probed the obsolete OverlayPlugin combatant-memory shape." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains("Legacy plugin 'postnamazu' loaded out-of-process.", StringComparison.Ordinal),
                    $"PostNamazu did not load out-of-process.{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "PostNamazu HTTP listener started:",
                        StringComparison.Ordinal) &&
                    output.Contains($":{postNamazuSmokePort}/", StringComparison.Ordinal),
                    $"PostNamazu did not start its configured HTTP listener." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "PostNamazu selected the cross-process game-side OverlayPlugin adapter.",
                        StringComparison.Ordinal),
                    $"PostNamazu did not select the real cross-process OverlayPlugin adapter." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                Assert(
                    output.Contains(
                        "Invoked legacy plugin 'postnamazu' action 'overlay'.",
                        StringComparison.Ordinal),
                    $"PostNamazu OverlayPlugin invocation did not cross the Host boundary." +
                    $"{Environment.NewLine}{output}{Environment.NewLine}{errors}");
                async Task ReadAndCompleteExpectedTtsAsync(string expectedText)
                {
                    var envelope = await ReadTriggerCommandAsync(pipe);
                    var request = envelope.Payload.Deserialize<HostCommandRequest>()
                                  ?? throw new InvalidDataException(
                                      "Triggernometry sent an invalid TTS request.");
                    Assert(
                        request.PluginId == "triggernometry" &&
                        request.Command == "tts" &&
                        request.Arguments.TryGetValue("text", out var text) &&
                        text == expectedText,
                        $"Expected Triggernometry TTS '{expectedText}', received " +
                        $"'{request.Arguments.GetValueOrDefault("text", "<missing>")}'.");
                    Assert(
                        !string.IsNullOrWhiteSpace(envelope.CorrelationId),
                        "Triggernometry TTS request had no correlation identifier.");
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.CommandResult,
                            HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "smoke"),
                            envelope.CorrelationId),
                        CancellationToken.None);
                }

                async Task ReadAndCompleteExpectedTtsSetAsync(params string[] expectedTexts)
                {
                    var receivedTexts = new HashSet<string>(StringComparer.Ordinal);
                    for (var index = 0; index < expectedTexts.Length; index++)
                    {
                        var envelope = await ReadTriggerCommandAsync(pipe);
                        var request = envelope.Payload.Deserialize<HostCommandRequest>()
                                      ?? throw new InvalidDataException(
                                          "Triggernometry sent an invalid TTS request.");
                        var receivedText = request.Arguments.GetValueOrDefault("text");
                        Assert(
                            request.PluginId == "triggernometry" &&
                            request.Command == "tts" &&
                            receivedText is not null,
                            "Triggernometry startup replay sent a non-TTS command.");
                        receivedTexts.Add(receivedText!);
                        Assert(
                            !string.IsNullOrWhiteSpace(envelope.CorrelationId),
                            "Triggernometry TTS request had no correlation identifier.");
                        await HostFrameCodec.WriteAsync(
                            pipe.Writer,
                            HostEnvelope.Create(
                                session,
                                clientSequence++,
                                HostMessageTypes.CommandResult,
                                HostMessagePriority.Control,
                                new HostCommandResult(true, "completed", "smoke"),
                                envelope.CorrelationId),
                            CancellationToken.None);
                    }

                    Assert(
                        receivedTexts.SetEquals(expectedTexts),
                        $"Triggernometry startup replay expected [{string.Join(", ", expectedTexts)}], " +
                        $"received [{string.Join(", ", receivedTexts)}].");
                }

                async Task ReadAndCompleteExpectedPostNamazuAsync(
                    string expectedAction,
                    params string[] expectedPayloadFragments)
                {
                    var envelope = await ReadTriggerCommandAsync(pipe);
                    var request = envelope.Payload.Deserialize<HostCommandRequest>()
                                  ?? throw new InvalidDataException(
                                      "PostNamazu sent an invalid semantic request.");
                    Assert(
                        request.PluginId == "postnamazu" &&
                        request.Command == expectedAction &&
                        request.Arguments.TryGetValue("payload", out var payload) &&
                        expectedPayloadFragments.All(fragment =>
                            payload.Contains(fragment, StringComparison.Ordinal)),
                        $"Expected PostNamazu semantic action '{expectedAction}' with payload " +
                        $"fragments [{string.Join(", ", expectedPayloadFragments)}].");
                    Assert(
                        !string.IsNullOrWhiteSpace(envelope.CorrelationId),
                        "PostNamazu semantic request had no correlation identifier.");
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.CommandResult,
                            HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "smoke"),
                            envelope.CorrelationId),
                        CancellationToken.None);
                }

                async Task ReadAndCompleteExpectedPostNamazuCommandAsync(string expectedText)
                {
                    var envelope = await ReadTriggerCommandAsync(pipe);
                    var request = envelope.Payload.Deserialize<HostCommandRequest>()
                                  ?? throw new InvalidDataException(
                                      "PostNamazu sent an invalid command request.");
                    Assert(
                        request.PluginId == "postnamazu" &&
                        request.Command == "postnamazu.chat" &&
                        request.Arguments.TryGetValue("text", out var text) &&
                        text == expectedText,
                        $"Expected queued PostNamazu command '{expectedText}'.");
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.CommandResult,
                            HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "smoke"),
                            envelope.CorrelationId),
                        CancellationToken.None);
                }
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
                    $"External legacy plugin Host test failed.{Environment.NewLine}" +
                    $"stdout:{Environment.NewLine}{output}{Environment.NewLine}" +
                    $"stderr:{Environment.NewLine}{errors}",
                    ex);
            }
        }
    }
}
