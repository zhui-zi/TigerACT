using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using TigerACT.ActRuntime;
using static TigerACT.ActRuntime.HtmlOverlayInput;

namespace TigerACT.Overlay;

// ImGui picks the hovered window before drawing. Give it only the painted parts of
// the browser's input rectangles, so moving and clicking in one frame also works.
internal sealed class WebOverlayHitTest
{
    private const int MaxAreas = 96;
    private const uint TransparentMax = 0x00ffffff;
    private readonly List<Rectangle> areas = [];
    private readonly Dictionary<(int X, int Width), int> columns = [];
    private long frameId;
    private BrowserInputRegion? region;
    private Size visible;
    private bool complex;

    internal ReadOnlySpan<Rectangle> GetAreas(
        in OffscreenFrameSnapshot frame, Size visibleSize, BrowserInputRegion? input, Vector2 pointer)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || visibleSize.Width <= 0 || visibleSize.Height <= 0 ||
            visibleSize.Width > frame.Width || visibleSize.Height > frame.Height ||
            (long)frame.Width * frame.Height * 4 != frame.RgbaPixels.Length) return [];

        if (frameId != frame.FrameId || visible != visibleSize || !ReferenceEquals(region, input))
        {
            frameId = frame.FrameId;
            visible = visibleSize;
            region = input;
            complex = !BuildAreas(frame, new Rectangle(Point.Empty, visible));
        }

        // For fragmented canvases, keep exact coverage near the mouse within the same budget.
        if (complex)
        {
            if (!(pointer.X >= 0 && pointer.Y >= 0 && pointer.X < visible.Width && pointer.Y < visible.Height))
                return [];
            var x = (int)pointer.X;
            var y = (int)pointer.Y;
            if (!BuildAreas(frame, new Rectangle(x - 24, y - 24, 49, 49)) &&
                !BuildAreas(frame, new Rectangle(x - 4, y - 4, 9, 9)))
                BuildAreas(frame, new Rectangle(x, y, 1, 1));
        }
        return CollectionsMarshal.AsSpan(areas);
    }

    private bool BuildAreas(in OffscreenFrameSnapshot frame, Rectangle clip)
    {
        areas.Clear();
        columns.Clear();
        clip.Intersect(new Rectangle(Point.Empty, visible));
        if (region is null) return AddPixels(frame, clip);
        var scaleX = visible.Width / region.ViewportSize.Width;
        var scaleY = visible.Height / region.ViewportSize.Height;
        var budget = Math.Max(65536L, 2L * clip.Width * clip.Height);
        foreach (var rect in region.Rectangles)
        {
            var bounds = Rectangle.FromLTRB(
                (int)MathF.Round(rect.Left * scaleX), (int)MathF.Round(rect.Top * scaleY),
                (int)MathF.Round(rect.Right * scaleX), (int)MathF.Round(rect.Bottom * scaleY));
            bounds.Intersect(clip);
            if (bounds.Width == 0 || bounds.Height == 0) continue;
            budget -= (long)bounds.Width * bounds.Height;
            if (budget < 0 || !AddPixels(frame, bounds)) return false;
            if (bounds == clip) return true;
        }
        return true;
    }

    private bool AddPixels(in OffscreenFrameSnapshot frame, Rectangle bounds)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(frame.RgbaPixels);
        for (var y = bounds.Top; y < bounds.Bottom; y++)
        {
            var row = pixels.Slice(y * frame.Width + bounds.Left, bounds.Width);
            while (!row.IsEmpty)
            {
                var start = row.IndexOfAnyExceptInRange(0u, TransparentMax);
                if (start < 0) break;
                row = row[start..];
                var length = row.IndexOfAnyInRange(0u, TransparentMax);
                if (length < 0) length = row.Length;
                var left = bounds.Right - row.Length;
                if (columns.TryGetValue((left, length), out var index) && areas[index].Bottom == y)
                {
                    var last = areas[index];
                    areas[index] = last with { Height = last.Height + 1 };
                }
                else
                {
                    if (areas.Count == MaxAreas) return false;
                    columns[(left, length)] = areas.Count;
                    areas.Add(new Rectangle(left, y, length, 1));
                }
                row = row[length..];
            }
        }
        return true;
    }
}
