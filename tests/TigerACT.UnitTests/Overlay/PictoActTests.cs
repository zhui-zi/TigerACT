using System.Numerics;
using TigerACT.Overlay;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public sealed class PictoActTests
{
    [Fact]
    public void ChangeRejectsTargetAndFlatAngleTogether()
        => Assert.Throws<InvalidDataException>(() =>
            PictoActCommandParser.Parse("Action: Change\nTag: Pair\nTarget: 1,2,3\nAngle: 10"));
    [Fact]
    public void NearPlaneClipsOnlyTheHiddenCornerBeforeViewportClipping()
    {
        var projected = PictoActProjection.ProjectTriangleAcrossNearPlane(
            new(0, 2, -1), new(-2, 0, 1), new(2, 0, 1),
            point => (point.Z >= 0, new Vector2(point.X, point.Y)));

        Assert.Equal(4, projected.Count);
        Assert.Contains(new Vector2(-1, 1), projected);
        Assert.Contains(new Vector2(1, 1), projected);
        var clipped = PictoActProjection.ClipPolygonToRectangle(
            projected, new(-0.5f, 0), new(0.5f, 2));
        Assert.Equal(4, clipped.Count);
        Assert.Equal(1f, Area(clipped), 5);
        Assert.Empty(PictoActProjection.ClipPolygonToRectangle(projected, Vector2.One, Vector2.Zero));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidOrHiddenProjectionNeverFillsTheViewport(bool inFront)
    {
        Assert.Empty(PictoActProjection.ProjectTriangleAcrossNearPlane(
            Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ,
            _ => (inFront, new Vector2(float.NaN, 0))));
    }

    [Fact]
    public void ConcavePathKeepsItsAreaAcrossWindingAndDegenerateEdges()
    {
        Vector2[] boundary = [new(0, 0), new(4, 0), new(4, 1), new(1, 1), new(1, 4), new(0, 4), new(0, 0)];
        Assert.Equal(7f, Area(boundary));
        Array.Reverse(boundary);
        Assert.Equal(7f, Area(boundary));
        Assert.Equal(7f, Area([boundary[0], boundary[0], .. boundary[1..]]));
        Assert.Empty(PictoActGeometry.TriangulatePolygon([new(0, 0), new(1, 1), new(2, 2)]));
        Assert.Empty(PictoActGeometry.TriangulatePolygon([new(0, 0), new(0.001f, 0), new(0, 2)]));
    }

    [Fact]
    public void ChangesUpdateTheEntireTagAndActorRemovalLeavesStaticShapesIntact()
    {
        using var overlay = new PictoActOverlayService(null!);
        overlay.Apply("""
            Omen: Circle
            Tag: Pair
            Pos: 1, 2, 3
            ---
            Omen: Circle
            Tag: pair
            Pos: 4, 5, 6
            ---
            Action: Change
            Tag: PAIR
            Color: 4, 2, 1, 3
            Scale: 2 + 3
            ---
            Action: Remove
            Type: ActorVfx
            Tag: pair
            """);

        var shapes = overlay.ShapeSnapshot;
        Assert.Equal(2, shapes.Count);
        Assert.Contains(shapes, shape => shape.Position == new Vector3(1, 3, 2));
        Assert.Contains(shapes, shape => shape.Position == new Vector3(4, 6, 5));
        Assert.All(shapes, shape =>
        {
            Assert.Equal(new Vector4(4, 2, 1, 3), shape.Color);
            Assert.Equal(5f, shape.PrimaryScale);
        });
        overlay.Apply("Action: Remove\nType: StaticVfx\nRegex: ^[Pp]air$");
        Assert.Equal(0, overlay.ShapeCount);
    }

    [Fact]
    public void RemovalCancelsOtherDueCommandsAndClearInvalidatesDelayedDrawings()
    {
        using var overlay = new PictoActOverlayService(null!);
        overlay.Apply("""
            Omen: Circle
            Tag: Old
            Delay: 60
            ---
            Action: Remove
            Tag: Old
            Delay: 30
            ---
            Omen: Circle
            Tag: New
            Delay: 40
            ---
            Omen: Circle
            Tag: Future
            Delay: 300
            """);

        Assert.Equal(0, overlay.ShapeCount);
        overlay.ProcessPending(DateTimeOffset.UtcNow.AddSeconds(120));
        Assert.Single(overlay.ShapeSnapshot);
        overlay.Clear();
        overlay.ProcessPending(DateTimeOffset.UtcNow.AddSeconds(360));
        Assert.Equal(0, overlay.ShapeCount);
    }

    [Fact]
    public void InvalidCommandDoesNotPartiallyApplyTheBatch()
    {
        using var overlay = new PictoActOverlayService(null!);
        Assert.Throws<InvalidDataException>(() =>
            overlay.Apply("Omen: Circle\n---\nOmen: Circle\nScale: _d"));
        Assert.Equal(0, overlay.ShapeCount);
    }

    [Fact]
    public void EntitySelectionUsesLiveUnownedEnemiesAndOverridesAxesAfterRanking()
    {
        var first = new PictoActEntity(0x40000001, new(2, 0, 3), 1, 2, 0, 1, 0, 0);
        var second = first with { EntityId = 0x40000002, Position = new(5, 4, 0), Heading = 2 };
        var result = PictoActEntityResolver.ResolveEntityState("0,0.NearEnemy2, y=88, z=6",
        [
            first with { EntityId = 0x40000003, OwnerId = 0x10000001 },
            first with { EntityId = 0x40000004, CurrentHp = 0 },
            first, first, second,
        ]);
        Assert.Equal((new Vector3(5, 6, 88), 2f), result);
    }

    [Fact]
    public void DistanceExpressionsUseGroundAndSpatialDistancesWhenTargetMoves()
    {
        var command = Assert.Single(PictoActCommandParser.Parse(
            "Omen: Circle\nPos: 0,0\nTarget: 10000001\nScale: _d, _d3, max(2, 3)",
            _ => new Vector3(3, 12, 4)));
        var shape = Assert.IsType<PictoActShape>(command.Shape);
        Assert.Equal((5f, 13f, 3f), (shape.PrimaryScale, shape.SecondaryScale, shape.TertiaryScale));

        var updated = PictoActTransforms.RefreshDynamicShape(
            shape, _ => new Vector3(6, 0, 8), _ => null);
        Assert.Equal((10f, 10f, 3f), (updated.PrimaryScale, updated.SecondaryScale, updated.TertiaryScale));
        Assert.Equal(updated, PictoActTransforms.RefreshDynamicShape(updated, _ => null, _ => null));
    }

    [Fact]
    public void ZeroDurationIsPersistentOnlyForPolygonsAndDecompositionPreservesArea()
    {
        var commands = PictoActCommandParser.Parse("""
            Action: Triangulate
            Points: 0,0; 4,0; 4,1; 1,1; 1,4; 0,4; 0,0; 99,99
            Time: 0
            ---
            Omen: Circle
            t: 0
            """);
        var polygon = Assert.IsType<PictoActShape>(commands[0].Shape);
        var circle = Assert.IsType<PictoActShape>(commands[1].Shape);
        Assert.Equal(DateTimeOffset.MaxValue, polygon.ExpiresAt);
        Assert.Equal(circle.StartsAt, circle.ExpiresAt);
        var triangles = PictoActGeometry.BuildNativeShapes(polygon);
        Assert.All(triangles, triangle => Assert.Equal(PictoActShapeKind.NativeOnly, triangle.Kind));
        Assert.Equal(7f, triangles.Sum(triangle => triangle.PrimaryScale * triangle.SecondaryScale / 2), 4);
    }

    [Theory]
    [InlineData("Omen: Circle\nt: -0.1")]
    [InlineData("Action: Triangulate\nPoints: 0,0; 4,0; 4,1\nTime: 3601")]
    [InlineData("Action: Change\nDelay: 3601")]
    [InlineData("Action: Remove\nDelay: 3601")]
    public void SchedulingLimitsApplyToEveryCommand(string payload)
    {
        Assert.Throws<InvalidDataException>(() => PictoActCommandParser.Parse(payload));
    }

    [Fact]
    public void NumberExpressionsRetainTriggerSyntaxAndFiniteResults()
    {
        Assert.Equal(0, PictoActExpressions.EvaluateNumericExpression(" "));
        Assert.Equal(Math.PI / 2, PictoActExpressions.EvaluateNumericExpression("2 > 1 ? π/2 : -π/2"), 6);
        Assert.Throws<FormatException>(() => PictoActExpressions.EvaluateNumericExpression("1/0"));
    }

    private static float Area(IReadOnlyList<Vector2> points) =>
        PictoActGeometry.TriangulatePolygon(points).Sum(triangle =>
        {
            var a = triangle.Second - triangle.First;
            var b = triangle.Third - triangle.First;
            return MathF.Abs(a.X * b.Y - a.Y * b.X) / 2;
        });
}
