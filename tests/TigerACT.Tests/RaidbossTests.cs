using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.Cactbot;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Storage;
using TigerACT.Infrastructure.Resources;
using TigerACT.Plugin;
using RainbowMage.OverlayPlugin;
using RainbowMage.OverlayPlugin.WebSocket;

internal static class RaidbossTests
{
    private const string Trigger = """
        Options.Triggers.push({
          id: 'TigerACT area', zoneId: 1238,
          timeline: [
            'hideall "--sync--"',
            '0 "--sync--" sync /TIGERACT_START/ window 10000,10000',
            '12 "全屏伤害"',
            '18 "分摊"',
          ],
          triggers: [{
            id: 'TigerACT test', regex: /TIGERACT_CALLOUT/, suppressSeconds: 1,
            alertText: () => '分散', tts: () => '分散'
          }]
        });
        """;

    internal static async Task Run(string root)
    {
        CheckPortConflict(root);
        var log = DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>();
        var paths = new PluginPaths(Path.Combine(root, "raidboss"));
        paths.EnsureCreated();
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var profile = new PluginConfiguration { EnableParsing = false, AutoStartParser = false };
        var services = new UiFixtureServices(new DirectoryInfo(paths.ConfigDirectory), profile);
        var constructor = typeof(Plugin).GetConstructors().Single();
        using var plugin = (Plugin)constructor.Invoke(constructor.GetParameters()
            .Select(p => services.Get(p.ParameterType)).ToArray());
        await ((Task)typeof(Plugin).GetField("startup", fields)!.GetValue(plugin)!).WaitAsync(TimeSpan.FromSeconds(10));
        var runtime = (SelfHostedActRuntime)typeof(Plugin).GetField("actRuntime", fields)!.GetValue(plugin)!;
        var port = LocalPort();
        var socket = $"ws://127.0.0.1:{port}/ws/";
        typeof(SelfHostedActRuntime).GetField("overlayWebSocketUri", fields)!.SetValue(runtime, socket);
        runtime.RefreshOverlayTemplates(socket);
        if (runtime.OverlayTemplates.Any(t => t.IsCactbot)) throw new Exception("Missing Cactbot files accepted");
        var installer = new CactbotPackageInstaller(paths, new PluginLogger(log));
        using var downloads = new ResourcePackManager(TestPaths.Package, TestPaths.Cache, new PluginLogger(log));
        await new BundledCactbotManager(downloads, installer).EnsureCurrentAsync(default);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/ws/");
        listener.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var oldArgs = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS");
        Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
            "--mute-audio --disable-background-networking --host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE 127.0.0.1\"");
        try
        {
            profile.EnableCactbot = true;
            runtime.StartCactbot();
            var host = runtime.RaidbossHost ?? throw new Exception("Raidboss did not start");
            var templates = runtime.OverlayTemplates.Where(t => t.IsCactbot).Select(t => t.Name).ToArray();
            foreach (var name in new[] { "Cactbot Raidboss", "Cactbot Jobs", "Cactbot Radar", "Cactbot OopsyRaidsy",
                "Cactbot Eureka", "Cactbot PullCounter", "Cactbot DPS Rdmty", "Cactbot DPS Xephero", "Cactbot Test" })
                if (!templates.Contains(name)) throw new Exception("Missing installed Cactbot template " + name);
            if (templates.Contains("Cactbot Fisher")) throw new Exception("Unavailable template was listed");
            Console.WriteLine("PASS  Cactbot installed after overlay initialization, local templates refreshed");
            var context = await (await listener.GetContextAsync().WaitAsync(token)).AcceptWebSocketAsync(null);
            using var ws = context.WebSocket;
            var calls = new ConcurrentQueue<string>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sendLock = new SemaphoreSlim(1);
            async Task Send(object data, WebSocket? client = null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
                await sendLock.WaitAsync(token);
                try { await (client ?? ws).SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token); }
                finally { sendLock.Release(); }
            }
            async Task Respond(WebSocket client)
            {
                var buffer = new byte[128 * 1024];
                while (client.State == WebSocketState.Open)
                {
                    var size = 0;
                    ValueWebSocketReceiveResult packet;
                    do
                    {
                        packet = await client.ReceiveAsync(buffer.AsMemory(size), token);
                        if (packet.MessageType == WebSocketMessageType.Close) return;
                        size += packet.Count;
                    } while (!packet.EndOfMessage && size < buffer.Length);
                    var data = JsonNode.Parse(buffer.AsSpan(0, size))!;
                    var call = data["call"]?.ToString();
                    var reply = new JsonObject { ["rseq"] = data["rseq"]?.DeepClone() };
                    switch (call)
                    {
                        case "cactbotLoadData":
                            reply["data"] = data["overlay"]?.ToString() == "options"
                                ? JsonNode.Parse("""{"raidboss":{"DefaultAlertOutput":"ttsAndText"}}""")
                                : new JsonObject();
                            break;
                        case "getCombatants": reply["combatants"] = new JsonArray(); break;
                        case "cactbotLoadUser":
                            reply["detail"] = new JsonObject
                            {
                                ["userLocation"] = "test", ["language"] = "cn", ["parserLanguage"] = "cn",
                                ["displayLanguage"] = "cn", ["gameRegion"] = "Chinese",
                                ["localUserFiles"] = new JsonObject { ["raidboss.js"] = Trigger },
                            };
                            break;
                        case "cactbotRequestState": ready.TrySetResult(); break;
                        case "cactbotSay": calls.Enqueue(data["text"]!.ToString()); break;
                    }
                    if (reply["rseq"] is not null) await Send(reply, client);
                }
            }
            var pump = Respond(ws);
            try
            {
                if (await Task.WhenAny(ready.Task, pump).WaitAsync(token) == pump)
                {
                    await pump;
                    throw new Exception("Raidboss closed its socket before initialization.");
                }
                await Send(new { type = "onPlayerChangedEvent", detail = new { name = "Test Player", id = 268435457, job = "PLD", currentHP = 90000, maxHP = 90000 } });
                await Send(new { type = "ChangeZone", zoneID = 1238, zoneName = "Test Area" });
                await Send(new { type = "onInCombatChangedEvent", detail = new { inGameCombat = true } });
                await Task.Delay(600, token);
                await Send(new { type = "onLogEvent", detail = new { logs = new[] { "TIGERACT_START", "TIGERACT_CALLOUT", "TIGERACT_CALLOUT" } } });
                var limit = Environment.TickCount64 + 4000;
                while ((calls.IsEmpty || host.LatestCactbotSnapshot.Alerts.Count == 0 ||
                    host.LatestCactbotSnapshot.Timelines.Count < 2) && Environment.TickCount64 < limit)
                    await Task.Delay(30, token);
                if (pump.IsFaulted) await pump;
                var snapshot = host.LatestCactbotSnapshot;
                var alerts = snapshot.Alerts.Select(a => a.Text).ToArray();
                var timeline = snapshot.Timelines.Select(t => t.LeftText).ToArray();
                await Task.Delay(250, token);
                if (!calls.SequenceEqual(["分散"]) || !alerts.Contains("分散") || host.TryGetLatestFrame(out _) ||
                    !timeline.Contains("全屏伤害") || !timeline.Contains("分摊"))
                    throw new Exception($"Unexpected result: speech {string.Join(',', calls)}, alerts {string.Join(',', alerts)}, bars {string.Join(',', timeline)}.");
                NativeUiTests.RenderRaidboss(plugin, "raidboss-triggered");
                Console.WriteLine("PASS  WebView2 Raidboss: two timers, one Chinese speech request and one visible native alert");

                await Send(new { type = "onPlayerChangedEvent", detail = new { name = "Test Player", id = 268435457,
                    job = "WHM", currentHP = 90000, maxHP = 90000 } });
                await Send(new { type = "ChangeZone", zoneID = 134, zoneName = "Middle La Noscea" });
                await Task.Delay(600, token);
                // The built-in striking dummy timeline synchronizes on a raw GameLog line.
                const string bow = "00|2025-01-01T00:00:00.0000000+08:00|001D|Test Player|Test Player恭敬地对木人行礼。|0000000000000000";
                await Send(new { type = "LogLine", rawLine = bow, line = bow.Split('|') });
                limit = Environment.TickCount64 + 8000;
                while (Environment.TickCount64 < limit && (!calls.Contains("集合") ||
                    !host.LatestCactbotSnapshot.Infos.Any(i => i.Text == "木人处集合")))
                    await Task.Delay(35, token);
                if (pump.IsFaulted) await pump;
                var dummy = host.LatestCactbotSnapshot;
                if (!dummy.Infos.Any(i => i.Text == "木人处集合") || !dummy.Timelines.Any(t => t.LeftText == "终极针") ||
                    calls.Count(s => s == "集合") != 1 || host.IsSuppressedOrHidden)
                    throw new Exception("Missing Summerford timeline, callout or speech");
                NativeUiTests.RenderRaidboss(plugin, "raidboss-summerford");
                Console.WriteLine("PASS  Built-in Summerford timeline, raw log sync, native Chinese callout and speech");

                const string module = "Cactbot Jobs";
                var settings = profile.GetOverlayWindowSettings(module);
                var windows = new List<IHtmlOverlayHost>();
                async Task ToggleJobs(bool open)
                {
                    typeof(Plugin).GetMethod("SetCactbotModule", fields)!.Invoke(plugin, [module, open]);
                    var busy = typeof(Plugin).GetProperty("Busy", fields)!;
                    while ((bool)busy.GetValue(plugin)!) await Task.Delay(10, token);
                    runtime.CopyActiveNativeOverlays(windows, true);
                    if (settings.IsVisible != open || settings.OpenOnStartup != open ||
                        windows.Count != (open ? 1 : 0) || !runtime.RaidbossOpen)
                        throw new Exception("Jobs toggle affected the main overlay or its own saved state");
                }
                await ToggleJobs(true);
                var jobs = windows.Single();
                if (jobs.OverlayTitle != module || !jobs.IsVisibleEditing) throw new Exception("Missing Jobs editor");
                using var jobsSocket = (await (await listener.GetContextAsync().WaitAsync(token)).AcceptWebSocketAsync(null)).WebSocket;
                var jobsPump = Respond(jobsSocket);
                try
                {
                    await Send(new { type = "onPlayerChangedEvent", detail = new { name = "Test Player", id = 268435457,
                        job = "PLD", currentHP = 90000, maxHP = 90000, currentMP = 8000, maxMP = 10000 } }, jobsSocket);
                    while (!jobs.TryGetLatestFrame(out _) && jobs.Status != OffscreenOverlayStatus.Error)
                        await Task.Delay(50, token);
                    if (!jobs.TryGetLatestFrame(out _)) throw new Exception("Jobs capture failed: " + jobs.StatusDetail);
                    settings.Left = 170;
                    settings.Top = 210;
                    settings.Width = 340;
                    settings.Height = 260;
                    await ToggleJobs(false);
                    if (jobs.IsShown || !jobs.ShutdownCompletion.IsCompletedSuccessfully || settings.IsEditing)
                        throw new Exception("Jobs survived close");
                }
                finally
                {
                    jobsSocket.Abort();
                    try { await jobsPump; } catch (OperationCanceledException) { } catch (WebSocketException) { }
                }
                await ToggleJobs(true);
                if (windows.Single() == jobs || windows.Single().Settings is not
                    { Left: 170, Top: 210, Width: 340, Height: 260, IsEditing: false })
                    throw new Exception("Reopening Jobs lost window placement");
                await runtime.StopCactbotAsync().WaitAsync(token);
                if (settings.IsVisible || windows.Single().IsShown || !windows.Single().ShutdownCompletion.IsCompletedSuccessfully)
                    throw new Exception("Jobs survived Cactbot shutdown");
                Console.WriteLine("PASS  Cactbot Jobs WebView2 frame, standalone close, placement restore and master shutdown");

                const string customKey = "custom-smoke";
                var customHtml = Path.Combine(root, "custom-overlay.html");
                File.WriteAllText(customHtml, """
                    <!doctype html>
                    <html><body style="margin:0;background:rgba(18,24,36,0.85);color:#38d6df;font:20px sans-serif;padding:12px;">
                    <div id="status">Loading...</div>
                    <script>
                      const match = /[?&]OVERLAY_WS=([^&]+)/i.exec(location.href);
                      if (match) {
                        const ws = new WebSocket(decodeURIComponent(match[1]));
                        ws.onopen = () => { document.getElementById('status').textContent = 'Connected'; };
                        ws.onmessage = e => {
                          if (e.data !== 'compact') {
                            document.body.style.background = e.data;
                            return;
                          }
                          document.documentElement.style.pointerEvents = 'none';
                          document.body.style.background = 'transparent';
                          document.body.innerHTML = '<canvas style="position:fixed;inset:0;width:100%;height:100%;background:#456"></canvas>' +
                            '<button style="pointer-events:auto;position:fixed;left:10vw;top:10vh;width:20vw;height:20vh">Test</button>';
                          document.querySelector('button').onclick = () => document.body.replaceChildren();
                        };
                      }
                    </script></body></html>
                    """);
                var customSettings = profile.GetOverlayWindowSettings(customKey);
                customSettings.DisplayName = "测试自定义悬浮窗";
                customSettings.SourceUrl = customHtml;
                customSettings.ConnectionMode = OverlayConnectionMode.Auto;
                customSettings.SetClickThrough(false);
                if (!runtime.ShowHtmlOverlay(customKey))
                    throw new Exception("Custom HTML overlay failed to open");
                runtime.CopyActiveNativeOverlays(windows, true);
                var customHost = windows.Single(w => w.OverlayTitle == customKey);
                using var customSocket = (await (await listener.GetContextAsync().WaitAsync(token)).AcceptWebSocketAsync(null)).WebSocket;
                var customDeadline = Environment.TickCount64 + 10000;
                while (Environment.TickCount64 < customDeadline &&
                    (customSettings.ConnectionState != OverlayConnectionState.Connected || !customHost.TryGetLatestFrame(out _)))
                {
                    await Task.Delay(50, token);
                }
                if (customSettings.ConnectionState != OverlayConnectionState.Connected ||
                    customSettings.DetectedConnectionMode != OverlayConnectionMode.OverlayPlugin ||
                    !customHost.TryGetLatestFrame(out _))
                {
                    throw new Exception($"Custom HTML overlay failed: state={customSettings.ConnectionState} ({customSettings.ConnectionStateDetail}), status={customHost.Status} ({customHost.StatusDetail})");
                }
                var browser = (OffscreenHtmlOverlayHost)customHost;
                browser.SetCapturePolicy(true, 15);
                foreach (var color in new[] { "red", "blue" })
                {
                    await customSocket.SendAsync(System.Text.Encoding.UTF8.GetBytes(color), WebSocketMessageType.Text, true, token);
                    var until = Environment.TickCount64 + 5000;
                    while (true)
                    {
                        using var lease = browser.Frames.Acquire(0);
                        if (lease != null && lease.Frame.RgbaPixels[color == "red" ? 0 : 2] == 255 &&
                            lease.Frame.RgbaPixels[1] == 0) break;
                        if (Environment.TickCount64 >= until) throw new Exception("Missing WebView2 repaint: " + color);
                        await Task.Delay(30, token);
                    }
                }
                async Task WaitForRegions(int? count, HtmlOverlayInput.BrowserInputRegion? previous = null)
                {
                    var until = Environment.TickCount64 + 5000;
                    while (browser.InputRegion?.Rectangles.Length != count ||
                        (previous is not null && ReferenceEquals(previous, browser.InputRegion)))
                    {
                        if (Environment.TickCount64 >= until)
                            throw new Exception($"Expected {count} web input regions, got {browser.InputRegion?.Rectangles.Length}.");
                        await Task.Delay(25, token);
                    }
                }
                await WaitForRegions(1);
                var expanded = browser.InputRegion;
                await customSocket.SendAsync("compact"u8.ToArray(), WebSocketMessageType.Text, true, token);
                await WaitForRegions(1, expanded);
                var region = browser.InputRegion!;
                var control = region.Rectangles.Single();
                if (!control.Contains(region.ViewportSize.Width * 0.2f, region.ViewportSize.Height * 0.2f) ||
                    control.Contains(region.ViewportSize.Width * 0.5f, region.ViewportSize.Height * 0.5f))
                    throw new Exception($"Unexpected input area {control} in {region.ViewportSize}.");
                customSettings.SetClickThrough(true);
                browser.ApplySettings();
                await WaitForRegions(null);
                customSettings.SetClickThrough(false);
                browser.ApplySettings();
                await WaitForRegions(1);
                customSettings.SetEditing(true);
                browser.ApplySettings();
                await WaitForRegions(null);
                customSettings.SetEditing(false);
                browser.ApplySettings();
                if (customSettings.IsClickThrough) throw new Exception("Layout editing reset click-through.");
                await WaitForRegions(1);
                if (!runtime.HideHtmlOverlay(customKey) || customSettings.IsClickThrough)
                    throw new Exception("Closing the web overlay reset click-through.");
                await WaitForRegions(null);
                if (!runtime.ShowHtmlOverlay(customKey) || customSettings.IsClickThrough)
                    throw new Exception("Reopening the web overlay reset click-through.");
                await WaitForRegions(1);
                var x = browser.ViewportWidth * 0.2f;
                var y = browser.ViewportHeight * 0.2f;
                browser.ForwardMouseButton(true, 0, x, y, 1, 1);
                browser.ForwardMouseButton(false, 0, x, y, 1, 0);
                await WaitForRegions(0);
                async Task WaitForPaint(bool empty)
                {
                    var until = Environment.TickCount64 + 5000;
                    while (true)
                    {
                        using (var lease = browser.Frames.Acquire(0))
                        {
                            if (lease != null && MemoryMarshal.Cast<byte, uint>(lease.Frame.RgbaPixels)
                                    .ContainsAnyExceptInRange(0u, 0x00ffffffu) != empty) return;
                        }
                        if (Environment.TickCount64 >= until) throw new Exception($"Stale web frame, expected empty={empty}.");
                        await Task.Delay(25, token);
                    }
                }
                await WaitForPaint(true);
                await customSocket.SendAsync("compact"u8.ToArray(), WebSocketMessageType.Text, true, token);
                await WaitForRegions(1);
                await WaitForPaint(false);
                Console.WriteLine("PASS  WebView2 CSS input regions, click-through toggle, hide on click and restore");
                customSocket.Abort();
                if (browser.Frames.TargetFps != 15 || !browser.TryGetLatestFrame(out var beforeExit))
                    throw new Exception("Could not apply the live capture policy");
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                typeof(OffscreenHtmlOverlayHost).GetMethod("PostToSta", flags)!.Invoke(browser, [(Action)(() =>
                {
                    try
                    {
                        typeof(OffscreenHtmlOverlayHost).GetMethod("BrowserExited", flags)!.Invoke(browser, null);
                        exited.SetResult();
                    }
                    catch (Exception ex) { exited.TrySetException(ex); }
                })]);
                await exited.Task.WaitAsync(token);
                if (browser.Status != OffscreenOverlayStatus.Error || browser.InputRegion is not null ||
                    browser.TryGetLatestFrame(out _) || !browser.Reload())
                    throw new Exception("Stale browser survived exit or reload was not accepted");
                using var reopened = (await (await listener.GetContextAsync().WaitAsync(token)).AcceptWebSocketAsync(null)).WebSocket;
                while (!browser.TryGetLatestFrame(out var restored) || restored.FrameId <= beforeExit.FrameId)
                    await Task.Delay(50, token);
                if (browser.Status != OffscreenOverlayStatus.Ready) throw new Exception("Reload did not restore WebView2");
                reopened.Abort();
                await runtime.DeleteHtmlOverlayAsync(customKey).WaitAsync(token);
                if (customSettings.IsClickThrough)
                    throw new Exception("Disposing the browser reset the saved click-through preference.");
                if (customHost.IsShown || !customHost.ShutdownCompletion.IsCompletedSuccessfully)
                    throw new Exception("Custom HTML overlay survived deletion");
                Console.WriteLine("PASS  Web overlay click-through survives editing, close, reopen and disposal");
                Console.WriteLine("PASS  Custom WebView2 repaints, OVERLAY_WS auto-detection, crash recovery and async deletion");
            }
            finally
            {
                await timeout.CancelAsync();
                try { await pump; } catch (OperationCanceledException) { } catch (WebSocketException) { }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Raidboss timed out: {runtime.RaidbossHost?.Status} {runtime.RaidbossHost?.StatusDetail}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", oldArgs);
            await runtime.StopCactbotAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (runtime.RaidbossOpen || profile.GetOverlayWindowSettings(SelfHostedActRuntime.CactbotOverlayName).IsVisible)
                throw new Exception("Raidboss survived shutdown");
        }
    }

    private static void CheckPortConflict(string root)
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.ExclusiveAddressUse = true;
        other.Start();
        var occupied = ((IPEndPoint)other.LocalEndpoint).Port;
        using var container = new TinyIoCContainer();
        container.Register<ILogger>(DispatchProxy.Create<ILogger, NoOpPluginLogProxy>());
        var config = new PluginConfig(Path.Combine(root, "overlay.json"), container)
            { WSServerIP = "127.0.0.1", WSServerPort = occupied };
        container.Register<IPluginConfig>(config);
        var server = new ServerController(container);
        try
        {
            if (!OverlayWebSocketEndpointSwitch.EnsureStarted(server, config) ||
                server.Port == occupied || server.Port != config.WSServerPort || server.Address != "127.0.0.1")
                throw new InvalidOperationException("OverlayPlugin failed to select a free loopback port.");
            var port = server.Port;
            if (!OverlayWebSocketEndpointSwitch.EnsureStarted(server, config) || server.Port != port)
                throw new InvalidOperationException("An active listener moved unexpectedly.");
            Console.WriteLine("PASS  OverlayPlugin local port conflict and listener reuse");
        }
        finally { server.Stop(); }
    }

    private static int LocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
