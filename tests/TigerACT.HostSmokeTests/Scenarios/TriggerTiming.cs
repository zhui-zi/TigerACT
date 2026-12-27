using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    async Task ValidateTriggernometryEntityTimingProbeAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        var (host, pipe, session) = await StartConnectedHostAsync(
            loadPlugins: true,
            faultInjection: true);
        await using (pipe)
        using (host)
        {
            try
            {
                _ = await ReadWithTimeoutAsync(pipe);
                var clientSequence = 1L;
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.Hello,
                        HostMessagePriority.Control,
                        new HostHello("entity-timing-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion])),
                    CancellationToken.None);
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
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
                        "entity-timing-permissions"),
                    CancellationToken.None);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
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

                HostFfxivEntitySnapshot? latestFullSnapshot = null;
                async Task PublishSnapshotAsync(bool includeTarget)
                {
                    latestFullSnapshot = CreateTestFfxivSnapshot(includeTarget);
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.FfxivEntities,
                            HostMessagePriority.State,
                            latestFullSnapshot),
                        CancellationToken.None);
                }

                async Task PublishTargetDeltaAsync()
                {
                    var baseline = latestFullSnapshot
                                   ?? throw new InvalidOperationException(
                                       "Entity timing delta has no full baseline.");
                    var current = CreateTestFfxivSnapshot(includeTarget: true);
                    var target = current.Combatants.Single(combatant => combatant.Id == 0x10005678);
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.FfxivEntityDelta,
                            HostMessagePriority.State,
                            new HostFfxivEntityDelta(
                                current.TerritoryId,
                                current.CurrentPlayerId,
                                baseline.Timestamp,
                                current.Timestamp,
                                [target],
                                [])),
                        CancellationToken.None);
                }

                async Task PublishProbeLogAsync(string text)
                {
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
                                    $"00|2026-08-20T00:00:00.0000000+08:00|0000|{text}|",
                                    false),
                            }),
                        CancellationToken.None);
                }

                async Task CompleteCommandAsync(HostEnvelope envelope)
                {
                    Assert(
                        !string.IsNullOrWhiteSpace(envelope.CorrelationId),
                        "Entity timing probe received a command without a correlation identifier.");
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.CommandResult,
                            HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "entity-timing-probe"),
                            envelope.CorrelationId),
                        CancellationToken.None);
                }

                async Task<(int Creates, int Changes)> ReadScenarioAsync(string mode)
                {
                    var creates = 0;
                    var changes = 0;
                    for (var commandIndex = 0; commandIndex < 100; commandIndex++)
                    {
                        var envelope = await ReadTriggerCommandAsync(pipe);
                        var request = envelope.Payload.Deserialize<HostCommandRequest>()
                                      ?? throw new InvalidDataException(
                                          "Entity timing probe received an invalid command request.");
                        var hasPayload = request.Arguments.TryGetValue("payload", out var payload);
                        Assert(
                            request.PluginId == "postnamazu" &&
                            request.Command == "postnamazu.pictoact" &&
                            hasPayload && payload is not null,
                            "Entity timing probe received an unexpected command.");
                        payload ??= string.Empty;

                        await CompleteCommandAsync(envelope);
                        if (payload.Contains($"Tag: ACTCOMPAT_ENTITY_{mode}_DONE", StringComparison.Ordinal))
                        {
                            return (creates, changes);
                        }

                        if (!payload.Contains($"Tag: ACTCOMPAT_ENTITY_{mode}_10005678", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (payload.Contains("Action: Change", StringComparison.Ordinal))
                        {
                            changes++;
                            Assert(
                                payload.Contains("Pos: 91.25, 108.75, 0", StringComparison.Ordinal),
                                $"Entity coordinates were not mapped to ACT's X/Y ground plane: {payload}");
                            // Heading is consumed by facing-sensitive trigger packs independently
                            // of XY, so verify it survives the same real Triggernometry expression path.
                            Assert(
                                payload.Contains("Theta: 1.5", StringComparison.Ordinal),
                                $"Entity heading was not exposed through Triggernometry: {payload}");
                            Assert(
                                payload.Contains("PlayerHeading: 0.5", StringComparison.Ordinal) &&
                                payload.Contains("PlayerAddress: 305419896", StringComparison.Ordinal),
                                $"P3 player heading/address inputs were not exposed through Triggernometry: {payload}");
                        }
                        else
                        {
                            creates++;
                        }
                    }

                    throw new InvalidOperationException(
                        $"Entity timing probe did not reach the {mode} completion marker.");
                }

                await PublishSnapshotAsync(includeTarget: true);
                await PublishProbeLogAsync("ACTCOMPAT_ENTITY_ACTUAL:10005678");
                var present = await ReadScenarioAsync("ACTUAL");

                await PublishSnapshotAsync(includeTarget: false);
                await PublishProbeLogAsync("ACTCOMPAT_ENTITY_ACTUAL:10005678");
                var firstActualCommand = await ReadTriggerCommandAsync(pipe);
                var firstActualRequest = firstActualCommand.Payload.Deserialize<HostCommandRequest>()
                                         ?? throw new InvalidDataException(
                                             "Delayed actual-chain probe received an invalid command.");
                Assert(
                    firstActualRequest.Arguments.GetValueOrDefault("payload")?.Contains(
                        "Tag: ACTCOMPAT_ENTITY_ACTUAL_10005678",
                        StringComparison.Ordinal) == true,
                    "Delayed actual-chain probe did not create its initial unpositioned drawing.");
                await CompleteCommandAsync(firstActualCommand);
                // Waiting here reproduces the entity-late race that previously ended the loop before
                // the next game-side update could expose the target.
                await Task.Delay(50);
                await PublishTargetDeltaAsync();
                var delayedActual = await ReadScenarioAsync("ACTUAL");

                await PublishSnapshotAsync(includeTarget: false);
                await PublishProbeLogAsync("ACTCOMPAT_ENTITY_RETRY:10005678");
                var firstRetryCommand = await ReadTriggerCommandAsync(pipe);
                var firstRetryRequest = firstRetryCommand.Payload.Deserialize<HostCommandRequest>()
                                        ?? throw new InvalidDataException(
                                            "Delayed retry-chain probe received an invalid command.");
                Assert(
                    firstRetryRequest.Arguments.GetValueOrDefault("payload")?.Contains(
                        "Tag: ACTCOMPAT_ENTITY_RETRY_10005678",
                        StringComparison.Ordinal) == true,
                    "Delayed retry-chain probe did not create its initial unpositioned drawing.");
                await CompleteCommandAsync(firstRetryCommand);
                await Task.Delay(50);
                await PublishTargetDeltaAsync();
                var delayedRetry = await ReadScenarioAsync("RETRY");

                Assert(
                    present.Creates == 1 && present.Changes > 0,
                    $"An entity present before activation was not resolved: create={present.Creates}, change={present.Changes}.");
                Assert(
                    delayedRetry.Changes > 0,
                    "Triggernometry did not observe a later DACT entity delta from inside an active loop.");
                Assert(
                    delayedActual.Changes > 0,
                    "The targeted U6b P1 compatibility patch did not recover an entity-late loop.");

                Console.WriteLine(
                    "TRIGGERNOMETRY_ENTITY_TIMING_RESULT=FIXED; " +
                    $"present(create={present.Creates},change={present.Changes}); " +
                    $"actual-delayed(change={delayedActual.Changes}); " +
                    $"retry-delayed(change={delayedRetry.Changes})");

                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.Shutdown,
                        HostMessagePriority.Control,
                        new HostHealth("stopping", "entity timing probe", DateTimeOffset.UtcNow),
                        "entity-timing-shutdown"),
                    CancellationToken.None);
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                var (output, error) = processLogs.TryGetValue(host.Id, out var log)
                    ? log.Snapshot()
                    : (string.Empty, string.Empty);
                Console.Error.WriteLine(
                    $"Entity timing Host output:{Environment.NewLine}{output}" +
                    $"{Environment.NewLine}Entity timing Host errors:{Environment.NewLine}{error}");
                throw;
            }
            finally
            {
                if (!host.HasExited)
                {
                    host.Kill(entireProcessTree: true);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }

    async Task ValidateTriggernometryTimingProbeAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        // Only the timing triggers are loaded, so no other closed-loop probe can add TTS noise.
        var timingConfiguration = $$$"""
            <?xml version="1.0" encoding="utf-8"?>
            <Configuration DebugLevel="Verbose" LogNormalEvents="false" FfxivLogNetwork="false" ShowWelcome="false" WarnAdmin="true" UpdateNotifications="Yes" UpdateCheckMethod="External" UpdateExternalChannelUrl="http://127.0.0.1:1/should-not-run.xml" StartupTriggerType="Trigger" StartupTriggerId="00000000-0000-0000-0000-000000000000" TtsMethod="ACT" StartEndpointOnLaunch="false" AutosaveEnabled="false" Language="English (en)" PreviousNotifiedPluginVersion="{{{TriggernometryVersion}}}" PluginVersion="2.1.1.2">
              <Root Id="2f6f2d0e-7a3e-4f71-9c0e-4d7f7d3c1a10" Enabled="true" Name="Timing probe">
                <Triggers>
                  <Trigger Enabled="true" Id="9d0c3b1e-0f5a-4f0f-8a64-1f2b9a6c0b01" Name="Refire window in game time" RegularExpression="ACTCOMPAT_REFIRE_(?&lt;n&gt;\d+)" Source="Log" PeriodRefire="Deny" RefirePeriodExpression="1000">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_REFIRE_FIRED_${n}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="9d0c3b1e-0f5a-4f0f-8a64-1f2b9a6c0b02" Name="Probe sentinel" RegularExpression="ACTCOMPAT_SENTINEL_(?&lt;n&gt;\d+)" Source="Log">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_SENTINEL_${n}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="9d0c3b1e-0f5a-4f0f-8a64-1f2b9a6c0b03" Name="Startup replay" RegularExpression="ACTCOMPAT_REPLAY_STALE" Source="Log">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_REPLAY_STALE" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="9d0c3b1e-0f5a-4f0f-8a64-1f2b9a6c0b04" Name="Entity referenced before its snapshot" RegularExpression="14:(?&lt;id&gt;4[0-9A-F]{7}):ACTCOMPAT_SPAWN:" Source="Log">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_SPAWN_SEEN">
                        <Condition Enabled="true" Grouping="Or">
                          <ConditionSingle Enabled="true" ExpressionL="${_entity[${id}].Exist}" ExpressionTypeL="String" ExpressionR="1" ExpressionTypeR="String" ConditionType="StringEqualCase" />
                        </Condition>
                      </Action>
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="9d0c3b1e-0f5a-4f0f-8a64-1f2b9a6c0b05" Name="Delay under a skewed packet clock" RegularExpression="ACTCOMPAT_DELAY_START" Source="Log">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" ExecutionDelayExpression="2000" UseTTSTextExpression="ACTCOMPAT_DELAY_FIRED" />
                    </Actions>
                  </Trigger>
                </Triggers>
              </Root>
              <RepositoryRoot Name="Remote triggers" Enabled="true">
                <Repositories />
              </RepositoryRoot>
            </Configuration>
            """;
        await File.WriteAllTextAsync(
            Path.Combine(configRoot!, "Config", "Triggernometry.config.xml"),
            timingConfiguration.Trim());
        var timingPluginRoot = Path.Combine(configRoot!, "timing-plugins");
        foreach (var bundled in new[] { "triggernometry" })
        {
            var source = Path.Combine(pluginRoot!, bundled);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(timingPluginRoot, bundled, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        var (host, pipe, session) = await StartConnectedHostAsync(
            loadPlugins: true,
            faultInjection: true,
            pluginRootOverride: timingPluginRoot);
        await using (pipe)
        using (host)
        {
            try
            {
                _ = await ReadWithTimeoutAsync(pipe);
                var clientSequence = 1L;
                async Task SendAsync<T>(string type, HostMessagePriority priority, T payload, string? correlationId = null)
                    => await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(session, clientSequence++, type, priority, payload, correlationId),
                        CancellationToken.None);

                // ACT and network forms carry the same game-side event time, as DACT publishes them.
                HostLogEvent Line(string text, DateTimeOffset at)
                    => new(
                        at,
                        $"00|{at.ToLocalTime():yyyy-MM-ddTHH:mm:ss.fffffffzzz}|0000|{text}|",
                        false,
                        $"[{at.ToLocalTime():HH:mm:ss.fff}] 0 00:0000:{text}");
                Task SendLinesAsync(params HostLogEvent[] lines)
                {
                    Console.WriteLine($"TIMING_PROBE_SEND {DateTime.Now:HH:mm:ss.fff} {string.Join(",", lines.Select(line => line.ActLine))}");
                    return SendAsync(HostMessageTypes.LogBatch, HostMessagePriority.Data, lines);
                }

                var spoken = new List<string>();
                async Task<HostEnvelope> ReadRecordingAsync(Func<HostEnvelope, bool> done)
                {
                    // Heartbeats arrive once per second, so this bounds each stage to about a minute.
                    for (var index = 0; index < 60; index++)
                    {
                        var envelope = await ReadWithTimeoutAsync(pipe);
                        if (envelope.Type == HostMessageTypes.CommandRequest &&
                            envelope.Payload.Deserialize<HostCommandRequest>() is { Command: "tts" } request)
                        {
                            spoken.Add(request.Arguments.GetValueOrDefault("text") ?? string.Empty);
                            Console.WriteLine($"TIMING_PROBE_TTS {DateTime.Now:HH:mm:ss.fff} {spoken[^1]}");
                            await SendAsync(
                                HostMessageTypes.CommandResult,
                                HostMessagePriority.Control,
                                new HostCommandResult(true, "completed", "timing-probe"),
                                envelope.CorrelationId);
                        }

                        if (done(envelope))
                        {
                            return envelope;
                        }
                    }

                    throw new InvalidOperationException(
                        $"Timing probe did not observe its expected frame; spoken=[{string.Join(",", spoken)}].");
                }

                async Task<List<string>> SpeakUntilSentinelAsync(int sentinel)
                {
                    var start = spoken.Count;
                    var marker = $"ACTCOMPAT_SENTINEL_{sentinel}";
                    await SendLinesAsync(Line(marker, DateTimeOffset.Now));
                    await ReadRecordingAsync(_ => spoken.Count > start && spoken[^1] == marker);
                    var stage = spoken.Skip(start).ToList();
                    Console.WriteLine($"TIMING_PROBE_STAGE {sentinel}: [{string.Join(",", stage)}]");
                    return stage;
                }

                await SendAsync(
                    HostMessageTypes.Hello,
                    HostMessagePriority.Control,
                    new HostHello("timing-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                await SendAsync(
                    HostMessageTypes.Permissions,
                    HostMessagePriority.Control,
                    new HostPermissionSnapshot(
                        new Dictionary<string, IReadOnlyList<string>>
                        {
                            ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration", "TextToSpeech"],
                        },
                        ["triggernometry"]),
                    "timing-permissions");
                await SendAsync(
                    HostMessageTypes.ZoneChanged,
                    HostMessagePriority.Critical,
                    new HostZoneEvent(1, "Host Smoke Zone", DateTimeOffset.UtcNow));
                var baseline = CreateTestFfxivSnapshot();
                await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State, baseline);

                // 4. A line received while plugins start is buffered; one minute later it is
                // no longer a valid callout and must not be replayed as if it just happened.
                await SendLinesAsync(Line("ACTCOMPAT_REPLAY_STALE", DateTimeOffset.Now.AddSeconds(-60)));
                var health = (await ReadRecordingAsync(envelope => envelope.Type == HostMessageTypes.Health))
                    .Payload.Deserialize<HostHealth>();
                Assert(
                    health?.State == "plugins.ready",
                    $"Timing probe plugins did not become ready: {health?.Detail}");
                await SpeakUntilSentinelAsync(0);

                // 3a. Two refire-denied events 1.5 s apart in game time arrive in one burst.
                var origin = DateTimeOffset.Now.AddSeconds(-10);
                await SendLinesAsync(
                    Line("ACTCOMPAT_REFIRE_1", origin),
                    Line("ACTCOMPAT_REFIRE_2", origin.AddMilliseconds(1_500)));
                await SpeakUntilSentinelAsync(1);

                // 3b. Two events 300 ms apart in game time arrive 1.2 s apart (a Host stall).
                await Task.Delay(1_500);
                await SendLinesAsync(Line("ACTCOMPAT_REFIRE_3", origin.AddSeconds(5)));
                await Task.Delay(1_200);
                await SendLinesAsync(Line("ACTCOMPAT_REFIRE_4", origin.AddMilliseconds(5_300)));
                await SpeakUntilSentinelAsync(2);

                // 2. The game logs an actor one frame before its snapshot reaches the Host: a cast by a
                // boss that has just spawned. It has to be a real actor field (StartsCasting's caster);
                // the wait no longer reads IDs out of arbitrary fields such as chat text.
                var spawnAt = DateTimeOffset.Now;
                await SendLinesAsync(new HostLogEvent(
                    spawnAt,
                    $"20|{spawnAt.ToLocalTime():yyyy-MM-ddTHH:mm:ss.fffffffzzz}|40001234|ACTCOMPAT_SPAWN|9C1A|Mechanic|10005678|Player|4.70|",
                    false,
                    $"[{spawnAt.ToLocalTime():HH:mm:ss.fff}] 20 14:40001234:ACTCOMPAT_SPAWN:9C1A:Mechanic:10005678:Player:4.70:"));
                await Task.Delay(80);
                var spawned = CreateTestFfxivSnapshot(includeTarget: true).Combatants
                    .Single(combatant => combatant.Id == 0x10005678) with { Id = 0x40001234 };
                await SendAsync(
                    HostMessageTypes.FfxivEntityDelta,
                    HostMessagePriority.State,
                    new HostFfxivEntityDelta(
                        baseline.TerritoryId,
                        baseline.CurrentPlayerId,
                        baseline.Timestamp,
                        DateTimeOffset.UtcNow,
                        [spawned],
                        []));
                await SpeakUntilSentinelAsync(3);

                // 5. A Host clock 8.5 s ahead of the game server: packet lines carry whole-millisecond
                // server time and arrive looking 8.5 s old. Runs last, since the learned offset is
                // process-wide. A 2 s action delay must still wait instead of firing on arrival.
                DateTimeOffset ServerNow()
                {
                    var at = DateTimeOffset.Now.AddMilliseconds(-8_500);
                    return at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMillisecond));
                }

                HostLogEvent Packet(string text, DateTimeOffset at)
                    => new(
                        at,
                        $"21|{at.ToLocalTime():yyyy-MM-ddTHH:mm:ss.fffffffzzz}|10005678|Probe|07|Attack|10001234|Player|{text}|",
                        false,
                        $"[{at.ToLocalTime():HH:mm:ss.fff}] 21 15:10005678:Probe:07:Attack:10001234:Player:{text}:");
                await SendLinesAsync(Packet("ACTCOMPAT_CLOCK", ServerNow()));
                await Task.Delay(100);
                var delaySentAt = DateTime.UtcNow;
                await SendLinesAsync(Packet("ACTCOMPAT_DELAY_START", ServerNow()));
                await ReadRecordingAsync(_ => spoken.Contains("ACTCOMPAT_DELAY_FIRED"));
                var delayElapsed = DateTime.UtcNow - delaySentAt;

                // Actions due at past game times and the sentinel's action can leave TN in either
                // order within a millisecond, so count each trigger by name after a final drain.
                var drainUntil = DateTime.UtcNow.AddSeconds(1.5);
                await ReadRecordingAsync(_ => DateTime.UtcNow >= drainUntil);
                int Fired(params int[] lines)
                    => spoken.Count(text => lines.Any(line => text == $"ACTCOMPAT_REFIRE_FIRED_{line}"));
                var staleReplayed = spoken.Contains("ACTCOMPAT_REPLAY_STALE");
                var burstFires = Fired(1, 2);
                var stallFires = Fired(3, 4);
                var spawnSeen = spoken.Contains("ACTCOMPAT_SPAWN_SEEN");

                Console.WriteLine(
                    "TRIGGERNOMETRY_TIMING_RESULT " +
                    $"staleReplayed={staleReplayed} burstFires={burstFires} stallFires={stallFires} spawnSeen={spawnSeen} " +
                    $"skewedDelayMs={delayElapsed.TotalMilliseconds:0}");
                Assert(!staleReplayed, "A one-minute-old startup log was replayed into Triggernometry as a live callout.");
                Assert(burstFires == 2, $"Refire suppression used Host receipt time: {burstFires} of 2 events 1.5 s apart fired.");
                Assert(stallFires == 1, $"Refire suppression used Host receipt time: {stallFires} of 2 events 0.3 s apart fired.");
                Assert(spawnSeen, "A log line that referenced an entity one frame before its snapshot was evaluated without the entity.");
                Assert(
                    delayElapsed >= TimeSpan.FromSeconds(1.5),
                    $"A 2 s delay on a packet line from a clock 8.5 s ahead fired after {delayElapsed.TotalMilliseconds:0} ms.");

                await SendAsync(
                    HostMessageTypes.Shutdown,
                    HostMessagePriority.Control,
                    new HostHealth("stopping", "timing probe", DateTimeOffset.UtcNow),
                    "timing-shutdown");
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                var (output, error) = processLogs.TryGetValue(host.Id, out var log)
                    ? log.Snapshot()
                    : (string.Empty, string.Empty);
                Console.Error.WriteLine(
                    $"Timing probe Host output:{Environment.NewLine}{output}" +
                    $"{Environment.NewLine}Timing probe Host errors:{Environment.NewLine}{error}");
                throw;
            }
            finally
            {
                if (!host.HasExited)
                {
                    host.Kill(entireProcessTree: true);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }

    // Player trigger pack settings (Triggernometry persistent variables) were lost whenever DACT was
    // closed or the Host restarted: TN writes them only on autosave (off here) and as the last step
    // of DeInitPlugin, after stopping its event thread and overlays, and the Host exited 250 ms
    // into DeInit. In players' logs DeInit outlasted that window under real load. Here TN's UI
    // thread is kept busy for 1.5 s at Shutdown instead, which delays DeInit the same way on any
    // machine. A variable set just before Shutdown must be in the file after the Host has exited.
    async Task ValidateTriggernometryShutdownSaveAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        var path = Path.Combine(configRoot!, "Config", "Triggernometry.config.xml");
        var configuration = XDocument.Load(path);
        var root = configuration.Root!.Element("Root")!;
        root.RemoveNodes();
        const string setter = """
            using System;
            using System.Threading;
            using Triggernometry.Core;
            using Triggernometry.Core.Scripting;
            ScriptHelper.SetScalarVariable(true, "ACTCOMPAT_BBY_SETTING", "kept-after-shutdown");
            RealPlugin.Instance.ui.BeginInvoke(new Action(() => Thread.Sleep(1500)));
            Console.WriteLine("ACTCOMPAT_PERSIST_SET");
            """;
        root.Add(new XElement("Triggers", new XElement("Trigger", new XAttribute("Enabled", "true"),
            new XAttribute("Id", Guid.NewGuid()), new XAttribute("Name", "persistent setting"),
            new XAttribute("RegularExpression", "^ACTCOMPAT_PERSIST_LINE$"), new XAttribute("Source", "Log"),
            new XElement("Actions", new XElement("Action", new XAttribute("ActionType", "ExecuteScript"),
                new XAttribute("OrderNumber", "1"), new XAttribute("ExecScriptExpression", setter))))));
        configuration.Save(path);
        string PersistedVariables() => XDocument.Load(path).Root!.Element("PersistentVariables")?.ToString() ?? string.Empty;
        Assert(!PersistedVariables().Contains("ACTCOMPAT_BBY_SETTING", StringComparison.Ordinal),
            "The shutdown-save fixture already holds the variable it checks for.");

        var (host, pipe, session) = await StartConnectedHostAsync(loadPlugins: true);
        using var watchdog = new System.Threading.Timer(_ =>
        {
            try { if (!host.HasExited) host.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }, null, TimeSpan.FromSeconds(120), Timeout.InfiniteTimeSpan);
        await using (pipe)
        using (host)
        {
            try
            {
                _ = await ReadWithTimeoutAsync(pipe);
                long sequence = 1;
                async Task Send<T>(string type, HostMessagePriority priority, T payload) =>
                    await HostFrameCodec.WriteAsync(pipe.Writer, HostEnvelope.Create(session, sequence++, type, priority, payload), CancellationToken.None);
                await Send(HostMessageTypes.Hello, HostMessagePriority.Control,
                    new HostHello("tn-shutdown-save", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                await Send(HostMessageTypes.Permissions, HostMessagePriority.Control,
                    new HostPermissionSnapshot(new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration", "HighRiskScript"],
                    }, ["triggernometry"]));
                var ready = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90);
                Assert(ready.Payload.Deserialize<HostHealth>()?.State == "plugins.ready", "Shutdown-save probe plugins not ready.");
                await Send(HostMessageTypes.LogBatch, HostMessagePriority.Data,
                    new[] { new HostLogEvent(DateTimeOffset.UtcNow, "ACTCOMPAT_PERSIST_LINE", false, "ACTCOMPAT_PERSIST_LINE") });
                await WaitForProcessOutputAsync(host, "ACTCOMPAT_PERSIST_SET", TimeSpan.FromSeconds(30));

                var stopwatch = Stopwatch.StartNew();
                await Send(HostMessageTypes.Shutdown, HostMessagePriority.Control,
                    new HostHealth("stopping", "Shutdown-save probe", DateTimeOffset.UtcNow));
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                // As the plugin side does (CompatibilityHostProcess.GracefulExitWindow).
                try
                {
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (TimeoutException)
                {
                    host.Kill(entireProcessTree: true);
                    await host.WaitForExitAsync();
                }
                var persisted = PersistedVariables();
                Assert(persisted.Contains("ACTCOMPAT_BBY_SETTING", StringComparison.Ordinal) &&
                       persisted.Contains("kept-after-shutdown", StringComparison.Ordinal),
                    "A Triggernometry persistent variable set before Shutdown was not saved when the Host exited.");
                Console.WriteLine(
                    $"Triggernometry shutdown save: persistent variable kept across Host exit with a busy UI thread (exit after {stopwatch.ElapsedMilliseconds} ms).");
            }
            catch
            {
                var log = processLogs[host.Id].Snapshot();
                Console.Error.WriteLine("Shutdown-save probe output:\n" + log.Output + "\n" + log.Error);
                throw;
            }
            finally
            {
                if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            }
        }
    }
}
