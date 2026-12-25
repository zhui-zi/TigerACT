using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using TigerACT.ActRuntime;
using TigerACT.Meter;
using TigerACT.Overlay;
using TigerACT.Parser;
using TigerACT.Protocol;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private enum Page { Meter, History, Upload, Speech, Extensions, Settings, Cactbot, Overlays }
    private readonly WindowSystem windows = new("TigerACT");
    private readonly MainWindow mainWindow;
    private readonly FileDialogManager files = new();
    private Page page = Page.History;

    private sealed class MainWindow : Window
    {
        private readonly Plugin owner;
        private UiTheme.ThemeScope? activeTheme;

        public MainWindow(Plugin owner)
            : base("TigerACT###TigerACT_Main",
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
        {
            this.owner = owner;
            RespectCloseHotkey = true;
        }

        public override void PreDraw()
        {
            activeTheme = UiTheme.PushMainTheme();
            var viewport = ImGui.GetMainViewport().WorkSize * 0.98f;
            ImGui.SetNextWindowSizeConstraints(Vector2.Min(new Vector2(35, 21) * Em, viewport), viewport);
            ImGui.SetNextWindowSize(Vector2.Min(new Vector2(920, 710) * (Em / 17f), viewport), ImGuiCond.FirstUseEver);
        }

        public override void Draw() => owner.DrawMainWindow();

        public override void PostDraw()
        {
            activeTheme?.Dispose();
            activeTheme = null;
        }
    }

    private bool resetScroll;
    private bool resetMeter;
    private readonly Dictionary<string, float> cardHeights = new(StringComparer.Ordinal);
    private sealed record Notice(string Message, bool Error, long Expires);
    private volatile Notice? notice;
    private long lastDrawError;

    private void ShowMessage(string message, bool error = false) =>
        notice = new(message, error, Environment.TickCount64 + (error ? 15000 : 4500));

    private void OpenMainUi() => OpenPage(page);
    private void OpenSettingsUi() => OpenPage(Page.Settings);

    private void OpenPage(Page target)
    {
        page = target;
        resetScroll = true;
        mainWindow.IsOpen = true;
        mainWindow.BringToFront();
    }

    private void OnCommand(string command, string arguments)
    {
        switch (arguments.Trim().ToLowerInvariant())
        {
            case "": mainWindow.Toggle(); break;
            case "meter":
                configuration.Meter.IsVisible = !configuration.Meter.IsVisible;
                SaveConfiguration();
                break;
            case "history": OpenPage(Page.History); break;
            case "logs": OpenLocation(ResolveActiveCombatLogDirectory()); break;
            case "fflogs": OpenPage(Page.Upload); break;
            case "tts": OpenPage(Page.Speech); break;
            case "cactbot": OpenPage(Page.Cactbot); break;
            case "overlay":
            case "overlays": OpenPage(Page.Overlays); break;
            case "plugins": OpenPage(Page.Extensions); break;
            case "clear":
                logReplayController.Stop();
                meterService.SelectLiveEncounter();
                parserEngine.ResetCurrentEncounter();
                break;
            default: OpenPage(Page.Settings); break;
        }
    }

    private void OpenLocation(string location)
    {
        try
        {
            if (!Directory.Exists(location) &&
                (!Uri.TryCreate(location, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps))
            {
                ShowMessage("目录尚未创建或链接无效。", true);
                return;
            }
            Process.Start(new ProcessStartInfo(location) { UseShellExecute = true });
        }
        catch (Exception ex) { ReportFailure(ex, "打开失败"); }
    }

    private InGameOverlayRenderer? inGameOverlayRenderer;
    private List<IHtmlOverlayHost>? activeOverlays;
    private int idleOverlayFrames;

    private void DrawWebOverlays(bool active, bool suppressed)
    {
        var fusion = configuration.OverlayFusion;
        var native = NativeRaidboss;
        var showRaidboss = active && native && configuration.EnableCactbot && !configuration.CactbotVoiceOnly;
        if (active && (actRuntime.IsOverlayRunning || showRaidboss))
        {
            activeOverlays ??= new(2);
            actRuntime.CopyActiveNativeOverlays(activeOverlays, native || configuration.CactbotVoiceOnly);
            if (activeOverlays.Count != 0 || showRaidboss)
            {
                if (inGameOverlayRenderer == null)
                {
                    TigerACT.UI.Kit.DactFonts.Initialize(services.PluginInterface.UiBuilder);
                    inGameOverlayRenderer = new(textures, text, SaveConfiguration, name => SetCactbotModule(name, false), services.Log);
                }
                idleOverlayFrames = 0;
                inGameOverlayRenderer.Draw(activeOverlays, fusion, suppressed);
                if (showRaidboss) DrawRaidbossWindows(inGameOverlayRenderer, suppressed);
                return;
            }
        }
        if (inGameOverlayRenderer != null && ++idleOverlayFrames > InGameOverlayRenderer.TextureDisposeDelayFrames)
            ReleaseOverlayRenderer();
    }

    private void ReleaseOverlayRenderer()
    {
        activeOverlays = null;
        inGameOverlayRenderer?.Dispose();
        inGameOverlayRenderer = null;
        TigerACT.UI.Kit.DactFonts.Dispose();
    }

    private void Draw()
    {
        if (Volatile.Read(ref pluginDisposing) != 0) return;
        try
        {
            var runtimeActive = IsSessionActive();
            if (runtimeActive)
            {
                var fusion = configuration.OverlayFusion;
                var context = GameUiFusionPolicy.Capture(services.Condition, services.ClientState, gameGui,
                    services.PluginInterface.UiBuilder);
                var display = GameUiFusionPolicy.Evaluate(fusion, context);
                triggernometryNativeBridge?.Update(DateTimeOffset.UtcNow);
                pictoActOverlay?.Draw();
                DrawWebOverlays(true, display.SuppressOverlays);
                if (!display.SuppressMeter && configuration.Meter.IsVisible)
                    DrawMeter();
            }
            else DrawWebOverlays(false, true);
            windows.Draw();
            files.Draw();
        }
        catch (Exception ex)
        {
            if (Environment.TickCount64 < lastDrawError) return;
            lastDrawError = Environment.TickCount64 + 10000;
            ReportFailure(ex, "界面");
        }
    }

    internal const string DefaultRepositoryUrl = "https://github.com/zhui-zi/TigerACT";
    internal static readonly string PluginVersionLabel = ResolvePluginVersionLabel();
    internal static readonly string PluginRepositoryUrl = ResolvePluginRepositoryUrl();
    private static readonly string PluginRepositorySlug = ResolveRepositorySlug(PluginRepositoryUrl);

    private static string ResolvePluginVersionLabel()
    {
        var version = typeof(Plugin).Assembly.GetName().Version;
        return version is null ? "v0.0.0.0" : $"v{version}";
    }

    private static string ResolvePluginRepositoryUrl()
    {
        var value = typeof(Plugin).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(static attr => string.Equals(attr.Key, "RepositoryUrl", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? value.TrimEnd('/')
            : DefaultRepositoryUrl;
    }

    private static string ResolveRepositorySlug(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.Trim('/');
            if (!string.IsNullOrEmpty(path)) return path;
        }
        return "zhui-zi/TigerACT";
    }

    private static float Em => ImGui.GetFontSize();
    private static float UiScale => MathF.Max(0.85f, Em / 17f);

    private void DrawMainWindow()
    {
        DrawStatusBar();
        ImGui.Dummy(new Vector2(0, 2f * UiScale));
        ImGui.Separator();
        ImGui.Dummy(new Vector2(0, 4f * UiScale));

        var availX = ImGui.GetContentRegionAvail().X;
        var navWidth = Math.Clamp(availX * 0.21f, 7.8f * Em, 11.2f * Em);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, UiTheme.SidebarBg);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 10f) * UiScale);
        var nav = ImGui.BeginChild("##navigation", new Vector2(navWidth, 0), true,
            ImGuiWindowFlags.AlwaysUseWindowPadding);
        try
        {
            if (nav)
            {
                var enabledShared = extensions.Shared.AllowedPluginIds.Count;
                var cactbotError = configuration.EnableCactbot &&
                    actRuntime.RaidbossHost is { Status: OffscreenOverlayStatus.Error };
                Vector4? cactbotDot = !configuration.EnableCactbot ? null
                    : cactbotError ? UiTheme.Error
                    : actRuntime.RaidbossOpen ? UiTheme.Success
                    : UiTheme.Warning;
                Vector4? meterDot = configuration.Meter.IsVisible ? UiTheme.Accent : null;
                Vector4? uploadDot = LiveUpload ? UiTheme.Success : null;

                NavGroup("战斗与统计", first: true);
                Navigate(Page.History, "战斗记录");
                Navigate(Page.Meter, "输出悬浮窗", meterDot);
                Navigate(Page.Upload, "FF Logs", uploadDot);

                NavGroup("副本与播报");
                Navigate(Page.Cactbot, "Cactbot", cactbotDot);
                Navigate(Page.Speech, "语音播报");

                var (openCustomOverlays, customOverlayError) = CountCustomOverlayStatus();
                NavGroup("扩展与系统");
                Navigate(Page.Overlays, "自定义悬浮窗",
                    statusDot: customOverlayError ? UiTheme.Error : null,
                    badge: openCustomOverlays > 0 ? openCustomOverlays.ToString() : null);
                Navigate(Page.Extensions, "ACT 扩展", badge: enabledShared > 0 ? enabledShared.ToString() : null);
                Navigate(Page.Settings, "基础设置");

                DrawSidebarFooter();
            }
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();
        }

        ImGui.SameLine(0, 12f * UiScale);
        ImGui.PushID((int)page);
        var active = ImGui.BeginChild("##content", Vector2.Zero, false);
        try
        {
            if (!active) return;
            if (resetScroll) ImGui.SetScrollY(0);
            resetScroll = false;
            var title = page switch
            {
                Page.History when detail != null => "战斗明细",
                Page.History => "战斗记录",
                Page.Meter => "输出悬浮窗",
                Page.Upload => "FF Logs",
                Page.Cactbot => "Cactbot",
                Page.Overlays => "自定义悬浮窗",
                Page.Speech => "语音播报",
                Page.Extensions => "ACT 扩展",
                _ => "基础设置",
            };

            DrawPageHeader(title);

            if (conflictingParser is { } other)
                Callout($"检测到 {other} 正在运行，TigerACT 已暂停采集。停用该解析器后将自动恢复。", UiTheme.Warning);

            switch (page)
            {
                case Page.Meter: DrawMeterSettings(); break;
                case Page.History: DrawHistory(); break;
                case Page.Upload: DrawUpload(); break;
                case Page.Cactbot: DrawCactbot(); break;
                case Page.Overlays: DrawOverlays(); break;
                case Page.Speech: DrawSpeech(); break;
                case Page.Extensions: DrawExtensions(); break;
                case Page.Settings: DrawSettings(); break;
            }
            ImGui.Dummy(new Vector2(0, 6f * UiScale));
        }
        finally
        {
            ImGui.EndChild();
            ImGui.PopID();
        }
    }

    private static void DrawPageHeader(string title)
    {
        var draw = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var barH = Em * 1.05f;
        draw.AddRectFilled(
            start + new Vector2(0, Em * 0.08f),
            start + new Vector2(3f * UiScale, Em * 0.08f + barH),
            UiTheme.Col(UiTheme.Accent), 1.5f * UiScale);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 9f * UiScale);
        ImGui.TextUnformatted(title);
        ImGui.Dummy(new Vector2(0, 1f * UiScale));
        ImGui.Separator();
        ImGui.Dummy(new Vector2(0, 2f * UiScale));
    }

    private static void NavGroup(string label, bool first = false)
    {
        if (!first)
        {
            ImGui.Dummy(new Vector2(0, 2f * UiScale));
            ImGui.Separator();
            ImGui.Dummy(new Vector2(0, 1f * UiScale));
        }
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 4f * UiScale);
        ColorLine(UiTheme.TextMuted, label);
    }

    private void Navigate(Page target, string label, Vector4? statusDot = null, string? badge = null)
    {
        var selected = page == target;
        var availX = ImGui.GetContentRegionAvail().X;
        var itemH = MathF.Round(Em * 1.58f);
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();

        ImGui.PushID((int)target);
        var clicked = ImGui.InvisibleButton("##nav", new Vector2(availX, itemH));
        var hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        if (selected || hovered)
        {
            var bg = selected ? UiTheme.AccentSoft : new Vector4(1f, 1f, 1f, 0.045f);
            draw.AddRectFilled(pos, pos + new Vector2(availX, itemH), UiTheme.Col(bg), 5f * UiScale);
        }
        if (selected)
        {
            var barInset = 4f * UiScale;
            draw.AddRectFilled(
                pos + new Vector2(0, barInset),
                pos + new Vector2(3f * UiScale, itemH - barInset),
                UiTheme.Col(UiTheme.Accent), 1.5f * UiScale);
        }

        var textColor = selected ? UiTheme.TextPrimary : hovered ? UiTheme.TextPrimary : UiTheme.TextSecondary;
        var textY = pos.Y + (itemH - Em) * 0.5f;
        draw.AddText(new Vector2(pos.X + 10f * UiScale, textY), UiTheme.Col(textColor), label);

        if (!string.IsNullOrEmpty(badge))
        {
            var badgeSize = ImGui.CalcTextSize(badge);
            var padX = 5f * UiScale;
            var pillW = MathF.Max(badgeSize.X + padX * 2, Em * 1.2f);
            var pillH = Em * 0.95f;
            var pillMin = new Vector2(pos.X + availX - pillW - 6f * UiScale, pos.Y + (itemH - pillH) * 0.5f);
            draw.AddRectFilled(pillMin, pillMin + new Vector2(pillW, pillH), UiTheme.Col(UiTheme.ButtonBg), pillH * 0.5f);
            draw.AddText(
                new Vector2(pillMin.X + (pillW - badgeSize.X) * 0.5f, pillMin.Y + (pillH - badgeSize.Y) * 0.5f - 0.5f),
                UiTheme.Col(UiTheme.TextSecondary), badge);
        }
        else if (statusDot is { } dot)
        {
            var center = new Vector2(pos.X + availX - 10f * UiScale, pos.Y + itemH * 0.5f);
            draw.AddCircleFilled(center, 3.2f * UiScale, UiTheme.Col(dot));
        }

        if (!clicked) return;
        if (target == Page.History) detail = null;
        page = target;
        resetScroll = true;
    }

    private void DrawSidebarFooter()
    {
        var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var fullDisplay = $"github.com/{PluginRepositorySlug}";
        var padX = 4f * UiScale;
        var padY = 3f * UiScale;
        var singleLineLink = ImGui.CalcTextSize(fullDisplay).X <= availX - padX * 2;
        var linkTextHeight = singleLineLink ? Em : Em * 2f + 2f * UiScale;
        var linkButtonHeight = linkTextHeight + padY * 2;
        var spacingY = ImGui.GetStyle().ItemSpacing.Y;
        var footerHeight = 3f * spacingY + 1f + Em + linkButtonHeight + 2f * UiScale;

        var remainingY = ImGui.GetContentRegionAvail().Y - footerHeight;
        ImGui.Dummy(new Vector2(0, MathF.Max(6f * UiScale, remainingY)));
        ImGui.Separator();

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + padX);
        ColorLine(UiTheme.TextMuted, $"版本 {PluginVersionLabel}");

        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var clicked = ImGui.InvisibleButton("##sidebar_github", new Vector2(availX, linkButtonHeight));
        var hovered = ImGui.IsItemHovered();
        var rightClicked = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right);

        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            draw.AddRectFilled(pos, pos + new Vector2(availX, linkButtonHeight),
                UiTheme.Col(new Vector4(1f, 1f, 1f, 0.055f)), 5f * UiScale);
        }

        var linkColor = hovered ? UiTheme.TextPrimary : UiTheme.Accent;
        if (singleLineLink)
        {
            var textPos = new Vector2(pos.X + padX, pos.Y + padY);
            draw.AddText(textPos, UiTheme.Col(linkColor), fullDisplay);
            if (hovered)
            {
                var lineY = textPos.Y + Em;
                draw.AddLine(new Vector2(textPos.X, lineY),
                    new Vector2(textPos.X + ImGui.CalcTextSize(fullDisplay).X, lineY),
                    UiTheme.Col(linkColor), 1f);
            }
        }
        else
        {
            const string hostLine = "github.com/";
            var firstPos = new Vector2(pos.X + padX, pos.Y + padY);
            var secondPos = new Vector2(pos.X + padX, pos.Y + padY + Em + 2f * UiScale);
            draw.AddText(firstPos, UiTheme.Col(hovered ? UiTheme.TextSecondary : UiTheme.TextMuted), hostLine);
            draw.AddText(secondPos, UiTheme.Col(linkColor), PluginRepositorySlug);
            if (hovered)
            {
                var slugW = MathF.Min(availX - padX * 2, ImGui.CalcTextSize(PluginRepositorySlug).X);
                var lineY = secondPos.Y + Em;
                draw.AddLine(new Vector2(secondPos.X, lineY), new Vector2(secondPos.X + slugW, lineY),
                    UiTheme.Col(linkColor), 1f);
            }
        }

        if (hovered)
            Hint($"打开 GitHub 项目页面（右键复制地址）\n{PluginRepositoryUrl}");

        if (clicked)
            OpenLocation(PluginRepositoryUrl);
        else if (rightClicked)
        {
            ImGui.SetClipboardText(PluginRepositoryUrl);
            ShowMessage("已复制 GitHub 项目地址。");
        }
    }

    private void DrawStatusBar()
    {
        var running = parserEngine.Status.State == ParserState.Running;
        var label = running ? "停止记录" : "开始记录";
        var style = ImGui.GetStyle();
        var rightButtonsWidth = ImGui.CalcTextSize(label).X + ImGui.CalcTextSize("日志目录").X
            + style.FramePadding.X * 4 + style.ItemSpacing.X * 2;
        var leftWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X - rightButtonsWidth);
        var line = ImGui.GetCursorPos();
        var left = ImGui.GetCursorScreenPos();
        var barH = ImGui.GetFrameHeight();

        ImGui.PushClipRect(left, left + new Vector2(leftWidth, barH), true);
        try { DrawStatus(left, barH); }
        finally { ImGui.PopClipRect(); }

        ImGui.SetCursorPos(new Vector2(line.X + leftWidth + style.ItemSpacing.X, line.Y));
        if (ImGui.Button("日志目录")) OpenLocation(ResolveActiveCombatLogDirectory());
        ImGui.SameLine();
        var toggled = running
            ? DangerButton(label, CanChangeParser)
            : PrimaryButton(label, CanChangeParser);
        if (toggled) ToggleRecording(running);
    }

    private void DrawStatus(Vector2 origin, float barH)
    {
        if (!extensionOperations.IsEmpty)
        {
            foreach (var (id, operation) in extensionOperations)
            {
                if (operation.Status is not { Error: null } progress) continue;
                var detailText = $"{ExtensionPolicy.Label(id)} · {progress.Detail}";
                DrawStatusPill(origin, barH, UiTheme.Accent, detailText);
                Hint(detailText);
                return;
            }
        }
        if (notice is { } n && n.Expires > Environment.TickCount64)
        {
            var message = n.Message.ReplaceLineEndings(" ");
            DrawStatusPill(origin, barH, n.Error ? UiTheme.Error : UiTheme.Success, message);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(message.Replace("%", "%%"));
            return;
        }
        if (Busy)
        {
            DrawStatusPill(origin, barH, UiTheme.Accent, Volatile.Read(ref ready) == 0 ? "正在初始化…" : "正在应用设置…");
            return;
        }
        if (conflictingParser is not null)
        {
            DrawStatusPill(origin, barH, UiTheme.Warning, "已暂停采集");
            return;
        }

        var status = parserEngine.Status;
        var profile = actRuntime.CaptureStatus;
        var region = ResolveGameRegionSelection().EffectiveRegion == HostGameRegion.Chinese ? "国服" : "国际服";
        var (stateColor, stateLabel) = status.State switch
        {
            ParserState.Running => profile.IsRankingSafe
                ? (UiTheme.Success, "正在记录")
                : (UiTheme.Warning, "备用解析 · 不可上传"),
            ParserState.Faulted => (UiTheme.Error, "解析异常"),
            ParserState.Initializing => (UiTheme.Accent, "正在启动"),
            _ => (UiTheme.TextMuted, "已停止"),
        };

        var usedW = DrawStatusPill(origin, barH, stateColor, stateLabel);
        var count = extensions.Shared.AllowedPluginIds.Count + (configuration.EnableCactbot ? 1 : 0);
        var meta = $"{region}  ·  {count} 个已启用扩展" + (LiveUpload ? "  ·  FF Logs 实时上传中" : "");
        var draw = ImGui.GetWindowDrawList();
        var textY = origin.Y + (barH - Em) * 0.5f;
        draw.AddText(new Vector2(origin.X + usedW + 10f * UiScale, textY),
            UiTheme.Col(LiveUpload ? UiTheme.Success : UiTheme.TextMuted), meta);
    }

    private static float DrawStatusPill(Vector2 origin, float barH, Vector4 color, string text)
    {
        var draw = ImGui.GetWindowDrawList();
        var padX = 9f * UiScale;
        var dotR = 3.5f * UiScale;
        var textSize = ImGui.CalcTextSize(text);
        var pillW = padX * 2 + dotR * 2 + 6f * UiScale + textSize.X;
        var pillH = MathF.Min(barH, Em * 1.42f);
        var min = new Vector2(origin.X, origin.Y + (barH - pillH) * 0.5f);
        var max = min + new Vector2(pillW, pillH);

        draw.AddRectFilled(min, max, UiTheme.Col(UiTheme.WithAlpha(color, 0.14f)), pillH * 0.5f);
        draw.AddRect(min, max, UiTheme.Col(UiTheme.WithAlpha(color, 0.38f)), pillH * 0.5f, ImDrawFlags.None, 1f);
        draw.AddCircleFilled(new Vector2(min.X + padX + dotR, min.Y + pillH * 0.5f), dotR, UiTheme.Col(color));
        draw.AddText(new Vector2(min.X + padX + dotR * 2 + 6f * UiScale, min.Y + (pillH - textSize.Y) * 0.5f),
            UiTheme.Col(color), text);

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(new Vector2(pillW, pillH));
        return pillW;
    }

    private readonly struct CardScope(
        Plugin owner,
        string id,
        Vector2 start,
        float padY,
        bool open) : IDisposable
    {
        public bool Open => open;

        public void Dispose()
        {
            if (!open) return;
            ImGui.EndTable();
            var endY = ImGui.GetCursorScreenPos().Y;
            var height = MathF.Max(1f, endY - start.Y + padY - ImGui.GetStyle().ItemSpacing.Y);
            owner.cardHeights[id] = height;
            ImGui.Dummy(new Vector2(0, padY + 2f * UiScale));
        }
    }

    private CardScope BeginCard(string id, string? title = null, string? subtitle = null, bool subCard = false)
    {
        var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var padX = (subCard ? 10f : 12f) * UiScale;
        var padY = (subCard ? 7f : 8f) * UiScale;
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();

        if (cardHeights.TryGetValue(id, out var cachedH) && cachedH > 1f)
        {
            var bg = subCard ? UiTheme.SubCardBg : UiTheme.CardBg;
            var rounding = (subCard ? 5f : 6f) * UiScale;
            draw.AddRectFilled(start, start + new Vector2(availX, cachedH), UiTheme.Col(bg), rounding);
            draw.AddRect(start, start + new Vector2(availX, cachedH), UiTheme.Col(UiTheme.Border), rounding, ImDrawFlags.None, 1f);
        }

        ImGui.SetCursorScreenPos(start + new Vector2(padX, padY));
        var innerW = MathF.Max(1f, availX - padX * 2);
        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, Vector2.Zero);
        var open = ImGui.BeginTable("##card_" + id, 1, ImGuiTableFlags.NoSavedSettings, new Vector2(innerW, 0));
        ImGui.PopStyleVar();
        if (!open) return new CardScope(this, id, start, padY, false);

        ImGui.TableNextColumn();
        if (!string.IsNullOrEmpty(title))
        {
            DrawCardHeader(title, subtitle);
        }
        return new CardScope(this, id, start, padY, true);
    }

    private static void DrawCardHeader(string title, string? subtitle = null)
    {
        var pos = ImGui.GetCursorScreenPos();
        var availX = ImGui.GetContentRegionAvail().X;
        var draw = ImGui.GetWindowDrawList();
        var dotR = 2.6f * UiScale;
        draw.AddCircleFilled(pos + new Vector2(dotR + 1f, Em * 0.52f), dotR, UiTheme.Col(UiTheme.Accent));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + dotR * 2 + 7f * UiScale);
        ImGui.TextUnformatted(title);
        if (!string.IsNullOrEmpty(subtitle))
        {
            ImGui.SameLine(0, 8f * UiScale);
            ColorLine(UiTheme.TextMuted, subtitle);
        }
        var sepY = ImGui.GetCursorScreenPos().Y;
        draw.AddLine(new Vector2(pos.X, sepY), new Vector2(pos.X + availX, sepY), UiTheme.Col(UiTheme.Divider), 1f);
        ImGui.Dummy(new Vector2(0, 4f * UiScale));
    }

    private static void Callout(string message, Vector4 color)
    {
        var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var padX = 11f * UiScale;
        var padY = 7f * UiScale;
        var wrapW = MathF.Max(40f, availX - padX * 2 - 4f * UiScale);
        var textSize = ImGui.CalcTextSize(message, false, wrapW);
        var boxH = textSize.Y + padY * 2;
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var rounding = 5f * UiScale;

        draw.AddRectFilled(pos, pos + new Vector2(availX, boxH), UiTheme.Col(UiTheme.WithAlpha(color, 0.10f)), rounding);
        draw.AddRect(pos, pos + new Vector2(availX, boxH), UiTheme.Col(UiTheme.WithAlpha(color, 0.30f)), rounding, ImDrawFlags.None, 1f);
        draw.AddRectFilled(pos + new Vector2(0, 2f), pos + new Vector2(3f * UiScale, boxH - 2f), UiTheme.Col(color), 1.5f);

        ImGui.SetCursorScreenPos(pos + new Vector2(padX + 2f * UiScale, padY));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapW);
        ColorLine(color, message);
        ImGui.PopTextWrapPos();
        ImGui.SetCursorScreenPos(new Vector2(pos.X, pos.Y + boxH + 7f * UiScale));
        ImGui.Dummy(Vector2.Zero);
    }

    private static void DrawBadge(string text, Vector4 color)
    {
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var padX = 6f * UiScale;
        var textSize = ImGui.CalcTextSize(text);
        var pillW = textSize.X + padX * 2;
        var pillH = Em * 1.18f;
        var frameH = ImGui.GetFrameHeight();
        var min = new Vector2(pos.X, pos.Y + (frameH - pillH) * 0.5f);
        draw.AddRectFilled(min, min + new Vector2(pillW, pillH), UiTheme.Col(UiTheme.WithAlpha(color, 0.14f)), 4f * UiScale);
        draw.AddRect(min, min + new Vector2(pillW, pillH), UiTheme.Col(UiTheme.WithAlpha(color, 0.35f)), 4f * UiScale, ImDrawFlags.None, 1f);
        draw.AddText(new Vector2(min.X + padX, min.Y + (pillH - textSize.Y) * 0.5f), UiTheme.Col(color), text);
        ImGui.Dummy(new Vector2(pillW, frameH));
    }

    private static bool Collapsible(string title)
    {
        ImGui.Dummy(new Vector2(0, 2f * UiScale));
        return ImGui.CollapsingHeader(title);
    }

    private static void ColorLine(Vector4 color, string value)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(value);
        ImGui.PopStyleColor();
    }

    private static void Note(string value, Vector4? color = null)
    {
        ImGui.PushTextWrapPos(0);
        ColorLine(color ?? Palette.Muted, value);
        ImGui.PopTextWrapPos();
    }

    private static bool ActionButton(string label, bool enabled = true)
    {
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.Button(label);
        ImGui.EndDisabled();
        return clicked;
    }

    private static bool PrimaryButton(string label, bool enabled = true)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.AccentFill);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.AccentHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.AccentActive);
        ImGui.PushStyleColor(ImGuiCol.Border, UiTheme.WithAlpha(UiTheme.Accent, 0.45f));
        try { return ActionButton(label, enabled); }
        finally { ImGui.PopStyleColor(4); }
    }

    private static bool DangerButton(string label, bool enabled = true)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.DangerFill);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.DangerHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.DangerActive);
        ImGui.PushStyleColor(ImGuiCol.Border, UiTheme.WithAlpha(UiTheme.Error, 0.45f));
        try { return ActionButton(label, enabled); }
        finally { ImGui.PopStyleColor(4); }
    }

    private static void Hint(string message)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(Em * 24);
        ImGui.TextUnformatted(message);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static bool BeginGrid(string id, int maxColumns = 2, float columnEm = 16.5f)
    {
        var columns = Math.Clamp((int)(ImGui.GetContentRegionAvail().X / (Em * columnEm)), 1, maxColumns);
        return ImGui.BeginTable(id, columns, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings);
    }

    private void Check(string label, bool enabled, Action<bool> apply)
    {
        if (!ImGui.Checkbox(label, ref enabled)) return;
        apply(enabled);
        SaveConfiguration();
    }

    private static void FieldLabel(string label, float width, float labelEm = 5.4f)
    {
        var start = ImGui.GetCursorPosX();
        var labelWidth = Math.Max(Em * labelEm, ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemInnerSpacing.X + 4f * UiScale);
        ImGui.AlignTextToFramePadding();
        ColorLine(UiTheme.TextSecondary, label);
        ImGui.SameLine();
        ImGui.SetCursorPosX(start + labelWidth);
        ImGui.SetNextItemWidth(Math.Max(Em * 3, MathF.Min(ImGui.GetContentRegionAvail().X - 1, Em * width)));
    }

    private void Pick<T>(string label, T current, IReadOnlyList<(T Id, string Label)> items,
        Action<T> apply, float width = 18f, float labelEm = 5.4f, bool save = true)
    {
        var selected = items.FirstOrDefault(p => EqualityComparer<T>.Default.Equals(p.Id, current));
        FieldLabel(label, width, labelEm);
        if (!ImGui.BeginCombo("##" + label, selected.Label ?? "请选择")) return;
        try
        {
            foreach (var item in items)
            {
                var active = EqualityComparer<T>.Default.Equals(item.Id, current);
                if (ImGui.Selectable(item.Label, active))
                {
                    apply(item.Id);
                    if (save) SaveConfiguration();
                }
                if (active) ImGui.SetItemDefaultFocus();
            }
        }
        finally { ImGui.EndCombo(); }
    }

    private void Slider(string label, int value, int from, int to, Action<int> apply, string format = "%d",
        float width = 18f, float labelEm = 5.4f)
    {
        FieldLabel(label, width, labelEm);
        if (ImGui.SliderInt("##" + label, ref value, from, to, format)) apply(value);
        if (ImGui.IsItemDeactivatedAfterEdit()) SaveConfiguration();
    }

    private static string TimeLabel(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes:00}:{time.Seconds:00}";
}
