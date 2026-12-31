using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.Meter;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private static readonly (DpsMetric, string)[] MeterMetrics =
    [
        (DpsMetric.EncDps, "EncDPS · 整场"), (DpsMetric.Rdps, "rDPS · 本地估算"),
        (DpsMetric.Adps, "aDPS"), (DpsMetric.Ndps, "nDPS"), (DpsMetric.PersonalDps, "个人 DPS"),
        (DpsMetric.ExtDps, "ExtDPS"),
    ];

    private void DrawMeterSettings()
    {
        var m = configuration.Meter;

        using (var quick = BeginCard("meter-quick", subCard: true))
        {
            if (quick.Open)
            {
                Check("显示悬浮窗", m.IsVisible, v => m.IsVisible = v);
                ImGui.SameLine(0, 12f * UiScale);
                Check("锁定位置", m.IsLocked, v => m.IsLocked = v);
                ImGui.SameLine(0, 12f * UiScale);
                ImGui.BeginDisabled(!m.IsLocked);
                Check("鼠标穿透", m.ClickThroughWhenLocked, v => m.ClickThroughWhenLocked = v);
                ImGui.EndDisabled();
                Hint("锁定位置后可开启鼠标穿透。");
                ImGui.SameLine(0, 12f * UiScale);
                if (SecondaryButton("重置位置")) resetMeter = true;
                if (meterService.IsViewingHistory)
                {
                    ImGui.SameLine(0, 6f * UiScale);
                    if (PrimaryButton("返回实时统计")) ReturnToLive();
                }
                ImGui.Dummy(new Vector2(0, 1f * UiScale));
                Note("拖动标题栏移动悬浮窗。拖动右下角调整宽度和高度上限，双击右下角取消上限。");
            }
        }

        using (var stats = BeginCard("meter-stats", "数据与口径"))
        {
            if (stats.Open)
            {
                if (BeginGrid("##meter-options"))
                {
                    ImGui.TableNextColumn();
                    Pick("显示范围", m.DisplayScope, [(MeterDisplayScope.Party, "当前小队"),
                        (MeterDisplayScope.Self, "自己"), (MeterDisplayScope.Alliance, "整个团队"),
                        (MeterDisplayScope.ParserScope, "跟随解析范围")], v => { m.DisplayScope = v; meterService.Invalidate(); });
                    ImGui.TableNextColumn();
                    Pick("姓名显示", m.PlayerIdentityMode, [(PlayerIdentityMode.Original, "角色名"), (PlayerIdentityMode.Job, "职业名"),
                        (PlayerIdentityMode.Anonymous, "匿名")], v => m.PlayerIdentityMode = v);
                    ImGui.TableNextColumn();
                    Pick("排序维度", m.SortMode, [(MeterSortMode.Dps, "输出"), (MeterSortMode.Taken, "承伤"), (MeterSortMode.Hps, "治疗")],
                        v => { m.SortMode = v; meterService.Invalidate(); });
                    ImGui.TableNextColumn();
                    ImGui.BeginDisabled(m.SortMode != MeterSortMode.Dps);
                    Pick("伤害口径", m.DpsMetric, MeterMetrics,
                        v => { m.DpsMetric = v; meterService.Invalidate(); });
                    ImGui.EndDisabled();
                    ImGui.EndTable();
                }

                ImGui.Dummy(new Vector2(0, 2f * UiScale));
                Check("用随机 NPC 名替换角色名", m.BlurNames, v => m.BlurNames = v);
                Hint("替换悬浮窗、明细和战绩导出中的玩家姓名。点击悬浮窗的眼睛按钮可快速切换。");
            }
        }

        DrawFflogsEstimateSettings();

        if (ImGui.CollapsingHeader("自定义战绩模板"))
        {
            var outer = m.ExportCustomTemplate;
            var row = m.ExportCustomRowTemplate;
            Note("摘要变量  {title}  {duration}  {teamMetric}  {teamRate}  {rows}");
            if (ImGui.InputText("摘要模板", ref outer, 1024)) { m.ExportCustomTemplate = outer; SaveConfiguration(); }
            Note("成员变量  {rank}  {job}  {name}  {rate}  {pct}  {hps}  {rdps}");
            if (ImGui.InputText("成员模板", ref row, 512)) { m.ExportCustomRowTemplate = row; SaveConfiguration(); }
            if (meterService.DisplayEncounter is { } sample)
                Note(EncounterTextExporter.Format(sample, m, text, zoneNameLocalizer.Localize,
                    EncounterExportPreset.Custom, outer, row, maxPlayers: 3));
            else Note("选择一场战斗后可在这里预览。");
        }

        using (var look = BeginCard("meter-look", "外观与排版"))
        {
            if (look.Open && BeginGrid("##meter-sizes"))
            {
                ImGui.TableNextColumn();
                Pick("布局模式", m.Layout, [(MeterLayout.List, "列表"), (MeterLayout.Horizontal, "横向"),
                    (MeterLayout.ByRole, "按职能分组")], v => { m.Layout = v; meterService.Invalidate(); });
                ImGui.TableNextColumn();
                Slider("窗口宽度", m.Width, MeterSettings.MinimumWidth, MeterSettings.MaximumWidth, v => m.Width = v, "%d px");
                ImGui.TableNextColumn();
                Slider("文字大小", (int)MathF.Round(100 * m.FontScale), MeterSettings.MinimumFontPercent, MeterSettings.MaximumFontPercent,
                    v => m.FontScale = v / 100f, "%d%%");
                ImGui.TableNextColumn();
                Slider("背景透明", (int)MathF.Round(100 * m.BackgroundOpacity), MeterSettings.MinimumOpacityPercent, 100, v => m.BackgroundOpacity = v / 100f, "%d%%");
                ImGui.EndTable();
            }
        }

        var sortSubtitle = m.SortMode switch
        {
            MeterSortMode.Taken => "当前显示「承伤」相关列",
            MeterSortMode.Hps => "当前显示「治疗」相关列",
            _ => "当前显示「输出」相关列",
        };
        using (var cols = BeginCard("meter-cols", "数据列", sortSubtitle))
        {
            if (cols.Open && BeginGrid("##meter-columns", 4, 7.4f))
            {
                ImGui.TableNextColumn();
                ImGui.BeginDisabled(m.PlayerIdentityMode == PlayerIdentityMode.Job && !m.BlurNames);
                Check("职业", m.ShowJob, v => m.ShowJob = v);
                ImGui.EndDisabled();
                if (m.Layout != MeterLayout.Horizontal)
                {
                    ImGui.TableNextColumn();
                    Check("名次", m.ShowRank, v => m.ShowRank = v);
                    foreach (var col in MeterFrame.Options(m.SortMode))
                    {
                        if (MeterFrame.IsPrimary(col, m)) continue;
                        ImGui.TableNextColumn();
                        Check(col.Title, (m.Columns & col.Flag) != 0,
                            v => m.Columns = v ? m.Columns | col.Flag : m.Columns & ~col.Flag);
                    }
                }
                ImGui.EndTable();
            }
        }

        using (var behavior = BeginCard("meter-behavior", "行为与刷新"))
        {
            if (behavior.Open)
            {
                if (BeginGrid("##meter-display", 2, 16.5f))
                {
                    ImGui.TableNextColumn();
                    Check("开战时返回实时统计", m.AutoReturnToLiveOnCombat, v => m.AutoReturnToLiveOnCombat = v);
                    ImGui.TableNextColumn();
                    Check("脱战后自动隐藏", m.AutoHideOutOfCombat, v => m.AutoHideOutOfCombat = v);
                    ImGui.TableNextColumn();
                    Slider("刷新间隔", m.RefreshIntervalMs, MeterSettings.MinimumRefreshMs, MeterSettings.MaximumRefreshMs,
                        v => m.RefreshIntervalMs = v, "%d ms");
                    if (m.AutoHideOutOfCombat)
                    {
                        ImGui.TableNextColumn();
                        Slider("隐藏延迟", m.AutoHideDelaySeconds, 0, PluginConfiguration.MaximumDelaySeconds, v => m.AutoHideDelaySeconds = v, "%d 秒");
                    }
                    ImGui.EndTable();
                }

                ImGui.Dummy(new Vector2(0, 2f * UiScale));
                ImGui.Separator();
                ImGui.Dummy(new Vector2(0, 2f * UiScale));
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextMuted, "过场动画、切换区域、隐藏界面与集体动作自动隐藏由全局界面联动控制。");
                ImGui.SameLine(0, 8f * UiScale);
                if (SmallSecondaryButton("前往基础设置")) OpenPage(Page.Settings);
            }
        }
    }
}
