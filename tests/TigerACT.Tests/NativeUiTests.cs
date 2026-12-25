using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Lumina.Data.Files;
using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Excel;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Meter;
using TigerACT.Plugin;
using TigerACT.Protocol;
using TigerACT.ActRuntime;
using TigerACT.Infrastructure.Resources;
using System.Collections.Concurrent;

internal static class NativeUiTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static unsafe NativeUiRasterizer SetupFonts()
    {
        var io = ImGui.GetIO();
        io.IniFilename = null;
        io.LogFilename = null;
        io.DeltaTime = 1f / 60;
        ushort* ranges = stackalloc ushort[] { 0x20, 0x024f, 0x2000, 0x30ff, 0x4e00, 0x9fff, 0xff00, 0xffef, 0 };
        io.Fonts.AddFontFromFileTTF(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts),
            "msyh.ttc"), 17, default, ranges);
        if (!io.Fonts.Build()) throw new Exception("Font atlas failed");
        return new NativeUiRasterizer(io.Fonts);
    }

    internal static void RenderRaidboss(Plugin plugin, string name)
    {
        NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "cimgui.dll"));
        var context = ImGui.CreateContext();
        try
        {
            var raster = SetupFonts();
            var io = ImGui.GetIO();
            io.DisplaySize = new(1280, 780);
            var draw = typeof(Plugin).GetMethod("DrawWebOverlays", Private)!;
            for (var i = 0; i < 20; i++)
            {
                ImGui.NewFrame();
                draw.Invoke(plugin, [true, false]);
                ImGui.Render();
            }
            var data = ImGui.GetDrawData();
            if (data.TotalVtxCount < 100) throw new Exception("WebView2 events did not produce a native frame");
            if (Environment.GetEnvironmentVariable("TIGERACT_UI_OUTPUT") is { } output)
            {
                Directory.CreateDirectory(output);
                raster.Save(data, Path.Combine(output, name + ".png"));
            }
        }
        finally
        {
            typeof(Plugin).GetMethod("ReleaseOverlayRenderer", Private)!.Invoke(plugin, null);
            ImGui.DestroyContext(context);
        }
    }

    internal static void Run(string root)
    {
        NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "cimgui.dll"));
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            var raster = SetupFonts();
            var output = Environment.GetEnvironmentVariable("TIGERACT_UI_OUTPUT");
            if (output != null) Directory.CreateDirectory(output);
            var config = new PluginConfiguration { EnableParsing = false, AutoStartParser = false };
            var services = new UiFixtureServices(new DirectoryInfo(root), config);
            using var game = Environment.GetEnvironmentVariable("TIGERACT_TEST_SQPACK") is { Length: > 0 } sqpack
                ? new Lumina.GameData(sqpack, new Lumina.LuminaOptions { LoadMultithreaded = false }) : null;
            if (game != null) services.GameIcon = id => LoadIcon(game, raster, id);
            var constructor = typeof(Plugin).GetConstructors().Single();
            using var plugin = (Plugin)constructor.Invoke(constructor.GetParameters()
                .Select(p => services.Get(p.ParameterType)).ToArray());
            if (plugin.Name != "TigerACT" || !services.Commands.ContainsKey("/tigeract") ||
                services.Commands.ContainsKey("/aact"))
                throw new Exception("Plugin or command registration failed");
            var expectedVersion = $"v{typeof(Plugin).Assembly.GetName().Version}";
            if (Plugin.PluginVersionLabel != expectedVersion ||
                Plugin.PluginRepositoryUrl != Plugin.DefaultRepositoryUrl)
                throw new Exception($"Unexpected plugin metadata: {Plugin.PluginVersionLabel} / {Plugin.PluginRepositoryUrl}");
            FieldInfo Field(string name) => typeof(Plugin).GetField(name, Private)!;
            void Set(string name, object? obj) => Field(name).SetValue(plugin, obj);
            void Draw(string name) => typeof(Plugin).GetMethod(name, Private)!.Invoke(plugin, null);
            ((Task)Field("startup").GetValue(plugin)!).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (Field("extensionError").GetValue(plugin) is string error) throw new Exception(error);
            if (Field("conflictingParser").GetValue(plugin) is string conflict) throw new Exception(conflict);
            foreach (var field in new[] { "uploads", "audioOutput", "estimates" })
            {
                var lazy = Field(field).GetValue(plugin)!;
                if ((bool)lazy.GetType().GetProperty("IsValueCreated")!.GetValue(lazy)!)
                    throw new Exception($"Unexpected startup work for {field}");
            }
            foreach (var field in new[] { "hostSupervisor", "hostCommandWorker", "pictoActOverlay", "triggernometryNativeBridge", "inGameOverlayRenderer" })
                if (Field(field).GetValue(plugin) != null) throw new Exception($"Unexpected startup work for {field}");
            bool NeedsOverlay() => (bool)typeof(Plugin).GetMethod("NeedsOverlay", Private)!.Invoke(plugin, null)!;
            if (NeedsOverlay()) throw new Exception("A native meter started the HTML overlay service.");
            Set("cactbotPrepared", true);
            if (!NeedsOverlay()) throw new Exception("Cactbot has no event source.");
            Set("cactbotPrepared", false);
            var create = typeof(Plugin).GetMethod("CreateHost", Private)!;
            Set("hostSupervisor", create.Invoke(plugin, null));
            var broker = (Task)Field("hostCommandWorker").GetValue(plugin)!;
            ((Task)typeof(Plugin).GetMethod("StopExtensionsAsync", Private)!
                .Invoke(plugin, [CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (!broker.IsCompletedSuccessfully || Field("hostSupervisor").GetValue(plugin) != null ||
                Field("hostCommandWorker").GetValue(plugin) != null)
                throw new Exception("Extension host cleanup failed.");
            Console.WriteLine("PASS  Optional services idle on startup and extension host disposal");
            var sample = Sample();
            var store = (EncounterStateStore)Field("stateStore").GetValue(plugin)!;
            store.Replace(sample, [sample, sample with { Id = Guid.NewGuid(), EnemyName = "测试目标" }]);
            var main = (Window)Field("mainWindow").GetValue(plugin)!;
            var registry = (WindowSystem)Field("windows").GetValue(plugin)!;
            if (!registry.Windows.Contains(main) || !main.RespectCloseHotkey)
                throw new InvalidOperationException("Window registration failed.");
            main.IsOpen = true;
            services.Commands["/tigeract"].Handler("/tigeract", "cactbot");
            if (Field("page").GetValue(plugin)?.ToString() != "Cactbot") throw new Exception("Cactbot command failed");
            services.Commands["/tigeract"].Handler("/tigeract", "overlays");
            if (Field("page").GetValue(plugin)?.ToString() != "Overlays") throw new Exception("Overlays command failed");
            var index = 0;
            void Render(string name, int page, bool meter = false, bool small = false, Vector2? display = null)
            {
                Set("page", Enum.ToObject(Field("page").FieldType, page));
                var size = display ?? (meter ? new Vector2(680, 500) : small ? new Vector2(626, 430) : new Vector2(930, 730));
                for (var frame = 0; frame < 3; frame++)
                {
                    io.DisplaySize = size;
                    ImGui.NewFrame();
                    ImGui.SetNextWindowPos(new Vector2(15));
                    if (meter) Draw("DrawMeter");
                    else
                    {
                        main.PreDraw();
                        ImGui.SetNextWindowSize(size - new Vector2(30));
                        var open = true;
                        var visible = ImGui.Begin(main.WindowName, ref open, main.Flags);
                        try { if (visible) main.Draw(); }
                        finally { ImGui.End(); }
                        main.PostDraw();
                    }
                    ImGui.Render();
                    var data = ImGui.GetDrawData();
                    if (frame != 2) continue;
                    if (data.TotalVtxCount < 100) throw new Exception(name + " returned an empty native frame");
                    if (output != null) raster.Save(data, Path.Combine(output, name + ".png"));
                    index++;
                }
            }
            string[] names = ["settings-meter", "history", "upload", "speech", "extensions", "settings", "cactbot", "overlays"];
            for (var i = 0; i < names.Length; i++) Render(names[i], i);

            // Verify built-in custom templates, URL normalization, adding/removing custom overlays, and UI rendering.
            var builtInTemplates = SelfHostedActRuntime.BuiltInCustomTemplates;
            if (!builtInTemplates.Any(t => t.Name == "Skyline") || !builtInTemplates.Any(t => t.Name == "Kagerou") ||
                builtInTemplates.Any(t => t.IsCactbot))
                throw new Exception("Built-in custom ACT templates are missing or misclassified.");
            if (!SelfHostedActRuntime.TryNormalizeCustomOverlayUri("https://example.com/#/timeline?scale=1", out _) ||
                !SelfHostedActRuntime.TryNormalizeCustomOverlayUri("\"C:\\overlays\\demo.html\"", out var quotedUri) ||
                !quotedUri.IsFile ||
                SelfHostedActRuntime.TryNormalizeCustomOverlayUri("not-a-url", out _))
                throw new Exception("Custom overlay URL normalization failed.");
            var addUrl = typeof(Plugin).GetMethod("AddCustomUrlOverlay", Private)!;
            var addTemplate = typeof(Plugin).GetMethod("AddTemplateOverlay", Private)!;
            var getManaged = typeof(Plugin).GetMethod("GetManagedCustomOverlays", Private)!;
            addUrl.Invoke(plugin, ["https://example.com/overlay/#/timeline", "团队时间轴", OverlayConnectionMode.Auto, true]);
            var managedAfterUrl = ((System.Collections.ICollection)getManaged.Invoke(plugin, null)!).Count;
            if (managedAfterUrl != 1 || !NeedsOverlay())
                throw new Exception("Custom URL overlay did not register or request OverlayPlugin.");
            addTemplate.Invoke(plugin, ["Skyline", "Skyline 主统计", true, getManaged.Invoke(plugin, null)!]);
            addTemplate.Invoke(plugin, ["Skyline", "Skyline 副本", false, getManaged.Invoke(plugin, null)!]);
            var managedCount = ((System.Collections.ICollection)getManaged.Invoke(plugin, null)!).Count;
            if (managedCount != 3)
                throw new Exception($"Expected 3 managed custom overlays, got {managedCount}.");
            Render("overlays-populated", 7, display: new(930, 1080));
            Render("overlays-populated-small", 7, small: true);
            foreach (var key in config.GetOverlayWindowSettingsSnapshot().Keys.ToArray())
                config.RemoveOverlayWindow(key);
            if (NeedsOverlay()) throw new Exception("Removing custom overlays did not release OverlayPlugin demand.");
            Console.WriteLine("PASS  Custom ACT overlays: URL normalization, built-in templates, duplicate instances, UI and removal");
            var pending = (ConcurrentDictionary<string, ExtensionOperation>)Field("extensionOperations").GetValue(plugin)!;
            var launch = typeof(Plugin).GetMethod("RunExtensionOperation", Private)!;
            var started = new CountdownEvent(2);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commits = 0;
            var concurrent = 0;
            var duplicates = 0;
            void BeginTransfer(string id, long bytes)
            {
                async Task Work(CancellationToken token, Func<Task> apply, ExtensionOperation operation)
                {
                    operation.TrackFile().Report(new ResourcePackDownloadProgress(bytes, 8000000));
                    if (started.IsSet) Interlocked.Increment(ref duplicates);
                    else started.Signal();
                    await release.Task.WaitAsync(token);
                    await apply();
                    if (Interlocked.Increment(ref concurrent) != 1) throw new Exception("Parallel host changes");
                    await Task.Delay(10, token);
                    Interlocked.Decrement(ref concurrent);
                    Interlocked.Increment(ref commits);
                }
                launch.Invoke(plugin, [id, "Ready", (Func<CancellationToken, Func<Task>, ExtensionOperation, Task>)Work]);
            }
            BeginTransfer("triggernometry", 4600000);
            BeginTransfer("simulant", 1200000);
            try
            {
                if (!started.Wait(TimeSpan.FromSeconds(3)) || pending.Count != 2 ||
                    (bool)typeof(Plugin).GetProperty("Busy", Private)!.GetValue(plugin)!)
                    throw new Exception("Concurrent extensions locked the entire interface.");
                BeginTransfer("simulant", 500);
                Render("extensions-progress", 4);
                Render("extensions-progress-small", 4, small: true);
            }
            finally { release.TrySetResult(); }
            Task.WhenAll(((List<Task>)Field("backgroundOperations").GetValue(plugin)!).ToArray())
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (commits != 2 || concurrent != 0 || duplicates != 0 || !pending.IsEmpty)
                throw new Exception("Duplicate, stalled or overlapping extension changes");
            Set("notice", null);
            pending["simulant"] = new ExtensionOperation { Status = new("失败", Error: "下载超时，请重试。") };
            Render("extensions-retry", 4, small: true);
            pending.Clear();
            Console.WriteLine("PASS  Concurrent extension transfers, per-item progress, duplicate prevention and serialized host changes");

            if (config.CactbotVoiceOnly) throw new Exception("New profiles hide the Raidboss overlay");
            var runtime = (SelfHostedActRuntime)Field("actRuntime").GetValue(plugin)!;
            var hostField = typeof(SelfHostedActRuntime).GetField("cactbotOverlay", Private)!;
            var raidboss = DispatchProxy.Create<IHtmlOverlayHost, UiFixtureProxy>();
            var snapshot = NativeCactbotSnapshot.Empty;
            var shown = false;
            ((UiFixtureProxy)raidboss).Handler = (m, _) => m.Name switch
            {
                "get_IsShown" => shown, "get_IsSuppressedOrHidden" => false,
                "get_IsNativeInGame" or "get_IsCactbotRaidboss" => true,
                "get_LatestCactbotSnapshot" => snapshot,
                "get_Status" => OffscreenOverlayStatus.Ready,
                _ => null,
            };
            var web = typeof(Plugin).GetMethod("DrawWebOverlays", Private)!;
            int DrawOverlay(string name, bool suppress = false)
            {
                io.DisplaySize = new(1280, 780);
                for (var i = 0; i < 24; i++)
                {
                    ImGui.NewFrame();
                    web.Invoke(plugin, [true, suppress]);
                    ImGui.Render();
                }
                var data = ImGui.GetDrawData();
                if (output != null && data.TotalVtxCount > 0) raster.Save(data, Path.Combine(output, name + ".png"));
                return data.TotalVtxCount;
            }
            config.EnableCactbot = true;
            Draw("EditRaidbossLayout");
            if (DrawOverlay("raidboss-preview") < 200) throw new Exception("Empty Raidboss preview");
            Draw("EndRaidbossEditing");
            config.CactbotSplitWindows = true;
            Draw("EditRaidbossLayout");
            if (DrawOverlay("raidboss-split-preview") < 200) throw new Exception("Empty split preview");
            var timeline = config.GetOverlayWindowSettings(SelfHostedActRuntime.CactbotTimelineOverlayName);
            var alerts = config.GetOverlayWindowSettings(SelfHostedActRuntime.CactbotAlertsOverlayName);
            if (!timeline.IsEditing || !alerts.IsEditing || timeline.Left == alerts.Left || timeline.Top == alerts.Top)
                throw new Exception("Raidboss layout sharing");
            void DragWindow(Vector2 start, Vector2 end, Action draw)
            {
                foreach (var (position, pressed) in new[] { (start, false), (start, true), (end, true), (end, true), (end, false) })
                {
                    io.AddMousePosEvent(position.X, position.Y);
                    io.AddMouseButtonEvent(0, pressed);
                    ImGui.NewFrame();
                    draw();
                    ImGui.Render();
                }
            }
            static Vector2 Position(HtmlOverlayWindowSettings s) => new(s.Left!.Value, s.Top!.Value);
            static Vector2 Size(HtmlOverlayWindowSettings s) => new(s.Width!.Value, s.Height!.Value);
            var before = Size(timeline);
            var alertSize = Size(alerts);
            var resizeCorner = Position(timeline) + before - new Vector2(5);
            var saveCount = services.Saves;
            void DrawWindows() => web.Invoke(plugin, [true, false]);
            DragWindow(resizeCorner, resizeCorner + new Vector2(60, 45), DrawWindows);
            if (Size(timeline) != before + new Vector2(60, 45) || Size(alerts) != alertSize ||
                services.Saves != saveCount + 1)
                throw new Exception($"Timeline resize: {before} to {Size(timeline)}, saves {services.Saves - saveCount}");
            var original = Position(timeline);
            var title = original + new Vector2(24, 14);
            DragWindow(title, title + new Vector2(50, 25), DrawWindows);
            var saved = (Position(timeline), Size(timeline));
            if (saved.Item1 != original + new Vector2(50, 25))
                throw new Exception($"Timeline move: {original} to {saved.Item1}");
            io.AddMousePosEvent(-1, -1);
            Render("cactbot-split", 6);
            Draw("EndRaidbossEditing");
            if (DrawOverlay("idle") != 0 || !timeline.IsClickThrough || !alerts.IsClickThrough)
                throw new Exception("Layout previews leaked into normal gameplay");
            Draw("EditRaidbossLayout");
            if (DrawOverlay("raidboss-reopened") < 200 || saved != (Position(timeline), Size(timeline)))
                throw new Exception("Reopening lost the Raidboss layout");
            Draw("EndRaidbossEditing");
            hostField.SetValue(runtime, raidboss);
            try
            {
                shown = true;
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                snapshot = snapshot with
                {
                    Alerts = [new(NativeCactbotAlertLevel.Alert, "分散", now)],
                    Timelines = [new("tank", "死刑", "", "remain", 12, 7.5, 4.5, false, false, "fill", "", "black", now)],
                };
                var live = DrawOverlay("raidboss-live");
                snapshot = snapshot with { Timelines = [] };
                var alertsOnly = DrawOverlay("raidboss-alert");
                if (alertsOnly < 10 || live <= alertsOnly) throw new Exception($"Raidboss live content missing: {live}, {alertsOnly}");
                config.CactbotVoiceOnly = true;
                if (DrawOverlay("voice-only") != 0) throw new Exception("Voice-only mode still drew alerts");
                config.CactbotVoiceOnly = false;
                if (DrawOverlay("suppressed", true) != 0) throw new Exception("Suppressed Raidboss still visible");
            }
            finally
            {
                hostField.SetValue(runtime, null);
                config.EnableCactbot = config.CactbotSplitWindows = false;
                Draw("ReleaseOverlayRenderer");
            }
            Console.WriteLine("PASS  Raidboss native previews, split placement, live timeline and text, voice-only mode and UI suppression");
            var uploader = typeof(Plugin).GetProperty("Uploads", Private)!.GetValue(plugin)!;
            var status = uploader.GetType().GetField("status", Private)!;
            var previous = status.GetValue(uploader);
            status.SetValue(uploader, new FflogsUploadStatus(true, true, "Tiger Test", [], false, 0, null, null));
            FflogsUploadFight[] choices = [new(0, "暗之巫女", 1704038400000), new(1, "测试目标", 1704038600000)];
            Set("preparedFights", Activator.CreateInstance(Field("preparedFights").FieldType, "Network_Test.zip", choices));
            Render("upload-fights", 2);
            Set("preparedFights", null);
            status.SetValue(uploader, previous);

            void SetConflict(string? name)
            {
                services.ActiveParser = name;
                Set("nextConflictCheck", 0L);
                Draw("CheckActiveParsers");
                var operations = (List<Task>)Field("backgroundOperations").GetValue(plugin)!;
                Task.WhenAll(operations.ToArray()).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                if ((string?)Field("conflictingParser").GetValue(plugin) != name)
                    throw new Exception("Active parser identity did not follow the plugin list.");
            }
            SetConflict("IINACT");
            Render("conflict", 5);
            SetConflict(null);
            Console.WriteLine("PASS  Parser conflict detection and recovery with recording disabled");
            Set("detail", sample);
            Set("detailMember", sample.Combatants[0].Id);
            Render("detail", 1);
            Set("detail", null);
            Set("historyMode", 2);
            Render("replay", 1);
            Render("extensions-small", 4, small: true);
            Render("compact", 0, small: true);
            if ((int)Field("historyMode").GetValue(plugin)! != 2) throw new Exception("Replay tab selection failed");
            Render("meter", 0, true);

            void ClickMeter(float x, float y)
            {
                foreach (var pressed in new[] { false, true, false })
                {
                    io.AddMousePosEvent(x, y);
                    io.AddMouseButtonEvent(0, pressed);
                    ImGui.NewFrame();
                    Draw("DrawMeter");
                    ImGui.Render();
                }
                io.AddMousePosEvent(-1, -1);
            }

            config.Meter.IsLocked = true;
            ClickMeter(115, 379);
            if (config.Meter.SortMode != MeterSortMode.Dps) throw new Exception("A click passed through the meter lock.");
            config.Meter.IsLocked = false;
            ClickMeter(40, 110);
            if ((int)Field("page").GetValue(plugin)! != 1 || (int)Field("historyMode").GetValue(plugin)! != 0)
                throw new Exception("History button failed");
            ClickMeter(485, 110);
            if ((int)Field("page").GetValue(plugin)! != 0) throw new Exception("Meter options button failed");
            var blurSaves = services.Saves;
            ClickMeter(416, 110);
            if (!config.Meter.BlurNames || services.Saves != blurSaves + 1)
                throw new Exception("Blur ID button failed");
            Render("meter-blurred", 0, true);
            ClickMeter(416, 110);
            if (config.Meter.BlurNames || services.Saves != blurSaves + 2)
                throw new Exception("Unblur ID button failed");
            ClickMeter(115, 379);
            if (config.Meter.SortMode != MeterSortMode.Taken) throw new Exception("DTPS tab failed");
            Render("meter-taken", 0, true);
            ClickMeter(165, 165);
            if (Field("detailKind").GetValue(plugin) is not ActionSummaryKind.IncomingDamage)
                throw new Exception("DTPS detail failed");
            Render("detail-taken", 1);
            if (Field("detailKind").GetValue(plugin) is not ActionSummaryKind.IncomingDamage)
                throw new Exception("DTPS detail tab was reset");
            Set("detail", null);
            Render("meter-return", 0, true);
            ClickMeter(180, 379);
            if (config.Meter.SortMode != MeterSortMode.Hps) throw new Exception("HPS tab failed");
            Render("meter-heal", 0, true);
            ClickMeter(452, 110);
            if (!(bool)Field("meterCollapsed").GetValue(plugin)!) throw new Exception("Fold failed");
            Render("meter-folding", 0, true);
            var midFold = (float)Field("meterExpandProgress").GetValue(plugin)!;
            if (midFold <= 0f || midFold >= 1f) throw new Exception($"Fold animation did not interpolate: {midFold}");
            for (var i = 0; i < 12; i++) { ImGui.NewFrame(); Draw("DrawMeter"); ImGui.Render(); }
            if ((float)Field("meterExpandProgress").GetValue(plugin)! != 0f) throw new Exception("Fold animation did not finish");
            Render("meter-folded", 0, true);
            ClickMeter(452, 110);
            if ((bool)Field("meterCollapsed").GetValue(plugin)!) throw new Exception("Unfold failed");
            Render("meter-expanding", 0, true);
            var midExpand = (float)Field("meterExpandProgress").GetValue(plugin)!;
            if (midExpand <= 0f || midExpand >= 1f) throw new Exception($"Unfold animation did not interpolate: {midExpand}");
            for (var i = 0; i < 12; i++) { ImGui.NewFrame(); Draw("DrawMeter"); ImGui.Render(); }
            if ((float)Field("meterExpandProgress").GetValue(plugin)! != 1f) throw new Exception("Unfold animation did not finish");
            ClickMeter(50, 379);
            if (config.Meter.SortMode != MeterSortMode.Dps) throw new Exception("DPS tab failed");
            ClickMeter(452, 110);
            for (var i = 0; i < 12; i++) { ImGui.NewFrame(); Draw("DrawMeter"); ImGui.Render(); }
            if ((float)Field("meterExpandProgress").GetValue(plugin)! != 0f) throw new Exception("DPS fold animation did not finish");
            Render("meter-folded-dps", 0, true);
            Set("detail", null);
            Set("detailMember", null);
            ClickMeter(165, 165);
            if ((string?)Field("detailMember").GetValue(plugin) != sample.Combatants[1].Id)
                throw new Exception("Collapsed meter did not show the local player's row");
            Set("detail", null);
            Set("detailMember", null);
            ClickMeter(452, 110);
            for (var i = 0; i < 12; i++) { ImGui.NewFrame(); Draw("DrawMeter"); ImGui.Render(); }
            if ((float)Field("meterExpandProgress").GetValue(plugin)! != 1f) throw new Exception("DPS unfold animation did not finish");
            void DragMeter(Vector2 start, Vector2 end) => DragWindow(start, end, () => Draw("DrawMeter"));
            var initialPosition = (Vector2)Field("meterPosition").GetValue(plugin)!;
            var corner = initialPosition + new Vector2(474, 294);
            var saves = services.Saves;
            DragMeter(corner, corner + new Vector2(85, -100));
            if (config.Meter.Width != 565 || config.Meter.Height != 200 || services.Saves != saves + 1 ||
                !initialPosition.Equals(Field("meterPosition").GetValue(plugin)))
                throw new Exception($"Meter drag failed: {config.Meter.Width} x {config.Meter.Height}, saves {services.Saves - saves}.");
            Render("meter-resized", 0, true);
            corner += new Vector2(85, -100);
            config.Meter.IsLocked = true;
            config.Meter.ClickThroughWhenLocked = false;
            DragMeter(corner, corner - new Vector2(100));
            if (config.Meter.Width != 565 || config.Meter.Height != 200) throw new Exception("Locked meter resized");
            config.Meter.IsLocked = false;
            config.Meter.ClickThroughWhenLocked = true;
            Render("meter-unlocked", 0, true);
            ClickMeter(corner.X, corner.Y);
            ClickMeter(corner.X, corner.Y);
            if (config.Meter.Height != 0) throw new Exception("Automatic height was not restored");
            config.Meter.Width = 480;
            Render("meter-auto", 0, true);
            Console.WriteLine("PASS  Native meter corner drag, scroll, lock, single save and automatic height");
            var alliance = sample with
            {
                PartyCapacity = 24,
                Combatants = Enumerable.Range(0, 3).SelectMany(group => sample.Combatants.Select((m, i) => m with
                {
                    Id = $"{group}{m.Id}", PartyGroup = group + 1, IsLocalPlayer = group == 0 && m.IsLocalPlayer,
                    Name = group == 0 ? m.Name : $"队员 {group * 8 + i + 1}",
                    EncDps = m.EncDps * (1 - group * 0.15),
                    TotalDamage = (long)(m.TotalDamage * (1 - group * 0.15)),
                })).ToArray()
            };
            store.Replace(alliance, [sample]);
            config.Meter.DisplayScope = MeterDisplayScope.Party;
            ClickMeter(235, 379);
            var meter = (MeterService)Field("meterService").GetValue(plugin)!;
            if (meter.GetRows().Count != 24) throw new Exception("Alliance tab failed");
            Render("meter-alliance", 0, true, display: new(680, 820));
            Render("meter-viewport", 0, true);
            ClickMeter(235, 485);
            if (meter.GetRows().Count != 8 || config.Meter.DisplayScope != MeterDisplayScope.Party)
                throw new Exception("Viewport footer or scope restoration failed");
            store.Replace(sample, [sample]);
            config.Meter.Width = 280;
            Render("meter-small", 0, true);
            config.Meter.Width = 303;
            config.Meter.FontScale = 0.86f;
            config.Meter.IsLocked = true;
            config.Meter.ClickThroughWhenLocked = false;
            Render("meter-locked-small", 0, true);
            config.Meter.IsLocked = false;
            Render("meter-unlocked-small", 0, true);
            var bottomRight = (Vector2)Field("meterPosition").GetValue(plugin)! + new Vector2(255, 258);
            DragMeter(bottomRight, bottomRight + new Vector2(86, -43));
            if (Math.Abs(config.Meter.Width * .86f - 346) > 1 || Math.Abs(config.Meter.Height * .86f - 220) > 1)
                throw new Exception($"Scaled meter drag failed: {config.Meter.Width} x {config.Meter.Height}");
            Render("meter-resized-small", 0, true);
            io.FontGlobalScale = 1.5f;
            config.Meter.Width = 303;
            config.Meter.Height = 0;
            Render("meter-combined-scale", 0, true, display: new(1000, 680));
            bottomRight = (Vector2)Field("meterPosition").GetValue(plugin)! + new Vector2(385, 386);
            DragMeter(bottomRight, bottomRight + new Vector2(129, -64));
            if (Math.Abs(config.Meter.Width * 1.29f - 519) > 1 || Math.Abs(config.Meter.Height * 1.29f - 327) > 1)
                throw new Exception($"Combined meter scales failed: {config.Meter.Width} x {config.Meter.Height}");
            config.Meter.FontScale = 1;
            config.Meter.Width = 480;
            config.Meter.Height = 0;
            Render("meter-scaled", 0, true, display: new(1000, 680));
            Render("settings-scaled", 0, display: new(1380, 1080));
            io.FontGlobalScale = 1f;
            config.Meter.Layout = MeterLayout.Horizontal;
            Render("horizontal", 0, true);
            config.Meter.BlurNames = true;
            Render("horizontal-blurred", 0, true);
            config.Meter.BlurNames = false;
            Set("meterCollapsed", true);
            Set("meterExpandProgress", 0f);
            Render("horizontal-folded", 0, true);
            Set("meterCollapsed", false);
            Set("meterExpandProgress", 1f);
            Console.WriteLine("PASS  " + index + " native ImGui views with simulated Dalamud services");
        }
        finally
        {
            ImGui.DestroyContext(context);
        }
    }

    private static ISharedImmediateTexture LoadIcon(Lumina.GameData game, NativeUiRasterizer raster, uint id)
    {
        var path = $"ui/icon/{id / 1000 * 1000:000000}/{id:000000}";
        var file = game.GetFile<TexFile>(path + "_hr1.tex") ?? game.GetFile<TexFile>(path + ".tex")
            ?? throw new FileNotFoundException(path);
        var pixels = file.ImageData.ToArray();
        for (var i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        var texture = new ImTextureID(id);
        raster.AddTexture(texture, pixels, file.Header.Width, file.Header.Height);
        var wrap = DispatchProxy.Create<IDalamudTextureWrap, UiFixtureProxy>();
        ((UiFixtureProxy)(object)wrap).Handler = (method, _) => method.Name == "get_Handle" ? texture : null;
        var shared = DispatchProxy.Create<ISharedImmediateTexture, UiFixtureProxy>();
        ((UiFixtureProxy)(object)shared).Handler = (method, _) => method.Name == "GetWrapOrDefault" ? wrap : null;
        return shared;
    }

    internal static Encounter Sample()
    {
        string[] names = ["星河旅人", "Tiger Test", "山吹", "夜空下的冒险者", "流星", "月光", "闪电", "海边的风"];
        string[] jobs = ["SAM", "PCT", "VPR", "BRD", "DRK", "WAR", "AST", "WHM"];
        var members = names.Select((name, i) =>
        {
            var damage = 8323100 - 856900 * i;
            var dps = damage / 315.0;
            return new Combatant((0x10000001 + i).ToString("X"), name, jobs[i], i == 1, damage,
                i > 5 ? 3278000 - i * 165000 : i == 5 ? 145500 : 0, i == 5 ? 1 : 0,
                dps, dps, dps, 324, 126 - i * 7, 17, Rdps: dps - 120,
                DirectHits: 110 - 9 * i, HighestDamage: 236970 - i * 21200, PartyGroup: 1,
                TotalDamageTaken: 332740 + i * 7130 + (i is 4 or 5 ? 410000 : 0),
                TotalHealingTaken: 279000 + i * 12220, TotalOverheal: i > 5 ? 720000 - 45600 * i : 0,
                HealHits: i > 5 ? 211 : 0, CriticalHeals: i > 5 ? 79 - 2 * i : 0);
        }).ToArray();
        var now = DateTimeOffset.Now;
        return new Encounter(Guid.NewGuid(), now.AddSeconds(-315), now, "伊甸希望乐园", "暗之巫女", members, [],
            [new(members[0].Id, "纷乱雪月花", 3392000, 0, 17, 7, 3), new(members[0].Id, "剑气", 1876000, 0, 23, 4, 5)])
            { CombatDuration = TimeSpan.FromSeconds(315), PartyCapacity = 8 };
    }
}

internal sealed class UiFixtureServices(DirectoryInfo directory, PluginConfiguration config)
{
    internal int Saves { get; private set; }
    internal Dictionary<string, CommandInfo> Commands { get; } = new();
    internal object PluginConfig { get; set; } = config;
    internal Func<uint, ISharedImmediateTexture>? GameIcon { get; set; }
    internal string? ActiveParser { get; set; }
    private readonly Dictionary<Type, object> services = new();
    internal object Get(Type type)
    {
        if (type == typeof(IDataManager)) return new EmptyGameTables();
        if (services.TryGetValue(type, out var service)) return service;
        service = DispatchProxy.Create(type, typeof(UiFixtureProxy));
        ((UiFixtureProxy)service).Handler = Invoke;
        services[type] = service;
        return service;
    }

    private object? Invoke(MethodInfo method, object?[] args)
    {
        var type = method.ReturnType;
        switch (method.Name)
        {
            case "AddHandler": return Commands.TryAdd((string)args[0]!, (CommandInfo)args[1]!);
            case "RemoveHandler": return Commands.Remove((string)args[0]!);
            case "GetFromGameIcon" when args[0] is GameIconLookup icon: return GameIcon?.Invoke(icon.IconId);
            case "get_AssemblyLocation": return new FileInfo(Path.Combine(TestPaths.Package, "TigerACT.dll"));
            case "get_ConfigDirectory": return directory;
            case "get_ConfigFile": return new FileInfo(directory.FullName + ".json");
            case "get_UiBuilder": return Get(type);
            case "GetPluginConfig": return PluginConfig;
            case "SavePluginConfig": Saves++; return null;
            case "get_InstalledPlugins":
            {
                var element = type.GenericTypeArguments.Single();
                var parsers = Array.CreateInstance(element, ActiveParser == null ? 0 : 1);
                if (ActiveParser == null) return parsers;
                var parser = DispatchProxy.Create(element, typeof(UiFixtureProxy));
                ((UiFixtureProxy)parser).Handler = (m, _) => m.Name switch
                {
                    "get_IsLoaded" => true, "get_InternalName" => ActiveParser, _ => null,
                };
                parsers.SetValue(parser, 0);
                return parsers;
            }
            case "get_IsInFrameworkUpdateThread": return true;
            case "RunOnFrameworkThread" when args[0] is Action action:
                action(); return Task.CompletedTask;
            case "ScanText": throw new InvalidOperationException("No live game.");
            case "Error" when args.FirstOrDefault() is Exception exception:
                Console.Error.WriteLine(exception); break;
        }
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type == typeof(string)) return string.Empty;
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public class UiFixtureProxy : DispatchProxy
{
    public required Func<MethodInfo, object?[], object?> Handler;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
}


internal sealed class EmptyGameTables : IDataManager
{
    public ClientLanguage Language => ClientLanguage.English;
    public Lumina.GameData GameData => null!;
    public ExcelModule Excel => null!;
    public bool HasModifiedGameDataFiles => false;
    public ExcelSheet<T> GetExcelSheet<T>(ClientLanguage? language = null, string? name = null)
        where T : struct, IExcelRow<T> => null!;
    public SubrowExcelSheet<T> GetSubrowExcelSheet<T>(ClientLanguage? language = null, string? name = null)
        where T : struct, IExcelSubrow<T> => null!;
    public FileResource? GetFile(string path) => null;
    public T? GetFile<T>(string path) where T : FileResource => null;
    public Task<T> GetFileAsync<T>(string path, CancellationToken token) where T : FileResource => Task.FromResult<T>(null!);
    public bool FileExists(string path) => false;
}
