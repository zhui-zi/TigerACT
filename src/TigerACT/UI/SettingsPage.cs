using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.ActRuntime;
using TigerACT.Overlay;
using TigerACT.Parser;
using TigerACT.Protocol;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private bool CanChangeParser => !Busy && IsSessionActive() && parserEngine.Status.State != ParserState.Initializing
        && !LiveUpload;

    private void ToggleRecording(bool running)
    {
        if (!CanChangeParser) return;
        Change(running ? "记录已停止" : "已开始记录", async token =>
        {
            if (running)
            {
                await parserEngine.StopAsync(token).ConfigureAwait(false);
                configuration.EnableParsing = false;
            }
            else
            {
                configuration.EnableParsing = true;
                await parserEngine.StartAsync(token).ConfigureAwait(false);
                VerifyParser();
            }
        });
    }

    private void DrawSettings()
    {
        var status = parserEngine.Status;
        var capture = actRuntime.CaptureStatus;
        var running = status.State == ParserState.Running;
        var busy = !CanChangeParser;

        using (var parserCard = BeginCard("settings-parser", "战斗解析",
            running ? $"{capture.GameVersion} · {(capture.IsRankingSafe ? "标准采集" : "备用采集")}" : null))
        {
            if (parserCard.Open)
            {
                Check("启动时自动开始记录", configuration.AutoStartParser && configuration.EnableParsing, v =>
                {
                    configuration.AutoStartParser = v;
                    if (v) configuration.EnableParsing = true;
                });
                ImGui.SameLine(0, 14f * UiScale);
                if (ActionButton("重启解析器", running && !busy))
                    Change("解析器已重启", RestartParserAsync);

                if (LiveUpload)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Callout("FF Logs 实时上传运行中，停止实时上传后可修改解析方式与日志目录。", UiTheme.Accent);
                }
                if (status.State is ParserState.Faulted)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Callout(status.Detail ?? status.Message, UiTheme.Error);
                }
                if (running)
                {
                    if (!capture.IsRankingSafe)
                    {
                        ImGui.Dummy(new Vector2(0, 2f * UiScale));
                        Callout(capture.DeucalionLoaded
                            ? "检测到外部 ACT 的 Deucalion，已使用备用采集。日志不可上传 FF Logs。关闭外部 ACT 后重启游戏可恢复标准采集。"
                            : "当前使用备用采集模式，数据不完整，无法上传至 FF Logs。", UiTheme.Warning);
                    }
                    if (!actRuntime.IsOverlayRunning && status.Detail is not null)
                    {
                        ImGui.Dummy(new Vector2(0, 2f * UiScale));
                        Callout("播报服务启动失败，日志仍在记录。" + status.Detail, UiTheme.Warning);
                    }
                }

                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                ImGui.BeginDisabled(busy);
                if (BeginGrid("##parser"))
                {
                    ImGui.TableNextColumn();
                    Pick("服务器", configuration.GameRegionMode, [(GameRegionMode.Auto, "跟随客户端"),
                        (GameRegionMode.Chinese, "国服"), (GameRegionMode.Global, "国际服")], value =>
                    {
                        configuration.GameRegionMode = value;
                        Change("服务器设置已应用", async token =>
                        {
                            await StopExtensionsAsync(token).ConfigureAwait(false);
                            if (running) await RestartParserAsync(token).ConfigureAwait(false);
                            await LoadExtensionsAsync(token, true).ConfigureAwait(false);
                        });
                    });
                    ImGui.TableNextColumn();
                    Pick("采集方式", configuration.ParserCaptureMode, [(ParserCaptureMode.Auto, "自动"),
                        (ParserCaptureMode.OpcodePacket, "标准采集"), (ParserCaptureMode.ClientHook, "备用采集")], value =>
                    {
                        configuration.ParserCaptureMode = value;
                        if (running) Change("采集方式已应用", RestartParserAsync);
                    });
                    ImGui.TableNextColumn();
                    Pick("解析范围", configuration.ParserScope, [(ParserScope.Auto, "自动"), (ParserScope.Self, "自己"),
                        (ParserScope.Party, "小队"), (ParserScope.Alliance, "团队"), (ParserScope.All, "全部")],
                        value => configuration.ParserScope = value);
                    ImGui.TableNextColumn();
                    Pick("分场方式", configuration.EncounterResetMode, [(EncounterResetMode.DactDefault, "按战斗进度"),
                        (EncounterResetMode.AfterCombat, "脱战后分场")], value => configuration.EncounterResetMode = value);
                    ImGui.EndTable();
                }
                if (configuration.EncounterResetMode == EncounterResetMode.AfterCombat)
                    Slider("等待时间", configuration.EncounterResetSeconds, 0, PluginConfiguration.MaximumDelaySeconds, v => configuration.EncounterResetSeconds = v, "%d 秒");
                ImGui.EndDisabled();
            }
        }

        DrawMcpSettings();

        using (var logCard = BeginCard("settings-logs", "ACT 日志与历史"))
        {
            if (logCard.Open)
            {
                var logDir = ResolveActiveCombatLogDirectory();
                DrawInsetInfoStrip("日志目录", logDir);
                ImGui.Dummy(new Vector2(0, 3f * UiScale));

                if (ActionButton("选择目录", !busy))
                    files.OpenFolderDialog("选择战斗日志目录", (ok, folder) => { if (ok) ChangeLogDirectory(folder); });
                ImGui.SameLine(0, 6f * UiScale);
                if (ActionButton("使用默认目录", !busy && !string.IsNullOrEmpty(configuration.LogDirectory)))
                    ChangeLogDirectory(paths.CombatLogDirectory);
                ImGui.SameLine(0, 6f * UiScale);
                if (SecondaryButton("在资源管理器中打开")) OpenLocation(logDir);

                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                var limit = configuration.HistoryLimit;
                FieldLabel("保留场次", 16f);
                if (ImGui.SliderInt("##保留场次", ref limit, 1, PluginConfiguration.MaximumHistoryLimit, "%d 场")) configuration.HistoryLimit = limit;
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    SaveConfiguration();
                    encounterService.QueueRetentionCleanup();
                }
                Note("历史上限仅影响界面内统计摘要，原始 Network 日志文件仍保留在本机目录中。");
            }
        }

        using (var fusionCard = BeginCard("settings-fusion", "悬浮窗显示", "自动隐藏同时作用于输出悬浮窗、Cactbot 与自定义悬浮窗"))
        {
            if (fusionCard.Open)
            {
                var fusion = configuration.OverlayFusion;
                void ApplyFusion(Action update)
                {
                    update();
                    GameUiFusionPolicy.SyncDalamudUiHideFlags(services.PluginInterface.UiBuilder, fusion);
                }

                if (fusion.RenderMode == OverlayRenderMode.NativeInGame)
                {
                    Pick("网页帧率", fusion.OffscreenOverlayTargetFps, [(15, "15 FPS"), (30, "30 FPS"), (60, "60 FPS")],
                        fps =>
                        {
                            fusion.OffscreenOverlayTargetFps = fps;
                            actRuntime.ApplyGameUiFusionSettings();
                        }, 10f);
                }
                if (BeginGrid("##global-fusion", 2, 15f))
                {
                    ImGui.TableNextColumn();
                    Check("过场动画时隐藏", fusion.HideDuringCutscene, v => ApplyFusion(() => fusion.HideDuringCutscene = v));
                    ImGui.TableNextColumn();
                    Check("切换区域时隐藏", fusion.HideDuringZoneTransition, v => ApplyFusion(() => fusion.HideDuringZoneTransition = v));
                    ImGui.TableNextColumn();
                    Check("跟随游戏界面隐藏", fusion.HideWhenGameUiHidden, v => ApplyFusion(() => fusion.HideWhenGameUiHidden = v));
                    ImGui.TableNextColumn();
                    Check("集体动作时隐藏", fusion.HideDuringGpose, v => ApplyFusion(() => fusion.HideDuringGpose = v));
                    ImGui.EndTable();
                }
            }
        }
    }

    private void DrawMcpSettings()
    {
        using var card = BeginCard("settings-mcp", "AI 接入（MCP）", "本机只读 · 默认匿名");
        if (!card.Open) return;
        Note("查询插件状态、实时战斗和历史记录，按时间筛选日志。查看死亡回顾、技能统计和开荒进度。", UiTheme.TextPrimary);
        if (mcpExecutable is null)
        {
            Callout("未找到 MCP 程序，请检查插件目录中的 mcp 文件夹是否完整。", UiTheme.Warning);
            return;
        }

        if (BeginGrid("##mcp-clients", 2, 11.5f))
        {
            ImGui.TableNextColumn();
            if (ActionButton("复制 Codex 命令"))
            {
                ImGui.SetClipboardText(new McpSetup(mcpExecutable, paths.ConfigDirectory, configuration.LogDirectory).CodexCommand());
                ShowMessage("已复制命令，请在 PowerShell 中运行。");
            }
            Note("在 PowerShell 中运行命令");
            ImGui.TableNextColumn();
            if (ActionButton("复制 Antigravity 配置"))
            {
                ImGui.SetClipboardText(new McpSetup(mcpExecutable, paths.ConfigDirectory, configuration.LogDirectory).AntigravityJson());
                ShowMessage("已复制配置，请合并到 mcp_config.json 并刷新 MCP 服务。");
            }
            Note("合并到 mcp_config.json");
            ImGui.EndTable();
        }
        Note("接入后，AI 客户端可能将查询结果发送给模型服务商。");
    }

    private static void DrawInsetInfoStrip(string label, string value)
    {
        var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var padX = 9f * UiScale;
        var padY = 5f * UiScale;
        var labelSize = ImGui.CalcTextSize(label);
        var gap = 10f * UiScale;
        var valueWrap = MathF.Max(40f, availX - padX * 2 - labelSize.X - gap);
        var valueSize = ImGui.CalcTextSize(value, false, valueWrap);
        var boxH = MathF.Max(labelSize.Y, valueSize.Y) + padY * 2;
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var rounding = UiTheme.ControlRounding(UiScale);

        draw.AddRectFilled(pos, pos + new Vector2(availX, boxH),
            UiTheme.Col(UiTheme.CardSurface(inset: true)), rounding);
        draw.AddRect(pos, pos + new Vector2(availX, boxH),
            UiTheme.Col(UiTheme.CardBorder(inset: true)), rounding, ImDrawFlags.None, 1f);

        ImGui.SetCursorScreenPos(pos + new Vector2(padX, padY));
        ColorLine(UiTheme.TextMuted, label);
        ImGui.SetCursorScreenPos(pos + new Vector2(padX + labelSize.X + gap, padY));
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + valueWrap);
        ColorLine(UiTheme.TextPrimary, value);
        ImGui.PopTextWrapPos();
        ImGui.SetCursorScreenPos(new Vector2(pos.X, pos.Y + boxH + 2f * UiScale));
        ImGui.Dummy(Vector2.Zero);
    }

    private void ChangeLogDirectory(string folder)
    {
        Change("已切换日志目录", async token =>
        {
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            Directory.CreateDirectory(target);
            using (var probe = new FileStream(Path.Combine(target, $".tigeract-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            var original = configuration.LogDirectory;
            configuration.LogDirectory = string.Equals(target, paths.CombatLogDirectory, StringComparison.OrdinalIgnoreCase)
                ? "" : target;
            if (!actRuntime.IsParserRunning) return;
            try { await RestartParserAsync(token).ConfigureAwait(false); }
            catch
            {
                configuration.LogDirectory = original;
                if (!token.IsCancellationRequested) await parserEngine.StartAsync(token).ConfigureAwait(false);
                throw;
            }
        });
    }

    private async Task RestartParserAsync(CancellationToken token)
    {
        await parserEngine.RestartAsync(token).ConfigureAwait(false);
        VerifyParser();
    }

    private void VerifyParser()
    {
        var status = parserEngine.Status;
        if (status.State != ParserState.Running)
            throw new InvalidOperationException(status.Detail ?? status.Message);
    }
}
