using System.Numerics;

namespace TigerACT.Overlay;

internal static class PictoActProjection
{
    internal static IReadOnlyList<Vector2> ProjectTriangleAcrossNearPlane(
        Vector3 first,
        Vector3 second,
        Vector3 third,
        Func<Vector3, (bool InFront, Vector2 Screen)> project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var vertices = new[]
        {
            Project(first, project),
            Project(second, project),
            Project(third, project),
        };
        var result = new List<Vector2>(4);
        var previous = vertices[^1];
        foreach (var current in vertices)
        {
            if (current.InFront != previous.InFront)
            {
                if (!TryProjectNearPlaneIntersection(previous, current, project, out var intersection))
                {
                    return [];
                }

                result.Add(intersection);
            }

            if (current.InFront)
            {
                if (!IsUsableProjection(current.Screen))
                {
                    return [];
                }

                result.Add(current.Screen);
            }

            previous = current;
        }

        return result;
    }

    private static ProjectedWorldVertex Project(
        Vector3 world,
        Func<Vector3, (bool InFront, Vector2 Screen)> project)
    {
        var (inFront, screen) = project(world);
        return new ProjectedWorldVertex(world, inFront, screen);
    }

    private static bool TryProjectNearPlaneIntersection(
        ProjectedWorldVertex first,
        ProjectedWorldVertex second,
        Func<Vector3, (bool InFront, Vector2 Screen)> project,
        out Vector2 screen)
    {
        var front = first.InFront ? first : second;
        var behind = first.InFront ? second : first;
        if (!IsUsableProjection(front.Screen))
        {
            screen = default;
            return false;
        }

        screen = front.Screen;
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var midpoint = Vector3.Lerp(front.World, behind.World, 0.5f);
            var projected = Project(midpoint, project);
            if (projected.InFront && IsUsableProjection(projected.Screen))
            {
                front = projected;
                screen = projected.Screen;
            }
            else
            {
                behind = projected;
            }
        }

        return true;
    }

    private static bool IsUsableProjection(Vector2 screen)
    {
        const float projectionLimit = 1_000_000f;
        // Near-plane projection approaches infinity. Keep the last finite point far outside
        // any practical viewport so the following rectangle clip remains numerically stable.
        return float.IsFinite(screen.X) &&
               float.IsFinite(screen.Y) &&
               Math.Abs(screen.X) <= projectionLimit &&
               Math.Abs(screen.Y) <= projectionLimit;
    }

    private readonly record struct ProjectedWorldVertex(
        Vector3 World,
        bool InFront,
        Vector2 Screen);

    internal static IReadOnlyList<Vector2> ClipPolygonToRectangle(
        IReadOnlyList<Vector2> points,
        Vector2 minimum,
        Vector2 maximum)
    {
        var count = points.Count > 1 && points[0] == points[^1]
            ? points.Count - 1
            : points.Count;
        if (count < 3 || maximum.X <= minimum.X || maximum.Y <= minimum.Y)
        {
            return [];
        }

        IReadOnlyList<Vector2> clipped = points.Take(count).ToArray();
        clipped = ClipPolygonAgainstEdge(
            clipped, vertical: true, boundary: minimum.X, keepGreater: true);
        clipped = ClipPolygonAgainstEdge(
            clipped, vertical: true, boundary: maximum.X, keepGreater: false);
        clipped = ClipPolygonAgainstEdge(
            clipped, vertical: false, boundary: minimum.Y, keepGreater: true);
        return ClipPolygonAgainstEdge(
            clipped, vertical: false, boundary: maximum.Y, keepGreater: false);
    }

    private static IReadOnlyList<Vector2> ClipPolygonAgainstEdge(
        IReadOnlyList<Vector2> points,
        bool vertical,
        float boundary,
        bool keepGreater)
    {
        if (points.Count == 0)
        {
            return [];
        }

        var result = new List<Vector2>(points.Count + 2);
        var previous = points[^1];
        var previousCoordinate = vertical ? previous.X : previous.Y;
        var previousInside = keepGreater
            ? previousCoordinate >= boundary
            : previousCoordinate <= boundary;
        foreach (var current in points)
        {
            var currentCoordinate = vertical ? current.X : current.Y;
            var currentInside = keepGreater
                ? currentCoordinate >= boundary
                : currentCoordinate <= boundary;
            if (currentInside != previousInside)
            {
                result.Add(vertical
                    ? IntersectVertical(previous, current, boundary)
                    : IntersectHorizontal(previous, current, boundary));
            }

            if (currentInside)
            {
                result.Add(current);
            }

            previous = current;
            previousInside = currentInside;
        }

        return result;
    }

    private static Vector2 IntersectVertical(Vector2 from, Vector2 to, float x)
    {
        var delta = to.X - from.X;
        var factor = Math.Abs(delta) < 0.00001f ? 0 : (x - from.X) / delta;
        return new Vector2(x, from.Y + (to.Y - from.Y) * Math.Clamp(factor, 0, 1));
    }

    private static Vector2 IntersectHorizontal(Vector2 from, Vector2 to, float y)
    {
        var delta = to.Y - from.Y;
        var factor = Math.Abs(delta) < 0.00001f ? 0 : (y - from.Y) / delta;
        return new Vector2(from.X + (to.X - from.X) * Math.Clamp(factor, 0, 1), y);
    }
}
