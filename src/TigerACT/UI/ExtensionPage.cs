using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Infrastructure.Processes;
using TigerACT.Infrastructure.Resources;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private long nextHealthRefresh;

    private void DrawExtensionVersion(string id, string version)
    {
        if (updateNotes.TryGetValue(id, out var warning))
        {
            ColorLine(Palette.Warning, version);
            Hint(warning);
        }
        else ColorLine(UiTheme.TextSecondary, version);
    }

    private HostSupervisorSnapshot? sharedHealth;

    private static void DrawOperationStatus(ExtensionStatus status)
    {
        if (status.Transfer is { Phase: DownloadPhase.Downloading } progress)
            ColorLine(UiTheme.Accent, $"{progress.Percent}%");
        else ColorLine(status.Error == null ? UiTheme.Accent : Palette.Error, status.Stage);
        Hint(status.Detail);
    }

    private void DrawOperationDetail(string id)
    {
        if (GetExtensionStatus(id) is not { } status) return;
        var name = ExtensionLabel(id);
        if (status.Error is not null)
        {
            Callout($"{name} · {status.Error}", UiTheme.Error);
        }
        else if (status.Transfer is { } transfer)
        {
            var label = $"{name} · {status.Detail}";
            var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
            var barH = MathF.Round(ImGui.GetFrameHeight() * 1.05f);
            var pos = ImGui.GetCursorScreenPos();
            var end = pos + new Vector2(availX, barH);
            var draw = ImGui.GetWindowDrawList();
            var rounding = UiTheme.ControlRounding(UiScale);
            var fraction = Math.Clamp(transfer.Percent / 100f, 0f, 1f);

            draw.AddRectFilled(pos, end, UiTheme.Col(UiTheme.CardSurface(inset: true)), rounding);
            if (fraction > 0f)
            {
                var fillEnd = new Vector2(pos.X + MathF.Max(rounding * 2f, availX * fraction), end.Y);
                draw.PushClipRect(pos, fillEnd, true);
                var fillLeft = UiTheme.Col(UiTheme.WithAlpha(UiTheme.Accent, UiTheme.IsLightTheme ? 0.24f : 0.32f));
                var fillRight = UiTheme.Col(UiTheme.WithAlpha(UiTheme.Accent, UiTheme.IsLightTheme ? 0.42f : 0.56f));
                draw.AddRectFilledMultiColor(pos, end, fillLeft, fillRight, fillRight, fillLeft);
                draw.PopClipRect();
            }
            draw.AddRect(pos, end, UiTheme.Col(UiTheme.WithAlpha(UiTheme.Accent, 0.42f)), rounding, ImDrawFlags.None, 1f);

            var textSize = ImGui.CalcTextSize(label);
            var textPos = pos + new Vector2(MathF.Max(10f * UiScale, (availX - textSize.X) * 0.5f), (barH - textSize.Y) * 0.5f);
            draw.PushClipRect(pos + new Vector2(6f * UiScale, 0), end - new Vector2(6f * UiScale, 0), true);
            draw.AddText(textPos, UiTheme.Col(UiTheme.TextPrimary), label);
            draw.PopClipRect();

            ImGui.Dummy(new Vector2(availX, barH));
            Hint(label);
        }
        else
        {
            Callout($"{name} · {status.Stage}", UiTheme.Accent);
        }
    }

    private static string ExtensionHint(string id) => id switch
    {
        "postnamazu" => "执行游戏命令和标记操作，可访问游戏内存。",
        "triggernometry" => "按战斗日志触发提醒，支持网络请求和读写文件。",
        "silverdasher" => "读取战斗信息，使用网络和游戏内存。",
        "simulant" => "独立运行模拟，可访问游戏内存。停用前请结束模拟并关闭仿生石防火墙。",
        _ => "",
    };

    private void DrawExtensions()
    {
        var now = Environment.TickCount64;
        if (now >= nextHealthRefresh)
        {
            sharedHealth = hostSupervisor?.Snapshot;
            nextHealthRefresh = now + 1000;
        }
        if (bundleError is { } bundleProblem) Callout(bundleProblem, UiTheme.Error);
        if (extensionError is { } hostProblem) Callout(hostProblem, UiTheme.Error);

        var plan = extensions;
        var packages = bundledPluginManager.Plugins;

        using (var tableCard = BeginCard("ext-list", "扩展列表", "点击名称打开项目主页"))
        {
            if (tableCard.Open)
            {
                var showType = ImGui.GetContentRegionAvail().X >= 30 * Em;
                if (ImGui.BeginTable("##extensions", showType ? 5 : 4,
                        ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX))
                {
                    try
                    {
                        var buttons = ImGui.CalcTextSize("配置启用").X + ImGui.GetStyle().FramePadding.X * 4
                            + ImGui.GetStyle().ItemSpacing.X + 4f * UiScale;
                        ImGui.TableSetupColumn("扩展", ImGuiTableColumnFlags.WidthStretch);
                        if (showType) ImGui.TableSetupColumn("运行方式", ImGuiTableColumnFlags.WidthFixed, 4.4f * Em);
                        ImGui.TableSetupColumn("版本", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("00.00.00.00").X + 4f * UiScale);
                        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, Em * 4.8f);
                        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, buttons);
                        DrawTableHeaders();

                        foreach (var id in ExtensionPolicy.Order)
                        {
                            ImGui.PushID(id);
                            try
                            {
                                var bundle = packages.FirstOrDefault(p => p.Id == id);
                                var operation = GetExtensionStatus(id);
                                var working = operation is { Error: null };
                                plan.Installed.TryGetValue(id, out var installed);
                                var enabled = plan.Enabled(id);
                                var blocked = plan.Blocked.TryGetValue(id, out var reason);
                                var health = sharedHealth;
                                var stage = health?.StartupStage(id);
                                var failed = enabled && health?.ProcessRunning == true && stage?.State == "failed";
                                var running = enabled && health?.ProcessRunning == true && stage is { Stage: "InitPlugin", State: "success" };
                                var missing = bundle is null && Volatile.Read(ref ready) != 0;
                                var status = missing ? "不可用" : blocked ? "待修复" : failed ? "异常" : running ? "运行中" :
                                    enabled ? health?.ProcessRunning == true ? "启动中" : "已暂停" : "未启用";

                                ImGui.TableNextRow();
                                ImGui.TableNextColumn();
                                ImGui.AlignTextToFramePadding();
                                var name = ExtensionPolicy.Label(id);
                                if (bundle is not null)
                                {
                                    if (ImGui.Selectable(name, false, ImGuiSelectableFlags.None, new(0, ImGui.GetFrameHeight())))
                                        OpenLocation(bundle.ProjectUrl);
                                    Hint($"{name}\n{ExtensionHint(id)}\n点击打开项目主页");
                                }
                                else ImGui.TextUnformatted(name);

                                if (showType)
                                {
                                    ImGui.TableNextColumn();
                                    DrawBadge("宿主", UiTheme.TextSecondary);
                                }

                                ImGui.TableNextColumn();
                                ImGui.AlignTextToFramePadding();
                                DrawExtensionVersion(id, installed?.DisplayVersion ?? bundle?.Version ?? "—");

                                ImGui.TableNextColumn();
                                if (operation is not null)
                                {
                                    ImGui.AlignTextToFramePadding();
                                    DrawOperationStatus(operation);
                                }
                                else
                                {
                                    var statusColor = running ? Palette.Accent : (failed || blocked || missing) ? Palette.Warning : Palette.Muted;
                                    DrawStatusDotText(statusColor, status, glow: running);
                                    if (failed) Hint(stage!.Detail);
                                    if (blocked) Hint(reason!);
                                    if (missing) Hint("找不到扩展版本信息。");
                                }

                                ImGui.TableNextColumn();
                                var label = enabled ? "停用" : operation?.Error != null ? "重试" : blocked ? "修复" : "启用";
                                var canClick = !working && (enabled || bundle is not null);
                                var toggled = enabled ? ActionButton(label, canClick) : PrimaryButton(label, canClick);
                                if (toggled) ApplyExtension(id, !enabled);
                                Hint(working ? operation!.Detail : ExtensionHint(id));
                                ImGui.SameLine(0, 4f * UiScale);
                                if (ActionButton("配置", !working && running)) OpenExtension(id);
                                if (!running) Hint("扩展运行后可打开配置。");
                            }
                            finally { ImGui.PopID(); }
                        }
                        DrawCactbotExtension(showType);
                    }
                    finally { ImGui.EndTable(); }
                }

                if (ExtensionPolicy.IsBundled("silverdasher"))
                    Note("银山雀儿为闭源插件，本发布已获作者直接授权。仅供 TigerACT 用户安装和更新，禁止擅自再发布、盗链或滥用缓存。");

                var hasProgress = false;
                foreach (var id in ExtensionPolicy.Order)
                {
                    if (GetExtensionStatus(id) is not null) { hasProgress = true; break; }
                }
                if (hasProgress || GetExtensionStatus("cactbot") is not null)
                {
                    ImGui.Dummy(new Vector2(0, 4f * UiScale));
                    foreach (var id in ExtensionPolicy.Order) DrawOperationDetail(id);
                    DrawOperationDetail("cactbot");
                }
            }
        }

        if (plan.Enabled("simulant"))
        {
            ImGui.Dummy(new Vector2(0, 2f * UiScale));
            Callout("停用或重启共享扩展宿主前，请先结束仿生石模拟并关闭其防火墙。", UiTheme.Warning);
        }

        ImGui.Dummy(new Vector2(0, 2f * UiScale));
        DrawManualExtensionsCard(plan);

        ImGui.Dummy(new Vector2(0, 2f * UiScale));
        if (Collapsible("高级权限"))
        {
            using var permCard = BeginCard("ext-perms", subCard: true);
            if (permCard.Open)
            {
                Note("仅对可信触发器或第三方插件开启高风险权限，修改后将重启相关扩展。");
                ImGui.Dummy(new Vector2(0, 2f * UiScale));
                DrawOptionalFeature("triggernometry", ActCapability.HighRiskScript, "Triggernometry 执行脚本");
                DrawOptionalFeature("triggernometry", ActCapability.LaunchExternalProcess, "Triggernometry 启动外部程序");
                foreach (var id in ExtensionPolicy.Order)
                {
                    if (!configuration.ActPluginPermissions.TryGetValue(id, out var saved) ||
                        !saved.Any(p => !p.Value && ExtensionPolicy.Standard(id, p.Key))) continue;
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    if (ActionButton($"恢复 {ExtensionPolicy.Label(id)} 常规功能", !Busy))
                        ChangePreferences(id, () =>
                        {
                            foreach (var capability in ExtensionPolicy.Requested(id))
                                if (!ExtensionPolicy.IsOptional(capability))
                                    configuration.SetActCapability(id, capability, true);
                        });
                }

                foreach (var item in plan.Manual)
                {
                    var id = item.Manifest.Id;
                    if (!configuration.ManualActPluginIds.Contains(id)) continue;
                    var requested = ActPluginPackageInstaller.GetRequestedCapabilities(item.Manifest);
                    ImGui.Dummy(new Vector2(0, 4f * UiScale));
                    ImGui.Separator();
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    ColorLine(UiTheme.TextSecondary, $"{item.Manifest.Name}（第三方插件）");
                    ImGui.PushID($"manual-perm-{id}");
                    try
                    {
                        foreach (var capability in ExtensionPolicy.ManualOptionalCapabilities)
                        {
                            var suffix = requested.Contains(capability) ? "（插件已声明）" : "";
                            DrawOptionalFeature(id, capability, $"{ExtensionPolicy.CapabilityLabel(capability)}{suffix}");
                        }
                    }
                    finally { ImGui.PopID(); }
                }
            }
        }

        if (Collapsible("扩展宿主状态"))
        {
            using var hostCard = BeginCard("ext-host", subCard: true);
            if (hostCard.Open)
            {
                DrawHostLine("共享扩展宿主", sharedHealth, plan.Shared.AllowedPluginIds.Count > 0);
                if (sharedHealth?.MemoryProtection.State is HostMemoryProtectionState.Monitoring or
                    HostMemoryProtectionState.EmergencyCountdown or HostMemoryProtectionState.DeferredForCombat)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    if (SecondaryButton("本次忽略内存保护")) hostSupervisor?.IgnoreMemoryProtectionForCurrentSession();
                }
            }
        }
    }

    private void ChangePreferences(string id, Action update)
    {
        if (extensions.Enabled(id))
            UpdateExtension(id, "设置已保存", async (_, stop, _) =>
            {
                await stop().ConfigureAwait(false);
                update();
                return null;
            });
        else
        {
            update();
            SaveConfiguration();
        }
    }

    private void DrawOptionalFeature(string id, ActCapability capability, string label)
    {
        var enabled = configuration.GetActPreference(id, capability);
        ImGui.BeginDisabled(Busy || GetExtensionStatus(id) is { Error: null });
        if (ImGui.Checkbox(label, ref enabled))
            ChangePreferences(id, () => configuration.SetActCapability(id, capability, enabled));
        ImGui.EndDisabled();
    }

    private void DrawHostLine(string label, HostSupervisorSnapshot? snapshot, bool enabled)
    {
        ImGui.PushID(label);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(0, 10f * UiScale);
        if (ActionButton("重启", !Busy && enabled && IsSessionActive()))
            Change(label + "已重启", async token =>
            {
                await StopExtensionsAsync(token).ConfigureAwait(false);
                await LoadExtensionsAsync(token, true).ConfigureAwait(false);
            });
        ImGui.SameLine(0, 6f * UiScale);
        if (DangerButton("停止", !Busy && snapshot?.ProcessRunning == true))
            Change(label + "已停止", StopExtensionsAsync);
        ImGui.SameLine(0, 12f * UiScale);
        ImGui.AlignTextToFramePadding();
        Note(snapshot?.ProcessRunning == true
            ? $"内存 {snapshot.HostWorkingSetBytes / 1048576.0:0} MB   ·   队列 {snapshot.DataQueueLength}   ·   丢弃 {snapshot.DroppedMessages}"
            : enabled ? "未运行" : "按需启动");
        ImGui.PopID();
    }

    private void DrawManualExtensionsCard(ExtensionPlan plan)
    {
        using var card = BeginCard("ext-manual", "第三方 ACT 插件", "手动导入 .dll 或 .zip，在共享扩展宿主中运行");
        if (!card.Open) return;

        var importing = GetExtensionStatus("manual-import") is { Error: null };
        if (PrimaryButton("导入 DLL / ZIP", !Busy && !importing))
            files.OpenFileDialog("选择第三方 ACT 插件", "ACT 插件{.dll,.zip}", (ok, path) =>
            {
                if (ok && !string.IsNullOrWhiteSpace(path)) ImportManualExtension(path);
            });
        Hint("支持标准 IActPluginV1 接口的 .dll（会自动复制同目录依赖）或完整 .zip 压缩包。");
        ImGui.SameLine(0, 6f * UiScale);
        if (ActionButton("插件目录"))
        {
            paths.EnsureCreated();
            OpenLocation(paths.ActPluginDirectory);
        }

        if (GetExtensionStatus("manual-import") is not null)
        {
            ImGui.Dummy(new Vector2(0, 4f * UiScale));
            DrawOperationDetail("manual-import");
        }

        if (plan.Manual.Count == 0)
        {
            ImGui.Dummy(new Vector2(0, 4f * UiScale));
            Note("尚未导入第三方 ACT 插件。请仅导入来源可信的 DLL 或压缩包。");
            return;
        }

        ImGui.Dummy(new Vector2(0, 4f * UiScale));
        if (ImGui.BeginTable("##manual-extensions", 4,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX))
        {
            try
            {
                var buttons = ImGui.CalcTextSize("启用配置卸载").X + ImGui.GetStyle().FramePadding.X * 6
                    + ImGui.GetStyle().ItemSpacing.X * 2 + 8f * UiScale;
                ImGui.TableSetupColumn("插件", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("版本", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("00.00.00.00").X + 4f * UiScale);
                ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, Em * 4.8f);
                ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, buttons);
                DrawTableHeaders();

                foreach (var item in plan.Manual)
                {
                    var id = item.Manifest.Id;
                    ImGui.PushID($"manual-{id}");
                    try
                    {
                        var operation = GetExtensionStatus(id);
                        var working = operation is { Error: null };
                        var enabled = plan.Enabled(id);
                        var health = sharedHealth;
                        var stage = health?.StartupStage(id);
                        var failed = enabled && health?.ProcessRunning == true && stage?.State == "failed";
                        var running = enabled && health?.ProcessRunning == true && stage is { Stage: "InitPlugin", State: "success" };
                        var status = failed ? "异常" : running ? "运行中" :
                            enabled ? health?.ProcessRunning == true ? "启动中" : "已暂停" : "未启用";

                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted(item.Manifest.Name);
                        Hint($"{item.Manifest.Name}\n程序集：{item.Manifest.EntryAssembly}\n入口类型：{item.Manifest.EntryType}");

                        ImGui.TableNextColumn();
                        ImGui.AlignTextToFramePadding();
                        ColorLine(UiTheme.TextSecondary, item.DisplayVersion);

                        ImGui.TableNextColumn();
                        if (operation is not null)
                        {
                            ImGui.AlignTextToFramePadding();
                            DrawOperationStatus(operation);
                        }
                        else
                        {
                            DrawStatusDotText(running ? Palette.Accent : failed ? Palette.Warning : Palette.Muted, status, glow: running);
                            if (failed) Hint(stage!.Detail);
                        }

                        ImGui.TableNextColumn();
                        var toggleLabel = enabled ? "停用" : operation?.Error != null ? "重试" : "启用";
                        var toggled = enabled ? ActionButton(toggleLabel, !working) : PrimaryButton(toggleLabel, !working);
                        if (toggled) ApplyManualExtension(id, !enabled);
                        ImGui.SameLine(0, 4f * UiScale);
                        if (ActionButton("配置", !working && running)) OpenExtension(id);
                        if (!running) Hint("插件运行后可打开配置窗口。");
                        ImGui.SameLine(0, 4f * UiScale);
                        if (DangerButton("卸载", !working)) UninstallManualExtension(id);
                        Hint("卸载后原文件会移至备份目录。");
                    }
                    finally { ImGui.PopID(); }
                }
            }
            finally { ImGui.EndTable(); }
        }

        var hasManualProgress = false;
        foreach (var item in plan.Manual)
        {
            if (GetExtensionStatus(item.Manifest.Id) is not null) { hasManualProgress = true; break; }
        }
        if (hasManualProgress)
        {
            ImGui.Dummy(new Vector2(0, 4f * UiScale));
            foreach (var item in plan.Manual) DrawOperationDetail(item.Manifest.Id);
        }
    }
}
