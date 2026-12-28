using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using static TigerACT.Overlay.PictoActGeometry;
using static TigerACT.Overlay.PictoActProjection;

namespace TigerACT.Overlay;

internal sealed class PictoActScreenRenderer(IGameGui gameGui)
{
    internal void DrawWorldShape(ImDrawListPtr drawList, PictoActShape shape)
    {
        var worldPath = BuildWorldPath(shape);
        var projected = new Vector2?[worldPath.Count];
        var fillPath = new Vector2[worldPath.Count];
        var fillProjectionValid = true;
        for (var index = 0; index < worldPath.Count; index++)
        {
            var inFront = gameGui.WorldToScreen(worldPath[index], out var screen, out var inView);
            if (!inFront || !float.IsFinite(screen.X) || !float.IsFinite(screen.Y))
            {
                fillProjectionValid = false;
                continue;
            }

            // The three-result projection distinguishes safe off-viewport coordinates from
            // points behind the camera, which would otherwise mirror across the viewport.
            fillPath[index] = screen;
            if (inView)
            {
                projected[index] = screen;
            }
        }

        var displayColor = NormalizeDisplayColor(
            shape.HasExplicitColor ? shape.Color : PictoActShape.DefaultColor);
        var viewport = ImGui.GetMainViewport();
        var viewportMaximum = viewport.Pos + viewport.Size;
        if (viewport.Size.X > 0 && viewport.Size.Y > 0)
        {
            var fillColor = displayColor with
            {
                W = Math.Clamp(displayColor.W * 0.24f, 0.05f, 0.34f),
            };
            var fill = ImGui.ColorConvertFloat4ToU32(fillColor);
            if (fillProjectionValid)
            {
                var clippedFillPath = ClipPolygonToRectangle(
                    fillPath,
                    viewport.Pos,
                    viewportMaximum);
                if (shape.Kind is PictoActShapeKind.Polygon or PictoActShapeKind.Fan)
                {
                    foreach (var (first, second, third) in TriangulatePolygon(clippedFillPath))
                    {
                        drawList.AddTriangleFilled(first, second, third, fill);
                    }
                }
                else
                {
                    DrawRadialFill(drawList, clippedFillPath, fill);
                }
            }
            else
            {
                // A single vertex behind the camera used to reject the whole fill. Clip each
                // world-space triangle independently so concave user polygons cannot bridge
                // separate visible regions while crossing the camera plane.
                foreach (var (first, second, third) in TriangulateWorldPath(shape, worldPath))
                {
                    var nearClipped = ProjectTriangleAcrossNearPlane(
                        first,
                        second,
                        third,
                        point =>
                        {
                            var inFront = gameGui.WorldToScreen(point, out var screen, out _);
                            return (inFront, screen);
                        });
                    var viewportClipped = ClipPolygonToRectangle(
                        nearClipped,
                        viewport.Pos,
                        viewportMaximum);
                    DrawConvexFill(drawList, viewportClipped, fill);
                }
            }
        }

        var outline = ImGui.ColorConvertFloat4ToU32(displayColor);
        Vector2? previous = null;
        foreach (var point in projected)
        {
            if (point is { } current && previous is { } from)
            {
                drawList.AddLine(from, current, outline, 3f);
            }

            previous = point;
        }
    }

    private static void DrawRadialFill(
        ImDrawListPtr drawList,
        IReadOnlyList<Vector2> points,
        uint color)
    {
        if (points.Count < 3)
        {
            return;
        }

        var center = Vector2.Zero;
        foreach (var point in points)
        {
            center += point;
        }

        center /= points.Count;
        for (var index = 0; index < points.Count; index++)
        {
            drawList.AddTriangleFilled(
                center,
                points[index],
                points[(index + 1) % points.Count],
                color);
        }
    }

    private static void DrawConvexFill(
        ImDrawListPtr drawList,
        IReadOnlyList<Vector2> points,
        uint color)
    {
        for (var index = 1; index + 1 < points.Count; index++)
        {
            drawList.AddTriangleFilled(points[0], points[index], points[index + 1], color);
        }
    }

    private static Vector4 NormalizeDisplayColor(Vector4 color)
    {
        var maximum = Math.Max(1f, Math.Max(color.X, Math.Max(color.Y, color.Z)));
        return new Vector4(
            Math.Clamp(color.X / maximum, 0, 1),
            Math.Clamp(color.Y / maximum, 0, 1),
            Math.Clamp(color.Z / maximum, 0, 1),
            Math.Clamp(color.W, 0, 1));
    }
}
