using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.ActRuntime;
using TigerACT.Core.Models;
using TigerACT.Encounters;
using TigerACT.Meter;
using TigerACT.Parser;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private int historyMode;
    private string historySearch = "";
    private (IReadOnlyList<Encounter>? Source, HistoryFilter Filter, string Search) historyKey;
    private IReadOnlyList<HistoryRow> historyRows = [];
    private int historyCount;
    private Dictionary<Guid, (TimeSpan Duration, long Damage)> groupTotals = [];
    private HashSet<Guid> storedHistoryIds = [];
    private bool highDifficultyOnly;
    private uint? clearProgress;
    private Guid? deleteHistory;
    private GameChatChannel exportChannel = GameChatChannel.Echo;
    private IReadOnlyList<DeathEvent>? deathSource;
    private DeathEvent[] orderedDeaths = [];
    private Dictionary<string, DeathEvent[]> deathsByMember = [];
    private MeterNpcNames? detailNames;

    private string MemberLabel(Combatant member, Encounter encounter)
    {
        var meter = configuration.Meter;
        if (!meter.BlurNames) return PlayerIdentityFormatter.Format(member, encounter.Combatants, meter, text);
        if (detailNames?.EncounterId != encounter.Id) detailNames = new(encounter.Id);
        return detailNames.Get(member.Id, member.Name);
    }

    private void DrawDelete(Guid id)
    {
        if (SmallSecondaryButton(deleteHistory == id ? "确认" : "删除"))
        {
            if (deleteHistory != id) { deleteHistory = id; return; }
            deleteHistory = null;
            if (meterService.SelectedHistoryEncounterId == id) meterService.SelectLiveEncounter();
            _ = encounterService.DeleteEncounter(id);
        }
        Hint("再次点击会删除这条历史记录及其快照。");
    }
    private IReadOnlyList<ActionSummary>? skillSource;
    private (string Id, ActionSummaryKind Kind) skillSelection;
    private ActionSummary[] sortedSkills = [];

    private ActionSummary[] GetSkills(IReadOnlyList<ActionSummary> source, string id, ActionSummaryKind kind)
    {
        if (source is ActionPages<ActionSummary> pages)
        {
            source = Array.Empty<ActionSummary>();
            foreach (var page in pages.Pages)
            {
                if ((ActionSummaryKind)page.Kind != kind || !page.Actor.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
                source = page.Rows;
                break;
            }
        }
        if (ReferenceEquals(source, skillSource) && skillSelection == (id, kind)) return sortedSkills;
        skillSource = source;
        skillSelection = (id, kind);
        return sortedSkills = source.Where(a => a.CombatantId.Equals(id, StringComparison.OrdinalIgnoreCase) &&
            a.EffectiveKind == kind).OrderByDescending(a => a.TotalDamage + a.TotalHealing).ToArray();
    }

    private static readonly string[] HistorySections = ["最近战斗", "开荒进度", "日志回放"];
    private static readonly string[] DetailSections = ["伤害", "治疗", "承伤", "受治疗"];
    private Encounter? detail;
    private string? detailMember;
    private ActionSummaryKind detailKind;
    private volatile ImportedLogSession? import;
    private double speed = 1;
    private bool overlayReplay;
    private bool hostReplay;
    private int importing;
    private CancellationTokenSource? importCancellation;
    private int progressionVersion = -1;
    private IReadOnlyList<DutyProgress> progression = [];
    private int replaySeek = -1;
    private EncounterExportPreset exportPreset;
    private readonly HashSet<Guid> expandedHistoryGroups = [];
    private readonly HashSet<Guid> seenHistoryGroups = [];

    private string ResolveEncounterTitle(Encounter encounter, string localizedZone, string? rawParentZone = null)
    {
        var enemy = encounter.EnemyName?.Trim();
        if (string.IsNullOrWhiteSpace(enemy)) return localizedZone;
        if (!string.IsNullOrWhiteSpace(encounter.ZoneName) &&
            enemy.Equals(encounter.ZoneName.Trim(), StringComparison.OrdinalIgnoreCase))
            return localizedZone;
        if (!string.IsNullOrWhiteSpace(rawParentZone) &&
            enemy.Equals(rawParentZone.Trim(), StringComparison.OrdinalIgnoreCase))
            return localizedZone;
        return enemy;
    }

    private void ReturnToLive()
    {
        logReplayController.Stop();
        meterService.SelectLiveEncounter();
        hostReplay = false;
        detail = null;
        replaySeek = -1;
    }

    private void ShowDetail(Encounter encounter, string? member = null, ActionSummaryKind kind = ActionSummaryKind.OutgoingDamage)
    {
        detail = encounter;
        exportChannel = GameChatChannel.Echo;
        detailMember = member;
        detailKind = kind;
        OpenPage(Page.History);
    }

    private void DrawHistory()
    {
        if (detail is { } selected)
        {
            if (selected.IsActive)
            {
                var display = meterService.DisplayEncounter;
                var current = stateStore.GetSnapshot();
                if (display?.Id == selected.Id) selected = display;
                else if (current.Current?.Id == selected.Id) selected = current.Current;
                else selected = current.Recent.FirstOrDefault(e => e.Id == selected.Id) ??
                    current.Recent.SelectMany(e => e.SegmentRecords).FirstOrDefault(e => e.Id == selected.Id) ?? selected;
                detail = selected;
            }
            DrawDetail(selected);
            return;
        }

        historyMode = Tabs("##history", HistorySections, historyMode, ref visibleHistoryTab);
        ImGui.Dummy(new Vector2(0, 4f * UiScale));

        if (meterService.IsViewingHistory || logReplayController.IsRunning)
        {
            using (var card = BeginCard("history-live-banner", subCard: true))
            {
                if (card.Open)
                {
                    DrawBadge(logReplayController.IsRunning ? "正在回放" : "历史视图", UiTheme.Accent);
                    ImGui.SameLine(0, 8f * UiScale);
                    ImGui.AlignTextToFramePadding();
                    ColorLine(UiTheme.TextSecondary, "悬浮窗当前显示的不是实时战斗数据。");
                    ImGui.SameLine(0, 10f * UiScale);
                    if (PrimaryButton("返回实时统计")) ReturnToLive();
                }
            }
        }

        if (historyMode == 0 && encounterService?.StorageUnavailable == true)
            ColorLine(UiTheme.Warning, "战斗记录暂时无法读写，已暂停清理。下次保存时将重试。");
        if (historyMode == 1 && progressionStore?.StorageUnavailable == true)
            ColorLine(UiTheme.Warning, "开荒记录暂时无法读写，原文件已保留。下次保存时将重试。");
        if (historyMode == 2) { DrawReplay(); return; }
        if (historyMode == 1) { DrawProgression(); return; }

        var snapshot = stateStore.GetSnapshot();
        if (snapshot.Current is { IsActive: true } active)
        {
            using var liveCard = BeginCard("history-active", subCard: true);
            if (liveCard.Open)
            {
                DrawBadge("战斗中", UiTheme.Success);
                ImGui.SameLine(0, 8f * UiScale);
                ImGui.AlignTextToFramePadding();
                var activeZone = zoneNameLocalizer.Localize(active.TerritoryId, active.ZoneName);
                var activeName = ResolveEncounterTitle(active, activeZone);
                ImGui.TextUnformatted($"{activeName}   ·   {TimeLabel(active.Duration)}   ·   总伤害 {active.TotalDamage:N0}");
                ImGui.SameLine(0, 10f * UiScale);
                if (SmallSecondaryButton("查看明细")) ShowDetail(active);
            }
        }

        // Filter bar (segmented pills)
        DrawFilterSegmentBar();
        ImGui.SameLine(0, 12f * UiScale);
        ImGui.SetNextItemWidth(Math.Max(6 * Em, ImGui.GetContentRegionAvail().X - 9 * Em));
        ImGui.InputTextWithHint("##history-search", "搜索区域或首领", ref historySearch, 128);
        var key = (snapshot.Recent, configuration.HistoryFilter, historySearch);
        if (historyKey != key)
        {
            historyKey = key;
            storedHistoryIds = snapshot.Recent.Select(e => e.Id).ToHashSet();
            var query = historySearch.Trim();
            bool Matches(Encounter e) => e.EnemyName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                e.ZoneName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                zoneNameLocalizer.Localize(e.TerritoryId, e.ZoneName).Contains(query, StringComparison.OrdinalIgnoreCase);
            historyRows = EncounterHistoryRules.BuildRows(snapshot.Recent, configuration.HistoryFilter)
                .Where(r => query.Length == 0 || Matches(r.Entry) || r.Entry.SegmentRecords.Any(Matches)).ToArray();
            groupTotals.Clear();
            foreach (var row in historyRows)
            {
                if (row.Entry.SegmentRecords.Count == 0) continue;
                var duration = TimeSpan.Zero;
                long damage = 0;
                foreach (var child in row.Entry.SegmentRecords)
                {
                    duration += child.Duration;
                    damage += child.TotalDamage;
                }
                groupTotals[row.Entry.Id] = (duration, damage);
            }
            historyCount = historyRows.Sum(r => Math.Max(1, r.Entry.SegmentRecords.Count));
        }
        var list = historyRows;
        var totalFights = historyCount;
        ImGui.SameLine(0, 12f * UiScale);
        ImGui.AlignTextToFramePadding();
        ColorLine(UiTheme.TextMuted, $"共 {totalFights} 场战斗");
        ImGui.Dummy(new Vector2(0, 3f * UiScale));

        if (list.Count == 0)
        {
            using var empty = BeginCard("history-empty");
            if (empty.Open)
                Note("当前筛选下暂无战斗记录。完成战斗后将自动保存，也可在「日志回放」中导入本地 Network 日志。");
            return;
        }

        using var tableCard = BeginCard("history-list");
        if (!tableCard.Open) return;

        var width = ImGui.GetContentRegionAvail().X;
        var wide = width >= 36 * Em;
        var showScore = configuration.Fflogs.Enabled && width >= 42 * Em;
        if (!ImGui.BeginTable("##encounters", showScore ? 6 : wide ? 5 : 4,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX)) return;
        try
        {
            var actionWidth = ImGui.CalcTextSize("悬浮窗上传删除").X + ImGui.GetStyle().FramePadding.X * 6 + 6f * UiScale
                + ImGui.GetStyle().ItemSpacing.X + 4f * UiScale;
            ImGui.TableSetupColumn("开始时间", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("00-00 00:00").X + 6f * UiScale);
            ImGui.TableSetupColumn("战斗", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("时长", ImGuiTableColumnFlags.WidthFixed, 4.2f * Em);
            if (wide) ImGui.TableSetupColumn("总伤害", ImGuiTableColumnFlags.WidthFixed, 6.6f * Em);
            if (showScore) ImGui.TableSetupColumn("我的估算", ImGuiTableColumnFlags.WidthFixed, 4.8f * Em);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, actionWidth);
            DrawTableHeaders();
            var firstGroup = true;
            foreach (var item in list)
            {
                var entry = item.Entry;
                var zone = zoneNameLocalizer.Localize(entry.TerritoryId, entry.ZoneName);

                // Flat row for standalone fights and single-pull duties (avoid wrapping 1 fight in a folder).
                if (entry.SegmentRecords.Count == 0)
                {
                    DrawPull(entry, zone, wide, showScore, rawParentZone: entry.ZoneName);
                    continue;
                }
                if (entry.SegmentRecords.Count == 1 && item.Summaries.Count == 0)
                {
                    var single = entry.SegmentRecords[0];
                    var singleZone = zoneNameLocalizer.Localize(
                        single.TerritoryId ?? entry.TerritoryId,
                        string.IsNullOrWhiteSpace(single.ZoneName) ? entry.ZoneName : single.ZoneName);
                    DrawPull(single, singleZone, wide, showScore, rawParentZone: entry.ZoneName, storedId: entry.Id);
                    continue;
                }

                // Multi-fight group: collapsible header with aggregated stats + indented child tree rows.
                ImGui.PushID(entry.Id.ToString());
                if (seenHistoryGroups.Add(entry.Id) && firstGroup)
                    expandedHistoryGroups.Add(entry.Id);
                firstGroup = false;

                var expanded = expandedHistoryGroups.Contains(entry.Id);
                var count = entry.SegmentRecords.Count;
                var (groupDuration, groupDamage) = groupTotals[entry.Id];

                ImGui.TableNextRow();
                var headerBg = UiTheme.WithAlpha(
                    UiTheme.IsLightTheme ? UiTheme.Accent : UiTheme.TextPrimary,
                    UiTheme.IsLightTheme ? 0.055f : 0.045f);
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, UiTheme.Col(headerBg));

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextMuted, $"{entry.StartTime.LocalDateTime:MM-dd HH:mm}");

                ImGui.TableNextColumn();
                if (DrawHistoryGroupHeader(zone, count, expanded))
                {
                    if (expanded) expandedHistoryGroups.Remove(entry.Id);
                    else expandedHistoryGroups.Add(entry.Id);
                    expanded = !expanded;
                }
                Hint($"{zone} · 共 {count} 场战斗\n点击{(expanded ? "收起" : "展开")}各场明细");

                ImGui.TableNextColumn();
                ColorLine(UiTheme.TextMuted, TimeLabel(groupDuration));
                if (wide)
                {
                    ImGui.TableNextColumn();
                    ColorLine(UiTheme.TextMuted, $"{groupDamage:N0}");
                }
                if (showScore && ImGui.TableNextColumn())
                {
                    ColorLine(UiTheme.TextMuted, "—");
                }
                ImGui.TableNextColumn();
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 3 * Em);
                var toggleLabel = expanded ? "收起" : "展开";
                if (SmallSecondaryButton(toggleLabel + "##group-toggle"))
                {
                    if (expanded) expandedHistoryGroups.Remove(entry.Id);
                    else expandedHistoryGroups.Add(entry.Id);
                    expanded = !expanded;
                }

                if (item.Summaries.Count == 0 && storedHistoryIds.Contains(entry.Id))
                {
                    ImGui.SameLine();
                    DrawDelete(entry.Id);
                }
                if (expanded)
                {
                    var totalChildren = item.Summaries.Count + count;
                    var childIndex = 0;
                    foreach (var summary in item.Summaries)
                    {
                        childIndex++;
                        DrawPull(summary, zone, wide, showScore, summary: true,
                            nested: true, isLastChild: childIndex == totalChildren,
                            parentDate: entry.StartTime.LocalDateTime.Date, rawParentZone: entry.ZoneName);
                    }
                    for (var i = count - 1; i >= 0; i--)
                    {
                        childIndex++;
                        var fight = entry.SegmentRecords[i];
                        var fightZone = zoneNameLocalizer.Localize(
                            fight.TerritoryId ?? entry.TerritoryId,
                            string.IsNullOrWhiteSpace(fight.ZoneName) ? entry.ZoneName : fight.ZoneName);
                        DrawPull(fight, fightZone, wide, showScore,
                            nested: true, isLastChild: childIndex == totalChildren,
                            pullNumber: i + 1,
                            parentDate: entry.StartTime.LocalDateTime.Date, rawParentZone: entry.ZoneName);
                    }
                }
                ImGui.PopID();
            }
        }
        finally { ImGui.EndTable(); }
    }

    private static readonly (HistoryFilter Filter, string Label)[] HistoryFilterItems =
    [
        (HistoryFilter.All, "全部"),
        (HistoryFilter.Duty, "副本"),
        (HistoryFilter.OpenWorld, "野外"),
    ];

    private void DrawFilterSegmentBar()
    {
        var style = ImGui.GetStyle();
        var draw = ImGui.GetWindowDrawList();
        var frameH = ImGui.GetFrameHeight();
        var padX = 11f * UiScale;
        var gap = 2f * UiScale;
        var inset = 2f * UiScale;
        var totalW = inset * 2 + gap * (HistoryFilterItems.Length - 1);
        Span<float> itemWidths = stackalloc float[HistoryFilterItems.Length];
        for (var i = 0; i < HistoryFilterItems.Length; i++)
        {
            itemWidths[i] = ImGui.CalcTextSize(HistoryFilterItems[i].Label).X + padX * 2;
            totalW += itemWidths[i];
        }

        var origin = ImGui.GetCursorScreenPos();
        var trackRounding = UiTheme.ControlRounding(UiScale);
        draw.AddRectFilled(origin, origin + new Vector2(totalW, frameH),
            UiTheme.Col(UiTheme.CardSurface(inset: true)), trackRounding);
        draw.AddRect(origin, origin + new Vector2(totalW, frameH),
            UiTheme.Col(UiTheme.CardBorder(inset: true)), trackRounding, ImDrawFlags.None, 1f);

        var x = origin.X + inset;
        var segH = frameH - inset * 2;
        var segRounding = MathF.Max(2f, trackRounding - 1.5f);
        var (primaryBase, primaryHover, _, _, primaryText) = UiTheme.PrimaryButtonColors();

        for (var i = 0; i < HistoryFilterItems.Length; i++)
        {
            var (filter, label) = HistoryFilterItems[i];
            var segW = itemWidths[i];
            var min = new Vector2(x, origin.Y + inset);
            var max = min + new Vector2(segW, segH);
            ImGui.SetCursorScreenPos(min);
            ImGui.PushID((int)filter);
            var clicked = ImGui.InvisibleButton("##filter-seg", new Vector2(segW, segH));
            ImGui.PopID();
            var hovered = ImGui.IsItemHovered();
            var active = configuration.HistoryFilter == filter;
            if (active)
            {
                draw.AddRectFilled(min, max, UiTheme.Col(hovered ? primaryHover : primaryBase), segRounding);
            }
            else if (hovered)
            {
                draw.AddRectFilled(min, max, UiTheme.Col(UiTheme.WithAlpha(UiTheme.TextPrimary, 0.08f)), segRounding);
            }
            var textSize = ImGui.CalcTextSize(label);
            var textCol = active ? primaryText : hovered ? UiTheme.TextPrimary : UiTheme.TextSecondary;
            draw.AddText(new Vector2(min.X + (segW - textSize.X) * 0.5f, min.Y + (segH - textSize.Y) * 0.5f),
                UiTheme.Col(textCol), label);

            if (clicked && !active)
            {
                configuration.HistoryFilter = filter;
                SaveConfiguration();
            }
            x += segW + gap;
        }

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(totalW, frameH));
    }

    private static bool DrawHistoryGroupHeader(string zone, int count, bool expanded)
    {
        var pos = ImGui.GetCursorScreenPos();
        var availX = MathF.Max(20f, ImGui.GetContentRegionAvail().X);
        var frameH = ImGui.GetFrameHeight();
        var lineH = ImGui.GetTextLineHeight();
        var clicked = ImGui.InvisibleButton("##run-toggle", new Vector2(availX, frameH));
        var hovered = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();

        if (hovered)
        {
            draw.AddRectFilled(
                pos - new Vector2(3f * UiScale, 1f),
                pos + new Vector2(availX, frameH + 1f),
                UiTheme.Col(UiTheme.WithAlpha(UiTheme.TextPrimary, UiTheme.IsLightTheme ? 0.06f : 0.07f)),
                3f * UiScale);
        }

        pos.Y += (frameH - lineH) * 0.5f;
        var chevCenter = new Vector2(pos.X + 5f * UiScale, pos.Y + lineH * 0.52f);
        var chevSize = 3.4f * UiScale;
        var chevCol = UiTheme.Col(hovered || expanded ? UiTheme.Accent : UiTheme.TextSecondary);
        if (expanded)
        {
            draw.AddTriangleFilled(
                chevCenter + new Vector2(-chevSize, -chevSize * 0.55f),
                chevCenter + new Vector2(chevSize, -chevSize * 0.55f),
                chevCenter + new Vector2(0f, chevSize * 0.75f),
                chevCol);
        }
        else
        {
            draw.AddTriangleFilled(
                chevCenter + new Vector2(-chevSize * 0.55f, -chevSize),
                chevCenter + new Vector2(chevSize * 0.75f, 0f),
                chevCenter + new Vector2(-chevSize * 0.55f, chevSize),
                chevCol);
        }

        var textX = pos.X + 15f * UiScale;
        var badgeText = $"{count} 场";
        var badgeTextSize = ImGui.CalcTextSize(badgeText);
        var badgePadX = 6f * UiScale;
        var badgeW = badgeTextSize.X + badgePadX * 2;
        var badgeH = lineH * 0.96f;
        var zoneWidth = ImGui.CalcTextSize(zone).X;
        var maxZoneW = MathF.Max(20f, availX - 15f * UiScale - badgeW - 10f * UiScale);
        var clippedZoneW = MathF.Min(zoneWidth, maxZoneW);

        draw.PushClipRect(new Vector2(textX, pos.Y - 1f), new Vector2(textX + clippedZoneW, pos.Y + lineH + 1f), true);
        draw.AddText(new Vector2(textX, pos.Y), UiTheme.Col(UiTheme.TextPrimary), zone);
        draw.PopClipRect();

        var badgeMin = new Vector2(textX + clippedZoneW + 8f * UiScale, pos.Y + (lineH - badgeH) * 0.5f);
        if (badgeMin.X + badgeW <= pos.X + availX + 2f)
        {
            var badgeCol = expanded ? UiTheme.Accent : UiTheme.TextSecondary;
            draw.AddRectFilled(badgeMin, badgeMin + new Vector2(badgeW, badgeH),
                UiTheme.Col(UiTheme.WithAlpha(badgeCol, UiTheme.IsLightTheme ? 0.11f : 0.14f)), badgeH * 0.5f);
            draw.AddRect(badgeMin, badgeMin + new Vector2(badgeW, badgeH),
                UiTheme.Col(UiTheme.WithAlpha(badgeCol, 0.34f)), badgeH * 0.5f, ImDrawFlags.None, 1f);
            draw.AddText(
                new Vector2(badgeMin.X + badgePadX, badgeMin.Y + (badgeH - badgeTextSize.Y) * 0.5f),
                UiTheme.Col(badgeCol), badgeText);
        }

        return clicked;
    }

    private void DrawPull(Encounter e, string zone, bool wide, bool showScore, bool summary = false,
        bool nested = false, bool isLastChild = false, int? pullNumber = null,
        DateTime? parentDate = null, string? rawParentZone = null, Guid? storedId = null)
    {
        ImGui.PushID(e.Id.ToString());
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        var localTime = e.StartTime.LocalDateTime;
        var timeText = nested && parentDate.HasValue && localTime.Date == parentDate.Value
            ? $"   {localTime:HH:mm:ss}"
            : $"{localTime:MM-dd HH:mm}";
        ColorLine(UiTheme.TextMuted, timeText);

        ImGui.TableNextColumn();
        var cellPos = ImGui.GetCursorScreenPos();
        var frameH = ImGui.GetFrameHeight();
        var title = summary ? $"合计 · {e.SegmentRecords.Count} 场" : ResolveEncounterTitle(e, zone, rawParentZone);
        if (nested)
        {
            var draw = ImGui.GetWindowDrawList();
            var guideX = cellPos.X + 5f * UiScale;
            var midY = cellPos.Y + frameH * 0.5f;
            var guideCol = UiTheme.Col(UiTheme.SoftDivider);
            var cellPadY = ImGui.GetStyle().CellPadding.Y;
            draw.AddLine(new Vector2(guideX, cellPos.Y - cellPadY),
                new Vector2(guideX, isLastChild ? midY : cellPos.Y + frameH + cellPadY), guideCol, 1f);
            draw.AddLine(new Vector2(guideX, midY), new Vector2(guideX + 7f * UiScale, midY), guideCol, 1f);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 15f * UiScale);
        }

        var displayLabel = nested && pullNumber.HasValue
            ? $"#{pullNumber.Value}  {title}"
            : (!nested && !summary && !string.IsNullOrWhiteSpace(zone) &&
               !title.Equals(zone, StringComparison.OrdinalIgnoreCase))
                ? $"{title}  ·  {zone}"
                : title;

        ImGui.AlignTextToFramePadding();
        if (ImGui.Selectable($"{displayLabel}##pull"))
            ShowDetail(e);
        Hint($"{title} · {zone}\n总伤害 {e.TotalDamage:N0} · 点击查看战斗明细");
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ColorLine(UiTheme.TextSecondary, TimeLabel(e.Duration));
        if (wide)
        {
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted($"{e.TotalDamage:N0}");
        }
        if (showScore && ImGui.TableNextColumn())
        {
            var score = summary ? default : MeterScore.Local(e);
            ImGui.AlignTextToFramePadding();
            ColorLine(score.Available ? score.Color : UiTheme.TextMuted, score.Text);
            if (score.Available && ImGui.IsItemHovered()) Hint(score.Description);
        }
        ImGui.TableNextColumn();
        if (SmallSecondaryButton("悬浮窗"))
        {
            logReplayController.Stop();
            meterService.SelectHistoryEncounter(e.Id);
            configuration.Meter.IsVisible = true;
            ShowDetail(e);
        }
        Hint("在悬浮窗中显示这场战斗并打开明细。");
        ImGui.SameLine(0, 4f * UiScale);
        if (summary)
        {
            ImGui.AlignTextToFramePadding();
            ColorLine(Palette.Muted, "合计");
        }
        else if (e.IsImported)
        {
            ImGui.AlignTextToFramePadding();
            ColorLine(Palette.Muted, "导入");
        }
        else if (SmallSecondaryButton("上传")) SelectForUpload(e);
        if (!nested || storedHistoryIds.Contains(e.Id))
        {
            ImGui.SameLine(0, 4f * UiScale);
            DrawDelete(storedId ?? e.Id);
        }
        ImGui.PopID();
    }

    private int visibleHistoryTab = -1;
    private int visibleDetailTab = -1;

    private static int Tabs(string id, string[] names, int current, ref int visible)
    {
        if (!ImGui.BeginTabBar(id)) return current;
        try
        {
            var select = visible != current || ImGui.IsWindowAppearing();
            var active = current;
            var activeText = UiTheme.ContrastTextOn(UiTheme.WithAlpha(UiTheme.Accent, UiTheme.IsLightTheme ? 0.90f : 0.84f));
            for (var i = 0; i < names.Length; i++)
            {
                var isSelected = current == i;
                if (isSelected) ImGui.PushStyleColor(ImGuiCol.Text, activeText);
                var opened = ImGui.BeginTabItem(names[i], isSelected && select
                    ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
                if (isSelected) ImGui.PopStyleColor();
                if (!opened) continue;
                if (!select) active = i;
                ImGui.EndTabItem();
            }
            return visible = active;
        }
        finally { ImGui.EndTabBar(); }
    }

    private void DrawProgression()
    {
        if (progressionVersion != progressionStore.Version)
        {
            progressionVersion = progressionStore.Version;
            progression = DutyProgress.Summarize(progressionStore.Pulls);
        }
        if (progression.Count == 0)
        {
            using var empty = BeginCard("prog-empty");
            if (empty.Open) Note("完成一次副本战斗后，这里会按副本汇总各阶段进度与常见团灭点。");
            return;
        }
        ImGui.Checkbox("仅看高难副本", ref highDifficultyOnly);
        foreach (var duty in progression)
        {
            if (highDifficultyOnly && !FflogsPhases.Covers(duty.TerritoryId) &&
                !duty.Name.Contains("零式") && !duty.Name.StartsWith("极") && !duty.Name.StartsWith("绝")) continue;
            using var card = BeginCard("prog-" + duty.TerritoryId);
            if (!card.Open) continue;
            ImGui.PushID((int)duty.TerritoryId);
            try
            {
                var best = duty.Best;
                DrawBadge(duty.Cleared ? "已通关" : $"P{best.Phase} · {best.BossHpFraction:P1}",
                    duty.Cleared ? UiTheme.Success : UiTheme.Warning);
                ImGui.SameLine(0, 8f * UiScale);
                ImGui.AlignTextToFramePadding();
                var open = ImGui.TreeNodeEx($"{duty.Name}   ·   共 {duty.Pulls.Count} 场###duty",
                    ImGuiTreeNodeFlags.SpanAvailWidth);
                if (!open) continue;

                Note(duty.Trend);
                if (clearProgress == duty.TerritoryId)
                {
                    if (DangerButton("确认清空"))
                    {
                        StartBackgroundOperation(() => progressionStore.RemoveTerritory(duty.TerritoryId));
                        clearProgress = null;
                    }
                    ImGui.SameLine();
                    if (SecondaryButton("取消")) clearProgress = null;
                }
                else if (SecondaryButton("清空该副本记录")) clearProgress = duty.TerritoryId;
                if (duty.WipePoints.Count > 0)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    ColorLine(UiTheme.TextMuted, "常见团灭点");
                    for (var i = 0; i < Math.Min(3, duty.WipePoints.Count); i++)
                    {
                        var point = duty.WipePoints[i];
                        Note($"  P{point.Phase}  ·  {point.Cast ?? point.Boss ?? "未知"}  ({point.Count} 次)", UiTheme.Warning);
                    }
                }

                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                if (ImGui.BeginTable("##pulls", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX))
                {
                    ImGui.TableSetupColumn("开始时间", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("00-00 00:00").X + 6f * UiScale);
                    ImGui.TableSetupColumn("时长", ImGuiTableColumnFlags.WidthFixed, 4.2f * Em);
                    ImGui.TableSetupColumn("阶段", ImGuiTableColumnFlags.WidthFixed, 3.2f * Em);
                    ImGui.TableSetupColumn("结果", ImGuiTableColumnFlags.WidthStretch);
                    DrawTableHeaders();
                    for (var index = duty.Pulls.Count - 1; index >= 0; index--)
                    {
                        var pull = duty.Pulls[index];
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn(); ColorLine(UiTheme.TextMuted, $"{pull.StartTime.LocalDateTime:MM-dd HH:mm}");
                        ImGui.TableNextColumn(); ColorLine(UiTheme.TextSecondary, TimeLabel(pull.EndTime - pull.StartTime));
                        ImGui.TableNextColumn(); ImGui.TextUnformatted($"P{pull.Phase}");
                        ImGui.TableNextColumn();
                        if (pull.FirstDeathSeconds is double first) ImGui.TextUnformatted($"首死 {TimeLabel(TimeSpan.FromSeconds(first))}");
                        if (pull.Cleared) ColorLine(UiTheme.Success, "通关");
                        else ImGui.TextUnformatted($"剩余 {pull.BossHpFraction:P1}   {pull.WipeCast}");
                    }
                    ImGui.EndTable();
                }
                ImGui.TreePop();
            }
            finally { ImGui.PopID(); }
        }
    }

    private void DrawDetail(Encounter encounter)
    {
        var list = encounter.Combatants;
        var meter = configuration.Meter;
        var zone = zoneNameLocalizer.Localize(encounter.TerritoryId, encounter.ZoneName);

        var selectedMember = list.Count > 0
            ? (list.FirstOrDefault(c => c.Id == detailMember) ?? list.FirstOrDefault(c => c.IsLocalPlayer) ?? list[0])
            : null;
        var detailScore = selectedMember != null && configuration.Fflogs.Enabled
            ? MeterScore.For(encounter, selectedMember)
            : default;

        using (var headerCard = BeginCard("detail-header", subCard: true))
        {
            if (headerCard.Open)
            {
                if (SecondaryButton("← 返回记录")) { detail = null; return; }
                ImGui.SameLine(0, 10f * UiScale);
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.Accent, ResolveEncounterTitle(encounter, zone));
                ImGui.SameLine(0, 8f * UiScale);
                DrawBadge(TimeLabel(encounter.Duration), UiTheme.TextSecondary);
                if (detailScore.Available)
                {
                    ImGui.SameLine(0, 6f * UiScale);
                    DrawBadge($"FF Logs {detailScore.Text}", detailScore.Color);
                    if (ImGui.IsItemHovered()) Hint(detailScore.Description);
                }
                ImGui.SameLine(0, 8f * UiScale);
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextMuted, $"{zone}  ·  {encounter.StartTime.LocalDateTime:yyyy-MM-dd HH:mm}");

                if (selectedMember == null)
                {
                    ImGui.Spacing();
                    Note("这场战斗没有成员数据。");
                    return;
                }

                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                ImGui.Separator();
                ImGui.Dummy(new Vector2(0, 3f * UiScale));

                var wideBar = ImGui.GetContentRegionAvail().X >= 36 * Em;
                FieldLabel("成员", wideBar ? 11f : 14f, labelEm: 3.4f);
                if (ImGui.BeginCombo("##成员", MemberLabel(selectedMember, encounter)))
                {
                    foreach (var entry in list)
                    {
                        var label = MemberLabel(entry, encounter);
                        if (ImGui.Selectable(label + "##" + entry.Id, selectedMember.Id == entry.Id)) detailMember = entry.Id;
                    }
                    ImGui.EndCombo();
                }

                if (wideBar) ImGui.SameLine(0, 12f * UiScale);
                FieldLabel("导出格式", 7.8f, labelEm: 4.8f);
                if (ImGui.BeginCombo("##导出格式", exportPreset switch
                {
                    EncounterExportPreset.Custom => "自定义",
                    EncounterExportPreset.SelfOnly => "个人",
                    EncounterExportPreset.HealerSummary => "治疗",
                    EncounterExportPreset.PartyMultiline => "多人分行",
                    _ => "队伍",
                }))
                {
                    if (ImGui.Selectable("自定义")) exportPreset = EncounterExportPreset.Custom;
                    if (ImGui.Selectable("队伍")) exportPreset = EncounterExportPreset.PartySummary;
                    if (ImGui.Selectable("多人分行")) exportPreset = EncounterExportPreset.PartyMultiline;
                    if (ImGui.Selectable("个人")) exportPreset = EncounterExportPreset.SelfOnly;
                    if (ImGui.Selectable("治疗")) exportPreset = EncounterExportPreset.HealerSummary;
                    ImGui.EndCombo();
                }

                ImGui.SameLine(0, 6f * UiScale);
                if (PrimaryButton("复制战绩"))
                {
                    var content = EncounterTextExporter.Format(encounter, meter, text, zoneNameLocalizer.Localize,
                        exportPreset, meter.ExportCustomTemplate, meter.ExportCustomRowTemplate, maxPlayers: 24);
                    ImGui.SetClipboardText(content);
                    ShowMessage("战绩已复制");
                }
                FieldLabel("聊天频道", 10f, labelEm: 5f);
                if (ImGui.BeginCombo("##聊天频道", exportChannel switch
                    { GameChatChannel.Party => "小队 /p", GameChatChannel.FreeCompany => "部队 /fc", _ => "仅自己可见 /echo" }))
                {
                    if (ImGui.Selectable("仅自己可见 /echo")) exportChannel = GameChatChannel.Echo;
                    if (ImGui.Selectable("小队 /p")) exportChannel = GameChatChannel.Party;
                    if (ImGui.Selectable("部队 /fc")) exportChannel = GameChatChannel.FreeCompany;
                    ImGui.EndCombo();
                }
                ImGui.SameLine();
                if (SecondaryButton(exportChannel == GameChatChannel.Echo ? "确认发送 /echo" : "确认发送 " + EncounterTextExporter.ChannelPrefix(exportChannel)))
                {
                    SendEncounterSummaryToChat(encounter, exportChannel, exportPreset);
                    exportChannel = GameChatChannel.Echo;
                }
            }
        }

        if (selectedMember == null) return;
        DrawDetailKpis(selectedMember);
        DrawRaidDetails(encounter, selectedMember);

        // Skill breakdown card
        using (var skillCard = BeginCard("detail-skills", "技能构成"))
        {
            if (skillCard.Open)
            {
                detailKind = (ActionSummaryKind)Tabs("##actions", DetailSections, (int)detailKind, ref visibleDetailTab);
                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                var actions = GetSkills(encounter.ActionSummaries, selectedMember.Id, detailKind);
                if (actions.Length == 0)
                {
                    Note("没有此类技能明细。");
                }
                else
                {
                    var totalAmount = actions.Sum(a => a.TotalDamage + a.TotalHealing);
                    var showShare = ImGui.GetContentRegionAvail().X >= 28 * Em && totalAmount > 0;
                    if (ImGui.BeginTable("##skills", showShare ? 5 : 4,
                            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX))
                    {
                        ImGui.TableSetupColumn("技能", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("次数", ImGuiTableColumnFlags.WidthFixed, 3.8f * Em);
                        ImGui.TableSetupColumn("总量", ImGuiTableColumnFlags.WidthFixed, 6.8f * Em);
                        if (showShare) ImGui.TableSetupColumn("占比", ImGuiTableColumnFlags.WidthFixed, 5.4f * Em);
                        ImGui.TableSetupColumn("最高", ImGuiTableColumnFlags.WidthFixed, 5.8f * Em);
                        DrawTableHeaders();
                        foreach (var a in actions)
                        {
                            var amount = a.TotalDamage + a.TotalHealing;
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn(); ImGui.TextUnformatted(a.ActionName);
                            ImGui.TableNextColumn(); ColorLine(UiTheme.TextSecondary, a.Uses.ToString());
                            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{amount:N0}");
                            if (showShare)
                            {
                                ImGui.TableNextColumn();
                                var share = Math.Clamp((float)((double)amount / totalAmount), 0f, 1f);
                                DrawShareCell(share);
                            }
                            ImGui.TableNextColumn();
                            if (a.MaxAmount > 0) ColorLine(UiTheme.TextSecondary, $"{a.MaxAmount:N0}");
                            else ColorLine(UiTheme.TextMuted, "—");
                        }
                        ImGui.EndTable();
                    }
                }
            }
        }

        // Death recaps
        var deaths = deathsByMember.GetValueOrDefault(selectedMember.Id) ?? [];
        if (deaths.Length > 0)
        {
            using var deathCard = BeginCard("detail-deaths", "死亡回放", $"共 {deaths.Length} 次");
            if (deathCard.Open)
            {
                foreach (var death in deaths)
                {
                    if (!ImGui.TreeNode($"死亡  {TimeLabel(death.Timestamp - encounter.StartTime)}  ·  致死：{death.LastDamageAction}##{death.Timestamp.Ticks}"))
                        continue;
                    foreach (var e in death.RecapEvents ?? [])
                    {
                        var sign = e.Kind == DeathRecapEventKind.Damage ? "−" : "+";
                        var source = !meter.BlurNames && meter.PlayerIdentityMode == PlayerIdentityMode.Original ? e.SourceName : "";
                        ColorLine(e.Kind == DeathRecapEventKind.Damage ? Palette.Error : Palette.Accent,
                            $"{(e.Timestamp - death.Timestamp).TotalSeconds,5:0.0}s   {e.ActionName}   {sign}{e.Amount:N0}   {source}");
                        if (e.Kind == DeathRecapEventKind.Damage) Note(MitigationLabel(e));
                    }
                    ImGui.TreePop();
                }
            }
        }
    }

    private static string MitigationLabel(DeathRecapEvent? hit) =>
        hit?.ActiveMitigations is { Count: > 0 } names ? "减伤  " + string.Join("、", names) : "未记录减伤";

    private static readonly string[] OverviewHeaders =
        ["成员", "职业", "EncDPS", "rDPS", "aDPS", "nDPS", "HPS", "eHPS", "承伤", "死亡", "活跃率", "FF Logs"];

    private void DrawRaidDetails(Encounter encounter, Combatant selected)
    {
        if (!ReferenceEquals(deathSource, encounter.DeathEvents))
        {
            deathSource = encounter.DeathEvents;
            orderedDeaths = deathSource.OrderBy(d => d.Timestamp).ToArray();
            deathsByMember = orderedDeaths.GroupBy(d => d.CombatantId).ToDictionary(g => g.Key, g => g.ToArray());
        }
        var healingSeconds = Math.Max(1, encounter.Duration.TotalSeconds);
        Note($"有效治疗 {selected.EffectiveHealing:N0}   eHPS {selected.EffectiveHealing / healingSeconds:N0}   过量 {selected.OverhealPercent:F1}%   活跃率 {selected.ActiveUptimePercent:F1}%");
        if (ImGui.CollapsingHeader("全员总览") && ImGui.BeginTable("##all-members", OverviewHeaders.Length,
            ImGuiTableFlags.ScrollX | ImGuiTableFlags.RowBg | ImGuiTableFlags.NoSavedSettings,
            new Vector2(0, Math.Min(10, encounter.Combatants.Count + 2) * ImGui.GetFrameHeightWithSpacing())))
        {
            foreach (var header in OverviewHeaders)
                ImGui.TableSetupColumn(header, ImGuiTableColumnFlags.WidthFixed, (header == "成员" ? 10 : 5) * Em);
            ImGui.TableSetupScrollFreeze(1, 1);
            ImGui.TableHeadersRow();
            foreach (var member in encounter.Combatants)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.Selectable(MemberLabel(member, encounter) + "##overview-" + member.Id,
                    selected.Id == member.Id, ImGuiSelectableFlags.SpanAllColumns)) detailMember = member.Id;
                void Cell(string value) { ImGui.TableNextColumn(); ImGui.TextUnformatted(value); }
                Cell(member.Job);
                Cell($"{(member.EncDps > 0 ? member.EncDps : member.TotalDamage / Math.Max(1, encounter.EffectiveDuration.TotalSeconds)):N0}");
                Cell($"{member.Rdps:N0}");
                Cell(member.RaidBuffBreakdown == null ? "—" : $"{member.Adps:N0}");
                Cell(member.RaidBuffBreakdown == null ? "—" : $"{member.Ndps:N0}");
                Cell($"{member.TotalHealing / healingSeconds:N0}");
                Cell($"{member.EffectiveHealing / healingSeconds:N0}");
                Cell($"{member.TotalDamageTaken:N0}");
                Cell($"{member.Deaths}");
                Cell($"{member.ActiveUptimePercent:F1}%");
                Cell(MeterScore.For(encounter, member).Text);
            }
            ImGui.EndTable();
        }
        if (ImGui.CollapsingHeader("团辅收支明细"))
        {
            Note($"提供 {selected.RaidBuffGivenDamage:N0}   获得 {selected.RaidBuffReceivedDamage:N0}");
            foreach (var buff in selected.RaidBuffBreakdown ?? [])
            {
                var actor = encounter.Combatants.FirstOrDefault(c => c.Id == buff.Actor || c.Name.Equals(buff.Actor, StringComparison.OrdinalIgnoreCase));
                var label = actor == null ? "其他成员" : MemberLabel(actor, encounter);
                var name = actRuntime.ResolveStatusName(buff.StatusId) ?? $"状态 {buff.StatusId:X}";
                Note($"{(buff.Given ? "提供给" : "来自")} {label}   {name}   {buff.Damage:N0}");
            }
        }
        if (ImGui.CollapsingHeader($"全队死亡时间轴（{orderedDeaths.Length}）###party-deaths"))
        {
            foreach (var death in orderedDeaths)
            {
                var victim = encounter.Combatants.FirstOrDefault(c => c.Id == death.CombatantId);
                var label = victim == null ? "未知成员" : MemberLabel(victim, encounter);
                var hit = death.RecapEvents?.LastOrDefault(e => e.Kind == DeathRecapEventKind.Damage);
                Note($"{TimeLabel(death.Timestamp - encounter.StartTime)}   {label}   {death.LastDamageAction ?? hit?.ActionName ?? "未知技能"}   {MitigationLabel(hit)}");
            }
        }
    }

    private void DrawDetailKpis(Combatant member)
    {
        var dpsLine = $"DPS {member.Dps:N0} · rDPS {member.Rdps:N0}";
        var style = ImGui.GetStyle();
        var minWidth = ImGui.CalcTextSize(dpsLine).X + 2 * (style.WindowPadding.X + style.CellPadding.X);
        var cols = ImGui.GetContentRegionAvail().X >= 4 * MathF.Max(9 * Em, minWidth) ? 4 : 2;
        var open = ImGui.BeginTable("##detail-kpis", cols, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings);
        if (!open) return;
        try
        {
            var critLine = member.DamageHits > 0
                ? $"暴击 {member.CriticalHits / (double)member.DamageHits:P1}"
                : "暂无命中";
            var dhLine = member.DamageHits > 0
                ? $"直击 {member.DirectHits / (double)member.DamageHits:P1} · 直暴 {member.CriticalDirectHits / (double)member.DamageHits:P1}"
                : "—";
            var highestLine = member.HighestDamage > 0
                ? (string.IsNullOrWhiteSpace(member.HighestDamageAction)
                    ? $"最高伤害 {member.HighestDamage:N0}"
                    : $"最高 {member.HighestDamageAction} {member.HighestDamage:N0}")
                : $"总伤害 {member.TotalDamage:N0}";
            var overhealPct = member.TotalHealing > 0
                ? $" ({member.TotalOverheal / (double)member.TotalHealing:P0})"
                : "";

            ImGui.TableNextColumn();
            DrawKpiBox("输出 · EncDPS", $"{member.EncDps:N0}", UiTheme.Accent, UiTheme.Accent,
                dpsLine,
                $"总伤害 {member.TotalDamage:N0}");

            ImGui.TableNextColumn();
            DrawKpiBox("暴击与直击", critLine, UiTheme.TextPrimary, UiTheme.Warning,
                dhLine,
                highestLine);

            ImGui.TableNextColumn();
            var healColor = member.EffectiveHealing > 0 ? UiTheme.Success : UiTheme.TextMuted;
            DrawKpiBox("有效治疗", $"{member.EffectiveHealing:N0}", healColor, healColor,
                $"总治疗 {member.TotalHealing:N0}",
                $"过量 {member.TotalOverheal:N0}{overhealPct}");

            ImGui.TableNextColumn();
            var surviveAccent = member.Deaths > 0 ? UiTheme.Error : UiTheme.TextSecondary;
            DrawKpiBox("承伤与生存", $"{member.TotalDamageTaken:N0}",
                member.Deaths > 0 ? UiTheme.Warning : UiTheme.TextPrimary, surviveAccent,
                $"受治疗 {member.TotalHealingTaken:N0}",
                $"死亡 {member.Deaths} 次",
                member.Deaths > 0 ? UiTheme.Error : UiTheme.TextMuted);
        }
        finally { ImGui.EndTable(); }
        ImGui.Dummy(new Vector2(0, 4f * UiScale));
    }

    private static void DrawShareCell(float share)
    {
        var pos = ImGui.GetCursorScreenPos();
        var availX = MathF.Max(20f, ImGui.GetContentRegionAvail().X);
        var lineH = ImGui.GetTextLineHeight();
        var draw = ImGui.GetWindowDrawList();
        var barH = 3f * UiScale;
        var barY = pos.Y + lineH + 2f * UiScale;
        var trackW = MathF.Max(12f, availX - 6f * UiScale);
        draw.AddRectFilled(
            new Vector2(pos.X, barY),
            new Vector2(pos.X + trackW, barY + barH),
            UiTheme.Col(UiTheme.WithAlpha(UiTheme.TextPrimary, UiTheme.IsLightTheme ? 0.08f : 0.10f)),
            barH * 0.5f);
        var fillW = MathF.Max(barH, trackW * share);
        draw.AddRectFilled(
            new Vector2(pos.X, barY),
            new Vector2(pos.X + fillW, barY + barH),
            UiTheme.Col(UiTheme.WithAlpha(UiTheme.Accent, 0.85f)),
            barH * 0.5f);
        ColorLine(UiTheme.Accent, $"{share:P1}");
        ImGui.Dummy(new Vector2(0, barH + 1f * UiScale));
    }

    private static void DrawKpiBox(string label, string value, Vector4 valueColor, Vector4 accentColor,
        string line1, string line2, Vector4? line2Color = null)
    {
        var availX = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var padX = ImGui.GetStyle().WindowPadding.X + 2f * UiScale;
        var padY = ImGui.GetStyle().WindowPadding.Y;
        var lineH = ImGui.GetTextLineHeightWithSpacing();
        var heroSize = Em * 1.28f;
        var boxH = padY * 2 + lineH * 3.15f + heroSize * 1.05f;
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        UiTheme.DrawCardBackground(draw, pos, pos + new Vector2(availX, boxH), uiScale: UiScale);

        // Subtle left accent pill along the card header/value region
        var stripW = 3f * UiScale;
        var stripY = pos.Y + padY;
        var stripH = lineH * 0.85f + heroSize;
        draw.AddRectFilled(
            new Vector2(pos.X + 3.5f * UiScale, stripY),
            new Vector2(pos.X + 3.5f * UiScale + stripW, stripY + stripH),
            UiTheme.Col(UiTheme.WithAlpha(accentColor, 0.85f)),
            stripW * 0.5f);

        var x = pos.X + padX + 3f * UiScale;
        var y = pos.Y + padY;

        draw.PushClipRect(pos + new Vector2(padX, 0), pos + new Vector2(availX - padX + 4f * UiScale, boxH), true);
        draw.AddText(new Vector2(x, y), UiTheme.Col(UiTheme.TextMuted), label);
        y += lineH * 0.92f;
        draw.AddText(ImGui.GetFont(), heroSize, new Vector2(x, y), UiTheme.Col(valueColor), value);
        y += heroSize * 1.08f + 2f * UiScale;
        draw.AddText(new Vector2(x, y), UiTheme.Col(UiTheme.TextSecondary), line1);
        y += lineH * 0.92f;
        draw.AddText(new Vector2(x, y), UiTheme.Col(line2Color ?? UiTheme.TextMuted), line2);
        draw.PopClipRect();

        ImGui.Dummy(new Vector2(availX, boxH));
        Hint($"{label}：{value}\n{line1}\n{line2}");
    }

    private void ImportLog(string file)
    {
        if (Interlocked.Exchange(ref importing, 1) != 0) return;
        ReturnToLive();
        import = null;
        importCancellation?.Dispose();
        var session = importCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        StartBackgroundOperation(async () =>
        {
            try
            {
                import = await NetworkLogImporter.ImportFileAsync(file,
                    actRuntime.ResolveStatusName, cancellationToken: session.Token,
                    isLimitBreakAction: actRuntime.IsLimitBreakAction,
                    dutyDamageTerritories: encounterModeStateProvider.DutyDamageTerritories,
                    isWeaponskillAction: actRuntime.IsWeaponskillAction, hammerActions: actRuntime.HammerActions).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        }, () => Volatile.Write(ref importing, 0));
    }

    private void DrawReplay()
    {
        using (var card = BeginCard("replay-source", "ACT 战斗日志", "支持 .log 与单日志 .zip"))
        {
            if (card.Open)
            {
                if (Volatile.Read(ref importing) != 0)
                {
                    if (DangerButton("取消读取")) importCancellation?.Cancel();
                    ImGui.SameLine(0, 8f * UiScale);
                    ImGui.AlignTextToFramePadding();
                    Note("正在解析日志文件…", UiTheme.Accent);
                    return;
                }

                if (PrimaryButton("打开 Network 日志"))
                    files.OpenFileDialog("选择 ACT 日志", "ACT{.log,.zip}", (bool accepted, string file) => { if (accepted) ImportLog(file); });

                if (import is not { } loaded)
                {
                    ImGui.Spacing();
                    Note("打开本机或他人分享的 Network 日志后，可逐场查看明细、存入历史记录或按倍速回放。");
                    return;
                }

                ImGui.SameLine(0, 10f * UiScale);
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextSecondary, $"{loaded.FileName}  ·  {loaded.TotalLines:N0} 行  ·  {loaded.Encounters.Count} 场");

                ImGui.Dummy(new Vector2(0, 4f * UiScale));
                ImGui.Separator();
                ImGui.Dummy(new Vector2(0, 4f * UiScale));

                Pick("回放速度", speed, [(0.5, "0.5×"), (1.0, "1×"), (2.0, "2×"), (4.0, "4×"), (8.0, "8×"), (16.0, "16×")],
                    v => { speed = v; logReplayController.SetSpeed(v); }, 7.5f, labelEm: 5.2f);
                ImGui.SameLine(0, 14f * UiScale);
                ImGui.BeginDisabled(logReplayController.IsRunning);
                ImGui.Checkbox("推送给 Cactbot", ref overlayReplay);
                ImGui.SameLine(0, 10f * UiScale);
                ImGui.Checkbox("推送给触发器", ref hostReplay);
                ImGui.EndDisabled();

                if (hostReplay)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Callout("仅对可信规则使用。触发器可能执行脚本或启动外部程序，回放结束后将重启扩展进程。", UiTheme.Warning);
                }

                var status = logReplayController.Status;
                if (status.State is LogReplayState.Playing or LogReplayState.Paused)
                {
                    ImGui.Dummy(new Vector2(0, 4f * UiScale));
                    if (PrimaryButton(status.State == LogReplayState.Playing ? "暂停" : "继续"))
                    {
                        if (status.State == LogReplayState.Playing) logReplayController.Pause();
                        else logReplayController.Resume();
                    }
                    ImGui.SameLine(0, 6f * UiScale);
                    if (DangerButton("结束回放")) { ReturnToLive(); return; }
                    ImGui.SameLine(0, 10f * UiScale);
                    ImGui.AlignTextToFramePadding();
                    ColorLine(UiTheme.Accent, $"{TimeLabel(status.Elapsed)} / {TimeLabel(status.TotalDuration)}");
                    var progress = replaySeek >= 0 ? replaySeek : (int)Math.Round(status.ProgressFraction * 100);
                    FieldLabel("回放进度", 18f, labelEm: 5.2f);
                    if (ImGui.SliderInt("##回放进度", ref progress, 0, 100, "%d%%")) replaySeek = progress;
                    var start = ImGui.GetItemRectMin();
                    var end = ImGui.GetItemRectMax();
                    foreach (var tick in logReplayController.Markers)
                    {
                        var x = start.X + (end.X - start.X - 2) * (float)tick.Fraction;
                        ImGui.GetWindowDrawList().AddLine(new(x, start.Y), new(x, start.Y + (tick.Wipe ? 10 : 5) * UiScale),
                            UiTheme.Col(tick.Wipe ? UiTheme.Error : UiTheme.Warning), 2);
                    }
                    if (ImGui.IsItemDeactivatedAfterEdit() && replaySeek >= 0)
                    {
                        logReplayController.SeekToFraction(replaySeek / 100.0);
                        replaySeek = -1;
                    }
                }
                if (status.State == LogReplayState.Error)
                    Callout(status.ErrorMessage ?? "回放失败", UiTheme.Error);
            }
        }

        if (import is not { } session) return;

        var inCombat = services.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat];
        if (inCombat) Callout("当前处于战斗中，脱战后才能启动日志回放。", UiTheme.Warning);
        var canReplay = !inCombat && (!hostReplay || extensions.Enabled("triggernometry") && hostSupervisor?.IsRunning == true)
            && (!overlayReplay || configuration.EnableCactbot && actRuntime.IsOverlayRunning);

        using var listCard = BeginCard("replay-fights", "日志中的战斗", $"共 {session.Encounters.Count} 场");
        if (!listCard.Open) return;

        if (!ImGui.BeginTable("##replay-table", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX)) return;
        try
        {
            var actionW = ImGui.CalcTextSize("确认回放查看存入记录导出单场").X
                + ImGui.GetStyle().FramePadding.X * 8 + ImGui.GetStyle().ItemSpacing.X * 3 + 6f * UiScale;
            ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("00:00:00").X + 8f * UiScale);
            ImGui.TableSetupColumn("战斗与区域", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, actionW);
            DrawTableHeaders();
            foreach (var pull in session.Encounters)
            {
                var entry = pull.Snapshot;
                ImGui.PushID(pull.Index);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextMuted, $"{entry.StartTime.LocalDateTime:HH:mm:ss}");
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted($"{entry.EnemyName}  ·  {entry.ZoneName}");
                ImGui.TableNextColumn();
                if (ActionButton(hostReplay ? "确认回放" : "回放", canReplay))
                {
                    configuration.Meter.IsVisible = true;
                    replaySeek = -1;
                    logReplayController.Start(session.FilePath, pull, new LogReplayOptions(speed, overlayReplay, hostReplay));
                }
                ImGui.SameLine(0, 4f * UiScale);
                if (SmallSecondaryButton("查看"))
                {
                    logReplayController.Stop();
                    var encounter = ActEncounterMapper.Map(entry);
                    meterService.PinExternalEncounter(encounter);
                    configuration.Meter.IsVisible = true;
                    ShowDetail(encounter);
                }
                ImGui.SameLine(0, 4f * UiScale);
                if (SmallSecondaryButton("存入记录"))
                {
                    encounterService.QueueFinishedEncounter(ActEncounterMapper.Map(entry) with
                    {
                        IsImported = true,
                        IsImportedDuty = zoneNameLocalizer.IsDuty(entry.TerritoryId),
                    });
                    ShowMessage("已加入战斗记录");
                }
                ImGui.SameLine(0, 4f * UiScale);
                if (SmallSecondaryButton("导出单场"))
                {
                    var target = Path.Combine(paths.LogDirectory, "Exported", $"Fight_{entry.StartTime:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.log");
                    StartBackgroundOperation(async () =>
                    {
                        await NetworkLogImporter.ExportEncounterLogAsync(session.FilePath, pull, target, shutdown.Token).ConfigureAwait(false);
                        await services.Framework.RunOnFrameworkThread(() => OpenLocation(Path.GetDirectoryName(target)!));
                    });
                }
                ImGui.PopID();
            }
        }
        finally { ImGui.EndTable(); }
    }
}
