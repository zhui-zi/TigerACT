using System.Numerics;

namespace TigerACT.Overlay;

internal static class PictoActGeometry
{
    private const int CurveSegments = 72;

    internal static IReadOnlyList<PictoActShape> BuildNativeShapes(PictoActShape shape)
    {
        if (shape.Kind != PictoActShapeKind.Polygon)
        {
            return [shape];
        }

        var polygon = shape.Polygon ??
                      throw new InvalidDataException("PictoACT polygon has no points.");
        var result = new List<PictoActShape>();
        foreach (var (first, second, third) in TriangulateWorldPath(shape, polygon))
        {
            AppendIsoscelesTriangleVfx(result, shape, first, second, third);
        }

        return result.Count > 0
            ? result
            : throw new InvalidDataException("PictoACT polygon could not be triangulated.");
    }

    private static void AppendIsoscelesTriangleVfx(
        List<PictoActShape> result,
        PictoActShape template,
        Vector3 first,
        Vector3 second,
        Vector3 third)
    {
        const float tolerance = 0.05f;
        var oppositeSides = new[]
        {
            (Length: GroundDistance(second, third), Vertex: first),
            (Length: GroundDistance(third, first), Vertex: second),
            (Length: GroundDistance(first, second), Vertex: third),
        }.OrderBy(pair => pair.Length).ToArray();
        var (a, vertexA) = oppositeSides[0];
        var (b, vertexB) = oppositeSides[1];
        var (c, vertexC) = oppositeSides[2];

        if (MathF.Abs(a - b) <= tolerance && c > tolerance)
        {
            AppendNativeIsosceles(result, template, vertexC, vertexA, vertexB);
            return;
        }

        if (MathF.Abs(b - c) <= tolerance && a > tolerance)
        {
            AppendNativeIsosceles(result, template, vertexA, vertexB, vertexC);
            return;
        }

        if (MathF.Abs(c - a) <= tolerance && b > tolerance)
        {
            AppendNativeIsosceles(result, template, vertexB, vertexC, vertexA);
            return;
        }

        var difference = a * a + b * b - c * c;
        var error = MathF.Sqrt(2) * tolerance * MathF.Max(a, b);
        if (difference > error)
        {
            var circumcenter = Circumcenter(vertexA, vertexB, vertexC);
            AppendNativeIsosceles(result, template, circumcenter, vertexA, vertexB);
            AppendNativeIsosceles(result, template, circumcenter, vertexB, vertexC);
            AppendNativeIsosceles(result, template, circumcenter, vertexC, vertexA);
            return;
        }

        if (difference >= -error)
        {
            var midpoint = (vertexA + vertexB) / 2;
            AppendNativeIsosceles(result, template, midpoint, vertexC, vertexA);
            AppendNativeIsosceles(result, template, midpoint, vertexC, vertexB);
            return;
        }

        var ab = GroundVector(vertexB, vertexA);
        var bc = GroundVector(vertexB, vertexC);
        var projection = Vector2.Dot(bc, ab) / ab.LengthSquared();
        var foot = new Vector3(
            vertexB.X + projection * ab.X,
            (vertexA.Y + vertexB.Y + vertexC.Y) / 3,
            vertexB.Z + projection * ab.Y);
        var midpointB = (vertexC + vertexA) / 2;
        var midpointA = (vertexC + vertexB) / 2;
        AppendNativeIsosceles(result, template, midpointA, foot, vertexB);
        AppendNativeIsosceles(result, template, midpointA, foot, vertexC);
        AppendNativeIsosceles(result, template, midpointB, foot, vertexC);
        AppendNativeIsosceles(result, template, midpointB, foot, vertexA);
    }

    private static void AppendNativeIsosceles(
        List<PictoActShape> result,
        PictoActShape template,
        Vector3 apex,
        Vector3 firstBaseVertex,
        Vector3 secondBaseVertex)
    {
        var baseMidpoint = (firstBaseVertex + secondBaseVertex) / 2;
        var halfBase = GroundDistance(firstBaseVertex, secondBaseVertex) / 2;
        var height = GroundDistance(apex, baseMidpoint);
        if (halfBase <= 0.00001f || height <= 0.00001f)
        {
            return;
        }

        // PictoACT's source implementation uses this right-isosceles omen. Its unit
        // triangle is scaled by sqrt(2), so arbitrary polygons retain their exact area.
        const string triangleVfxPath = "vfx/omen/eff/x6d3_b2_triangle90_p1.avfx";
        var angle = MathF.Atan2(baseMidpoint.X - apex.X, baseMidpoint.Z - apex.Z);
        result.Add(template with
        {
            VfxPath = triangleVfxPath,
            Kind = PictoActShapeKind.NativeOnly,
            Position = apex,
            PrimaryScale = halfBase * MathF.Sqrt(2),
            SecondaryScale = height * MathF.Sqrt(2),
            Angle = angle,
            Pitch = 0,
            Yaw = 0,
            TertiaryScale = 1,
            SourcePosition = apex,
            SourceTarget = null,
            SourceAngle = angle,
            TransformCenter = null,
            TransformRotation = null,
            KeepX = true,
            KeepY = true,
            SourcePolygon = null,
            Polygon = null,
        });
    }

