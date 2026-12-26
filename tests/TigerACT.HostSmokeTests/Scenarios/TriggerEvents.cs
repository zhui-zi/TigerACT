using System.Text.Json;
using System.Xml.Linq;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    // The U7b v1.0.6 chain
    // reads the tether source's height from _entity at the moment the tether line arrives
    // (18.5 = first statue) to decide whether the player is the knockback target; the final call
    // specifies the knockback corner for the target and the opposite corner for everyone else. If the
    // entity is absent or stale at that moment, the target hears the other group's corner.
    async Task ValidateTriggernometryU7bTetherProbeAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        var configurationPath = Path.Combine(configRoot!, "Config", "Triggernometry.config.xml");
        var configuration = XDocument.Load(configurationPath);
        var root = configuration.Root!.Element("Root")!;
        root.RemoveNodes();
        var fixture = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "U7bP1Tether.xml"));
        var folder = new XElement(fixture.Root!.Element("ExportedFolder")!);
        folder.Name = "Folder";
        // Never play the pack's direct speech on the test machine; its calls are observed as text.
        foreach (var speech in folder.Descendants("ActionPlaySpeech").ToArray())
            speech.ReplaceWith(new XElement("ActionLogMessage",
                new XAttribute("Message", "DACT_U7B_SPEECH:" + (string?)speech.Attribute("Message"))));
        root.Add(new XElement("Folders", folder));
        configuration.Root!.Add(XElement.Parse("""
            <PersistentVariables><Scalar /><List /><Table /><Dict><Item><Key><string>U7b_cfg</string></Key>
            <Value><VariableDictionary LastChanger="U7b offline fixture"><Items /></VariableDictionary></Value>
            </Item></Dict></PersistentVariables>
            """));
        root.Add(XElement.Parse("""
            <Triggers><Trigger Enabled="true" Id="6c4d6f0e-5a52-4c0c-9a53-0d5a1c3e7b11" Name="Synthetic party setup" RegularExpression="^DACT_U7B_RESET$">
            <Actions>
            <Action OrderNumber="1" ActionType="Variable" Asynchronous="False" VariableOp="UnsetRegexUniversal" VariableName="^U7b" />
            <Action OrderNumber="2" ActionType="Variable" Asynchronous="False" VariableOp="SetNumeric" VariableName="myIdx" VariableExpression="8" />
            <Action OrderNumber="3" ActionType="Variable" Asynchronous="False" VariableOp="SetNumeric" VariableName="myIdx_isTH" VariableExpression="0" />
            </Actions></Trigger>
            <Trigger Enabled="true" Id="0f6f7b1c-93f0-4a43-8d0b-5f5f5d6f2a22" Name="Observe spoken calls" RegularExpression="^tts:\d+:(?&lt;text&gt;.+)$"><Actions>
            <Action ActionType="NamedCallback" NamedCallbackName="PictoACT" NamedCallbackParam="DACT_U7B_TTS ${text}" />
            </Actions></Trigger></Triggers>
            """));
        configuration.Save(configurationPath);
        var (host, pipe, session) = await StartConnectedHostAsync(loadPlugins: true, faultInjection: true);
        await using (pipe)
        using (host)
        {
            try
            {
                _ = await ReadWithTimeoutAsync(pipe);
                var sequence = 1L;
                async Task SendAsync<T>(string type, HostMessagePriority priority, T payload, string? correlation = null)
                    => await HostFrameCodec.WriteAsync(pipe.Writer,
                        HostEnvelope.Create(session, sequence++, type, priority, payload, correlation), CancellationToken.None);
                await SendAsync(HostMessageTypes.Hello, HostMessagePriority.Control,
                    new HostHello("u7b-tether-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                await SendAsync(HostMessageTypes.Permissions, HostMessagePriority.Control,
                    new HostPermissionSnapshot(new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration"],
                        ["postnamazu"] = ["ReadCombatLogs", "ReadLocalConfiguration", "GameCommand"],
                    }, ["triggernometry", "postnamazu"]));
                await SendAsync(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical,
                    new HostZoneEvent(1363, "Dancing Mad (Ultimate)", DateTimeOffset.UtcNow));
                var ready = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90).WaitAsync(TimeSpan.FromSeconds(30));
                Assert(ready.Payload.Deserialize<HostHealth>()?.State == "plugins.ready", "U7b tether Host did not load both real plugins.");

                async Task LineAsync(string line, int settleMilliseconds = 100)
                {
                    await SendAsync(HostMessageTypes.LogBatch, HostMessagePriority.Data,
                        new[] { new HostLogEvent(DateTimeOffset.UtcNow, line, false, line) });
                    await Task.Delay(settleMilliseconds);
                }

                // Collects what the pack would have spoken until the Host has been quiet for a while.
                async Task<List<string>> SpokenAsync()
                {
                    var spoken = new List<string>();
                    var until = DateTimeOffset.UtcNow.AddMilliseconds(2500);
                    while (DateTimeOffset.UtcNow < until)
                    {
                        using var cancellation = new CancellationTokenSource(until - DateTimeOffset.UtcNow);
                        HostEnvelope? envelope;
                        try { envelope = await HostFrameCodec.ReadAsync(pipe.Reader, cancellation.Token); }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                        if (envelope is null) throw new EndOfStreamException("U7b tether Host closed its pipe.");
                        if (envelope.Type != HostMessageTypes.CommandRequest) continue;
                        var request = envelope.Payload.Deserialize<HostCommandRequest>()!;
                        var payload = request.Arguments.GetValueOrDefault("payload") ?? string.Empty;
                        if (payload.StartsWith("DACT_U7B_TTS ", StringComparison.Ordinal)) spoken.Add(payload["DACT_U7B_TTS ".Length..].Trim());
                        await SendAsync(HostMessageTypes.CommandResult, HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "offline-u7b-tether"), envelope.CorrelationId);
                    }
                    return spoken;
                }

                var playerSnapshot = CreateTestFfxivSnapshot();
                var template = playerSnapshot.Combatants[0];
                var statue = template with { Id = 0x4001895C, Name = "", Type = 7, BNpcNameId = 0, BNpcId = 2015156, PosX = 100, PosY = 0, PosZ = 100, Heading = 0 };
                // The snapshot carries game coordinates: PosY is the height TN exposes as _entity.z.
                HostFfxivCombatant Source(uint id, float height) => template with
                    { Id = id, Name = "", Type = 2, BNpcNameId = 0, BNpcId = 18041, PosX = 100, PosY = height, PosZ = 80, Heading = 0 };
                const float FirstStatueHeight = 18.5f;
                var results = new Dictionary<string, List<string>>();

                // The game side numbers every capture of its object table and stamps each log line
                // with the first capture that begins after the line (HostEntityEpochClock). `late`
                // sends the tether source's current state in that capture, 60 ms after the tether
                // line, which is how a moved or newly spawned actor really reaches the Host.
                var epoch = 0L;
                async Task<List<string>> CaseAsync(string name, uint sourceId, HostFfxivCombatant[] known,
                    bool late, bool ordered, bool removedBeforeTether = false)
                {
                    var baseline = playerSnapshot with
                    {
                        TerritoryId = 1363, Timestamp = DateTimeOffset.UtcNow,
                        Combatants = [.. playerSnapshot.Combatants, statue, .. known],
                        Epoch = ++epoch,
                    };
                    await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State, baseline);
                    await Task.Delay(200);
                    if (removedBeforeTether)
                    {
                        await SendAsync(HostMessageTypes.FfxivEntityDelta, HostMessagePriority.State,
                            new HostFfxivEntityDelta(1363, baseline.CurrentPlayerId, baseline.Timestamp,
                                DateTimeOffset.UtcNow, [], [sourceId], ++epoch));
                        await Task.Delay(150);
                    }
                    await LineAsync("DACT_U7B_RESET");
                    await LineAsync("[21:38:41.638] 273 111:4001895C:019D:1:2:0:0:", 300);
                    var tether = $"[21:38:42.000] 35 23:{sourceId:X8}::10001234:Host Smoke Player:0000:0000:002D:E0000000:000F:0000:";
                    var awaited = late ? epoch + 1 : epoch;
                    await SendAsync(HostMessageTypes.LogBatch, HostMessagePriority.Data,
                        new[] { new HostLogEvent(DateTimeOffset.UtcNow, tether, false, tether, ordered ? awaited : 0) });
                    if (late)
                    {
                        await Task.Delay(60);
                        await SendAsync(HostMessageTypes.FfxivEntityDelta, HostMessagePriority.State,
                            new HostFfxivEntityDelta(1363, baseline.CurrentPlayerId, baseline.Timestamp,
                                DateTimeOffset.UtcNow, [Source(sourceId, FirstStatueHeight)], [], ++epoch));
                    }
                    await Task.Delay(400);
                    await LineAsync("[21:38:43.000] 263 107:4001895C:BA98:100:100:0:0:");
                    await LineAsync("[21:38:44.000] 27 1B:4001895C::0:0:02A2:");
                    await LineAsync("[21:38:45.000] 27 1B:10001234::0:0:007F:");
                    var spoken = await SpokenAsync();
                    results[name] = spoken;
                    Console.WriteLine($"U7B_TETHER_CASE {name}: {string.Join(" | ", spoken)}");
                    await Task.Delay(1200);
                    return spoken;
                }

                // The knockback target is told so, then sent to the knockback corner.
                static bool Correct(List<string> spoken)
                    => spoken.Count == 2 && spoken[0] == "点名击退" && spoken[1].StartsWith("击退到", StringComparison.Ordinal);
                // What the player reported: no target call, and the other group's (opposite) corner.
                static bool Reversed(List<string> spoken)
                    => spoken.Count == 1 && spoken[0].StartsWith("直接去", StringComparison.Ordinal);

                Assert(Correct(await CaseAsync("current", 0x4001A001, [Source(0x4001A001, FirstStatueHeight)], late: false, ordered: true)),
                    "U7b P1 knockback call is wrong even with a current tether source.");
                // Control: a sender without the ordering promise still shows the reported failure.
                // If this ever passes, the cases below no longer prove that ordering is what fixes it.
                Assert(Reversed(await CaseAsync("moved-unordered", 0x4001A002, [Source(0x4001A002, 0)], late: true, ordered: false)),
                    "The reported reversed call no longer reproduces without entity ordering.");
                Assert(Correct(await CaseAsync("moved", 0x4001A003, [Source(0x4001A003, 0)], late: true, ordered: true)),
                    "A tether source that had just moved was read at its old height.");
                Assert(Correct(await CaseAsync("new", 0x4001A004, [], late: true, ordered: true)),
                    "A newly spawned tether source was read before it reached the Host.");
                Assert(Correct(await CaseAsync("returned", 0x4001A005, [Source(0x4001A005, FirstStatueHeight)], late: true, ordered: true,
                        removedBeforeTether: true)),
                    "A tether source that left and came back was read while absent.");
                Console.WriteLine("U7b P1 tether: knockback target call with current/moved/new/returned tether source passed; unordered control reproduces the reported reversed call.");

                var output = Environment.GetEnvironmentVariable("ACTCOMPAT_U7B_PROBE_OUTPUT");
                if (!string.IsNullOrWhiteSpace(output))
                    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(results,
                        new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                await SendAsync(HostMessageTypes.Shutdown, HostMessagePriority.Control,
                    new HostHealth("stopping", "U7b tether probe", DateTimeOffset.UtcNow));
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Console.WriteLine("U7B_TETHER_HOST_LOG_BEGIN");
                foreach (var line in ReadProcessLog(host).Output.Split('\n').Where(x => x.Contains("Triggernometry:") || x.Contains("not ready within")))
                    Console.WriteLine(line.TrimEnd());
                Console.WriteLine("U7B_TETHER_HOST_LOG_END");
            }
            catch
            {
                if (!host.HasExited)
                {
                    host.Kill(entireProcessTree: true);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                var (output, error) = ReadProcessLog(host);
                Console.Error.WriteLine($"U7b tether Host output:\n{output}\nU7b tether Host errors:\n{error}");
                throw;
            }
        }
    }

    async Task ValidateTriggernometryU7bProbeAsync(bool validateOrdering = false)
    {
        await PrepareLegacySmokeConfigurationAsync();
        var configurationPath = Path.Combine(configRoot!, "Config", "Triggernometry.config.xml");
        var configuration = XDocument.Load(configurationPath);
        var root = configuration.Root!.Element("Root")!;
        root.RemoveNodes();
        var fixture = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures",
            validateOrdering ? "U7bP1Current.xml" : "U7bP1.xml"));
        var folder = new XElement(fixture.Root!.Element("ExportedFolder")!);
        folder.Name = "Folder";
        // Speech is an observation sink in this offline test. Keep every original match, condition,
        // variable and PictoACT action, but never send the fixture's speech to a user's speakers.
        foreach (var speech in folder.Descendants("Action").Where(x => (string?)x.Attribute("ActionType") == "UseTTS"))
        {
            speech.SetAttributeValue("ActionType", "LogMessage");
            speech.SetAttributeValue("LogMessageText", "DACT_U7B_SPEECH:" + (string?)speech.Attribute("UseTTSTextExpression"));
            speech.SetAttributeValue("LogProcess", "False");
            speech.SetAttributeValue("LogProcessACT", "False");
        }
        root.Add(new XElement("Folders", folder));
        // The real repository requires /e cfg first. Seed an empty persisted dictionary so
        // its .get(..., default) calls exercise the author's default settings.
        configuration.Root!.Add(XElement.Parse("""
            <PersistentVariables><Scalar /><List /><Table /><Dict><Item><Key><string>U7b_cfg</string></Key>
            <Value><VariableDictionary LastChanger="U7b offline fixture"><Items /></VariableDictionary></Value>
            </Item></Dict></PersistentVariables>
            """));
        root.Add(XElement.Parse("""
            <Triggers><Trigger Enabled="true" Id="2b051a79-49f5-4cee-8381-c33032639d15" Name="Synthetic party setup" RegularExpression="^DACT_U7B_RESET$">
            <Actions>
            <Action OrderNumber="1" ActionType="Variable" Asynchronous="False" VariableOp="UnsetRegexUniversal" VariableName="^U7b" />
            <Action OrderNumber="2" ActionType="Variable" Asynchronous="False" VariableOp="SetNumeric" VariableName="myIdx" VariableExpression="1" />
            <Action OrderNumber="3" ActionType="Variable" Asynchronous="False" VariableOp="SetNumeric" VariableName="myIdx_isTH" VariableExpression="1" />
            </Actions></Trigger>
            <Trigger Enabled="true" Id="bcac2255-2521-452d-a1e0-72f06b6456c5" Name="Inspect probe prerequisites" RegularExpression="^DACT_U7B_INSPECT$"><Actions>
            <Action ActionType="NamedCallback" NamedCallbackName="PictoACT" NamedCallbackParam="DACT_U7B_DIAG phase=${v:U7b_phase}, ice=${v:U7b11a_b真冰}, fire=${v:U7b11a_b真火}, raw=${v:U7b11a_b散raw}, party=${v:myIdx}, cfg=${epd:U7b_cfg}" />
            </Actions></Trigger></Triggers>
            """));
        configuration.Save(configurationPath);
        var (host, pipe, session) = await StartConnectedHostAsync(loadPlugins: true, faultInjection: true);
        await using (pipe)
        using (host)
        {
            try
            {
                _ = await ReadWithTimeoutAsync(pipe);
                var sequence = 1L;
                async Task SendAsync<T>(string type, HostMessagePriority priority, T payload, string? correlation = null)
                    => await HostFrameCodec.WriteAsync(pipe.Writer,
                        HostEnvelope.Create(session, sequence++, type, priority, payload, correlation), CancellationToken.None);
                await SendAsync(HostMessageTypes.Hello, HostMessagePriority.Control,
                    new HostHello("u7b-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                await SendAsync(HostMessageTypes.Permissions, HostMessagePriority.Control,
                    new HostPermissionSnapshot(new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration"],
                        ["postnamazu"] = ["ReadCombatLogs", "ReadLocalConfiguration", "GameCommand"],
                    }, ["triggernometry", "postnamazu"]));
                await SendAsync(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical,
                    new HostZoneEvent(1363, "Dancing Mad (Ultimate)", DateTimeOffset.UtcNow));
                var ready = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90).WaitAsync(TimeSpan.FromSeconds(30));
                Assert(ready.Payload.Deserialize<HostHealth>()?.State == "plugins.ready", "U7b Host did not load both real plugins.");

                async Task LineAsync(string line, int settleMilliseconds = 100)
                {
                    await SendAsync(HostMessageTypes.LogBatch, HostMessagePriority.Data,
                        new[] { new HostLogEvent(DateTimeOffset.UtcNow, line, false, line) });
                    // Upstream dispatches sibling triggers asynchronously; let each prerequisite
                    // settle before advancing this deterministic event-content regression.
                    await Task.Delay(settleMilliseconds);
                }

                // The trigger's refire gate uses event time. Each repeated scenario is a new event.
                Task EventAsync(string body, int settleMilliseconds = 100)
                    => LineAsync(FormattableString.Invariant($"[{DateTime.Now:HH:mm:ss.fff}] {body}"), settleMilliseconds);

                Task<HostEnvelope?>? pendingFrame = null;
                async Task<List<string>> DrawingsAsync(int expected)
                {
                    var result = new List<string>();
                    var until = DateTimeOffset.UtcNow.AddSeconds(expected == 0 ? 1 : 5);
                    while (DateTimeOffset.UtcNow < until)
                    {
                        var remaining = until - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero) break;
                        // A collection window can end between the frame header and payload.
                        // Keep the read alive for the next window.
                        pendingFrame ??= HostFrameCodec.ReadAsync(pipe.Reader, CancellationToken.None).AsTask();
                        HostEnvelope? envelope;
                        try { envelope = await pendingFrame.WaitAsync(remaining); }
                        catch (TimeoutException) { break; }
                        pendingFrame = null;
                        if (envelope is null) throw new EndOfStreamException("Host pipe closed during the U7b probe.");
                        if (envelope.Type == HostMessageTypes.Diagnostic)
                            Assert(!envelope.Payload.GetRawText().Contains("ActorControl initialization observer", StringComparison.Ordinal),
                                "The initialization observer threw: " + envelope.Payload.GetRawText());
                        if (envelope.Type != HostMessageTypes.CommandRequest) continue;
                        var request = envelope.Payload.Deserialize<HostCommandRequest>()!;
                        Assert(request.Command == "postnamazu.pictoact", "Unexpected U7b probe action: " + request.Command);
                        var payload = request.Arguments["payload"];
                        if (payload.StartsWith("DACT_U7B_DIAG", StringComparison.Ordinal)) Console.WriteLine(payload);
                        else result.Add(payload);
                        await SendAsync(HostMessageTypes.CommandResult, HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "offline-u7b"), envelope.CorrelationId);
                        if (result.Count >= expected) until = DateTimeOffset.UtcNow.AddMilliseconds(400);
                    }
                    Assert(result.Count == expected, $"U7b expected {expected} PictoACT commands, got {result.Count}.");
                    return result;
                }

                var playerSnapshot = CreateTestFfxivSnapshot();
                var template = playerSnapshot.Combatants[0];
                var statue = template with { Id = 0x4001895C, Name = "", Type = 7, BNpcNameId = 0, BNpcId = 2015156, PosX = 100, PosY = 0, PosZ = 100, Heading = 0 };
                var left = statue with { Id = 0x40018959, BNpcId = 2015164, PosX = 92, PosY = 15, PosZ = 27 };
                var right = left with { Id = 0x4001895A, BNpcId = 2015165, PosX = 108 };
                var observed = new Dictionary<string, List<string>>();
                foreach (var includeUnnamed in new[] { false, true })
                {
                    var prefix = includeUnnamed ? "retained" : "filtered";
                    await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State,
                        playerSnapshot with
                        {
                            TerritoryId = 1363, Timestamp = DateTimeOffset.UtcNow,
                            Combatants = includeUnnamed ? [.. playerSnapshot.Combatants, statue, left, right] : playerSnapshot.Combatants,
                        });
                    await Task.Delay(200);
                    foreach (var actor in new[] { "40018959", "4001895A" })
                    {
                        await EventAsync($"273 111:{actor}:019D:40:80:0:0:");
                        var drawings = await DrawingsAsync(includeUnnamed ? 1 : 0);
                        if (includeUnnamed)
                            Assert(drawings[0].Contains("Tag: U7b12_半场刀") && drawings[0].Contains("Omen: Fan180") &&
                                drawings[0].Contains(actor == "40018959" ? "Angle: 1 ?" : "Angle: 0 ?"), "U7b half-room payload changed.");
                        observed[$"{prefix}-{actor}"] = drawings;
                        await Task.Delay(1100);
                    }
                    foreach (var spread in new[] { true, false })
                    {
                        await LineAsync("DACT_U7B_RESET");
                        await EventAsync("273 111:4001895C:019D:1:2:0:0:");
                        await EventAsync("263 107:4001895C:BA98:100:100:0:0:");
                        await EventAsync("27 1B:4001895C::0:0:02A2:");
                        await EventAsync($"27 1B:10001234::0:0:{(spread ? "007F" : "0080")}:");
                        await LineAsync("DACT_U7B_INSPECT");
                        // The original resource emits the eight/two circles plus one personal arrow.
                        var drawings = await DrawingsAsync(includeUnnamed ? (spread ? 9 : 3) : 0);
                        if (includeUnnamed)
                        {
                            var circles = drawings.Count(x => x.Contains("Tag: U7b11a_散摊\r\n"));
                            Assert(circles == (spread ? 8 : 2), $"U7b {(spread ? "spread" : "stack")} emitted {circles} circles.");
                        }
                        observed[$"{prefix}-{(spread ? "spread" : "stack")}"] = drawings;
                        await Task.Delay(1100);
                    }
                }
                if (validateOrdering)
                {
                    // Exercise the real rewritten DLL, its log conversion and its separate
                    // action worker. Sending every dependent event before the object snapshot
                    // deliberately removes the sleeps that hid this race in content probes.
                    foreach (var delta in new[] { false, true })
                    foreach (var spread in new[] { true, false })
                    {
                        var baseline = playerSnapshot with { TerritoryId = 1363, Timestamp = DateTimeOffset.UtcNow };
                        await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State,
                            baseline);
                        await Task.Delay(150);
                        await LineAsync("DACT_U7B_RESET");
                        await EventAsync($"273 111:{(spread ? "4001895C" : "4001895c")}:019D:1:2:0:0:", 0);
                        await EventAsync("263 107:4001895C:BA98:100:100:0:0:", 0);
                        await EventAsync("27 1B:4001895C::0:0:02A2:", 0);
                        await EventAsync($"27 1B:10001234::0:0:{(spread ? "007F" : "0080")}:", 0);
                        await Task.Delay(50);
                        if (delta)
                            await SendAsync(HostMessageTypes.FfxivEntityDelta, HostMessagePriority.State,
                                new HostFfxivEntityDelta(1363, baseline.CurrentPlayerId, baseline.Timestamp,
                                    DateTimeOffset.UtcNow, [statue], []));
                        else
                            await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State,
                                baseline with { Timestamp = DateTimeOffset.UtcNow, Combatants = [.. baseline.Combatants, statue] });
                        var drawings = await DrawingsAsync(spread ? 9 : 3);
                        Assert(drawings.Count(x => x.Contains("Tag: U7b11a_散摊\r\n")) == (spread ? 8 : 2),
                            "Late U7b entity with a dependent event backlog lost or duplicated circles.");
                        observed[$"late-{(delta ? "delta" : "snapshot")}-backlog-{(spread ? "spread" : "stack")}"] = drawings;
                        await Task.Delay(1100);
                    }
                }
                var output = Environment.GetEnvironmentVariable("ACTCOMPAT_U7B_PROBE_OUTPUT");
                if (!string.IsNullOrWhiteSpace(output))
                    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(observed, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"U7b {(validateOrdering ? "v1.0.5 built-in conversion + late entity/action ordering" : "original Utils")}/phase/8-circle/2-circle/left/right chain passed.");
                await SendAsync(HostMessageTypes.Shutdown, HostMessagePriority.Control,
                    new HostHealth("stopping", "U7b probe", DateTimeOffset.UtcNow));
                if (pendingFrame is null || (await pendingFrame.WaitAsync(TimeSpan.FromSeconds(3)))?.Type != HostMessageTypes.ShutdownAck)
                    await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (validateOrdering)
                {
                    var log = ReadProcessLog(host).Output;
                    var diagnosticRecords = DrawingDiagnosticTests.ParseRecords(log);
                    Assert(diagnosticRecords.Any(r => r.GetProperty("stage").GetString() == "entity-change"), "Missing entity arrival diagnostics.");
                    Assert(diagnosticRecords.Any(r => r.GetProperty("stage").GetString() == "callback-return"), "Missing original PictoACT callback diagnostics.");
                    Assert(!diagnosticRecords.Any(r => r.GetProperty("stage").GetString() == "observer-error"), "Drawing observer failed during original U7b chain.");
                    Assert(log.Split("U7b P1 initialization completed after waiting for its scene entity.").Length - 1 == 4,
                        "All late-entity cases must observe actual initialization completion, not rely on expiry.");
                    // The four deliberately filtered-object controls expire; the four recovered
                    // backlogs must complete without adding any more expiry warnings.
                    Assert(log.Split("prerequisites were not ready within 500 ms").Length - 1 == 4,
                        "A recovered initialization unexpectedly fell back to its timeout.");
                }
            }
            catch
            {
                if (!host.HasExited)
                {
                    host.Kill(entireProcessTree: true);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                var (output, error) = ReadProcessLog(host);
                Console.Error.WriteLine($"U7b Host output:\n{output}\nU7b Host errors:\n{error}");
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

    async Task ValidateTriggernometryMapEffectProbeAsync()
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
                        new HostHello("mapeffect-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion])),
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
                                    "HighRiskScript",
                                ],
                                ["postnamazu"] =
                                [
                                    "ReadCombatLogs",
                                    "ReadLocalConfiguration",
                                    "GameCommand",
                                ],
                            },
                            ["triggernometry", "postnamazu"]),
                        "mapeffect-permissions"),
                    CancellationToken.None);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.ZoneChanged,
                        HostMessagePriority.Critical,
                        new HostZoneEvent(1122, "The Omega Protocol (Ultimate)", DateTimeOffset.UtcNow)),
                    CancellationToken.None);
                var healthEnvelope = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90);
                var health = healthEnvelope.Payload.Deserialize<HostHealth>()
                             ?? throw new InvalidDataException("Host returned no plugin health.");
                Assert(
                    health.State == "plugins.ready",
                    $"Legacy plugin runtime did not become ready: {health.Detail}");

                async Task PublishLegacyLineAsync(string actLine)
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
                                // The Host intentionally prefers ActLine for Triggernometry. This lets the
                                // probe exercise the exact 257/101 text shape consumed by the U6b regex.
                                new HostLogEvent(
                                    DateTimeOffset.UtcNow,
                                    "101|2026-08-20T00:00:00.0000000+08:00|probe|",
                                    false,
                                    actLine),
                            }),
                        CancellationToken.None);
                }

                async Task CompleteCommandAsync(HostEnvelope envelope)
                {
                    Assert(
                        !string.IsNullOrWhiteSpace(envelope.CorrelationId),
                        "MapEffect probe received a command without a correlation identifier.");
                    await HostFrameCodec.WriteAsync(
                        pipe.Writer,
                        HostEnvelope.Create(
                            session,
                            clientSequence++,
                            HostMessageTypes.CommandResult,
                            HostMessagePriority.Control,
                            new HostCommandResult(true, "completed", "mapeffect-probe"),
                            envelope.CorrelationId),
                        CancellationToken.None);
                }

                async Task<HashSet<string>> ReadMarkersAsync(int minimumCount, TimeSpan quietWindow)
                {
                    var markers = new HashSet<string>(StringComparer.Ordinal);
                    var quietUntil = DateTimeOffset.UtcNow + quietWindow;
                    while (markers.Count < minimumCount || DateTimeOffset.UtcNow < quietUntil)
                    {
                        var remaining = markers.Count < minimumCount
                            ? TimeSpan.FromSeconds(3)
                            : quietUntil - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                        {
                            break;
                        }

                        HostEnvelope? envelope;
                        using (var readCancellation = new CancellationTokenSource(remaining))
                        {
                            try
                            {
                                envelope = await HostFrameCodec.ReadAsync(
                                    pipe.Reader,
                                    readCancellation.Token);
                            }
                            catch (OperationCanceledException) when (readCancellation.IsCancellationRequested)
                            {
                                break;
                            }
                        }

                        if (envelope is null)
                        {
                            throw new EndOfStreamException("Host pipe closed during the MapEffect probe.");
                        }

                        if (envelope.Type != HostMessageTypes.CommandRequest)
                        {
                            continue;
                        }

                        var request = envelope.Payload.Deserialize<HostCommandRequest>()
                                      ?? throw new InvalidDataException(
                                          "MapEffect probe received an invalid command request.");
                        var payload = request.Arguments.GetValueOrDefault("payload") ?? string.Empty;
                        Assert(
                            request.PluginId == "postnamazu" &&
                            request.Command == "postnamazu.pictoact" &&
                            payload.Contains("Tag: ACTCOMPAT_MAP_", StringComparison.Ordinal),
                            $"MapEffect probe received an unexpected command: {request.PluginId}/{request.Command} {payload}");
                        await CompleteCommandAsync(envelope);

                        if (payload.Contains("Tag: ACTCOMPAT_MAP_STRICT_", StringComparison.Ordinal))
                        {
                            markers.Add("strict");
                        }
                        if (payload.Contains("Tag: ACTCOMPAT_MAP_RELAXED_", StringComparison.Ordinal))
                        {
                            markers.Add("relaxed");
                        }

                        // Once one callback arrives, wait a full scheduling window for a sibling
                        // trigger before concluding that the strict expression remained silent.
                        if (markers.Count >= minimumCount)
                        {
                            quietUntil = DateTimeOffset.UtcNow + quietWindow;
                        }
                    }

                    Assert(
                        markers.Count >= minimumCount,
                        $"MapEffect probe received only {string.Join(",", markers)} marker(s).");
                    return markers;
                }

                await PublishLegacyLineAsync("[02:09:21.900] 257 101:800375AC:00020001:02::");
                var single = await ReadMarkersAsync(2, TimeSpan.FromMilliseconds(150));

                var multiResults = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var scenario in new[]
                         {
                             (Name: "map4", Direction: "04"),
                             (Name: "map8", Direction: "08"),
                             (Name: "map12", Direction: "07"),
                         })
                {
                    await PublishLegacyLineAsync(
                        $"[02:09:22.000] 257 101::00020001:{scenario.Direction}::");
                    multiResults[scenario.Name] = await ReadMarkersAsync(
                        2,
                        TimeSpan.FromMilliseconds(500));
                }

                Assert(
                    single.SetEquals(["strict", "relaxed"]),
                    "A single MapEffect line did not match both U6b-style expressions.");
                foreach (var (scenario, markers) in multiResults)
                {
                    Assert(
                        markers.SetEquals(["strict", "relaxed"]),
                        $"{scenario} did not match both the patched U6b trigger and control: " +
                        string.Join(",", markers));
                }

                Console.WriteLine(
                    "TRIGGERNOMETRY_MAPEFFECT_RESULT=FIXED; " +
                    "single(strict=1,relaxed=1); " +
                    string.Join(
                        "; ",
                        multiResults.Select(result =>
                            $"{result.Key}(strict={(result.Value.Contains("strict") ? 1 : 0)}," +
                            $"relaxed={(result.Value.Contains("relaxed") ? 1 : 0)})")));

                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        clientSequence++,
                        HostMessageTypes.Shutdown,
                        HostMessagePriority.Control,
                        new HostHealth("stopping", "MapEffect probe", DateTimeOffset.UtcNow),
                        "mapeffect-shutdown"),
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
                    $"MapEffect Host output:{Environment.NewLine}{output}" +
                    $"{Environment.NewLine}MapEffect Host errors:{Environment.NewLine}{error}");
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
}
