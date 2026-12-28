using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TigerACT.Host;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    static async Task DeleteTemporaryDirectoryWithRetryAsync(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (
                attempt < 9 && ex is IOException or UnauthorizedAccessException)
            {
                // Windows can retain a just-unloaded plugin image briefly after Host exit.
                await Task.Delay(100);
            }
        }
    }

    // Exercise version migration with the changelog already acknowledged.
    private Version TriggernometryVersion =>
        System.Reflection.AssemblyName.GetAssemblyName(triggernometryAssembly!).Version!;

    async Task PrepareLegacySmokeConfigurationAsync()
    {
        var configurationDirectory = Path.Combine(configRoot!, "Config");
        Directory.CreateDirectory(configurationDirectory);
        var configurationPath = Path.Combine(
            configurationDirectory,
            "Triggernometry.config.xml");
        var configuration = $$$"""
            <?xml version="1.0" encoding="utf-8"?>
            <Configuration DebugLevel="Verbose" LogNormalEvents="true" FfxivLogNetwork="true" ShowWelcome="false" WarnAdmin="true" UpdateNotifications="Yes" UpdateCheckMethod="External" UpdateExternalChannelUrl="http://127.0.0.1:1/should-not-run.xml" StartupTriggerType="Trigger" StartupTriggerId="00000000-0000-0000-0000-000000000000" TtsMethod="ACT" StartEndpointOnLaunch="false" AutosaveEnabled="false" Language="English (en)" PreviousNotifiedPluginVersion="{{{TriggernometryVersion}}}" PluginVersion="2.1.1.2">
              <Root Id="5eef94df-0eaf-41c7-9364-73857a7825e8" Enabled="true" Name="Host smoke">
                <Triggers>
                  <Trigger Enabled="true" Id="7bddbd49-ec9e-47ea-b6a3-2613cd86128c" Name="Standard log closed loop" RegularExpression="ACTCOMPAT_SMOKE_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_LOG_MATCH" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="7a268e31-303b-46f7-9a12-188638097b61" Name="Network equivalent closed loop" RegularExpression="ACTCOMPAT_SMOKE_LINE" Source="FFXIVNetwork">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_NETWORK_MATCH" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="8f111f41-1aa4-45cc-a426-88c991842a21" Name="ACT legacy echo line closed loop" RegularExpression="^.{15}\S+ 00:0038::echo test &lt;se\.10&gt;$" Source="Log">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_LEGACY_ECHO_MATCH" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="51997209-fb1d-4c07-80d5-d6542feeeacb" Name="C# self-reference regression" RegularExpression="ACTCOMPAT_SCRIPT_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="ExecuteScript" OrderNumber="1" ExecScriptExpression="using System.Windows.Forms;&#xD;&#xA;&#xD;&#xA;_ = typeof(MessageBox);&#xD;&#xA;Triggernometry.Core.Scripting.ScriptHelper.SetScalarVariable(false, &quot;ACTCOMPAT_SCRIPT_OK&quot;, 1);&#xD;&#xA;System.Console.WriteLine(&quot;ACTCOMPAT_SCRIPT_REFERENCE_OK&quot;);" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="1751009c-1494-44f1-9708-37af4d4dc618" Name="OverlayPlugin handler IPC closed loop" RegularExpression="ACTCOMPAT_OVERLAY_HANDLER_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="ExecuteScript" OrderNumber="1" ExecScriptExpression="using Newtonsoft.Json.Linq;&#xD;&#xA;using Triggernometry.PluginBridges;&#xD;&#xA;&#xD;&#xA;var response = ModuleEvents.CallOverlayHandler(JObject.Parse(&quot;{\&quot;call\&quot;:\&quot;getLanguage\&quot;}&quot;));&#xD;&#xA;System.Console.WriteLine(&quot;ACTCOMPAT_OVERLAY_HANDLER_OK:&quot; + response[&quot;language&quot;]);" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="d97e5f16-f275-44d9-be68-c46e646e5a42" Name="Required ACT plugin order closed loop" RegularExpression="ACTCOMPAT_PLUGIN_ORDER_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="ExecuteScript" OrderNumber="1" ExecScriptExpression="using System.Linq;&#xD;&#xA;using Advanced_Combat_Tracker;&#xD;&#xA;&#xD;&#xA;System.Console.WriteLine(&quot;ACTCOMPAT_PLUGIN_ORDER:&quot; + string.Join(&quot;&gt;&quot;, ActGlobals.oFormActMain.ActPlugins.Select(plugin =&gt; plugin.pluginFile.Name)));" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="744a6947-da25-49a7-8353-738a88c4086e" Name="PictoACT _me callback closed loop" RegularExpression="ACTCOMPAT_PICTO_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Omen: Rect&#xD;&#xA;Delay: 2.5&#xD;&#xA;t: 5&#xD;&#xA;Pos: ${_me.Pos}&#xD;&#xA;Angle: 0 + pi/2&#xD;&#xA;Scale: 2.5, 28, 1" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="0b7c968a-c565-49ca-a02e-6ac25e096be1" Name="P1 actual entity timing probe" RegularExpression="ACTCOMPAT_ENTITY_ACTUAL:(?&lt;tid&gt;1.{7})" Source="Log" Sequential="True">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Omen: Circle&#xD;&#xA;Tag: ACTCOMPAT_ENTITY_ACTUAL_${tid}&#xD;&#xA;t: 1&#xD;&#xA;Scale: 15" />
                      <Action ActionType="Loop" OrderNumber="2" LoopDelayExpression="10">
                        <LoopCondition Enabled="true" Grouping="Or">
                          <ConditionSingle Enabled="true" ExpressionL="${_sincems}" ExpressionTypeL="Numeric" ExpressionR="300" ExpressionTypeR="Numeric" ConditionType="NumericLessEqual" />
                        </LoopCondition>
                        <LoopActions>
                          <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Change&#xD;&#xA;Tag: ACTCOMPAT_ENTITY_ACTUAL_${tid}&#xD;&#xA;Pos: ${_entity[${tid}].XY}, 0&#xD;&#xA;Theta: ${_entity[${tid}].Heading}&#xD;&#xA;PlayerHeading: ${_me.Heading}&#xD;&#xA;PlayerAddress: ${_me.Address}">
                            <Condition Enabled="true" Grouping="Or">
                              <ConditionSingle Enabled="true" ExpressionL="${_entity[${tid}].Exist}" ExpressionTypeL="String" ExpressionR="1" ExpressionTypeR="String" ConditionType="StringEqualCase" />
                            </Condition>
                          </Action>
                        </LoopActions>
                        <Condition Enabled="true" Grouping="Or">
                          <ConditionSingle Enabled="true" ExpressionL="${_entity[${tid}].HP}" ExpressionTypeL="String" ExpressionR="0" ExpressionTypeR="String" ConditionType="NumericGreater" />
                        </Condition>
                      </Action>
                      <Action ActionType="NamedCallback" OrderNumber="3" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Remove&#xD;&#xA;Tag: ACTCOMPAT_ENTITY_ACTUAL_DONE" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="534a9334-c2a2-4c2b-9edf-f3486098fe22" Name="P1 per-iteration entity timing probe" RegularExpression="ACTCOMPAT_ENTITY_RETRY:(?&lt;tid&gt;1.{7})" Source="Log" Sequential="True">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Omen: Circle&#xD;&#xA;Tag: ACTCOMPAT_ENTITY_RETRY_${tid}&#xD;&#xA;t: 1&#xD;&#xA;Scale: 15" />
                      <Action ActionType="Loop" OrderNumber="2" LoopDelayExpression="10">
                        <LoopCondition Enabled="true" Grouping="Or">
                          <ConditionSingle Enabled="true" ExpressionL="${_sincems}" ExpressionTypeL="Numeric" ExpressionR="300" ExpressionTypeR="Numeric" ConditionType="NumericLessEqual" />
                        </LoopCondition>
                        <LoopActions>
                          <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Change&#xD;&#xA;Tag: ACTCOMPAT_ENTITY_RETRY_${tid}&#xD;&#xA;Pos: ${_entity[${tid}].XY}, 0&#xD;&#xA;Theta: ${_entity[${tid}].Heading}&#xD;&#xA;PlayerHeading: ${_me.Heading}&#xD;&#xA;PlayerAddress: ${_me.Address}">
                            <Condition Enabled="true" Grouping="Or">
                              <ConditionSingle Enabled="true" ExpressionL="${_entity[${tid}].Exist}" ExpressionTypeL="String" ExpressionR="1" ExpressionTypeR="String" ConditionType="StringEqualCase" />
                            </Condition>
                          </Action>
                        </LoopActions>
                      </Action>
                      <Action ActionType="NamedCallback" OrderNumber="3" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Remove&#xD;&#xA;Tag: ACTCOMPAT_ENTITY_RETRY_DONE" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="df719e7c-6138-4c4e-9d15-bacbf41d88c9" Name="U6b P2 strict MapEffect probe" RegularExpression="^.{15}\S+ 101:.{8}:0002....:(?&lt;dir&gt;0[1-8]):" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Remove&#xD;&#xA;Tag: ACTCOMPAT_MAP_STRICT_${dir}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="a60b0098-abaa-471c-b8fd-9c295a87ce2f" Name="U6b relaxed MapEffect control" RegularExpression="^.{15}\S+ 101:[^:]*:0002....:(?&lt;dir&gt;0[1-8]):" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="PictoACT" NamedCallbackParam="Action: Remove&#xD;&#xA;Tag: ACTCOMPAT_MAP_RELAXED_${dir}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="80d5ffc0-d534-4fcb-95a7-1ee3b72519b0" Name="Mark _me expression callback closed loop" RegularExpression="ACTCOMPAT_MARK_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="mark" NamedCallbackParam="{&quot;ActorID&quot;:&quot;0x${_me.id}&quot;,&quot;MarkType&quot;:&quot;attack1&quot;,&quot;LocalOnly&quot;:true}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="a9c32bf3-3346-40e9-878e-1cbb944247c8" Name="Waymark _me expression callback closed loop" RegularExpression="ACTCOMPAT_PLACE_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="place" NamedCallbackParam="{&quot;LocalOnly&quot;:true,&quot;A&quot;:{&quot;X&quot;:${_me.x},&quot;Y&quot;:${_me.z},&quot;Z&quot;:${_me.y},&quot;Active&quot;:true}}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="2d40782b-ee43-43fc-b41c-dff46fdc8761" Name="Preset callback closed loop" RegularExpression="ACTCOMPAT_PRESET_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="preset" NamedCallbackParam="{&quot;Name&quot;:&quot;Slot 30&quot;,&quot;MapID&quot;:777,&quot;A&quot;:{&quot;X&quot;:1.25,&quot;Y&quot;:2.5,&quot;Z&quot;:-3.75,&quot;Active&quot;:true}}" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="cb7e1d82-04fd-4a93-866e-7f1f5f538d71" Name="SendKey callback closed loop" RegularExpression="ACTCOMPAT_SENDKEY_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="sendkey" NamedCallbackParam="65" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="4e30f383-db3f-480a-b7ec-d0ff20918cdd" Name="Queue callback closed loop" RegularExpression="ACTCOMPAT_QUEUE_LINE" Source="Log">
                    <Actions>
                      <Action ActionType="NamedCallback" OrderNumber="1" NamedCallbackName="queue" NamedCallbackParam="[{&quot;C&quot;:&quot;qid&quot;,&quot;P&quot;:&quot;ACTCOMPAT_QUEUE_ID&quot;,&quot;D&quot;:0},{&quot;C&quot;:&quot;command&quot;,&quot;P&quot;:&quot;//e ACTCOMPAT_QUEUE&quot;,&quot;D&quot;:0}]" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="0b595eff-da67-45ce-ab7c-1e4f7477d6d2" Name="Combat start closed loop" RegularExpression="^OnCombatStart$" Source="ACT">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_COMBAT_START" />
                    </Actions>
                  </Trigger>
                  <Trigger Enabled="true" Id="bc61e907-5ff7-4a44-8e08-395545e1dcb4" Name="Combat end closed loop" RegularExpression="^OnCombatEnd$" Source="ACT">
                    <Actions>
                      <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_COMBAT_END" />
                    </Actions>
                  </Trigger>
                </Triggers>
                <Folders>
                  <Folder Enabled="true" Id="851063af-2d80-46d1-936c-95f75f9e67bc" Name="Zone restricted" ZoneFilterEnabled="true" ZoneFilterRegularExpression="^Host Smoke Zone$">
                    <Triggers>
                      <Trigger Enabled="true" Id="72e0426f-6d28-4656-b815-eb42e9ef82f6" Name="Zone change closed loop" RegularExpression="ACTCOMPAT_ZONE_LINE" Source="Log">
                        <Actions>
                          <Action ActionType="UseTTS" OrderNumber="1" UseTTSTextExpression="ACTCOMPAT_ZONE_MATCH" />
                        </Actions>
                      </Trigger>
                    </Triggers>
                  </Folder>
                </Folders>
              </Root>
              <RepositoryRoot Name="Remote triggers" Enabled="true">
                <Repositories />
              </RepositoryRoot>
            </Configuration>
            """;
        // Repository content reaches this compatibility method through TriggernometryExport.Unserialize.
        // The smoke fixture is a local configuration, so apply the same boundary explicitly before
        // exercising Triggernometry's real action scheduler.
        await File.WriteAllTextAsync(
            configurationPath,
            HostPluginBridge.PatchTriggernometryExportXml(configuration.Trim()));

        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            postNamazuSmokePort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }

        var postNamazuConfigurationPath = Path.Combine(
            configurationDirectory,
            "PostNamazu.config.xml");
        var postNamazuConfiguration = $$"""
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <Config>
              <Port>{{postNamazuSmokePort}}</Port>
              <AutoStart>True</AutoStart>
              <Language>EN</Language>
              <Actions>
                <Command>True</Command>
                <Mark>True</Mark>
                <NormalCommand>True</NormalCommand>
                <Preset>True</Preset>
                <Queue>True</Queue>
                <SendKey>True</SendKey>
                <WayMark>True</WayMark>
              </Actions>
            </Config>
            """;
        await File.WriteAllTextAsync(
            postNamazuConfigurationPath,
            postNamazuConfiguration.Trim());
    }

    async Task<string> WaitForPostNamazuListenerAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
        Exception? lastFailure = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var content = new StringContent("ACTCOMPAT_HTTP_BRIDGE", Encoding.UTF8);
                using var response = await client.PostAsync(
                    $"http://127.0.0.1:{postNamazuSmokePort}/NamazuLog",
                    content);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastFailure = ex;
                await Task.Delay(100);
            }
        }

        throw new InvalidOperationException(
            $"PostNamazu did not listen on loopback port {postNamazuSmokePort}.",
            lastFailure);
    }

    async Task<(Process Host, HostTestPipe Pipe, string Session)> StartConnectedHostAsync(
        bool loadPlugins = false,
        bool faultInjection = false,
        string? pluginRootOverride = null,
        string? configRootOverride = null)
    {
        var session = Guid.NewGuid().ToString("N");
        var pipeName = $"TigerACT-Test-{session}";
        var startInfo = new ProcessStartInfo(hostExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment["ACTCOMPAT_HOST_PICTO_POS"] = "<1.25, 2.5, -3.75>";
        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("--session");
        startInfo.ArgumentList.Add(session);
        if (loadPlugins)
        {
            startInfo.ArgumentList.Add("--plugin-root");
            startInfo.ArgumentList.Add(pluginRootOverride ?? pluginRoot!);
            startInfo.ArgumentList.Add("--config-root");
            startInfo.ArgumentList.Add(configRootOverride ?? configRoot!);
        }
        if (faultInjection)
        {
            startInfo.ArgumentList.Add("--enable-fault-injection");
        }
        var host = Process.Start(startInfo)
                   ?? throw new InvalidOperationException("ACT Host did not start.");
        var processLog = new ProcessLog();
        processLogs[host.Id] = processLog;
        host.OutputDataReceived += (_, eventArgs) => processLog.AppendOutput(eventArgs.Data);
        host.ErrorDataReceived += (_, eventArgs) => processLog.AppendError(eventArgs.Data);
        host.BeginOutputReadLine();
        host.BeginErrorReadLine();
        var reader = new NamedPipeClientStream(
            ".",
            $"{pipeName}-h2g",
            PipeDirection.In,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var writer = new NamedPipeClientStream(
            ".",
            $"{pipeName}-g2h",
            PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var pipe = new HostTestPipe(reader, writer);
        try
        {
            await Task.WhenAll(
                reader.ConnectAsync(TimeSpan.FromSeconds(5), CancellationToken.None),
                writer.ConnectAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
            return (host, pipe, session);
        }
        catch
        {
            await pipe.DisposeAsync();
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
            }

            host.Dispose();
            throw;
        }
    }

    (string Output, string Error) ReadProcessLog(Process process)
    {
        process.WaitForExit();
        return processLogs.TryGetValue(process.Id, out var log)
            ? log.Snapshot()
            : (string.Empty, string.Empty);
    }

    async Task WaitForProcessOutputAsync(
        Process process,
        string expected,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var (output, error) = processLogs.TryGetValue(process.Id, out var log)
                ? log.Snapshot()
                : (string.Empty, string.Empty);
            if (output.Contains(expected, StringComparison.Ordinal))
            {
                return;
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Host exited before emitting '{expected}'.{Environment.NewLine}" +
                    $"stdout:{Environment.NewLine}{output}{Environment.NewLine}" +
                    $"stderr:{Environment.NewLine}{error}");
            }

            await Task.Delay(50);
        }

        var (finalOutput, finalError) = processLogs.TryGetValue(process.Id, out var finalLog)
            ? finalLog.Snapshot()
            : (string.Empty, string.Empty);
        throw new TimeoutException(
            $"Host did not emit '{expected}' within {timeout.TotalSeconds:N0} seconds." +
            $"{Environment.NewLine}stdout:{Environment.NewLine}{finalOutput}" +
            $"{Environment.NewLine}stderr:{Environment.NewLine}{finalError}");
    }

    async Task<HostEnvelope> ReadWithTimeoutAsync(HostTestPipe pipe)
        => await HostFrameCodec.ReadAsync(pipe.Reader, CancellationToken.None)
               .AsTask()
               .WaitAsync(TimeSpan.FromSeconds(3))
           ?? throw new EndOfStreamException("Host pipe closed before a frame arrived.");

    async Task<HostEnvelope> ReadUntilAsync(
        HostTestPipe pipe,
        string type,
        int maximumFrames = 10)
    {
        for (var index = 0; index < maximumFrames; index++)
        {
            var envelope = await ReadWithTimeoutAsync(pipe);
            if (envelope.Type == type)
            {
                return envelope;
            }
        }

        throw new InvalidOperationException(
            $"Host did not send {type} within {maximumFrames} frames.");
    }

    async Task<HostEnvelope> ReadTriggerCommandAsync(HostTestPipe pipe)
    {
        const int maximumFrames = 90;
        HostHeartbeat? lastHeartbeat = null;
        for (var index = 0; index < maximumFrames; index++)
        {
            var envelope = await ReadWithTimeoutAsync(pipe);
            if (envelope.Type == HostMessageTypes.CommandRequest)
            {
                return envelope;
            }

            if (envelope.Type == HostMessageTypes.Heartbeat)
            {
                lastHeartbeat = envelope.Payload.Deserialize<HostHeartbeat>();
            }
        }

        var runtime = lastHeartbeat?.Stages.FirstOrDefault(stage =>
            stage.PluginId == "triggernometry" && stage.Stage == "Runtime queues");
        var logBridge = lastHeartbeat?.Stages.FirstOrDefault(stage =>
            stage.PluginId == "act-host" && stage.Stage == "Log bridge");
        var callbacks = lastHeartbeat?.Plugins.Count > 0
            ? string.Join(
                "; ",
                lastHeartbeat.Plugins.Select(plugin =>
                    $"{plugin.PluginId}:{plugin.CompletedEvents}/{plugin.Exceptions}"))
            : "none";
        throw new InvalidOperationException(
            $"Host did not send Triggernometry command.request within {maximumFrames} frames. " +
            $"Runtime={runtime?.Detail ?? "unavailable"}; " +
            $"bridge={logBridge?.Detail ?? "unavailable"}; callbacks={callbacks}.");
    }

    string FindProjectRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "TigerACT.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the TigerACT source root.");
    }

    static void AssertThrows<TException>(Action action, string message)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