    private static Vector3 Circumcenter(Vector3 first, Vector3 second, Vector3 third)
    {
        var denominator = 2 * (
            first.X * (second.Z - third.Z) +
            second.X * (third.Z - first.Z) +
            third.X * (first.Z - second.Z));
        if (MathF.Abs(denominator) <= 0.00001f)
        {
            return (first + second + third) / 3;
        }

        var firstSquared = first.X * first.X + first.Z * first.Z;
        var secondSquared = second.X * second.X + second.Z * second.Z;
        var thirdSquared = third.X * third.X + third.Z * third.Z;
        return new Vector3(
            (firstSquared * (second.Z - third.Z) +
             secondSquared * (third.Z - first.Z) +
             thirdSquared * (first.Z - second.Z)) / denominator,
            (first.Y + second.Y + third.Y) / 3,
            (firstSquared * (third.X - second.X) +
             secondSquared * (first.X - third.X) +
             thirdSquared * (second.X - first.X)) / denominator);
    }

    private static Vector2 GroundVector(Vector3 from, Vector3 to)
        => new(to.X - from.X, to.Z - from.Z);

    private static float GroundDistance(Vector3 first, Vector3 second)
        => GroundVector(first, second).Length();

    internal static IReadOnlyList<Vector3> BuildWorldPath(PictoActShape shape)
        => shape.Kind switch
        {
            PictoActShapeKind.Circle => BuildCirclePath(shape),
            PictoActShapeKind.Rectangle => BuildRectanglePath(shape, bidirectional: false),
            PictoActShapeKind.BidirectionalRectangle =>
                BuildRectanglePath(shape, bidirectional: true),
            PictoActShapeKind.Fan => BuildFanPath(shape),
            PictoActShapeKind.Polygon => BuildPolygonPath(shape),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

    private static IReadOnlyList<Vector3> BuildPolygonPath(PictoActShape shape)
    {
        var points = shape.Polygon ??
                     throw new InvalidDataException("PictoACT polygon has no points.");
        return [.. points, points[0]];
    }

    internal static IReadOnlyList<(Vector2 First, Vector2 Second, Vector2 Third)>
        TriangulatePolygon(IReadOnlyList<Vector2> closedPoints)
        => TriangulatePolygonIndices(closedPoints)
            .Select(indices => (
                closedPoints[indices.First],
                closedPoints[indices.Second],
                closedPoints[indices.Third]))
            .ToArray();

    internal static IReadOnlyList<(Vector3 First, Vector3 Second, Vector3 Third)>
        TriangulateWorldPath(PictoActShape shape, IReadOnlyList<Vector3> closedPoints)
    {
        var count = closedPoints.Count > 1 && closedPoints[0] == closedPoints[^1]
            ? closedPoints.Count - 1
            : closedPoints.Count;
        if (count < 3)
        {
            return [];
        }

        if (shape.Kind == PictoActShapeKind.Circle)
        {
            return Enumerable.Range(0, count)
                .Select(index => (
                    shape.Position,
                    closedPoints[index],
                    closedPoints[(index + 1) % count]))
                .ToArray();
        }

        if (shape.Kind == PictoActShapeKind.Fan)
        {
            return Enumerable.Range(1, count - 2)
                .Select(index => (
                    closedPoints[0],
                    closedPoints[index],
                    closedPoints[index + 1]))
                .ToArray();
        }

        if (shape.Kind is PictoActShapeKind.Rectangle or PictoActShapeKind.BidirectionalRectangle)
        {
            return Enumerable.Range(1, count - 2)
                .Select(index => (
                    closedPoints[0],
                    closedPoints[index],
                    closedPoints[index + 1]))
                .ToArray();
        }

        var groundPoints = closedPoints
            .Take(count)
            .Select(static point => new Vector2(point.X, point.Z))
            .ToArray();
        return TriangulatePolygonIndices(groundPoints)
            .Select(indices => (
                closedPoints[indices.First],
                closedPoints[indices.Second],
                closedPoints[indices.Third]))
            .ToArray();
    }

    private static IReadOnlyList<(int First, int Second, int Third)>
        TriangulatePolygonIndices(IReadOnlyList<Vector2> closedPoints)
    {
        var count = closedPoints.Count > 1 && closedPoints[0] == closedPoints[^1]
            ? closedPoints.Count - 1
            : closedPoints.Count;
        if (count < 3)
        {
            return [];
        }

        var indices = Enumerable.Range(0, count).ToList();
        var signedArea = 0f;
        for (var index = 0; index < count; index++)
        {
            var current = closedPoints[index];
            var next = closedPoints[(index + 1) % count];
            signedArea += current.X * next.Y - next.X * current.Y;
        }

        if (signedArea < 0)
        {
            indices.Reverse();
        }

        var triangles = new List<(int, int, int)>(count - 2);
        while (indices.Count > 3)
        {
            var clipped = false;
            for (var index = 0; index < indices.Count; index++)
            {
                var previous = indices[(index - 1 + indices.Count) % indices.Count];
                var current = indices[index];
                var next = indices[(index + 1) % indices.Count];
                var a = closedPoints[previous];
                var b = closedPoints[current];
                var c = closedPoints[next];
                // Triggernometry 2.3.0.0 (3dc6f54) drops duplicate, near-duplicate and collinear
                // vertices instead of skipping them. A repeated point otherwise blocks every ear
                // that touches it and leaves part of the polygon unfilled.
                if (IsDegenerateTriangle(a, b, c))
                {
                    indices.RemoveAt(index);
                    clipped = true;
                    break;
                }

                if (Cross(a, b, c) <= 0.00001f || indices.Any(candidate =>
                        candidate != previous && candidate != current && candidate != next &&
                        IsInsideTriangle(closedPoints[candidate], a, b, c)))
                {
                    continue;
                }

                triangles.Add((previous, current, next));
                indices.RemoveAt(index);
                clipped = true;
                break;
            }

            if (!clipped)
            {
                // Degenerate user points should still show an outline instead of
                // spinning forever in the renderer.
                return triangles;
            }
        }

        if (indices.Count == 3 &&
            !IsDegenerateTriangle(
                closedPoints[indices[0]],
                closedPoints[indices[1]],
                closedPoints[indices[2]]))
        {
            triangles.Add((indices[0], indices[1], indices[2]));
        }

        return triangles;
    }

    // Matches Triggernometry's default 0.05 triangulation tolerance (squared).
    private const float DegenerateEdgeSquared = 0.05f * 0.05f;

    private static bool IsDegenerateTriangle(Vector2 a, Vector2 b, Vector2 c)
        => Vector2.DistanceSquared(a, b) <= DegenerateEdgeSquared ||
           Vector2.DistanceSquared(b, c) <= DegenerateEdgeSquared ||
           Vector2.DistanceSquared(c, a) <= DegenerateEdgeSquared ||
           MathF.Abs(Cross(a, b, c)) <= 0.00001f;

    private static float Cross(Vector2 a, Vector2 b, Vector2 c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static bool IsInsideTriangle(Vector2 point, Vector2 a, Vector2 b, Vector2 c)
        // A reflex vertex on an ear boundary must also block clipping; otherwise the
        // produced triangles overlap and a concave safe zone gains extra filled area.
        => Cross(a, b, point) >= -0.00001f &&
           Cross(b, c, point) >= -0.00001f &&
           Cross(c, a, point) >= -0.00001f;

    private static IReadOnlyList<Vector3> BuildCirclePath(PictoActShape shape)
    {
        var result = new Vector3[CurveSegments + 1];
        for (var index = 0; index <= CurveSegments; index++)
        {
            var angle = MathF.Tau * index / CurveSegments;
            result[index] = shape.Position + GroundOffset(angle, shape.PrimaryScale);
        }

        return result;
    }

    private static IReadOnlyList<Vector3> BuildRectanglePath(
        PictoActShape shape,
        bool bidirectional)
    {
        var forward = GroundOffset(shape.Angle, 1);
        var right = GroundOffset(shape.Angle + MathF.PI / 2, 1);
        var start = bidirectional
            ? shape.Position - forward * shape.SecondaryScale
            : shape.Position;
        var end = shape.Position + forward * shape.SecondaryScale;
        var halfWidth = shape.PrimaryScale;
        return
        [
            start - right * halfWidth,
            start + right * halfWidth,
            end + right * halfWidth,
            end - right * halfWidth,
            start - right * halfWidth,
        ];
    }

    private static IReadOnlyList<Vector3> BuildFanPath(PictoActShape shape)
    {
        var result = new List<Vector3>(CurveSegments + 3) { shape.Position };
        var segmentCount = Math.Max(
            8,
            (int)MathF.Ceiling(CurveSegments * shape.FanRadians / MathF.Tau));
        var start = shape.Angle - shape.FanRadians / 2;
        for (var index = 0; index <= segmentCount; index++)
        {
            var angle = start + shape.FanRadians * index / segmentCount;
            result.Add(shape.Position + GroundOffset(angle, shape.PrimaryScale));
        }

        result.Add(shape.Position);
        return result;
    }

    private static Vector3 GroundOffset(float angle, float distance)
        => new(
            MathF.Sin(angle) * distance,
            0,
            MathF.Cos(angle) * distance);
}
