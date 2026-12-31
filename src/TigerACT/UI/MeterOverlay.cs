using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using TigerACT.Core.Models;
using TigerACT.Meter;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private readonly struct MeterColors(float opacity)
    {
        public readonly uint Text = UiTheme.Col(UiTheme.TextPrimary);
        public readonly uint Dim = UiTheme.Col(UiTheme.TextSecondary);
        public readonly uint Accent = UiTheme.Col(UiTheme.Accent);
        public readonly uint Error = UiTheme.Col(UiTheme.Error);
        public readonly uint LocalText = UiTheme.Col(Vector4.Lerp(UiTheme.Accent, UiTheme.TextPrimary, 0.65f));
        public readonly uint Divider = UiTheme.Col(UiTheme.SoftDivider);
        public readonly uint Hairline = UiTheme.Col(UiTheme.WithAlpha(
            UiTheme.IsLightTheme ? UiTheme.Border : Vector4.One,
            UiTheme.IsLightTheme ? 0.24f : 0.09f));
        public readonly uint OuterBorder = UiTheme.Col(UiTheme.WithAlpha(
            UiTheme.IsLightTheme ? UiTheme.Border : Vector4.Lerp(UiTheme.Border, UiTheme.TextPrimary, 0.28f),
            MathF.Max(0.32f, opacity * 0.56f)));
        public readonly uint HoverPill = UiTheme.Col(UiTheme.WithAlpha(
            UiTheme.TextPrimary, UiTheme.IsLightTheme ? 0.09f : 0.11f));
        public readonly uint Bar = Background(ImGuiCol.TitleBg, opacity);
        public readonly uint Headings = Background(ImGuiCol.TableHeaderBg, opacity);
        public readonly uint Row = Background(ImGuiCol.TableRowBg, opacity);
        public readonly uint Alternate = Background(ImGuiCol.TableRowBgAlt, opacity);
        public readonly uint Hovered = Background(ImGuiCol.HeaderHovered, opacity);

        // Composite translucent table colors before applying the meter's own opacity.
        private static uint Background(ImGuiCol slot, float opacity)
        {
            var color = UiTheme.Color(slot);
            return UiTheme.Col(UiTheme.WithAlpha(Vector4.Lerp(UiTheme.WindowBg, color, color.W), opacity));
        }
    }

    private MeterColors meterColors;
    private IReadOnlyList<CombatantRow>? meterSource;
    private MeterFrame? meterFrame;
    private (MeterLayout, MeterColumns, PlayerIdentityMode, DpsMetric, MeterSortMode, bool, bool) meterKey;
    private readonly MeterGeometry meterGeometry = new();
    private readonly MeterBarAnimation meterBars = new();
    private readonly Dictionary<uint, ISharedImmediateTexture?> jobIcons = [];
    private const float MeterFoldDurationSeconds = 0.18f;
    private long lastMeterActive;
    private long meterSeconds = -1;
    private string meterClock = "00:00";
    private bool meterCollapsed;
    private float meterExpandProgress = 1f;
    private Vector2 meterPosition;
    private Vector2? meterAnchorPosition;
    private bool draggingMeter;
    private (Vector2 Size, int HeightLimit)? resizeStart;
    private bool meterSizeChanged;
    private MeterDisplayScope previousScope = MeterDisplayScope.Party;

    private static uint MeterColor(uint rgb, float alpha) =>
        (rgb >> 16 & 255) | (rgb & 0xff00) | ((rgb & 255) << 16) | ((uint)(255 * alpha) << 24);

    internal static uint JobColor(in MeterLine line) => line.Job switch
    {
        "PLD" or "GLA" => 0x559bed, "WAR" or "MRD" => 0x4074d4,
        "DRK" => 0x616bd2, "GNB" => 0x399ad2,

        "WHM" or "CNJ" => 0x73c98f, "SCH" => 0x48ad58, "AST" => 0x83bc52, "SGE" => 0x32ba79,

        "MNK" or "PGL" => 0xe27247, "DRG" or "LNC" => 0xcf5071, "NIN" or "ROG" => 0xc43845,
        "SAM" => 0xe45136, "RPR" => 0xad3e60, "VPR" => 0xc35b47,
        "BRD" or "ARC" => 0xef6252, "MCH" => 0xc84e52, "DNC" => 0xe46587,
        "BLM" or "THM" => 0xb6424f, "SMN" or "ACN" => 0xde705e, "RDM" => 0xd63459,
        "PCT" => 0xe68188, "BLU" => 0xbd5871, "BST" => 0xd06038,

        "LB" => 0xd5ab56,
        _ => line.Role switch { 0 => 0x518ace, 2 => 0x43ba87, _ => 0xcb5975 },
    };

    private void DrawMeter()
    {
        var meter = configuration.Meter;
        var encounter = meterService.DisplayEncounter;
        var preview = mainWindow.IsOpen && page == Page.Meter;
        if (encounter is null && !preview && (!actRuntime.IsParserRunning || meter.AutoHideOutOfCombat)) return;
        var now = Environment.TickCount64;
        if (encounter?.IsActive == true) lastMeterActive = now;
        if (!preview && !meterService.IsViewingHistory && meter.AutoHideOutOfCombat &&
            (lastMeterActive == 0 || now - lastMeterActive > meter.AutoHideDelaySeconds * 1000L))
            return;

        var rows = encounter is null ? Array.Empty<CombatantRow>() : meterService.GetRows(encounter);
        var horizontal = meter.Layout == MeterLayout.Horizontal;
        var size = Em * meter.FontScale;
        var rounding = MathF.Round(size * 0.3f);
        var viewport = ImGui.GetMainViewport();
        var width = MathF.Floor(MathF.Min(viewport.WorkSize.X, meter.Width * size / 17f));
        var tiles = horizontal ? Math.Clamp((int)(width / (9 * size)), 1, 8) : 1;
        var rowHeight = MathF.Round(size * (horizontal ? 2.85f : rows.Count > 12 ? 1.32f : 1.55f));
        var rowCount = Math.Max(1, (rows.Count + tiles - 1) / tiles);
        var bar = MathF.Round(2.04f * size);
        var headings = horizontal ? 0 : MathF.Round(1.52f * size);
        var footer = MathF.Round(1.85f * size);
        var minimumHeight = bar + headings + rowHeight + footer;
        var contentHeight = bar + headings + rowCount * rowHeight + footer;
        var desiredHeight = meter.Height == 0 ? contentHeight
            : Math.Clamp(MathF.Round(meter.Height * size / 17f), minimumHeight, contentHeight);
        var fullHeight = MathF.Min(viewport.WorkSize.Y, desiredHeight);
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var targetExpand = meterCollapsed ? 0f : 1f;
        if (meterExpandProgress != targetExpand)
        {
            var step = dt / MeterFoldDurationSeconds;
            meterExpandProgress = meterExpandProgress < targetExpand
                ? MathF.Min(targetExpand, meterExpandProgress + step)
                : MathF.Max(targetExpand, meterExpandProgress - step);
            if (MathF.Abs(meterExpandProgress - targetExpand) < 0.001f)
                meterExpandProgress = targetExpand;
        }
        var expand = meterExpandProgress * meterExpandProgress * (3f - 2f * meterExpandProgress);
        var animating = expand > 0f && expand < 1f;
        var collapsedHeight = MathF.Min(viewport.WorkSize.Y, bar + headings + rowHeight);
        var height = expand <= 0f ? collapsedHeight : expand >= 1f ? fullHeight
            : MathF.Round(collapsedHeight + (fullHeight - collapsedHeight) * expand);
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse |
                    ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollbar |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoBackground;
        if (meter.IsLocked) flags |= ImGuiWindowFlags.NoMove;
        if (meter.IsLocked && meter.ClickThroughWhenLocked) flags |= ImGuiWindowFlags.NoInputs;
        ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);
        if (resetMeter)
        {
            meter.WindowLeft = meter.WindowTop = null;
            meterAnchorPosition = null;
            SaveConfiguration();
        }
        if (meterAnchorPosition == null && meter.WindowLeft is float left && meter.WindowTop is float savedTop &&
            float.IsFinite(left) && float.IsFinite(savedTop)) meterAnchorPosition = new(left, savedTop);
        var prefer = meterAnchorPosition ?? viewport.WorkPos + new Vector2(1.4f, 5.5f) * Em;
        var limit = Vector2.Max(viewport.WorkPos, viewport.WorkPos + viewport.WorkSize - new Vector2(width, height));
        ImGui.SetNextWindowPos(Vector2.Clamp(prefer, viewport.WorkPos, limit),
            resetMeter || meterAnchorPosition.HasValue ? ImGuiCond.Always : ImGuiCond.FirstUseEver);
        resetMeter = false;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, rounding);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        var draw = ImGui.Begin("##TigerACT_Output", flags);
        try
        {
            if (!draw) return;
            ImGui.SetWindowFontScale(meter.FontScale);
            var canvas = ImGui.GetWindowDrawList();
            var origin = meterPosition = ImGui.GetWindowPos();
            meterColors = new MeterColors(meter.BackgroundOpacity);
            canvas.AddRectFilled(origin, origin + new Vector2(width, bar), meterColors.Bar, rounding, ImDrawFlags.RoundCornersTop);
            canvas.AddLine(new Vector2(origin.X, origin.Y + bar - 0.5f),
                new Vector2(origin.X + width, origin.Y + bar - 0.5f), meterColors.Hairline, 1f);
            DrawMeterHeader(canvas, encounter, meter, origin, width, bar, expand);
            meterAnchorPosition ??= Vector2.Clamp(prefer, viewport.WorkPos, limit) == prefer ? origin : prefer;

            var showEstimates = configuration.Fflogs.Enabled;
            var displayKey = (meter.Layout, meter.Columns, meter.PlayerIdentityMode, meter.DpsMetric,
                meter.SortMode, showEstimates, meter.BlurNames);
            if (!ReferenceEquals(rows, meterSource) || meterFrame is null || displayKey != meterKey)
            {
                meterFrame = MeterFrame.Create(encounter, rows, meter, text, showEstimates, meterFrame);
                meterSource = rows;
                meterKey = displayKey;
            }
            var frame = meterFrame;
            meterBars.Update(frame, encounter?.Id, meter, ImGui.GetTime());

            var collapsed = expand <= 0f;
            var body = origin + new Vector2(0, bar + headings);
            var bodyHeight = Math.Max(1, fullHeight - bar - footer - headings);
            var scroll = !collapsed && rowCount * rowHeight > bodyHeight;
            var available = scroll ? width - ImGui.GetStyle().ScrollbarSize : width;
            var footerVisible = collapsed ? 0f : animating ? MathF.Round(footer * expand) : footer;
            var footerTop = origin.Y + height - footerVisible;
            var contentClipBottom = MathF.Max(origin.Y + bar, footerTop);
            var visibleBodyHeight = MathF.Max(0f, contentClipBottom - body.Y);
            meterGeometry.Measure(frame, meter, available, size);

            if (contentClipBottom > origin.Y + bar)
            {
                canvas.PushClipRect(origin + new Vector2(0, bar), new Vector2(origin.X + width, contentClipBottom), true);
                try
                {
                    if (!horizontal)
                    {
                        var top = origin + new Vector2(0, bar);
                        canvas.AddRectFilled(top, body + new Vector2(width, 0), meterColors.Headings);
                        canvas.AddLine(new Vector2(top.X, body.Y - 0.5f),
                            new Vector2(top.X + width, body.Y - 0.5f), meterColors.Hairline, 1f);
                        var y = top.Y + (headings - size) * 0.5f;
                        canvas.AddText(new Vector2(top.X + 0.55f * size, y), meterColors.Dim, "名字");
                        meterGeometry.DrawValues(canvas, top.X, y, frame, -1, meterColors);
                    }

                    if (visibleBodyHeight > 0.5f)
                    {
                        ImGui.SetCursorScreenPos(body);
                        if (collapsed)
                        {
                            DrawMeterCollapsedRow(encounter, meter, frame, available, rowHeight, rounding);
                        }
                        else
                        {
                            var useChild = scroll || animating;
                            if (useChild)
                            {
                                var childFlags = ImGuiWindowFlags.NoBackground | (flags & ImGuiWindowFlags.NoInputs);
                                if (animating) childFlags |= ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
                                ImGui.BeginChild("##rows", new Vector2(width, animating ? visibleBodyHeight : bodyHeight), false, childFlags);
                            }
                            try
                            {
                                DrawMeterRows(encounter, meter, frame, available, tiles, rowHeight);
                            }
                            finally
                            {
                                if (useChild) ImGui.EndChild();
                            }
                        }
                    }
                }
                finally { canvas.PopClipRect(); }
            }

            if (!collapsed)
            {
                var grip = meter.IsLocked || animating ? 0 : MathF.Round(size * 1.15f);
                canvas.PushClipRect(origin + new Vector2(0, bar), origin + new Vector2(width, height), true);
                try
                {
                    var footerOrigin = new Vector2(origin.X, footerTop);
                    canvas.AddRectFilled(footerOrigin, origin + new Vector2(width, height), meterColors.Bar,
                        rounding, ImDrawFlags.RoundCornersBottom);
                    canvas.AddLine(new Vector2(origin.X, footerTop + 0.5f),
                        new Vector2(origin.X + width, footerTop + 0.5f), meterColors.Hairline, 1f);
                    DrawMeterFooter(canvas, meter, frame, footerOrigin, width, footer, grip, !animating);
                }
                finally { canvas.PopClipRect(); }
                if (!meter.IsLocked && !animating)
                    DrawMeterResize(canvas, meter, origin, new Vector2(width, height), grip, minimumHeight);
            }

            canvas.AddRect(origin, origin + new Vector2(width, height), meterColors.OuterBorder,
                rounding, ImDrawFlags.None, 1f);
            if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows) && ImGui.IsMouseReleased(ImGuiMouseButton.Right))
                ImGui.OpenPopup("##meter-menu");
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8) * UiScale);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8, 5) * UiScale);
            if (ImGui.BeginPopup("##meter-menu"))
            {
                if (ImGui.BeginMenu("切换战斗"))
                {
                    if (ImGui.MenuItem("返回实时统计")) ReturnToLive();
                    foreach (var option in meterService.GetQuickHistoryOptions(zoneNameLocalizer.Localize))
                        if (ImGui.MenuItem($"{option.StartTime.LocalDateTime:MM-dd HH:mm}  {option.Title}##{option.EncounterId}"))
                        {
                            logReplayController.Stop();
                            meterService.SelectHistoryEncounter(option.EncounterId);
                        }
                    ImGui.EndMenu();
                }
                if (ImGui.BeginMenu("切换口径"))
                {
                    foreach (var (metric, label) in MeterMetrics)
                        if (ImGui.MenuItem(label, "", meter.DpsMetric == metric))
                        {
                            meter.DpsMetric = metric;
                            meter.SortMode = MeterSortMode.Dps;
                            meterService.Invalidate();
                            SaveConfiguration();
                        }
                    ImGui.EndMenu();
                }
                if (ImGui.MenuItem("切分/重置当前战斗"))
                {
                    ReturnToLive();
                    parserEngine.ResetCurrentEncounter();
                }
                if (encounter != null && ImGui.MenuItem("复制战绩摘要"))
                    ImGui.SetClipboardText(EncounterTextExporter.Format(encounter, meter, text, zoneNameLocalizer.Localize));
                if (ImGui.MenuItem("锁定悬浮窗", "", meter.IsLocked))
                {
                    meter.IsLocked = !meter.IsLocked;
                    SaveConfiguration();
                }
                if (ImGui.MenuItem("鼠标穿透", "", meter.ClickThroughWhenLocked))
                {
                    meter.ClickThroughWhenLocked = !meter.ClickThroughWhenLocked;
                    SaveConfiguration();
                }
                ImGui.EndPopup();
            }
            ImGui.PopStyleVar(2);
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleVar(5);
        }
    }

    private void DrawMeterResize(ImDrawListPtr canvas, MeterSettings meter, Vector2 origin, Vector2 dimensions,
        float grip, float minimumHeight)
    {
        var corner = origin + dimensions;
        ImGui.SetCursorScreenPos(corner - new Vector2(grip));
        ImGui.InvisibleButton("##resize-meter", new Vector2(grip));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        if (hovered || active) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNwse);
        var ink = active || hovered ? meterColors.Accent : meterColors.Dim;
        for (var i = 1; i <= 3; i++)
        {
            var inset = grip * 0.16f;
            var offset = inset + i * grip * 0.22f;
            canvas.AddLine(corner - new Vector2(offset, inset), corner - new Vector2(inset, offset), ink,
                MathF.Max(1, grip * 0.065f));
        }

        if (ImGui.IsItemActivated())
        {
            resizeStart = (dimensions, meter.Height);
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                resizeStart = null;
                meter.Height = 0;
                SaveConfiguration();
            }
        }
        if (active && resizeStart is { } initial && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            var delta = ImGui.GetMouseDragDelta(ImGuiMouseButton.Left);
            var viewport = ImGui.GetMainViewport();
            var pixels = Vector2.Min(initial.Size + delta, viewport.WorkPos + viewport.WorkSize - origin);
            var units = 17f / Em;
            var width = Math.Clamp((int)MathF.Round(pixels.X * units), MeterSettings.MinimumWidth, MeterSettings.MaximumWidth);
            var height = MathF.Abs(delta.Y) < 2 ? initial.HeightLimit
                : (int)MathF.Round(MathF.Max(minimumHeight, pixels.Y) * units);
            meterSizeChanged |= width != meter.Width || height != meter.Height;
            meter.Width = width;
            meter.Height = height;
        }
        if (!active)
        {
            resizeStart = null;
            if (meterSizeChanged) SaveConfiguration();
            meterSizeChanged = false;
        }
        if (hovered && !active) Hint("拖动调整宽度和高度上限，双击取消上限。");
    }

    private static void MeterClip(ImDrawListPtr draw, Vector2 start, float right, string value, uint color)
    {
        if (right <= start.X) return;
        draw.PushClipRect(start - Vector2.One, new Vector2(right, start.Y + 1.18f * Em), true);
        draw.AddText(start, color, value);
        draw.PopClipRect();
    }

    private static void DrawPrivacyIcon(ImDrawListPtr canvas, Vector2 center, float size, float thick,
        uint ink, bool hidden, uint backdrop)
    {
        const int segments = 10;
        var rx = size * 0.43f;
        var ry = size * 0.27f;
        canvas.PathClear();
        for (var i = 0; i <= segments; i++)
        {
            var t = (float)i / segments;
            var px = -rx + 2f * rx * t;
            var py = -ry * MathF.Sin(t * MathF.PI);
            canvas.PathLineTo(center + new Vector2(px, py));
        }
        for (var i = 1; i < segments; i++)
        {
            var t = (float)i / segments;
            var px = rx - 2f * rx * t;
            var py = ry * MathF.Sin(t * MathF.PI);
            canvas.PathLineTo(center + new Vector2(px, py));
        }
        canvas.PathStroke(ink, ImDrawFlags.Closed, thick);
        canvas.AddCircleFilled(center, size * 0.13f, ink);
        if (hidden)
        {
            var slashStart = center + new Vector2(-0.36f, 0.34f) * size;
            var slashEnd = center + new Vector2(0.36f, -0.34f) * size;
            var cutoutOffset = new Vector2(-0.07f, -0.07f) * size;
            canvas.AddLine(slashStart + cutoutOffset, slashEnd + cutoutOffset, backdrop, thick * 1.15f);
            canvas.AddLine(slashStart, slashEnd, ink, thick * 1.1f);
        }
    }

    private void DrawMeterHeader(ImDrawListPtr canvas, Encounter? encounter, MeterSettings meter,
        Vector2 origin, float width, float height, float expand)
    {
        var size = Em;
        var center = origin + new Vector2(height / 2, height / 2);
        var y = center.Y - size * 0.5f;
        var thick = Math.Max(1.4f, size * 0.10f);
        var hoverInset = MathF.Max(2.5f, height * 0.12f);
        var hoverRound = MathF.Round(size * 0.24f);

        ImGui.InvisibleButton("##history", new Vector2(height));
        if (ImGui.IsItemHovered())
            canvas.AddRectFilled(origin + new Vector2(hoverInset), origin + new Vector2(height - hoverInset),
                meterColors.HoverPill, hoverRound);
        canvas.PathArcTo(center, size * 0.45f, -2.86f, 2.48f, 26);
        canvas.PathStroke(meterColors.Accent, ImDrawFlags.None, thick);
        canvas.AddTriangleFilled(center + new Vector2(-0.7f, -0.26f) * size,
            center + new Vector2(-0.25f, -0.26f) * size, center + new Vector2(-0.47f, -0.01f) * size, meterColors.Accent);
        canvas.AddLine(center, center - new Vector2(0, size * 0.27f), meterColors.Accent, thick);
        canvas.AddLine(center, center + new Vector2(0.18f, 0.12f) * size, meterColors.Accent, thick);
        if (ImGui.IsItemClicked())
        {
            detail = null;
            historyMode = 0;
            OpenPage(Page.History);
        }
        Hint("战斗记录");

        var duration = encounter?.Duration ?? TimeSpan.Zero;
        if (meterSeconds != (long)duration.TotalSeconds)
        {
            meterSeconds = (long)duration.TotalSeconds;
            meterClock = TimeLabel(duration);
        }
        var cursor = origin.X + height;
        canvas.AddText(new Vector2(cursor, y), meterColors.Accent, meterClock);
        cursor += ImGui.CalcTextSize(meterClock).X + size * 0.66f;
        var label = encounter is null ? "TigerACT" : string.IsNullOrEmpty(encounter.EnemyName)
            ? zoneNameLocalizer.Localize(encounter.TerritoryId, encounter.ZoneName) : encounter.EnemyName;
        var state = meterService.IsViewingReplay ? "回放" : meterService.IsViewingHistory ? "历史" :
            encounter?.IsTransitioning == true ? "转场" : null;
        if (state != null)
        {
            var tagSize = ImGui.CalcTextSize(state);
            var tagPadX = size * 0.28f;
            var tagH = size * 1.12f;
            var tagW = tagSize.X + tagPadX * 2;
            var tagMin = new Vector2(cursor, center.Y - tagH * 0.5f);
            canvas.AddRectFilled(tagMin, tagMin + new Vector2(tagW, tagH),
                UiTheme.Col(UiTheme.WithAlpha(UiTheme.Accent, 0.16f)), tagH * 0.5f);
            canvas.AddRect(tagMin, tagMin + new Vector2(tagW, tagH),
                UiTheme.Col(UiTheme.WithAlpha(UiTheme.Accent, 0.36f)), tagH * 0.5f, ImDrawFlags.None, 1f);
            canvas.AddText(new Vector2(tagMin.X + tagPadX, tagMin.Y + (tagH - tagSize.Y) * 0.5f),
                meterColors.Accent, state);
            cursor += tagW + size * 0.45f;
        }
        MeterClip(canvas, new(cursor, y), origin.X + width - height * 3, label, meterColors.Text);

        ImGui.SetCursorScreenPos(origin + new Vector2(height, 0));
        ImGui.InvisibleButton("##title", new Vector2(Math.Max(1, width - height * 4), height));
        if (!meter.IsLocked && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            meterAnchorPosition = origin + ImGui.GetIO().MouseDelta;
            draggingMeter = true;
        }
        else if (draggingMeter && meterAnchorPosition is { } position)
        {
            draggingMeter = false;
            meter.WindowLeft = position.X;
            meter.WindowTop = position.Y;
            SaveConfiguration();
        }

        center.X = origin.X + width - 2.5f * height;
        var blurMin = new Vector2(origin.X + width - 3f * height, origin.Y);
        ImGui.SetCursorScreenPos(blurMin);
        ImGui.InvisibleButton("##blur", new Vector2(height));
        var blurHovered = ImGui.IsItemHovered();
        if (blurHovered)
            canvas.AddRectFilled(blurMin + new Vector2(hoverInset), blurMin + new Vector2(height - hoverInset),
                meterColors.HoverPill, hoverRound);
        var ink = meter.BlurNames || blurHovered ? meterColors.Accent : meterColors.Dim;
        DrawPrivacyIcon(canvas, center, size, thick, ink, meter.BlurNames, meterColors.Bar);
        if (ImGui.IsItemClicked())
        {
            meter.BlurNames = !meter.BlurNames;
            SaveConfiguration();
        }
        Hint(meter.BlurNames ? "恢复原有姓名显示" : "用随机 NPC 名替换角色名");

        center.X = origin.X + width - 1.5f * height;
        var foldMin = new Vector2(origin.X + width - 2f * height, origin.Y);
        ImGui.SetCursorScreenPos(foldMin);
        ImGui.InvisibleButton("##fold", new Vector2(height));
        var foldHovered = ImGui.IsItemHovered();
        if (foldHovered)
            canvas.AddRectFilled(foldMin + new Vector2(hoverInset), foldMin + new Vector2(height - hoverInset),
                meterColors.HoverPill, hoverRound);
        ink = foldHovered ? meterColors.Accent : meterColors.Dim;
        var angle = (1f - expand) * MathF.PI;
        var cos = MathF.Cos(angle);
        var sin = MathF.Sin(angle);
        Vector2 Rotate(float rx, float ry) => center + new Vector2(rx * cos - ry * sin, rx * sin + ry * cos);
        var left = Rotate(-size * 0.32f, size * 0.13f);
        var tip = Rotate(0f, -size * 0.13f);
        var right = Rotate(size * 0.32f, size * 0.13f);
        canvas.AddLine(left, tip, ink, thick);
        canvas.AddLine(tip, right, ink, thick);
        if (ImGui.IsItemClicked()) meterCollapsed = !meterCollapsed;
        Hint(meterCollapsed ? "展开全部成员" : "收起（仅显示自己）");

        center.X = origin.X + width - 0.5f * height;
        var optMin = new Vector2(origin.X + width - height, origin.Y);
        ImGui.SetCursorScreenPos(optMin);
        ImGui.InvisibleButton("##options", new Vector2(height));
        var optHovered = ImGui.IsItemHovered();
        if (optHovered)
            canvas.AddRectFilled(optMin + new Vector2(hoverInset), optMin + new Vector2(height - hoverInset),
                meterColors.HoverPill, hoverRound);
        ink = optHovered ? meterColors.Accent : meterColors.Dim;
        for (var i = -1; i <= 1; i++)
            canvas.AddCircleFilled(center + new Vector2(0, i * size * 0.34f), size * 0.095f, ink);
        if (ImGui.IsItemClicked()) OpenPage(Page.Meter);
        Hint("悬浮窗设置");
    }

    private static int FindLocalLineIndex(MeterLine[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].Local) return i;
        return -1;
    }

    private void DrawMeterCollapsedRow(Encounter? encounter, MeterSettings meter, MeterFrame frame,
        float width, float rowHeight, float rounding)
    {
        var canvas = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        var size = Em;
        var localIndex = FindLocalLineIndex(frame.Lines);
        if (localIndex < 0)
        {
            canvas.AddRectFilled(origin, origin + new Vector2(width, rowHeight), meterColors.Row,
                rounding, ImDrawFlags.RoundCornersBottom);
            var message = frame.Lines.Length == 0 ? "等待战斗数据" : "暂无本人数据";
            canvas.AddText(origin + new Vector2(0.55f * size, (rowHeight - size) * 0.5f), meterColors.Dim, message);
            ImGui.Dummy(new Vector2(width, rowHeight));
            return;
        }

        DrawMeterRow(canvas, encounter, meter, frame, localIndex, 0, origin, width, 1, rowHeight, rounding);
    }

    private void DrawMeterRows(Encounter? encounter, MeterSettings meter, MeterFrame frame,
        float width, int tiles, float rowHeight)
    {
        var canvas = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        var size = Em;
        if (frame.Lines.Length == 0)
        {
            canvas.AddRectFilled(origin, origin + new Vector2(width, rowHeight), meterColors.Row);
            canvas.AddText(origin + new Vector2(0.55f * size, (rowHeight - size) * 0.5f), meterColors.Dim, "等待战斗数据");
            ImGui.Dummy(new Vector2(width, rowHeight));
            return;
        }

        for (var i = 0; i < frame.Lines.Length; i++)
            DrawMeterRow(canvas, encounter, meter, frame, i, i, origin, width, tiles, rowHeight);
    }

    private void DrawMeterRow(ImDrawListPtr canvas, Encounter? encounter, MeterSettings meter, MeterFrame frame,
        int lineIndex, int slotIndex, Vector2 origin, float width, int tiles, float rowHeight, float rounding = 0f)
    {
        var size = Em;
        var horizontal = meter.Layout == MeterLayout.Horizontal;
        ref readonly var player = ref frame.Lines[lineIndex];
        var start = origin + new Vector2(MathF.Floor(width * (slotIndex % tiles) / tiles), slotIndex / tiles * rowHeight);
        var end = new Vector2(origin.X + MathF.Floor(width * (slotIndex % tiles + 1) / tiles), start.Y + rowHeight);
        ImGui.SetCursorScreenPos(start);
        ImGui.PushID(lineIndex);
        ImGui.InvisibleButton("##member", end - start);
        ImGui.PopID();
        if (!ImGui.IsItemVisible()) return;
        var hovered = ImGui.IsItemHovered();
        var tone = JobColor(player);
        var alpha = meter.BackgroundOpacity;
        var shade = hovered ? meterColors.Hovered : slotIndex % 2 == 0 ? meterColors.Row : meterColors.Alternate;
        canvas.AddRectFilled(start, end, shade, rounding, ImDrawFlags.RoundCornersBottom);

        void DrawFill(float fillWidth, uint leftColor, uint rightColor)
        {
            var limit = new Vector2(start.X + fillWidth, end.Y);
            if (rounding == 0f)
            {
                canvas.AddRectFilledMultiColor(start, limit, leftColor, rightColor, rightColor, leftColor);
                return;
            }

            // Clip the folded row's rounded outline to keep narrow fills inside the corners.
            canvas.PushClipRect(start, limit, true);
            canvas.AddRectFilled(start, end, leftColor, rounding, ImDrawFlags.RoundCornersBottom);
            canvas.PopClipRect();
        }

        var fraction = meterBars[lineIndex];
        if (fraction > 0)
        {
            var barWidth = (end.X - start.X) * fraction;
            var baseAlpha = alpha * (player.Local ? 0.68f : 0.52f);
            var tailAlpha = alpha * (player.Local ? 0.42f : 0.30f);
            DrawFill(barWidth,
                ImGui.GetColorU32(MeterColor(tone, baseAlpha)),
                ImGui.GetColorU32(MeterColor(tone, tailAlpha)));
            var accentLineH = MathF.Max(1.5f, size * 0.095f);
            var edgeCol = ImGui.GetColorU32(MeterColor(tone, MathF.Min(1f, alpha * (player.Local ? 0.96f : 0.82f))));
            if (rounding == 0f)
            {
                canvas.AddRectFilled(
                    new Vector2(start.X, end.Y - accentLineH),
                    new Vector2(start.X + barWidth, end.Y),
                    edgeCol);
            }
        }
        if (player.Local)
        {
            var stripW = MathF.Max(2.5f, size * 0.16f);
            if (rounding == 0f)
                canvas.AddRectFilled(start, new Vector2(start.X + stripW, end.Y), meterColors.Accent);
            else
            {
                canvas.PushClipRect(start, new Vector2(start.X + stripW, end.Y), true);
                canvas.AddRectFilled(start, end, meterColors.Accent, rounding, ImDrawFlags.RoundCornersBottom);
                canvas.PopClipRect();
            }
        }

        if (horizontal)
        {
            if (slotIndex % tiles != 0)
                canvas.AddLine(start, new Vector2(start.X, end.Y), meterColors.Hairline, 1f);
            if (slotIndex >= tiles)
                canvas.AddLine(start, new Vector2(end.X, start.Y), meterColors.Hairline, 1f);
        }
        else if (rounding == 0f && slotIndex > 0)
        {
            canvas.AddLine(start, new Vector2(end.X, start.Y), meterColors.Hairline, 1f);
        }

        var y = start.Y + (horizontal ? size * 0.22f : (rowHeight - size) * 0.5f);
        var x = start.X + size * 0.40f;
        if (meter.ShowRank && !horizontal)
        {
            var right = x + meterGeometry.RankWidth;
            canvas.AddText(new Vector2(right - ImGui.CalcTextSize(player.Rank).X, y), meterColors.Dim, player.Rank);
            x = right + size * 0.38f;
        }
        if (meter.ShowJob && (meter.PlayerIdentityMode != PlayerIdentityMode.Job || meter.BlurNames))
        {
            if (player.Icon != 0 && !jobIcons.ContainsKey(player.Icon))
                jobIcons[player.Icon] = textures.GetFromGameIcon(new GameIconLookup(player.Icon));
            var texture = jobIcons.GetValueOrDefault(player.Icon)?.GetWrapOrDefault();
            if (texture != null)
            {
                var corner = new Vector2(x, y - 0.08f * size);
                canvas.AddImage(texture.Handle, corner, corner + new Vector2(1.16f * size));
                x += size * 1.40f;
            }
            else
            {
                canvas.AddText(new Vector2(x, y), meterColors.Dim, player.Job);
                x += ImGui.CalcTextSize(player.Job).X + size * 0.35f;
            }
        }
        var stop = horizontal ? end.X - size * 0.4f : origin.X + meterGeometry.NameEnd;
        var nameColor = player.Local ? meterColors.LocalText : meterColors.Text;
        var nameEnd = stop;
        if (horizontal && player.Score.Available)
        {
            var score = player.Values[frame.ScoreColumn];
            var left = stop - ImGui.CalcTextSize(score).X;
            if (left > x + 2 * size)
            {
                canvas.AddText(new(left, y), UiTheme.Col(player.Score.Color), score);
                nameEnd = left - 0.4f * size;
            }
        }
        MeterClip(canvas, new Vector2(x, y), nameEnd, player.Player, nameColor);
        if (horizontal)
        {
            var bottom = y + 1.25f * size;
            canvas.AddText(new Vector2(start.X + size * 0.40f, bottom), meterColors.Text, player.Values[frame.Primary]);
            canvas.AddText(new Vector2(stop - ImGui.CalcTextSize(frame.Metric).X, bottom), meterColors.Dim, frame.Metric);
        }
        else meterGeometry.DrawValues(canvas, origin.X, y, frame, lineIndex, meterColors);
        if (!hovered) return;
        if (ImGui.IsItemClicked())
        {
            var kind = meter.SortMode switch
            {
                MeterSortMode.Taken => ActionSummaryKind.IncomingDamage,
                MeterSortMode.Hps => ActionSummaryKind.OutgoingHealing,
                _ => ActionSummaryKind.OutgoingDamage,
            };
            ShowDetail(encounter!, player.Id, kind);
        }
        else if (horizontal || player.Score.Available || meterGeometry.HasHiddenColumns || x + ImGui.CalcTextSize(player.Player).X > nameEnd)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(player.Player);
            for (var j = 0; j < frame.Headings.Length; j++)
                if (j != frame.ScoreColumn && (horizontal || meterGeometry.IsHidden(j)))
                    ImGui.TextUnformatted($"{frame.Headings[j].Title}   {player.Values[j]}");
            if (player.Score.Available) ImGui.TextUnformatted(player.Score.Description);
            ImGui.EndTooltip();
        }
    }

    private void DrawMeterFooter(ImDrawListPtr canvas, MeterSettings meter, MeterFrame frame,
        Vector2 origin, float width, float height, float grip, bool interactive = true)
    {
        var size = Em;
        var y = origin.Y + (height - size) * 0.5f;
        var tabWidth = MathF.Min(3.65f * size, (width - grip) * 0.155f);
        var right = origin.X;
        for (var i = 0; i < 4; i++)
        {
            var mode = i == 1 ? MeterSortMode.Taken : i == 2 ? MeterSortMode.Hps : MeterSortMode.Dps;
            var label = i switch { 0 => "输出", 1 => "承伤", 2 => "治疗", _ => "24人" };
            var active = i == 3 ? meter.DisplayScope == MeterDisplayScope.Alliance : meter.SortMode == mode;
            var tab = origin + new Vector2(tabWidth * i, 0);
            var hovered = false;
            if (interactive)
            {
                ImGui.SetCursorScreenPos(tab);
                ImGui.InvisibleButton(label, new Vector2(tabWidth, height));
                hovered = ImGui.IsItemHovered();
                if (ImGui.IsItemClicked() && (i == 3 || !active))
                {
                    if (i != 3) meter.SortMode = mode;
                    else if (active) meter.DisplayScope = previousScope;
                    else
                    {
                        previousScope = meter.DisplayScope;
                        meter.DisplayScope = MeterDisplayScope.Alliance;
                    }
                    meterService.Invalidate();
                    SaveConfiguration();
                }
            }
            if (hovered && !active)
            {
                canvas.AddRectFilled(tab + new Vector2(2f, 2f), tab + new Vector2(tabWidth - 2f, height - 2f),
                    meterColors.HoverPill, MathF.Round(size * 0.2f));
            }
            var x = tab.X + (tabWidth - ImGui.CalcTextSize(label).X) * 0.5f;
            canvas.AddText(new Vector2(x, y), active || hovered ? meterColors.Accent : meterColors.Dim, label);
            if (active)
            {
                var indW = MathF.Min(tabWidth - 8f, ImGui.CalcTextSize(label).X + 6f);
                var indH = MathF.Max(2f, size * 0.12f);
                var indX = tab.X + (tabWidth - indW) * 0.5f;
                canvas.AddRectFilled(
                    new Vector2(indX, origin.Y + height - indH - 1f),
                    new Vector2(indX + indW, origin.Y + height - 1f),
                    meterColors.Accent, indH * 0.5f);
            }
            right = tab.X + tabWidth;
            canvas.AddLine(new Vector2(right, y), new Vector2(right, y + size), meterColors.Divider);
        }
        var edge = origin.X + width - grip - 0.5f * size;
        var totalWidth = ImGui.CalcTextSize(frame.Total).X;
        var unitWidth = ImGui.CalcTextSize(frame.Metric).X;
        if (edge - right > totalWidth + unitWidth + size * 0.65f)
        {
            edge -= unitWidth;
            canvas.AddText(new Vector2(edge, y), meterColors.Dim, frame.Metric);
            edge -= size * 0.30f;
        }
        edge -= totalWidth;
        MeterClip(canvas, new Vector2(Math.Max(edge, right + 1), y), origin.X + width - grip, frame.Total, meterColors.Text);
        edge -= ImGui.CalcTextSize(frame.Position).X + size * 0.80f;
        if (edge > right + 0.3f * size)
            canvas.AddText(new Vector2(edge, y), meterColors.Accent, frame.Position);
    }
}
