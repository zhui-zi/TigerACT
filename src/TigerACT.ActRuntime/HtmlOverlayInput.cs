using System.Text.Json;

namespace TigerACT.ActRuntime;

internal static class HtmlOverlayInput
{
    internal const int ResizeGripSize = 36;
    private const int DragThreshold = 6;
    internal const int MinimumOverlayWidth = 120;
    internal const int MinimumOverlayHeight = 80;
    internal const int MaximumInputRegionLength = 262_144;
    private const int MaximumBrowserInputRegions = 2048;

    internal static BrowserInputRegion? ParseRegion(string json)
    {
        var payload = JsonSerializer.Deserialize<BrowserInputRegionPayload>(json);
        if (payload is null || !float.IsFinite(payload.ViewportWidth) ||
            !float.IsFinite(payload.ViewportHeight) ||
            payload.ViewportWidth <= 0 || payload.ViewportHeight <= 0 ||
            payload.ViewportWidth > 100_000 || payload.ViewportHeight > 100_000 ||
            payload.Rectangles is null ||
            payload.Rectangles.Length > MaximumBrowserInputRegions)
        {
            return null;
        }

        var rectangles = new List<RectangleF>(payload.Rectangles.Length);
        foreach (var values in payload.Rectangles)
        {
            if (values is not { Length: 4 } || values.Any(value => !float.IsFinite(value)))
            {
                continue;
            }

            var left = Math.Clamp(values[0], 0, payload.ViewportWidth);
            var top = Math.Clamp(values[1], 0, payload.ViewportHeight);
            var right = Math.Clamp(values[0] + values[2], 0, payload.ViewportWidth);
            var bottom = Math.Clamp(values[1] + values[3], 0, payload.ViewportHeight);
            if (right <= left || bottom <= top)
            {
                continue;
            }

            rectangles.Add(RectangleF.FromLTRB(left, top, right, bottom));
        }

        return new BrowserInputRegion(
            new SizeF(payload.ViewportWidth, payload.ViewportHeight),
            rectangles.ToArray());
    }

    internal static OverlayInteraction GetOverlayInteraction(
        Size clientSize,
        Point clientPoint)
    {
        return clientPoint.X >= clientSize.Width - ResizeGripSize &&
               clientPoint.Y >= clientSize.Height - ResizeGripSize
            ? OverlayInteraction.Resize
            : OverlayInteraction.Move;
    }

    internal static bool ShouldBeginOverlayInteraction(
        bool isEditing,
        bool isVisible,
        bool isButtonDown,
        bool wasButtonDown,
        bool cursorInside)
        => isEditing &&
           isVisible &&
           isButtonDown &&
           !wasButtonDown &&
           cursorInside;

    internal static bool HasExceededDragThreshold(Point startCursor, Point currentCursor)
        => Math.Abs(currentCursor.X - startCursor.X) >= DragThreshold ||
           Math.Abs(currentCursor.Y - startCursor.Y) >= DragThreshold;

    internal static Rectangle CalculateInteractionBounds(
        Rectangle startBounds,
        Point startCursor,
        Point currentCursor,
        OverlayInteraction interaction)
    {
        var deltaX = currentCursor.X - startCursor.X;
        var deltaY = currentCursor.Y - startCursor.Y;
        return interaction switch
        {
            OverlayInteraction.Move => new Rectangle(
                startBounds.X + deltaX,
                startBounds.Y + deltaY,
                startBounds.Width,
                startBounds.Height),
            OverlayInteraction.Resize => new Rectangle(
                startBounds.Location,
                new Size(
                    Math.Max(MinimumOverlayWidth, startBounds.Width + deltaX),
                    Math.Max(MinimumOverlayHeight, startBounds.Height + deltaY))),
            _ => startBounds,
        };
    }

    internal static PointF CalculateBrowserInputPoint(
        Size proxySize,
        SizeF viewportSize,
        Point proxyPoint)
    {
        if (proxySize.Width <= 0 || proxySize.Height <= 0 ||
            viewportSize.Width <= 0 || viewportSize.Height <= 0)
        {
            return PointF.Empty;
        }

        return new PointF(
            Math.Clamp(
                proxyPoint.X * viewportSize.Width / proxySize.Width,
                0,
                Math.Max(0, viewportSize.Width - 1)),
            Math.Clamp(
                proxyPoint.Y * viewportSize.Height / proxySize.Height,
                0,
                Math.Max(0, viewportSize.Height - 1)));
    }

    internal static Rectangle[] CalculateInputProxyRectangles(
        Size proxySize,
        SizeF viewportSize,
        IReadOnlyList<RectangleF> browserRectangles)
    {
        if (proxySize.Width <= 0 || proxySize.Height <= 0 ||
            viewportSize.Width <= 0 || viewportSize.Height <= 0)
        {
            return [];
        }

        const int padding = 2;
        var scaleX = proxySize.Width / viewportSize.Width;
        var scaleY = proxySize.Height / viewportSize.Height;
        var rectangles = new List<Rectangle>(browserRectangles.Count);
        foreach (var browserRectangle in browserRectangles)
        {
            var left = Math.Clamp(
                (int)Math.Floor(browserRectangle.Left * scaleX) - padding,
                0,
                proxySize.Width);
            var top = Math.Clamp(
                (int)Math.Floor(browserRectangle.Top * scaleY) - padding,
                0,
                proxySize.Height);
            var right = Math.Clamp(
                (int)Math.Ceiling(browserRectangle.Right * scaleX) + padding,
                0,
                proxySize.Width);
            var bottom = Math.Clamp(
                (int)Math.Ceiling(browserRectangle.Bottom * scaleY) + padding,
                0,
                proxySize.Height);
            if (right > left && bottom > top)
            {
                rectangles.Add(Rectangle.FromLTRB(left, top, right, bottom));
            }
        }

        return rectangles.ToArray();
    }

    internal enum OverlayInteraction
    {
        None,
        Move,
        Resize,
    }

    internal sealed record BrowserInputRegion(SizeF ViewportSize, RectangleF[] Rectangles);

    private sealed class BrowserInputRegionPayload
    {
        [System.Text.Json.Serialization.JsonPropertyName("viewportWidth")]
        public float ViewportWidth { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("viewportHeight")]
        public float ViewportHeight { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("rectangles")]
        public float[][]? Rectangles { get; init; }
    }
}
