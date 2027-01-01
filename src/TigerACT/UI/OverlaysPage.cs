using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.ActRuntime;
using TigerACT.UI;
using static TigerACT.ActRuntime.SelfHostedActRuntime;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private static readonly (OverlayConnectionMode Id, string Label)[] ConnectionModeItems =
    [
        (OverlayConnectionMode.Auto, "自动检测（推荐）"),
        (OverlayConnectionMode.OverlayPlugin, "现代协议 · OVERLAY_WS"),
        (OverlayConnectionMode.ActWebSocket, "旧版协议 · HOST_PORT"),
        (OverlayConnectionMode.Original, "原样打开（不附加连接参数）"),
    ];

    private int overlaySourceMode;
    private string newOverlayName = "";
    private string newOverlayUrl = "";
    private OverlayConnectionMode newOverlayProtocol = OverlayConnectionMode.Auto;
    private string newOverlayTemplate = "Skyline";
    private bool newOverlayOpenOnStartup = true;
    private string? selectedCustomOverlayKey;
    private string? editOverlaySourceKey;
    private string editOverlayUrl = "";
    private string? pendingDeleteOverlayKey;
    private bool wsEndpointSynced;
    private bool wsListenAll;
    private int wsPort = OverlayWebSocketEndpoint.DefaultPort;

    private static string TemplateLabel(ActOverlayTemplate template) => template.Name switch
    {
        "Skyline" => "Skyline · 现代统计模板",
        "Kagerou" => "Kagerou · 经典统计模板",
        "MopiMopi" => "MopiMopi · 经典统计模板",
        "Horizoverlay" => "Horizoverlay · 横向统计",
        "Ikegami" => "Ikegami · 简约横向",
        "NextUI" => "NextUI · 模块化界面",
        "Ember Overlay" => "Ember Overlay · 多功能统计",
        "Ember Spell Timers" => "Ember Spell Timers · 技能计时",
        _ => template.Name,
    };

    private static bool IsBuiltInTemplateKey(string key)
        => BuiltInCustomTemplates.Any(template => template.Name.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static string OverlayDisplayTitle(string key, HtmlOverlayWindowSettings settings)
        => !string.IsNullOrWhiteSpace(settings.DisplayName) ? settings.DisplayName : key;

    private static string NormalizeOverlaySourceInput(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed is { Length: >= 2 } && trimmed[0] == '"' && trimmed[^1] == '"')
            trimmed = trimmed[1..^1].Trim();
        return trimmed;
    }

    private static string DeriveDefaultOverlayName(Uri uri)
    {
        if (uri.IsFile)
        {
            var fileName = Path.GetFileNameWithoutExtension(uri.LocalPath);
            if (!string.IsNullOrWhiteSpace(fileName)) return fileName;
        }
        else if (!string.IsNullOrWhiteSpace(uri.Host))
        {
            var segment = uri.Segments.LastOrDefault(static s => s != "/")?.Trim('/');
            return string.IsNullOrWhiteSpace(segment) ? uri.Host : $"{uri.Host} · {segment}";
        }
        return "自定义悬浮窗";
    }

    private List<(string Key, HtmlOverlayWindowSettings Settings, bool IsTemplate)> GetManagedCustomOverlays()
    {
        var result = new List<(string Key, HtmlOverlayWindowSettings Settings, bool IsTemplate)>();
        foreach (var (key, settings) in configuration.GetOverlayWindowSettingsSnapshot())
        {
            if (string.IsNullOrWhiteSpace(key) || IsCactbotOverlayName(key)) continue;
            var hasCustomUrl = !string.IsNullOrWhiteSpace(settings.SourceUrl);
            var isTemplate = !hasCustomUrl && IsBuiltInTemplateKey(key);
            if (!hasCustomUrl && (!isTemplate ||
                (!settings.HasBeenOpened && !settings.OpenOnStartup && !settings.IsVisible &&
                 string.IsNullOrWhiteSpace(settings.DisplayName))))
            {
                continue;
            }
            result.Add((key, settings, isTemplate));
        }
        result.Sort(static (a, b) =>
        {
            var cmp = string.Compare(
                OverlayDisplayTitle(a.Key, a.Settings),
                OverlayDisplayTitle(b.Key, b.Settings),
                StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }

    private (int OpenCount, bool HasError) CountCustomOverlayStatus()
    {
        var openCount = 0;
        var hasError = false;
        foreach (var (key, settings) in configuration.GetOverlayWindowSettingsSnapshot())
        {
            if (string.IsNullOrWhiteSpace(key) || IsCactbotOverlayName(key) || !settings.IsVisible) continue;
            openCount++;
            if (actRuntime.TryGetOverlayStatus(key, out var status, out _) && status == OffscreenOverlayStatus.Error)
                hasError = true;
        }
        return (openCount, hasError);
    }

    private void DrawOverlays()
    {
        var parserRunning = actRuntime.IsParserRunning;
        var managed = GetManagedCustomOverlays();

        if (!parserRunning)
        {
            Callout("战斗记录当前已停止。你可以先添加和配置自定义悬浮窗，开始记录后将自动打开已启用的悬浮窗。", UiTheme.Warning);
        }
        else if (!actRuntime.IsOverlayRunning && NeedsOverlay() && parserEngine.Status.Detail is { Length: > 0 } err)
        {
            Callout("悬浮窗服务启动失败：" + err, UiTheme.Error);
        }

        DrawAddOverlayCard(managed, parserRunning);
        DrawManagedOverlaysListCard(managed, parserRunning);

        if (managed.Count > 0)
        {
            var current = managed.FirstOrDefault(item =>
                selectedCustomOverlayKey is not null &&
                item.Key.Equals(selectedCustomOverlayKey, StringComparison.OrdinalIgnoreCase));
            if (current.Key is null)
            {
                current = managed[0];
                selectedCustomOverlayKey = current.Key;
            }
            DrawSelectedOverlayDetailCard(current.Key, current.Settings, current.IsTemplate, parserRunning);
        }

        DrawWebSocketServerSection();
    }

    private void DrawAddOverlayCard(
        IReadOnlyList<(string Key, HtmlOverlayWindowSettings Settings, bool IsTemplate)> managed,
        bool parserRunning)
    {
        using var card = BeginCard("overlays-add", "添加自定义悬浮窗", "支持网址、本地 HTML 与内置模板");
        if (!card.Open) return;

        ImGui.AlignTextToFramePadding();
        ColorLine(UiTheme.TextSecondary, "来源");
        ImGui.SameLine(0, 10f * UiScale);
        if (ImGui.RadioButton("自定义网址 / 本地文件", overlaySourceMode == 0)) overlaySourceMode = 0;
        ImGui.SameLine(0, 12f * UiScale);
        if (ImGui.RadioButton("内置 ACT 模板", overlaySourceMode == 1)) overlaySourceMode = 1;
        ImGui.Dummy(new Vector2(0, 2f * UiScale));

        var templates = BuiltInCustomTemplates;
        var canAdd = false;
        var normalizedUrl = "";

        if (overlaySourceMode == 0)
        {
            FieldLabel("名称", 22f, 4.6f);
            ImGui.InputTextWithHint("##new-overlay-name", "例如：团队减伤轴、我的统计（留空自动命名）",
                ref newOverlayName, 120);

            var style = ImGui.GetStyle();
            var browseWidth = ImGui.CalcTextSize("本地文件").X + style.FramePadding.X * 2 + style.ItemSpacing.X;
            var labelStart = ImGui.GetCursorPosX();
            var labelWidth = Math.Max(Em * 4.6f, ImGui.CalcTextSize("地址").X + style.ItemInnerSpacing.X + 4f * UiScale);
            ImGui.AlignTextToFramePadding();
            ColorLine(UiTheme.TextSecondary, "地址");
            ImGui.SameLine();
            ImGui.SetCursorPosX(labelStart + labelWidth);
            var urlWidth = Math.Max(Em * 6f, ImGui.GetContentRegionAvail().X - browseWidth - 2f);
            ImGui.SetNextItemWidth(urlWidth);
            ImGui.InputTextWithHint("##new-overlay-url", "https://... 或选择本地 .html 文件",
                ref newOverlayUrl, 1024);
            ImGui.SameLine();
            if (SecondaryButton("本地文件##browse-new-overlay"))
            {
                files.OpenFileDialog("选择本地 HTML 悬浮窗", ".html,.htm", (ok, path) =>
                {
                    if (!ok || string.IsNullOrWhiteSpace(path)) return;
                    newOverlayUrl = path;
                    if (string.IsNullOrWhiteSpace(newOverlayName))
                        newOverlayName = Path.GetFileNameWithoutExtension(path);
                });
            }

            Pick("连接协议", newOverlayProtocol, ConnectionModeItems, mode => newOverlayProtocol = mode, 22f, 4.6f, save: false);
            Hint("自动检测会先以 OverlayPlugin 协议（OVERLAY_WS）连接，超时后自动回退到旧版 ACTWebSocket（HOST_PORT）。");

            normalizedUrl = NormalizeOverlaySourceInput(newOverlayUrl);
            canAdd = TryNormalizeCustomOverlayUri(normalizedUrl, out _);
            if (!string.IsNullOrWhiteSpace(normalizedUrl) && !canAdd)
                Note("请输入有效的 http://、https:// 网址，或本机 HTML 文件完整路径。", UiTheme.Warning);
        }
        else
        {
            var templateItems = templates.Select(t => (t.Name, TemplateLabel(t))).ToArray();
            if (templateItems.Length > 0 && !templates.Any(t => t.Name.Equals(newOverlayTemplate, StringComparison.OrdinalIgnoreCase)))
                newOverlayTemplate = templates[0].Name;
            Pick("预设模板", newOverlayTemplate, templateItems, value => newOverlayTemplate = value, 22f, 4.6f, save: false);

            FieldLabel("名称", 22f, 4.6f);
            ImGui.InputTextWithHint("##new-template-name", "留空则使用模板默认名称", ref newOverlayName, 120);
            canAdd = templates.Any(t => t.Name.Equals(newOverlayTemplate, StringComparison.OrdinalIgnoreCase));
        }

        ImGui.Dummy(new Vector2(0, 2f * UiScale));
        ImGui.Checkbox("启动时自动打开##new-overlay-startup", ref newOverlayOpenOnStartup);
        ImGui.SameLine(0, 14f * UiScale);
        var addLabel = parserRunning ? "添加并打开" : "添加悬浮窗";
        if (PrimaryButton(addLabel, canAdd && !Busy))
        {
            if (overlaySourceMode == 0)
                AddCustomUrlOverlay(normalizedUrl, newOverlayName.Trim(), newOverlayProtocol, newOverlayOpenOnStartup);
            else
                AddTemplateOverlay(newOverlayTemplate, newOverlayName.Trim(), newOverlayOpenOnStartup, managed);
        }
    }

    private void DrawManagedOverlaysListCard(
        IReadOnlyList<(string Key, HtmlOverlayWindowSettings Settings, bool IsTemplate)> managed,
        bool parserRunning)
    {
        using var card = BeginCard("overlays-list", "已添加的悬浮窗",
            managed.Count > 0 ? $"共 {managed.Count} 个，点击名称查看或修改详细设置" : null);
        if (!card.Open) return;

        if (managed.Count == 0)
        {
            Note("还没有添加自定义悬浮窗。你可以在上方输入任意 ACT 悬浮窗网址（如时间轴、减伤统计、第三方输出统计等）或选择内置模板添加。");
            return;
        }

        var showSource = ImGui.GetContentRegionAvail().X >= 32f * Em;
        if (!ImGui.BeginTable("##custom-overlays", showSource ? 4 : 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX))
            return;
        try
        {
            var style = ImGui.GetStyle();
            var actionsWidth = ImGui.CalcTextSize("关闭调整").X + style.FramePadding.X * 4
                + style.ItemSpacing.X + 4f * UiScale;
            ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);
            if (showSource) ImGui.TableSetupColumn("类型", ImGuiTableColumnFlags.WidthFixed, 4.4f * Em);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 5.2f * Em);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, actionsWidth);
            DrawTableHeaders();

            foreach (var (key, settings, isTemplate) in managed)
            {
                ImGui.PushID(key);
                try
                {
                    var selected = selectedCustomOverlayKey is not null &&
                        key.Equals(selectedCustomOverlayKey, StringComparison.OrdinalIgnoreCase);
                    var open = settings.IsVisible;
                    var hasHostStatus = actRuntime.TryGetOverlayStatus(key, out var hostStatus, out var hostDetail);
                    var (statusColor, statusLabel, statusHint) = DescribeOverlayRowStatus(
                        settings, open, hasHostStatus, hostStatus, hostDetail);

                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    var title = OverlayDisplayTitle(key, settings);
                    if (ImGui.Selectable(title, selected, ImGuiSelectableFlags.None, new(0, ImGui.GetFrameHeight())))
                    {
                        selectedCustomOverlayKey = key;
                        pendingDeleteOverlayKey = null;
                    }
                    if (!isTemplate && !string.IsNullOrWhiteSpace(settings.SourceUrl))
                        Hint(settings.SourceUrl);

                    if (showSource)
                    {
                        ImGui.TableNextColumn();
                        DrawBadge(isTemplate ? "模板" : "自定义", isTemplate ? UiTheme.TextSecondary : UiTheme.Accent);
                    }

                    ImGui.TableNextColumn();
                    DrawStatusDotText(statusColor, statusLabel, glow: open && !settings.IsUserHidden);
                    if (!string.IsNullOrWhiteSpace(statusHint)) Hint(statusHint);

                    ImGui.TableNextColumn();
                    var canOpen = open || parserRunning;
                    if (ActionButton(open ? "关闭" : "打开", !Busy && canOpen))
                        SetCustomOverlayOpen(key, !open);
                    if (!canOpen) Hint("请先开始战斗记录。");
                    ImGui.SameLine(0, 4f * UiScale);
                    if (ActionButton(settings.IsEditing ? "完成" : "调整", open && !Busy))
                    {
                        settings.SetEditing(!settings.IsEditing);
                        actRuntime.ApplyOverlayWindowSettings(key);
                        SaveConfiguration();
                    }
                    if (!open) Hint("打开悬浮窗后可拖动调整位置与尺寸。");
                }
                finally { ImGui.PopID(); }
            }
        }
        finally { ImGui.EndTable(); }
    }

    private void DrawSelectedOverlayDetailCard(
        string key,
        HtmlOverlayWindowSettings settings,
        bool isTemplate,
        bool parserRunning)
    {
        if (!string.Equals(editOverlaySourceKey, key, StringComparison.OrdinalIgnoreCase))
        {
            editOverlaySourceKey = key;
            editOverlayUrl = settings.SourceUrl;
        }

        var title = OverlayDisplayTitle(key, settings);
        using var card = BeginCard("overlays-detail", $"悬浮窗设置 · {title}",
            isTemplate ? $"内置模板 · {key}" : "自定义页面");
        if (!card.Open) return;

        ImGui.PushID("detail-" + key);
        try
        {
            var open = settings.IsVisible;
            var editing = settings.IsEditing;
            var hasHostStatus = actRuntime.TryGetOverlayStatus(key, out var hostStatus, out var hostDetail);

            if (open && hasHostStatus && hostStatus == OffscreenOverlayStatus.Error)
                Callout(string.IsNullOrWhiteSpace(hostDetail) ? "悬浮窗渲染异常，请尝试刷新或检查页面地址。" : hostDetail, UiTheme.Error);
            else if (open && !isTemplate && settings.ConnectionState != OverlayConnectionState.None)
            {
                var connColor = settings.ConnectionState switch
                {
                    OverlayConnectionState.Connected => UiTheme.Success,
                    OverlayConnectionState.Failed => UiTheme.Warning,
                    _ => UiTheme.Accent,
                };
                var connText = string.IsNullOrWhiteSpace(settings.ConnectionStateDetail)
                    ? settings.ConnectionState.ToString()
                    : settings.ConnectionStateDetail;
                Callout("数据连接状态：" + connText, connColor);
            }

            // Primary action bar
            var toggleLabel = open ? "关闭悬浮窗" : "打开悬浮窗";
            if (open ? ActionButton(toggleLabel, !Busy) : PrimaryButton(toggleLabel, !Busy && parserRunning))
                SetCustomOverlayOpen(key, !open);
            if (!open && !parserRunning) Hint("请先开始战斗记录。");

            ImGui.SameLine(0, 6f * UiScale);
            var editClicked = editing
                ? PrimaryButton("完成并锁定", open && !Busy)
                : ActionButton("调整位置与大小", open && !Busy);
            if (editClicked)
            {
                settings.SetEditing(!editing);
                actRuntime.ApplyOverlayWindowSettings(key);
                SaveConfiguration();
            }

            ImGui.SameLine(0, 6f * UiScale);
            if (ActionButton("刷新", open && !Busy))
            {
                if (!actRuntime.ReloadHtmlOverlay(key))
                    ShowMessage("未能刷新该悬浮窗。", true);
            }

            ImGui.SameLine(0, 6f * UiScale);
            if (ActionButton("重置位置", !Busy))
            {
                settings.Left = settings.Top = settings.Width = settings.Height = null;
                if (open)
                {
                    settings.SetEditing(true);
                    actRuntime.ApplyOverlayWindowSettings(key);
                }
                SaveConfiguration();
            }

            ImGui.SameLine(0, 6f * UiScale);
            var confirmingDelete = string.Equals(pendingDeleteOverlayKey, key, StringComparison.OrdinalIgnoreCase);
            if (!confirmingDelete)
            {
                if (DangerButton("删除", !Busy)) pendingDeleteOverlayKey = key;
            }
            else
            {
                if (DangerButton("确认删除", !Busy))
                {
                    pendingDeleteOverlayKey = null;
                    DeleteCustomOverlay(key, title);
                    return;
                }
                ImGui.SameLine(0, 4f * UiScale);
                if (SecondaryButton("取消")) pendingDeleteOverlayKey = null;
            }

            ImGui.Dummy(new Vector2(0, 4f * UiScale));
            ImGui.Separator();
            ImGui.Dummy(new Vector2(0, 4f * UiScale));

            // Display name
            var displayName = settings.DisplayName;
            FieldLabel("显示名称", 22f, 4.6f);
            if (ImGui.InputTextWithHint("##edit-overlay-name", key, ref displayName, 120))
                settings.DisplayName = displayName;
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                var trimmedName = settings.DisplayName.Trim();
                settings.DisplayName = isTemplate && string.IsNullOrWhiteSpace(trimmedName) ? key : trimmedName;
                SaveConfiguration();
            }

            // Source URL & connection mode (custom overlays)
            if (!isTemplate)
            {
                var style = ImGui.GetStyle();
                var buttonsWidth = ImGui.CalcTextSize("浏览应用").X + style.FramePadding.X * 4
                    + style.ItemSpacing.X * 2 + 2f;
                var labelStart = ImGui.GetCursorPosX();
                var labelWidth = Math.Max(Em * 4.6f, ImGui.CalcTextSize("页面地址").X + style.ItemInnerSpacing.X + 4f * UiScale);
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextSecondary, "页面地址");
                ImGui.SameLine();
                ImGui.SetCursorPosX(labelStart + labelWidth);
                ImGui.SetNextItemWidth(Math.Max(Em * 6f, ImGui.GetContentRegionAvail().X - buttonsWidth));
                ImGui.InputText("##edit-overlay-url", ref editOverlayUrl, 1024);
                ImGui.SameLine();
                if (SecondaryButton("浏览##edit-browse"))
                {
                    files.OpenFileDialog("选择本地 HTML 悬浮窗", ".html,.htm", (ok, path) =>
                    {
                        if (ok && !string.IsNullOrWhiteSpace(path)) editOverlayUrl = path;
                    });
                }
                ImGui.SameLine();
                var trimmedEditUrl = NormalizeOverlaySourceInput(editOverlayUrl);
                var validUrl = TryNormalizeCustomOverlayUri(trimmedEditUrl, out _);
                var changedUrl = !string.Equals(trimmedEditUrl, settings.SourceUrl, StringComparison.Ordinal);
                if (PrimaryButton("应用##apply-url", validUrl && changedUrl && !Busy))
                {
                    settings.SourceUrl = trimmedEditUrl;
                    editOverlayUrl = trimmedEditUrl;
                    actRuntime.ApplyCustomOverlaySource(key);
                    SaveConfiguration();
                    ShowMessage("已更新悬浮窗页面地址");
                }
                if (!string.IsNullOrWhiteSpace(trimmedEditUrl) && !validUrl)
                    Note("页面地址无效，请输入 http://、https:// 网址或本地 HTML 路径。", UiTheme.Warning);

                Pick("连接协议", settings.ConnectionMode, ConnectionModeItems, mode =>
                {
                    if (settings.ConnectionMode == mode) return;
                    settings.ConnectionMode = mode;
                    actRuntime.ApplyCustomOverlaySource(key);
                }, 22f, 4.6f);
            }
            else if (BuiltInCustomTemplates.FirstOrDefault(t => t.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } tpl)
            {
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextSecondary, "模板地址");
                ImGui.SameLine(0, 8f * UiScale);
                Note(tpl.Uri, UiTheme.TextMuted);
            }

            // Zoom & behavior
            Slider("显示缩放", (int)MathF.Round(100 * settings.ZoomFactor), HtmlOverlayWindowSettings.MinimumZoomPercent,
                HtmlOverlayWindowSettings.MaximumZoomPercent, value =>
            {
                settings.ZoomFactor = value / 100f;
                actRuntime.ApplyOverlayWindowSettings(key);
            }, "%d%%", width: 16f, labelEm: 4.6f);

            ImGui.Dummy(new Vector2(0, 2f * UiScale));
            if (BeginGrid("##overlay-flags", 2, 14.5f))
            {
                ImGui.TableNextColumn();
                Check("启动时自动打开", settings.OpenOnStartup, v => settings.OpenOnStartup = v);

                ImGui.TableNextColumn();
                Check("鼠标穿透", settings.IsClickThrough, v =>
                {
                    settings.SetClickThrough(v);
                    actRuntime.ApplyOverlayWindowSettings(key);
                });
                Hint("开启后整个悬浮窗都可点穿。关闭后可操作网页按钮和菜单，空白处仍可点穿。调整位置时临时接收鼠标操作，完成后沿用此设置。");

                ImGui.TableNextColumn();
                Check("临时隐藏画面", settings.IsUserHidden, v =>
                {
                    settings.IsUserHidden = v;
                    actRuntime.ApplyOverlayWindowSettings(key);
                });
                Hint("仅隐藏显示画面，保持后台数据连接与计时器运行。");

                ImGui.TableNextColumn();
                Check("脱战后自动隐藏", settings.AutoHideOutOfCombat, v =>
                {
                    settings.AutoHideOutOfCombat = v;
                    actRuntime.ApplyOverlayWindowSettings(key);
                });

                ImGui.EndTable();
            }

            if (settings.AutoHideOutOfCombat)
            {
                Slider("隐藏延迟", settings.AutoHideDelaySeconds, 0, PluginConfiguration.MaximumDelaySeconds, v =>
                {
                    settings.AutoHideDelaySeconds = v;
                    actRuntime.ApplyOverlayWindowSettings(key);
                }, "%d 秒", width: 14f, labelEm: 4.6f);
            }

            ImGui.Dummy(new Vector2(0, 2f * UiScale));
            ImGui.Separator();
            ImGui.Dummy(new Vector2(0, 2f * UiScale));
            ImGui.AlignTextToFramePadding();
            ColorLine(UiTheme.TextMuted, "过场动画、切图、隐藏界面与集体动作自动隐藏由全局设置统一控制。");
            ImGui.SameLine(0, 8f * UiScale);
            if (SmallSecondaryButton("前往基础设置")) OpenPage(Page.Settings);
        }
        finally { ImGui.PopID(); }
    }

    private void DrawWebSocketServerSection()
    {
        if (!Collapsible("WSServer · 外部浏览器连接")) return;
        using var card = BeginCard("overlays-ws", subCard: true);
        if (!card.Open) return;

        var endpoint = actRuntime.OverlayWebSocketEndpoint;
        if (endpoint is null)
        {
            wsEndpointSynced = false;
            Note("悬浮窗 WebSocket 服务尚未启动。开始战斗记录并打开任意自定义悬浮窗、Cactbot 或兼容扩展后将自动启动。");
            return;
        }

        if (!wsEndpointSynced)
        {
            wsListenAll = endpoint.ListensOnEveryInterface;
            wsPort = endpoint.Port;
            wsEndpointSynced = true;
        }

        ImGui.AlignTextToFramePadding();
        ColorLine(UiTheme.TextSecondary, "服务地址");
        ImGui.SameLine(0, 8f * UiScale);
        ColorLine(endpoint.Running ? UiTheme.Accent : UiTheme.Warning, endpoint.LocalUrl);
        ImGui.SameLine(0, 10f * UiScale);
        if (SmallSecondaryButton("复制地址"))
        {
            ImGui.SetClipboardText(endpoint.LocalUrl);
            ShowMessage("已复制 WSServer 地址");
        }
        Note($"外部浏览器或 OBS 可在悬浮窗链接后附加 ?OVERLAY_WS={endpoint.LocalUrl} 接入实时数据。");

        ImGui.Dummy(new Vector2(0, 3f * UiScale));
        if (BeginGrid("##ws-config", 2, 15f))
        {
            ImGui.TableNextColumn();
            Pick("监听范围", wsListenAll,
                [(false, "仅本机 (127.0.0.1)"), (true, "局域网全部地址 (*)")],
                v => wsListenAll = v, 14f, 4.6f, save: false);
            ImGui.TableNextColumn();
            FieldLabel("端口", 8f, 3.2f);
            var port = wsPort;
            if (ImGui.InputInt("##ws-port", ref port, 0, 0))
                wsPort = Math.Clamp(port, 1, 65535);
            ImGui.EndTable();
        }

        var targetAddr = wsListenAll ? OverlayWebSocketEndpoint.AnyAddress : OverlayWebSocketEndpoint.LoopbackAddress;
        var changed = endpoint.Port != wsPort || !string.Equals(endpoint.Address, targetAddr, StringComparison.Ordinal);
        if (ActionButton("应用端口并重启悬浮窗服务", changed && !Busy && !LiveUpload))
        {
            var address = targetAddr;
            var port = wsPort;
            Change("悬浮窗服务端口已更新", async token =>
            {
                var result = await parserAdapter.SetOverlayWebSocketEndpointAsync(address, port, token)
                    .ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    throw new InvalidOperationException(result.Status switch
                    {
                        OverlayWebSocketChangeStatus.PortInUse => $"端口 {port} 已被占用，请更换其他端口。",
                        OverlayWebSocketChangeStatus.InvalidPort => "端口范围必须在 1 到 65535 之间。",
                        OverlayWebSocketChangeStatus.InvalidAddress => "监听地址无效。",
                        _ => result.Detail ?? "无法应用新的监听端口。",
                    });
                }
                wsEndpointSynced = false;
            });
        }
        if (LiveUpload) Hint("FF Logs 实时上传运行中，暂不可重启解析与悬浮窗服务。");
    }

    private static (Vector4 Color, string Label, string Hint) DescribeOverlayRowStatus(
        HtmlOverlayWindowSettings settings,
        bool open,
        bool hasHostStatus,
        OffscreenOverlayStatus hostStatus,
        string hostDetail)
    {
        if (!open)
            return (Palette.Muted, settings.OpenOnStartup ? "待启动" : "未打开",
                settings.OpenOnStartup ? "已启用启动时自动打开" : "");
        if (hasHostStatus && hostStatus == OffscreenOverlayStatus.Error)
            return (Palette.Error, "异常", hostDetail);
        if (settings.IsEditing)
            return (UiTheme.Accent, "调整中", "拖动标题栏移动，拖动右下角调整尺寸");
        if (settings.IsUserHidden)
            return (Palette.Warning, "已隐藏", "画面已隐藏，后台连接保持运行");
        if (hasHostStatus && hostStatus == OffscreenOverlayStatus.Initializing)
            return (UiTheme.Accent, "启动中", hostDetail);
        if (settings.ConnectionState == OverlayConnectionState.Failed)
            return (Palette.Warning, "未连接", settings.ConnectionStateDetail);
        return (UiTheme.Success, "运行中", settings.ConnectionStateDetail);
    }

    private void AddCustomUrlOverlay(
        string sourceUrl,
        string displayName,
        OverlayConnectionMode protocol,
        bool openOnStartup)
    {
        if (!TryNormalizeCustomOverlayUri(sourceUrl, out var uri))
        {
            ShowMessage("悬浮窗地址无效，请输入 http://、https:// 或本地 HTML 路径。", true);
            return;
        }

        var key = $"custom-{Guid.NewGuid():N}"[..15];
        var title = string.IsNullOrWhiteSpace(displayName) ? DeriveDefaultOverlayName(uri) : displayName;
        var settings = configuration.GetOverlayWindowSettings(key);
        settings.DisplayName = title;
        settings.SourceUrl = sourceUrl;
        settings.ConnectionMode = protocol;
        settings.OpenOnStartup = openOnStartup;
        settings.ResetConnectionDetection();

        newOverlayName = "";
        newOverlayUrl = "";
        selectedCustomOverlayKey = key;
        editOverlaySourceKey = key;
        editOverlayUrl = sourceUrl;
        pendingDeleteOverlayKey = null;

        if (actRuntime.IsParserRunning)
        {
            SetCustomOverlayOpen(key, true, firstOpenEdit: true);
        }
        else
        {
            SaveConfiguration();
            ShowMessage($"已添加悬浮窗「{title}」，开始记录后即可打开");
        }
    }

    private void AddTemplateOverlay(
        string templateName,
        string displayName,
        bool openOnStartup,
        IReadOnlyList<(string Key, HtmlOverlayWindowSettings Settings, bool IsTemplate)> managed)
    {
        var template = BuiltInCustomTemplates.FirstOrDefault(t =>
            t.Name.Equals(templateName, StringComparison.OrdinalIgnoreCase));
        if (template is null)
        {
            ShowMessage("未找到所选模板。", true);
            return;
        }

        var templateAlreadyAdded = managed.Any(item => item.Key.Equals(template.Name, StringComparison.OrdinalIgnoreCase));
        string key;
        HtmlOverlayWindowSettings settings;
        string title;
        if (!templateAlreadyAdded)
        {
            key = template.Name;
            title = string.IsNullOrWhiteSpace(displayName) ? template.Name : displayName;
            settings = configuration.GetOverlayWindowSettings(key);
            settings.DisplayName = title;
            settings.SourceUrl = "";
            settings.OpenOnStartup = openOnStartup;
        }
        else
        {
            key = $"custom-{Guid.NewGuid():N}"[..15];
            title = string.IsNullOrWhiteSpace(displayName) ? $"{template.Name} (副本)" : displayName;
            settings = configuration.GetOverlayWindowSettings(key);
            settings.DisplayName = title;
            settings.SourceUrl = template.Uri;
            settings.ConnectionMode = OverlayConnectionMode.Auto;
            settings.OpenOnStartup = openOnStartup;
            settings.ResetConnectionDetection();
        }

        newOverlayName = "";
        selectedCustomOverlayKey = key;
        editOverlaySourceKey = key;
        editOverlayUrl = settings.SourceUrl;
        pendingDeleteOverlayKey = null;

        if (actRuntime.IsParserRunning)
        {
            SetCustomOverlayOpen(key, true, firstOpenEdit: true);
        }
        else
        {
            SaveConfiguration();
            ShowMessage($"已添加模板「{title}」，开始记录后即可打开");
        }
    }

    private void SetCustomOverlayOpen(string key, bool open, bool firstOpenEdit = false)
    {
        var settings = configuration.GetOverlayWindowSettings(key);
        var title = OverlayDisplayTitle(key, settings);
        Change($"{title} {(open ? "已打开" : "已关闭")}", async token =>
        {
            if (!open)
            {
                settings.SetEditing(false);
                actRuntime.HideHtmlOverlay(key);
                SyncOverlay();
                return;
            }

            if (!actRuntime.IsParserRunning)
                throw new InvalidOperationException("请先开始战斗记录后再打开悬浮窗。");

            var firstOpen = firstOpenEdit || !settings.HasBeenOpened;
            configuration.EmbeddedPlugins.OverlayPluginEnabled = true;
            if (!actRuntime.IsOverlayRunning)
                actRuntime.StartOverlay();
            if (!settings.IsVisible && !actRuntime.ShowHtmlOverlay(key))
                throw new InvalidOperationException("无法打开悬浮窗，请检查页面地址是否有效。");

            settings.HasBeenOpened = true;
            if (firstOpen) settings.SetEditing(true);
            actRuntime.ApplyOverlayWindowSettings(key);
            await Task.CompletedTask;
        });
    }

    private void DeleteCustomOverlay(string key, string title)
    {
        Change($"已删除悬浮窗「{title}」", async token =>
        {
            await actRuntime.DeleteHtmlOverlayAsync(key).WaitAsync(token).ConfigureAwait(false);
            configuration.RemoveOverlayWindow(key);
            if (string.Equals(selectedCustomOverlayKey, key, StringComparison.OrdinalIgnoreCase))
                selectedCustomOverlayKey = null;
            if (string.Equals(editOverlaySourceKey, key, StringComparison.OrdinalIgnoreCase))
            {
                editOverlaySourceKey = null;
                editOverlayUrl = "";
            }
            SyncOverlay();
        });
    }
}
