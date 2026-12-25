using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    async Task ValidateU7bClearEffectsAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        var path = Path.Combine(configRoot!, "Config", "Triggernometry.config.xml");
        var configuration = XDocument.Load(path);
        var root = configuration.Root!.Element("Root")!;
        root.RemoveNodes();
        var fixture = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "U7bClearEffects.xml"));
        var folder = new XElement(fixture.Root!.Element("ExportedFolder")!);
        folder.Name = "Folder";
        root.Add(new XElement("Folders", folder));
        // Keep the original conditions, regexes, delays and address expressions. The
        // only substitute is the native effect sink, so replay cannot touch the game.
        const string setup = """
            using System;
            using Triggernometry.Core;
            RealPlugin.Instance.RegisterNamedCallback("Redraw", new Action<object,string>((_, value) =>
                Console.WriteLine("DACT_CLEAR_CAPTURE " + value + " " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
            Console.WriteLine("DACT_CLEAR_READY");
            """;
        root.Add(new XElement("Triggers", new XElement("Trigger", new XAttribute("Enabled", "true"),
            new XAttribute("Id", Guid.NewGuid()), new XAttribute("Name", "clear-probe setup"),
            new XAttribute("RegularExpression", "^DACT_CLEAR_SETUP$"), new XElement("Actions",
                new XElement("Action", new XAttribute("ActionType", "ExecuteScript"), new XAttribute("ExecScriptExpression", setup))))));
        configuration.Save(path);
        var (host, pipe, session) = await StartConnectedHostAsync(loadPlugins: true, faultInjection: true);
        using var watchdog = new System.Threading.Timer(_ =>
        {
            try { if (!host.HasExited) host.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }, null, TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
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
                    new HostHello("u7b-clear-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                await Send(HostMessageTypes.Permissions, HostMessagePriority.Control,
                    new HostPermissionSnapshot(new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration", "HighRiskScript"],
                        ["postnamazu"] = ["ReadCombatLogs", "ReadLocalConfiguration"],
                    }, ["triggernometry", "postnamazu"]));
                await Send(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical,
                    new HostZoneEvent(1363, "Dancing Mad", DateTimeOffset.UtcNow));
                var ready = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90);
                Assert(ready.Payload.Deserialize<HostHealth>()?.State == "plugins.ready", "Clear probe plugins not ready.");
                var baseline = CreateTestFfxivSnapshot() with { TerritoryId = 1363 };
                string[] abilities = ["BABE", "BAD6", "BAFB", "BAF2", "BABC", "C269", "BB23", "BB20", "C572", "BB4F", "BB35"];
                int[] delays = [0, 0, 1000, 1000, 2500, 800, 1000, 1500, 2500, 0, 1000];
                var actors = abilities.Select((_, index) => baseline.Combatants[0] with
                { Id = 0x400F0001u + (uint)index, Type = 2, Name = "CLEAR_PROBE_NPC", BNpcId = 19508, Address = 0x12340000 + index * 0x1000 }).ToArray();
                async Task Snapshot(uint zone, IEnumerable<HostFfxivCombatant> npcs) =>
                    await Send(HostMessageTypes.FfxivEntities, HostMessagePriority.State,
                        baseline with { TerritoryId = zone, Timestamp = DateTimeOffset.UtcNow, Combatants = [.. baseline.Combatants, .. npcs] });
                async Task Line(string text) => await Send(HostMessageTypes.LogBatch, HostMessagePriority.Data,
                    new[] { new HostLogEvent(DateTimeOffset.UtcNow, text, false, text) });
                string Ability(uint actor, string ability) => $"[{DateTime.Now:HH:mm:ss.fff}] 264 108:{actor:X8}:{ability}:00000001:1:100.000:100.000:0.000:0.000:E0000000";
                (string Address, long At)[] Captures() => processLogs[host.Id].Snapshot().Output.Split('\n')
                    .Where(line => line.StartsWith("DACT_CLEAR_CAPTURE ", StringComparison.Ordinal))
                    .Select(line => line[19..].Trim().Split(' ')).Select(parts => (parts[0], long.Parse(parts[1]))).ToArray();
                async Task WaitCount(int expected)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(7);
                    while (Captures().Length < expected && DateTime.UtcNow < deadline) await Task.Delay(25);
                    Assert(Captures().Length == expected, $"Clear callback count: expected {expected}, actual {Captures().Length}.");
                }
                await Snapshot(1363, actors);
                await Line("DACT_CLEAR_SETUP");
                await WaitForProcessOutputAsync(host, "DACT_CLEAR_READY", TimeSpan.FromSeconds(15));
                var sent = new long[abilities.Length];
                for (var i = 0; i < abilities.Length; i++)
                {
                    sent[i] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await Line(Ability(actors[i].Id, abilities[i]));
                }
                await WaitCount(11);
                for (var i = 0; i < actors.Length; i++)
                {
                    var hit = Captures().Single(record => record.Address == actors[i].Address.ToString());
                    var elapsed = hit.At - sent[i];
                    Assert(elapsed >= delays[i] - 150 && elapsed < delays[i] + 3000,
                        $"Unexpected {abilities[i]} delay: {elapsed}ms, expected {delays[i]}ms.");
                    Console.WriteLine($"CLEAR_CASE {abilities[i]} address={hit.Address} expectedMs={delays[i]} actualMs={elapsed}");
                }
                var firstRecords = DrawingDiagnosticTests.ParseRecords(processLogs[host.Id].Snapshot().Output);
                foreach (var node in folder.Descendants("Trigger"))
                    Assert(firstRecords.Any(record => record.GetProperty("stage").GetString() == "callback-return" &&
                        record.GetProperty("nodeId").GetString() == node.Attribute("Id")!.Value), "Missing original-node Redraw return: " + node.Attribute("Name"));
                // The real ancestor's zone filter must still block the same payload.
                await Send(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical, new HostZoneEvent(134, "Outside", DateTimeOffset.UtcNow));
                await Snapshot(134, actors);
                await Task.Delay(100);
                await Line(Ability(actors[0].Id, "BABE"));
                await Task.Delay(350);
                Assert(Captures().Length == 11, "Clear effects bypassed the original zone condition.");
                await Send(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical, new HostZoneEvent(1363, "Dancing Mad", DateTimeOffset.UtcNow));
                await Snapshot(1363, actors);
                // Test a one-frame-late NPC separately from the pre-populated positive cases.
                var late = actors[0] with { Id = 0x400F00E1, Address = 0x23450000 };
                await Line(Ability(late.Id, "BAF2"));
                await Task.Delay(100);
                await Snapshot(1363, [.. actors, late]);
                await WaitCount(12);
                Assert(Captures().Last().Address == late.Address.ToString(), "Late NPC address was lost.");
                var replayPath = Environment.GetEnvironmentVariable("ACTCOMPAT_CLEAR_EVENT_INPUT");
                if (!string.IsNullOrEmpty(replayPath))
                {
                    var payloads = JsonSerializer.Deserialize<string[]>(File.ReadAllText(replayPath))!;
                    var ids = payloads.Select(payload => Convert.ToUInt32(payload.Split(':')[1], 16)).Distinct().ToArray();
                    var replayActors = ids.Select((id, index) => actors[0] with { Id = id, Address = 0x34560000 + index * 0x1000 }).ToArray();
                    await Snapshot(1363, replayActors);
                    await Task.Delay(100);
                    foreach (var payload in payloads) await Line($"[{DateTime.Now:HH:mm:ss.fff}] 264 {payload}");
                    await WaitCount(12 + payloads.Length);
                    var actual = Captures().Skip(12).GroupBy(record => record.Address).ToDictionary(group => group.Key, group => group.Count());
                    foreach (var actor in replayActors)
                        Assert(actual.GetValueOrDefault(actor.Address.ToString()) == payloads.Count(payload => payload.Split(':')[1] == actor.Id.ToString("X8")), "Replay actor/address count mismatch.");
                    Console.WriteLine($"CLEAR_REPLAY {payloads.Length} captured; original payloads, rebased receipt times, synthetic NPC addresses.");
                }
                await Send(HostMessageTypes.Shutdown, HostMessagePriority.Control, new HostHealth("stopping", "Clear probe", DateTimeOffset.UtcNow));
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var log = ReadProcessLog(host).Output;
                var output = Environment.GetEnvironmentVariable("ACTCOMPAT_CLEAR_PROBE_OUTPUT");
                if (!string.IsNullOrEmpty(output)) await File.WriteAllTextAsync(output, log);
                Console.WriteLine("Clear effects: all 11 original nodes, resolved NPC addresses/delays, zone block and late NPC passed; native effects not executed.");
            }
            catch
            {
                var log = processLogs[host.Id].Snapshot();
                Console.Error.WriteLine("Clear probe output:\n" + log.Output + "\n" + log.Error);
                throw;
            }
            finally
            {
                if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            }
        }
    }

    async Task ValidateDrawingDiagnosticProbeAsync()
    {
        await PrepareLegacySmokeConfigurationAsync();
        var path = Path.Combine(configRoot!, "Config", "Triggernometry.config.xml");
        var configuration = XDocument.Load(path);
        var root = configuration.Root!.Element("Root")!;
        root.RemoveNodes();
        var fixture = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "U7aOrb.xml"));
        var folder = new XElement(fixture.Root!.Element("ExportedFolder")!);
        folder.Name = "Folder";
        root.Add(new XElement("Folders", folder));
        var redrawFixture = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RedrawMinimal.xml"));
        var redrawFolder = new XElement(redrawFixture.Root!.Element("ExportedFolder")!);
        redrawFolder.Name = "Folder";
        root.Element("Folders")!.Add(redrawFolder);
        // Only the isolated probe registers these sinks; the fixture's original nodes,
        // expressions and delays stay intact. No native permission or real game is used.
        var setup = """
            using System;
            using Triggernometry.Core;
            using Triggernometry.Core.Scripting;
            var plugin = RealPlugin.Instance;
            ScriptHelper.SetDictVariable(true, "U7a_cfg", new Triggernometry.Core.Variables.VariableDictionary(new System.Collections.Generic.Dictionary<string,string> { {"P1光轮缩放on", "1"} }));
            foreach (var name in new [] {"ObjectScaling", "SetOpacity", "Redraw"}) {
                var capturedName = name;
                plugin.RegisterNamedCallback(name, new Action<object,string>((_, value) => {
                    if (ScriptHelper.GetScalarVariable(false,"DACT_DRAW_THROW")?.ToString() == "1")
                        throw new InvalidOperationException("EXPECTED_DRAW_CALLBACK_FAILURE");
                    Console.WriteLine("DACT_DRAW_CAPTURE " + capturedName + " " + value);
                }));
            }
            Console.WriteLine("DACT_DRAW_SETUP_DONE");
            """;
        XElement ScriptTrigger(string name, string script) => new("Trigger",
            new XAttribute("Enabled", "true"), new XAttribute("Id", Guid.NewGuid()), new XAttribute("Name", name),
            new XAttribute("RegularExpression", "^" + name + "$"), new XElement("Actions",
                new XElement("Action", new XAttribute("ActionType", "ExecuteScript"), new XAttribute("ExecScriptExpression", script))));
        // Force the restore to finish after the sender's short log delay. Its unique marker
        // must be observed; the initial setup's old output cannot establish readiness here.
        var restoreSetup = setup.Replace("var plugin = RealPlugin.Instance;",
            "System.Threading.Thread.Sleep(750); var plugin = RealPlugin.Instance;", StringComparison.Ordinal)
            .Replace("DACT_DRAW_SETUP_DONE", "DACT_DRAW_RESTORE_DONE", StringComparison.Ordinal);
        root.Add(new XElement("Triggers", ScriptTrigger("DACT_DRAW_SETUP", setup),
            ScriptTrigger("DACT_DRAW_RESTORE", restoreSetup),
            ScriptTrigger("DACT_DRAW_OFF", "Triggernometry.Core.Scripting.ScriptHelper.SetDictVariable(true, \"U7a_cfg\", new Triggernometry.Core.Variables.VariableDictionary(new System.Collections.Generic.Dictionary<string,string> { {\"P1光轮缩放on\", \"0\"} })); System.Console.WriteLine(\"DACT_DRAW_OFF_DONE\");"),
            ScriptTrigger("DACT_DRAW_THROW", "Triggernometry.Core.Scripting.ScriptHelper.SetScalarVariable(false, \"DACT_DRAW_THROW\", 1); System.Console.WriteLine(\"DACT_DRAW_THROW_DONE\");")));
        configuration.Save(path);
        var (host, pipe, session) = await StartConnectedHostAsync(loadPlugins: true, faultInjection: true);
        using var watchdog = new System.Threading.Timer(_ =>
        {
            try { if (!host.HasExited) host.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }, null, TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
        await using (pipe)
        using (host)
        {
            try
            {
                _ = await ReadWithTimeoutAsync(pipe);
                var sequence = 1L;
                async Task SendAsync<T>(string type, HostMessagePriority priority, T payload) =>
                    await HostFrameCodec.WriteAsync(pipe.Writer, HostEnvelope.Create(session, sequence++, type, priority, payload), CancellationToken.None);
                await SendAsync(HostMessageTypes.Hello, HostMessagePriority.Control,
                    new HostHello("drawing-diagnostic-probe", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                Console.WriteLine("Drawing probe: handshake ready.");
                await SendAsync(HostMessageTypes.Permissions, HostMessagePriority.Control,
                    new HostPermissionSnapshot(new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration", "HighRiskScript"],
                        ["postnamazu"] = ["ReadCombatLogs", "ReadLocalConfiguration", "GameCommand"],
                    }, ["triggernometry", "postnamazu"]));
                await SendAsync(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical,
                    new HostZoneEvent(1238, "Another Future", DateTimeOffset.UtcNow));
                var ready = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90).WaitAsync(TimeSpan.FromSeconds(30));
                Assert(ready.Payload.Deserialize<HostHealth>()?.State == "plugins.ready", "Drawing probe plugins not ready.");
                Console.WriteLine("Drawing probe: plugins ready.");
                var baseline = CreateTestFfxivSnapshot() with { TerritoryId = 1238, Timestamp = DateTimeOffset.UtcNow };
                var orb = baseline.Combatants[0] with { Id = 0x40FF0001, Type = 2, Name = "PRIVATE_ORB_NAME", BNpcId = 17821, Address = 0x12340000 };
                await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State,
                    baseline with { Combatants = [.. baseline.Combatants, orb] });
                async Task Line(string line)
                {
                    await SendAsync(HostMessageTypes.LogBatch, HostMessagePriority.Data,
                        new[] { new HostLogEvent(DateTimeOffset.UtcNow, line, false, line) });
                    await Task.Delay(200);
                }
                async Task Setup(string command, string marker)
                {
                    await Line(command);
                    await WaitForProcessOutputAsync(host, marker, TimeSpan.FromSeconds(15));
                    Console.WriteLine("Drawing probe: " + marker);
                }
                string OrbLine(string time, string id = "40FF0001") =>
                    $"[{time}] ChatLog 03:{id}:PRIVATE_ORB_NAME:0:100:0:0:0:0:17821:0:0:0:0:0:0:100:100:0:";
                await Setup("DACT_DRAW_SETUP", "DACT_DRAW_SETUP_DONE");
                // Run the exact user-importable fixture through TN's parser, regex,
                // expression resolver and named callback without touching game memory.
                await Line("[21:00:00.000] ChatLog 00:0038::dact_redraw_self");
                var selfAddress = baseline.Combatants.Single(actor => actor.Id == baseline.CurrentPlayerId).Address;
                Assert(selfAddress != 0, "Redraw probe needs a nonzero self address.");
                await WaitForProcessOutputAsync(host, "DACT_DRAW_CAPTURE Redraw " + selfAddress, TimeSpan.FromSeconds(5));
                await Line("[21:00:00.001] ChatLog 108:4000A032:BAF2:0:1:");
                await Line("[21:00:00.000] ChatLog 14:40000001:PRIVATE_BOSS:9CD7:cast:");
                await Line(OrbLine("21:00:01.000"));
                await WaitForProcessOutputAsync(host, "DACT_DRAW_CAPTURE ObjectScaling", TimeSpan.FromSeconds(5));
                await Task.Delay(9500); // Exercise the original 8.4-second delayed callback too.
                await Setup("DACT_DRAW_OFF", "DACT_DRAW_OFF_DONE");
                await Line(OrbLine("21:00:20.000"));
                await Setup("DACT_DRAW_RESTORE", "DACT_DRAW_RESTORE_DONE");
                await Line(OrbLine("21:00:30.000", "40FF0002"));
                bool MissingEntityCallback(JsonElement record) =>
                    record.GetProperty("stage").GetString() == "callback-enter" &&
                    record.GetProperty("event").GetProperty("Actor").GetString() == "40FF0002" &&
                    !record.GetProperty("state").GetProperty("snapshot").GetProperty("present").GetBoolean();
                // The fixture requires the callback to see an absent entity. Waiting for
                // that observation prevents a faster state frame from invalidating the scenario.
                var missingEntityDeadline = DateTime.UtcNow.AddSeconds(15);
                // ReadProcessLog waits for exit, so use the live log snapshot while the
                // Host must remain available to receive the late entity frame.
                while (!DrawingDiagnosticTests.ParseRecords(processLogs[host.Id].Snapshot().Output).Any(MissingEntityCallback))
                {
                    Assert(DateTime.UtcNow < missingEntityDeadline, "Missing-entity fixture did not reach its callback before the late snapshot.");
                    await Task.Delay(50);
                }
                Console.WriteLine("Drawing probe: missing-entity callback observed.");
                await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State,
                    baseline with { Timestamp = DateTimeOffset.UtcNow, Combatants = [.. baseline.Combatants, orb, orb with { Id = 0x40FF0002, Address = 0x12350000 }] });
                await Task.Delay(9500);
                await Setup("DACT_DRAW_THROW", "DACT_DRAW_THROW_DONE");
                await Line(OrbLine("21:00:40.000"));
                await Task.Delay(700);
                await SendAsync(HostMessageTypes.Shutdown, HostMessagePriority.Control,
                    new HostHealth("stopping", "Drawing diagnostic probe", DateTimeOffset.UtcNow));
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var log = ReadProcessLog(host).Output;
                var records = DrawingDiagnosticTests.ParseRecords(log);
                foreach (var stage in new[] { "received", "queued" })
                    Assert(records.Any(record => record.GetProperty("stage").GetString() == stage &&
                        record.GetProperty("event").GetProperty("Type").GetString() == "108" &&
                        record.GetProperty("event").GetProperty("Detail").GetString() == "BAF2"),
                        "108 ability did not reach diagnostic stage: " + stage);
                bool Stage(string stage) => records.Any(r => r.GetProperty("stage").GetString() == stage);
                foreach (var stage in new[] { "received", "queued", "inventory", "match", "condition-blocked", "fire-return", "action-return", "callback-return", "callback-throw", "exception", "entity-change" })
                    Assert(Stage(stage), "Missing real TN diagnostic stage: " + stage);
                Assert(!Stage("observer-error"), "Observer failed during U7a chain.");
                Assert(records.Any(r => r.GetProperty("stage").GetString() == "condition-blocked" && r.GetProperty("blocked").GetBoolean()), "Disabled feature condition not recorded.");
                Assert(!records.Any(r => r.GetProperty("stage").GetString() == "callback-enter" && r.GetProperty("event").GetProperty("Time").GetString() == "[21:00:20.000]"), "Diagnostics bypassed a disabled feature.");
                Assert(records.Any(MissingEntityCallback), "Missing entity prerequisite not recorded at invocation.");
                Assert(records.Any(r => r.TryGetProperty("state", out var state) && state.TryGetProperty("variables", out var variables) && variables.ValueKind == JsonValueKind.Object && variables.GetProperty("U7a1_光轮_is火safe").GetString() == "1"), "Original cast did not produce observed fire-safe variable.");
                Assert(!string.Join('\n', records.Select(r => r.GetRawText())).Contains("PRIVATE_"), "Player/NPC labels leaked into new diagnostics.");
                var output = Environment.GetEnvironmentVariable("ACTCOMPAT_DRAWING_PROBE_OUTPUT");
                if (!string.IsNullOrWhiteSpace(output)) await File.WriteAllTextAsync(output, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"Drawing diagnostics: real U7a cast/orb/disabled feature/missing+late entity/callback failure passed ({records.Length} records).");
            }
            catch
            {
                var log = ReadProcessLog(host);
                Console.Error.WriteLine("Drawing probe output:\n" + log.Output + "\n" + log.Error);
                throw;
            }
            finally
            {
                if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            }
        }
    }

    async Task ValidateDrawingSoakAsync()
    {
        if (pluginRoot is null || configRoot is null)
            throw new ArgumentException("Drawing soak requires Host.exe, plugin-root and an isolated config-root.");
        await PrepareLegacySmokeConfigurationAsync();
        var path = Path.Combine(configRoot, "Config", "Triggernometry.config.xml");
        var config = XDocument.Load(path);
        var root = config.Root!.Element("Root")!;
        // Retain the existing real 'place' fixture, but avoid TTS and unrelated actions.
        var place = new XElement(root.Descendants("Trigger").Single(x =>
            (string?)x.Attribute("RegularExpression") == "ACTCOMPAT_PLACE_LINE"));
        root.RemoveNodes();
        root.Add(new XElement("Triggers", place, XElement.Parse("""
            <Trigger Enabled="true" Id="de843d23-862b-478c-8fc6-5f45a6a55d24" Name="Drawing lifetime cycle"
                     RegularExpression="^DACT_SOAK:(?&lt;iteration&gt;[0-9]+)$" Source="Log" Sequential="True">
              <Actions>
                <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Omen: Circle&#10;Tag: DACT_SOAK_${iteration}&#10;Pos: ${_me.Pos}&#10;Scale: 1&#10;t: 30" />
                <Action ActionType="NamedCallback" OrderNumber="2" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Change&#10;Tag: DACT_SOAK_${iteration}&#10;Pos: ${_me.Pos}&#10;Angle: ${_me.Heading}" />
                <Action ActionType="NamedCallback" OrderNumber="3" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Remove&#10;Tag: DACT_SOAK_${iteration}" />
              </Actions>
            </Trigger>
            """)));
        config.Save(path);
        var timer = Stopwatch.StartNew();
        var completed = 0;
        var sample = CreateTestFfxivSnapshot();
        for (var generation = 0; generation < 3; generation++)
        {
            // A new process uses the same on-disk test configuration, as a UI Host restart
            // does. No game process or user's installed configuration is touched.
            var (host, pipe, session) = await StartConnectedHostAsync(loadPlugins: true);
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
                        new HostHello("drawing-soak", "1", Environment.ProcessId, [HostProtocol.CurrentVersion]));
                    await ReadUntilAsync(pipe, HostMessageTypes.HelloAck, 90);
                    await SendAsync(HostMessageTypes.Permissions, HostMessagePriority.Control,
                        new HostPermissionSnapshot(new Dictionary<string, IReadOnlyList<string>>
                        {
                            ["triggernometry"] = ["ReadCombatLogs", "ReadLocalConfiguration"],
                            ["postnamazu"] = ["ReadCombatLogs", "ReadLocalConfiguration", "GameCommand"],
                        }, ["triggernometry", "postnamazu"]));
                    var ready = await ReadUntilAsync(pipe, HostMessageTypes.Health, 90);
                    Assert(ready.Payload.Deserialize<HostHealth>()?.State == "plugins.ready", "Soak plugins not ready.");
                    HostFfxivEntitySnapshot? baseline = null;
                    var territory = 1363u;
                    for (var iteration = 0; iteration < 400; iteration++)
                    {
                        if (iteration % 100 == 0)
                        {
                            territory = iteration % 200 == 0 ? 1363u : 1325u;
                            await SendAsync(HostMessageTypes.ZoneChanged, HostMessagePriority.Critical,
                                new HostZoneEvent(territory, "Drawing lifetime test", DateTimeOffset.UtcNow));
                            baseline = null;
                        }
                        var player = sample.Combatants[0] with
                        {
                            PosX = 80 + iteration % 40 + generation,
                            PosY = generation + iteration % 3,
                            PosZ = 85 + iteration % 30,
                            Heading = (iteration % 4) * MathF.PI / 2,
                        };
                        var snapshot = sample with { TerritoryId = territory, Timestamp = DateTimeOffset.UtcNow, Combatants = [player] };
                        if (baseline is null || iteration % 10 == 0)
                        {
                            await SendAsync(HostMessageTypes.FfxivEntities, HostMessagePriority.State, snapshot);
                            baseline = snapshot;
                        }
                        else await SendAsync(HostMessageTypes.FfxivEntityDelta, HostMessagePriority.State,
                            new HostFfxivEntityDelta(territory, snapshot.CurrentPlayerId, baseline.Timestamp, snapshot.Timestamp, [player], []));
                        await SendAsync(HostMessageTypes.CombatStarted, HostMessagePriority.Critical,
                            new HostCombatEvent(true, DateTimeOffset.UtcNow));
                        var tag = $"DACT_SOAK_{generation * 400 + iteration}";
                        var line = $"DACT_SOAK:{generation * 400 + iteration}";
                        await SendAsync(HostMessageTypes.LogBatch, HostMessagePriority.Data, new[]
                        {
                            new HostLogEvent(DateTimeOffset.UtcNow, line, false, line),
                            new HostLogEvent(DateTimeOffset.UtcNow, "ACTCOMPAT_PLACE_LINE", false, "ACTCOMPAT_PLACE_LINE"),
                        });
                        var seen = new HashSet<string>();
                        for (var commandIndex = 0; commandIndex < 4; commandIndex++)
                        {
                            var envelope = await ReadTriggerCommandAsync(pipe).WaitAsync(TimeSpan.FromSeconds(10));
                            var request = envelope.Payload.Deserialize<HostCommandRequest>()!;
                            var payload = request.Arguments["payload"];
                            Assert(request.PluginId == "postnamazu", "Soak callback lost plugin identity.");
                            if (request.Command == "postnamazu.place")
                            {
                                using var marks = JsonDocument.Parse(payload);
                                var mark = marks.RootElement.GetProperty("A");
                                Assert(mark.GetProperty("X").GetSingle() == player.PosX &&
                                    mark.GetProperty("Y").GetSingle() == player.PosY &&
                                    mark.GetProperty("Z").GetSingle() == player.PosZ,
                                    $"Waymark coordinates stopped updating at {tag}: {payload}");
                                Assert(seen.Add("place"), "Duplicate waymark callback.");
                            }
                            else
                            {
                                Assert(request.Command == "postnamazu.pictoact" &&
                                    payload.Split('\n').Any(x => x.Trim() == "Tag: " + tag),
                                    $"Drawing callback retained an old pull at {tag}: {payload}");
                                var kind = payload.StartsWith("Action: Change") ? "change" : payload.StartsWith("Action: Remove") ? "remove" : "create";
                                if (kind != "remove")
                                {
                                    var positionLine = payload.Split('\n').Single(x => x.StartsWith("Pos:"));
                                    var coordinates = positionLine[4..].Trim().Trim('<', '>').Split(',')
                                        .Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                                    // Triggernometry/PictoACT Pos is X, horizontal Y, height;
                                    // the protocol combatant uses the game's X, height, Z.
                                    Assert(coordinates.SequenceEqual(new[] { player.PosX, player.PosZ, player.PosY }),
                                        $"PictoACT coordinates stopped updating at {tag}: {payload}");
                                }
                                Assert(seen.Add(kind), "Duplicate drawing callback: " + kind);
                            }
                            // This acknowledges the game-side boundary only. Real game memory
                            // placement and native VFX rendering are outside this offline test.
                            await SendAsync(HostMessageTypes.CommandResult, HostMessagePriority.Control,
                                new HostCommandResult(true, "completed", "offline-soak"), envelope.CorrelationId);
                            completed++;
                        }
                        Assert(seen.SetEquals(["create", "change", "remove", "place"]), "Incomplete drawing cycle.");
                        await SendAsync(HostMessageTypes.CombatEnded, HostMessagePriority.Critical,
                            new HostCombatEvent(false, DateTimeOffset.UtcNow));
                        // Let heartbeat/timer/action workers run between cycles at the
                        // drawing resolver's normal cadence, instead of only testing bursts.
                        await Task.Delay(100);
                        if ((iteration + 1) % 100 == 0)
                            Console.WriteLine($"Host generation {generation + 1}: {iteration + 1}/400 cycles passed.");
                    }
                    await SendAsync(HostMessageTypes.Shutdown, HostMessagePriority.Control,
                        new HostHealth("stopping", "drawing soak restart", DateTimeOffset.UtcNow));
                    await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 90);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Assert(host.ExitCode == 0, "Soak Host did not shut down cleanly.");
                }
                catch
                {
                    if (!host.HasExited) host.Kill(entireProcessTree: true);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    var log = ReadProcessLog(host);
                    Console.Error.WriteLine($"Drawing soak stdout:\n{log.Output}\nstderr:\n{log.Error}");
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
        Console.WriteLine($"PASS 1200 real Host drawing/waymark cycles, {completed} callbacks, 3 processes / 2 restarts, full+delta entity updates, 12 zone entries; wall={timer.Elapsed.TotalSeconds:F1}s at 100 ms cadence (not an hours-long soak).");
    }
}
