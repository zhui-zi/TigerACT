using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.Meter;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private sealed class MeterGeometry
    {
        private MeterFrame? source;
        private (float Width, float Size, bool Rank, bool Job) key;
        private float[] edges = [];
        private float[] widths = [];
        private float[] textWidths = [];
        public float RankWidth { get; private set; }
        public float NameEnd { get; private set; }
        public bool HasHiddenColumns { get; private set; }
        public bool IsHidden(int index) => edges[index] < 0;

        public void Measure(MeterFrame frame, MeterSettings settings, float width, float size)
        {
            var job = settings.ShowJob && (settings.PlayerIdentityMode != PlayerIdentityMode.Job || settings.BlurNames);
            var nextKey = (width, size, settings.ShowRank, job);
            if (ReferenceEquals(frame, source) && nextKey == key) return;
            source = frame;
            key = nextKey;
            var count = frame.Headings.Length;
            if (edges.Length < count)
            {
                edges = new float[count];
                widths = new float[count];
            }
            var slots = count * (frame.Lines.Length + 1);
            if (textWidths.Length < slots) textWidths = new float[slots];
            var gap = size * 0.56f;
            var remaining = width - 0.48f * size;
            RankWidth = ImGui.CalcTextSize(frame.Lines.Length > 9 ? "88" : "8").X;
            var minimum = size * (3.55f + (job ? 2.6f : 0) + (settings.ShowRank ? 0.38f : 0)) +
                          (settings.ShowRank ? RankWidth : 0);
            for (var j = 0; j < count; j++)
            {
                var heading = frame.Headings[j].Heading;
                var longest = textWidths[j] = ImGui.CalcTextSize(heading).X;
                for (var i = 0; i < frame.Lines.Length; i++)
                {
                    var measured = ImGui.CalcTextSize(frame.Lines[i].Values[j]).X;
                    textWidths[(i + 1) * count + j] = measured;
                    longest = MathF.Max(longest, measured);
                }
                edges[j] = 0;
                widths[j] = longest + gap;
                remaining -= widths[j];
            }
            HasHiddenColumns = false;
            while (remaining < minimum)
            {
                var drop = -1;
                for (var j = count - 1; j >= 0; j--)
                    if (j != frame.Primary && !IsHidden(j) &&
                        (drop < 0 || frame.Headings[j].Priority < frame.Headings[drop].Priority)) drop = j;
                if (drop < 0) break;
                edges[drop] = -1;
                remaining += widths[drop];
                HasHiddenColumns = true;
            }
            NameEnd = remaining;
            for (var j = 0; j < count; j++)
                if (!IsHidden(j)) edges[j] = remaining += widths[j];
        }

        public void DrawValues(ImDrawListPtr canvas, float left, float y, MeterFrame frame, int row, in MeterColors colors)
        {
            for (var j = 0; j < frame.Headings.Length; j++)
            {
                if (IsHidden(j)) continue;
                var value = row < 0 ? frame.Headings[j].Heading : frame.Lines[row].Values[j];
                var x = left + edges[j] - textWidths[(row + 1) * frame.Headings.Length + j];
                var color = row < 0 ? (j == frame.Primary ? colors.Accent : colors.Dim) : colors.Text;
                if (row >= 0 && frame.Headings[j].Flag == MeterColumns.Deaths)
                    color = value is ("·" or "0" or "—") ? colors.Dim : colors.Error;
                else if (j == frame.ScoreColumn && row >= 0 && frame.Lines[row].Score.Available)
                    color = UiTheme.Col(frame.Lines[row].Score.Color);
                canvas.AddText(new Vector2(x, y), color, value);
            }
        }
    }
}
