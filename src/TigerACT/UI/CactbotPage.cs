using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.ActRuntime;
using TigerACT.Overlay;
using TigerACT.UI;
using static TigerACT.ActRuntime.SelfHostedActRuntime;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private static readonly string[] CombinedWindow = [CactbotOverlayName];
    private static readonly string[] SplitWindows = [CactbotTimelineOverlayName, CactbotAlertsOverlayName];

    private bool NativeRaidboss => configuration.OverlayFusion is
        { NativeCactbotRaidboss: true, RenderMode: OverlayRenderMode.NativeInGame };
    private string[] RaidbossWindows => NativeRaidboss && configuration.CactbotSplitWindows
        ? SplitWindows : CombinedWindow;

    private NativeCactbotSnapshot? raidbossTest;
    private long raidbossTestUntil;
    private bool TestingRaidboss => raidbossTest != null && Environment.TickCount64 < raidbossTestUntil &&
        !services.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat];

    private void TestRaidboss()
    {
        const string message = "分散，注意脚下";
        var stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        raidbossTest = new(false, false, [], [new(NativeCactbotAlertLevel.Alert, message, stamp)], [],
            [new("test", "测试机制", "", "remain", 6, 6, 0, false, false, "fill", "", "black", stamp)], stamp, 0);
        raidbossTestUntil = Environment.TickCount64 + 6000;
        TestChime();
        AudioOutput.Speak(message, "cactbot-test");
    }

    private void DrawRaidbossWindows(InGameOverlayRenderer renderer, bool suppressed)
    {
        // Both panels consume the same trigger stream so speech and sounds run once.
        var source = actRuntime.RaidbossHost;
        var snapshot = TestingRaidboss ? raidbossTest! : source?.LatestCactbotSnapshot ?? NativeCactbotSnapshot.Empty;
        foreach (var name in RaidbossWindows)
        {
            var window = configuration.GetOverlayWindowSettings(name);
            if (!window.IsEditing && (suppressed || window.IsUserHidden ||
                !TestingRaidboss && source is not { IsShown: true, IsSuppressedOrHidden: false })) continue;
            renderer.DrawRaidboss(snapshot, window, name, configuration.CactbotStyle);
        }
    }

    private void EditRaidbossLayout()
    {
        foreach (var name in RaidbossWindows) configuration.GetOverlayWindowSettings(name).SetEditing(true);
        if (!NativeRaidboss) actRuntime.ApplyOverlayWindowSettings(CactbotOverlayName);
    }

    private void EndRaidbossEditing()
    {
        foreach (var name in RaidbossWindows)
            configuration.GetOverlayWindowSettings(name).SetEditing(false);
        if (!NativeRaidboss) actRuntime.ApplyOverlayWindowSettings(CactbotOverlayName);
    }

    private void DrawCactbotExtension(bool showType)
    {
        ImGui.PushID("cactbot");
        try
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (ImGui.Selectable("Cactbot", false, ImGuiSelectableFlags.None, new(0, ImGui.GetFrameHeight())))
                OpenLocation(bundledCactbot.ProjectUrl);
            Hint("显示副本时间轴、机制提示和其他 ACT 悬浮窗。点击打开项目主页。");
            if (showType)
            {
                ImGui.TableNextColumn();
                DrawBadge("内置", UiTheme.Accent);
            }
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            DrawExtensionVersion("cactbot", bundledCactbot.BundledVersion);
            ImGui.TableNextColumn();
            if (GetExtensionStatus("cactbot") is { } status)
            {
                ImGui.AlignTextToFramePadding();
                DrawOperationStatus(status);
            }
            else if (!configuration.EnableCactbot) DrawStatusDotText(Palette.Muted, "未启用");
            else if (actRuntime.RaidbossHost is { Status: OffscreenOverlayStatus.Error } host)
            {
                DrawStatusDotText(Palette.Error, "异常", glow: true);
                Hint(host.StatusDetail);
            }
            else if (actRuntime.RaidbossOpen) DrawStatusDotText(Palette.Accent, configuration.CactbotVoiceOnly ? "仅语音" : "运行中", glow: true);
            else DrawStatusDotText(Palette.Warning, actRuntime.IsParserRunning ? "未就绪" : "已暂停");
            ImGui.TableNextColumn();
            DrawCactbotToggle(true);
            ImGui.SameLine(0, 4f * UiScale);
            if (SecondaryButton("配置")) OpenPage(Page.Cactbot);
        }
        finally { ImGui.PopID(); }
    }

    private void DrawCactbotToggle(bool compact = false)
    {
        var enabled = configuration.EnableCactbot;
        var status = GetExtensionStatus("cactbot");
        var label = enabled ? "停用" : status?.Error != null ? "重试" : "启用";
        var fullLabel = compact ? label : label + " Cactbot";
        var canToggle = status is not { Error: null } && (enabled || IsSessionActive());
        var clicked = enabled
            ? (compact ? ActionButton(fullLabel, canToggle) : DangerButton(fullLabel, canToggle))
            : PrimaryButton(fullLabel, canToggle);
        if (clicked) EnableCactbot(!enabled);
        if (status != null) Hint(status.Detail);
    }

    private void DrawCactbotRules()
    {
        if (ActionButton("规则设置", configuration.EnableCactbot && actRuntime.RaidbossOpen && !Busy)
            && !actRuntime.ShowCactbotSettings())
            ShowMessage("规则窗口不可用，请重启解析器。", true);
        if (!actRuntime.RaidbossOpen) Hint("开始记录并启用 Cactbot 后可打开规则设置。");
    }

    private void DrawCactbot()
    {
        using (var bar = BeginCard("cactbot-toolbar", subCard: true))
        {
            if (bar.Open)
            {
                DrawCactbotToggle();
                ImGui.SameLine(0, 8f * UiScale);
                DrawCactbotRules();
                ImGui.SameLine(0, 6f * UiScale);
                if (SecondaryButton("自定义规则目录"))
                {
                    try
                    {
                        var folder = actRuntime.CactbotUserDirectory;
                        Directory.CreateDirectory(folder);
                        OpenLocation(folder);
                    }
                    catch (Exception ex) { ReportFailure(ex, "打开规则目录"); }
                }
                ImGui.SameLine(0, 6f * UiScale);
                if (SecondaryButton("语音设置")) OpenPage(Page.Speech);
            }
        }

        DrawOperationDetail("cactbot");

        if (!configuration.EnableCactbot)
        {
            using var intro = BeginCard("cactbot-intro", "尚未启用 Cactbot");
            if (intro.Open)
                Note("点击上方「启用 Cactbot」后，将自动下载最新资源并打开 Raidboss 悬浮窗预览，可自由调整时间轴和机制提示的位置与缩放。");
            return;
        }

        var host = actRuntime.RaidbossHost;
        if (!actRuntime.IsParserRunning)
            Callout("战斗记录当前已停止。开始记录后将自动加载副本规则，当前可直接预览与调整悬浮窗布局。", UiTheme.Warning);
        else if (!actRuntime.RaidbossOpen || host?.Status == OffscreenOverlayStatus.Error)
        {
            Callout(host?.StatusDetail is { Length: > 0 } error ? error : "Raidboss 尚未启动。", UiTheme.Warning);
            if (PrimaryButton("重新打开 Raidboss", !Busy && GetExtensionStatus("cactbot") is not { Error: null }))
                EnableCactbot(true);
            ImGui.Dummy(new Vector2(0, 4f * UiScale));
        }
        else if (host?.Status != OffscreenOverlayStatus.Ready)
        {
            Callout("正在启动 Raidboss…", UiTheme.Accent);
        }

        using (var raidbossCard = BeginCard("cactbot-raidboss", "Raidboss · 时间轴与机制提示"))
        {
            if (raidbossCard.Open)
            {
                Check("原生渲染 Raidboss", configuration.OverlayFusion.NativeCactbotRaidboss, v =>
                {
                    EndRaidbossEditing();
                    configuration.OverlayFusion.NativeCactbotRaidboss = v;
                    actRuntime.ApplyOverlayWindowSettings(CactbotOverlayName);
                });
                Hint("关闭后通过 WebView2 显示，可使用自定义 user/raidboss.css。");
                if (NativeRaidboss && !configuration.CactbotVoiceOnly)
                {
                    if (SecondaryButton("测试时间轴与播报", !services.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]))
                        TestRaidboss();
                    if (ImGui.CollapsingHeader("原生外观"))
                    {
                        var style = configuration.CactbotStyle;
                        Slider("背景不透明度", style.BackgroundPercent, 0, 100, v => style.BackgroundPercent = v, "%d%%");
                        Slider("最多行数", style.MaxRows, 0, 10, v => style.MaxRows = v);
                        Hint("设为 0 时跟随时间轴设置。");
                        Pick("排列方向", style.Direction, [(0, "跟随时间轴"), (1, "从上到下"), (2, "从下到上")], v => style.Direction = v);
                        Slider("字体缩放", style.FontPercent, 70, 160, v => style.FontPercent = v, "%d%%");
                        Slider("紧急色强度", style.AlarmPercent, 0, 100, v => style.AlarmPercent = v, "%d%%");
                        Slider("警告色强度", style.AlertPercent, 0, 100, v => style.AlertPercent = v, "%d%%");
                        Slider("提示色强度", style.InfoPercent, 0, 100, v => style.InfoPercent = v, "%d%%");
                    }
                }
                var mode = configuration.CactbotVoiceOnly ? 2 : NativeRaidboss && configuration.CactbotSplitWindows ? 1 : 0;
                void Mode(int value, string label)
                {
                    if (!ImGui.RadioButton(label, mode == value) || mode == value) return;
                    EndRaidbossEditing();
                    configuration.CactbotVoiceOnly = value == 2;
                    configuration.CactbotSplitWindows = value == 1;
                    if (value != 2) EditRaidbossLayout();
                    SaveConfiguration();
                }

                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextSecondary, "显示模式");
                ImGui.SameLine(0, 10f * UiScale);
                Mode(0, "合并显示");
                if (NativeRaidboss)
                {
                    ImGui.SameLine(0, 12f * UiScale);
                    Mode(1, "分开显示");
                }
                ImGui.SameLine(0, 12f * UiScale);
                Mode(2, "仅语音");

                if (!configuration.CactbotVoiceOnly)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Note("拖动预览窗口标题栏移动位置，拖动右下角调整尺寸；锁定后仅在触发时间轴或机制提示时显示。");
                    ImGui.Dummy(new Vector2(0, 4f * UiScale));
                    foreach (var name in RaidbossWindows) DrawCactbotLayout(name);
                }
                else
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Note("当前仅通过语音播报提示机制，不显示时间轴与文字悬浮窗。");
                }
            }
        }

        if (actRuntime.IsOverlayRunning && cactbotPrepared)
        {
            using var modCard = BeginCard("cactbot-modules", "其他 Cactbot 悬浮窗");
            if (modCard.Open) DrawCactbotModules();
        }
    }

    private void DrawCactbotLayout(string name)
    {
        var settings = configuration.GetOverlayWindowSettings(name);
        using var sub = BeginCard("cactbot-win-" + name, subCard: true);
        if (!sub.Open) return;

        ImGui.PushID(name);
        try
        {
            var editing = !settings.IsLocked || settings.IsEditing;
            var title = name switch
            {
                CactbotTimelineOverlayName => "时间轴窗口",
                CactbotAlertsOverlayName => "机制提示窗口",
                _ => "合并窗口",
            };
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(title);
            ImGui.SameLine(0, 8f * UiScale);
            DrawBadge(editing ? "调整中" : "已锁定", editing ? UiTheme.Accent : UiTheme.TextMuted);
            ImGui.SameLine(0, 12f * UiScale);
            var toggleClicked = editing ? PrimaryButton("完成并锁定") : SecondaryButton("预览与调整");
            if (toggleClicked)
            {
                settings.SetEditing(!editing);
                if (!NativeRaidboss) actRuntime.ApplyOverlayWindowSettings(name);
                SaveConfiguration();
            }
            ImGui.SameLine(0, 6f * UiScale);
            if (SecondaryButton("重置位置"))
            {
                settings.Left = settings.Top = settings.Width = settings.Height = null;
                settings.SetEditing(true);
                if (!NativeRaidboss) actRuntime.ApplyOverlayWindowSettings(name);
                SaveConfiguration();
            }
            ImGui.Dummy(new Vector2(0, 2f * UiScale));
            Slider("显示缩放", (int)MathF.Round(100 * settings.ZoomFactor), HtmlOverlayWindowSettings.MinimumZoomPercent,
                HtmlOverlayWindowSettings.MaximumZoomPercent, value =>
            {
                settings.ZoomFactor = value / 100f;
                if (!NativeRaidboss) actRuntime.ApplyOverlayWindowSettings(name);
            }, "%d%%", width: 16f, labelEm: 5.0f);
        }
        finally { ImGui.PopID(); }
    }

    private static string? ModuleTitle(string name) => name switch
    {
        "Cactbot OopsyRaidsy" => "失误与死亡报告 · OopsyRaidsy",
        CactbotRadarOverlayName => "目标监控雷达 · Radar",
        "Cactbot Jobs" => "职业与增益追踪 · Jobs",
        "Cactbot Eureka" => "优雷卡工具 · Eureka",
        "Cactbot PullCounter" => "开怪计数 · PullCounter",
        "Cactbot DPS Xephero" => "伤害统计 · Xephero",
        "Cactbot DPS Rdmty" => "伤害统计 · Rdmty",
        "Cactbot Fisher" => "钓鱼助手 · Fisher",
        "Cactbot Test" => "事件测试 · Test",
        _ => null,
    };

    private void DrawCactbotModules()
    {
        if (!ImGui.BeginTable("##cactbot-modules", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX)) return;
        try
        {
            ImGui.TableSetupColumn("悬浮窗", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, Em * 5.0f);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed,
                ImGui.CalcTextSize("关闭调整").X + ImGui.GetStyle().FramePadding.X * 4 + ImGui.GetStyle().ItemSpacing.X + 4f * UiScale);
            DrawTableHeaders();
            foreach (var template in actRuntime.OverlayTemplates)
            {
                if (!template.IsCactbot || ModuleTitle(template.Name) is not { } title) continue;
                var name = template.Name;
                ImGui.PushID(name);
                try
                {
                    var settings = configuration.GetOverlayWindowSettings(name);
                    var open = settings.IsVisible;
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted(title);
                    ImGui.TableNextColumn();
                    DrawStatusDotText(open ? Palette.Accent : Palette.Muted, open ? "已打开" : "未打开", glow: open);
                    ImGui.TableNextColumn();
                    if (ActionButton(open ? "关闭" : "打开", !Busy && GetExtensionStatus("cactbot") is not { Error: null }))
                        SetCactbotModule(name, !open);
                    ImGui.SameLine(0, 4f * UiScale);
                    if (ActionButton(settings.IsEditing ? "完成" : "调整", open))
                    {
                        settings.SetEditing(!settings.IsEditing);
                        actRuntime.ApplyOverlayWindowSettings(name);
                        SaveConfiguration();
                    }
                }
                finally { ImGui.PopID(); }
            }
        }
        finally { ImGui.EndTable(); }
    }

    private void SetCactbotModule(string name, bool open)
    {
        Change(ModuleTitle(name) + (open ? " 已打开" : " 已关闭"), async token =>
        {
            var settings = configuration.GetOverlayWindowSettings(name);
            if (!open)
            {
                settings.OpenOnStartup = false;
                await actRuntime.StopCactbotWindowAsync(name).WaitAsync(token).ConfigureAwait(false);
                return;
            }

            if (!configuration.EnableCactbot || !actRuntime.ShowHtmlOverlay(name))
                throw new InvalidOperationException("无法打开悬浮窗，请检查记录状态和 Cactbot 文件。");
            if (!settings.HasBeenOpened) settings.SetEditing(true);
            settings.HasBeenOpened = settings.OpenOnStartup = true;
            actRuntime.ApplyOverlayWindowSettings(name);
        });
    }
}
