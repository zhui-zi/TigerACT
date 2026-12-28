using System.Numerics;

namespace TigerACT.Overlay;

internal static class PictoActTransforms
{
    internal static PictoActShape ApplyPatch(
        PictoActShape shape,
        PictoActShapePatch patch)
    {
        var positionSpecified = patch.Position.HasValue;
        var sourcePosition = patch.Position ?? shape.SourcePosition;
        var sourcePositionEntity = positionSpecified
            ? patch.PositionEntity
            : shape.SourcePositionEntity;
        var sourceTarget = patch.TargetSpecified
            ? patch.Target
            : patch.Angle.HasValue
                ? null
                : shape.SourceTarget;
        var sourceTargetEntity = patch.TargetSpecified
            ? patch.TargetEntity
            : patch.Angle.HasValue
                ? null
                : shape.SourceTargetEntity;
        var sourceAngle = patch.Angle ??
            (sourceTarget.HasValue && (positionSpecified || patch.TargetSpecified)
                ? DirectionTo(sourcePosition, sourceTarget.Value)
                : shape.SourceAngle);
        var transformCenter = patch.TransformCenterSpecified
            ? patch.TransformCenter
            : shape.TransformCenter;
        var transformCenterEntity = patch.TransformCenterSpecified
            ? patch.TransformCenterEntity
            : shape.TransformCenterEntity;
        var transformRotationMode = patch.TransformRotationMode !=
                                    PictoActTransformRotationMode.Unspecified
            ? patch.TransformRotationMode
            : shape.TransformRotationMode;
        var transformRotationTarget = patch.TransformRotationSpecified
            ? patch.TransformRotationTarget
            : shape.TransformRotationTarget;
        var transformRotationTargetEntity = patch.TransformRotationSpecified
            ? patch.TransformRotationTargetEntity
            : shape.TransformRotationTargetEntity;
        var transformRotation = transformRotationMode switch
        {
            PictoActTransformRotationMode.Fixed => patch.TransformRotationSpecified
                ? patch.TransformRotation
                : shape.TransformRotation,
            PictoActTransformRotationMode.Target when transformRotationTarget.HasValue =>
                DirectionTo(transformCenter ?? Vector3.Zero, transformRotationTarget.Value),
            PictoActTransformRotationMode.Default when transformCenterEntity is null => null,
            _ => shape.TransformRotation ?? MathF.PI,
        };
        var keepX = patch.KeepX ?? shape.KeepX;
        var keepY = patch.KeepY ?? shape.KeepY;
        var (position, angle) = ResolveTransform(
            sourcePosition,
            sourceAngle,
            transformCenter,
            transformRotation,
            keepX,
            keepY);
        var polygon = shape.SourcePolygon?
            .Select(point => ResolveTransform(
                point,
                MathF.PI,
                transformCenter,
                transformRotation,
                keepX,
                keepY).Position)
            .ToArray();
        var scaleExpression = patch.ScaleExpression ?? shape.ScaleExpression;
        var scaleIsCylindrical = patch.ScaleExpression is not null
            ? patch.ScaleIsCylindrical
            : shape.ScaleIsCylindrical;
        var scale = scaleExpression is not null
            ? PictoActCoordinates.ParseScale(
                scaleExpression,
                scaleIsCylindrical,
                TargetDistances(sourcePosition, sourceTarget))
            : (Vector3?)null;
        return shape with
        {
            SourcePosition = sourcePosition,
            SourcePositionEntity = sourcePositionEntity,
            SourceTarget = sourceTarget,
            SourceTargetEntity = sourceTargetEntity,
            Position = position,
            PrimaryScale = MathF.Abs(scale?.X ?? shape.PrimaryScale),
            SecondaryScale = MathF.Abs(scale?.Y ?? shape.SecondaryScale),
            TertiaryScale = MathF.Abs(scale?.Z ?? shape.TertiaryScale),
            SourceAngle = sourceAngle,
            Angle = angle,
            Pitch = patch.Pitch ?? shape.Pitch,
            Yaw = patch.Yaw ?? shape.Yaw,
            Color = patch.Color ?? shape.Color,
            HasExplicitColor = patch.Color.HasValue || shape.HasExplicitColor,
            TransformCenter = transformCenter,
            TransformCenterEntity = transformCenterEntity,
            TransformRotation = transformRotation,
            TransformRotationMode = transformRotationMode,
            TransformRotationTarget = transformRotationTarget,
            TransformRotationTargetEntity = transformRotationTargetEntity,
            KeepX = keepX,
            KeepY = keepY,
            ScaleExpression = scaleExpression,
            ScaleIsCylindrical = scaleIsCylindrical,
            Polygon = polygon,
        };
    }

    internal static PictoActShape RefreshDynamicShape(
        PictoActShape shape,
        Func<string, Vector3?> positionResolver,
        Func<string, float?> headingResolver)
    {
        if (!shape.RequiresDynamicRefresh)
        {
            return shape;
        }

        var sourcePosition = shape.SourcePositionEntity is not null
            ? ResolveDynamicValue(
                shape.SourcePositionEntity,
                shape.SourcePosition,
                positionResolver)
            : shape.SourcePosition;
        var sourceTarget = shape.SourceTargetEntity is not null
            ? ResolveDynamicValue(
                shape.SourceTargetEntity,
                shape.SourceTarget ?? Vector3.Zero,
                positionResolver)
            : shape.SourceTarget;
        var transformCenter = shape.TransformCenterEntity is not null
            ? ResolveDynamicValue(
                shape.TransformCenterEntity,
                shape.TransformCenter ?? Vector3.Zero,
                positionResolver)
            : shape.TransformCenter;
        var transformRotationTarget = shape.TransformRotationTargetEntity is not null
            ? ResolveDynamicValue(
                shape.TransformRotationTargetEntity,
                shape.TransformRotationTarget ?? Vector3.Zero,
                positionResolver)
            : shape.TransformRotationTarget;
        var transformRotation = shape.TransformRotationMode switch
        {
            PictoActTransformRotationMode.Default when shape.TransformCenterEntity is not null =>
                headingResolver(shape.TransformCenterEntity) ?? shape.TransformRotation ?? MathF.PI,
            PictoActTransformRotationMode.Default => null,
            PictoActTransformRotationMode.Target when transformRotationTarget.HasValue =>
                DirectionTo(transformCenter ?? Vector3.Zero, transformRotationTarget.Value),
            _ => shape.TransformRotation,
        };
        var sourceAngle = sourceTarget.HasValue
            ? DirectionTo(sourcePosition, sourceTarget.Value)
            : shape.SourceAngle;
        var (position, angle) = ResolveTransform(
            sourcePosition,
            sourceAngle,
            transformCenter,
            transformRotation,
            shape.KeepX,
            shape.KeepY);
        var scale = shape.ScaleExpression is not null
            ? PictoActCoordinates.ParseScale(
                shape.ScaleExpression,
                shape.ScaleIsCylindrical,
                TargetDistances(sourcePosition, sourceTarget))
            : new Vector3(shape.PrimaryScale, shape.SecondaryScale, shape.TertiaryScale);
        var polygon = shape.SourcePolygon?
            .Select(point => ResolveTransform(
                point,
                MathF.PI,
                transformCenter,
                transformRotation,
                shape.KeepX,
                shape.KeepY).Position)
            .ToArray();

        return shape with
        {
            SourcePosition = sourcePosition,
            SourceTarget = sourceTarget,
            SourceAngle = sourceAngle,
            TransformCenter = transformCenter,
            TransformRotation = transformRotation,
            TransformRotationTarget = transformRotationTarget,
            Position = position,
            Angle = angle,
            PrimaryScale = scale.X,
            SecondaryScale = scale.Y,
            TertiaryScale = scale.Z,
            Polygon = polygon,
        };
    }

    private static Vector3 ResolveDynamicValue(
        string entityReference,
        Vector3 previousValue,
        Func<string, Vector3?> resolver)
        => resolver(entityReference) ?? previousValue;

    internal static bool HasEquivalentRenderState(PictoActShape first, PictoActShape second)
        => first.Position == second.Position &&
           first.PrimaryScale == second.PrimaryScale &&
           first.SecondaryScale == second.SecondaryScale &&
           first.TertiaryScale == second.TertiaryScale &&
           first.Angle == second.Angle &&
           first.Pitch == second.Pitch &&
           first.Yaw == second.Yaw &&
           PolygonEquals(first.Polygon, second.Polygon);

    private static bool PolygonEquals(
        IReadOnlyList<Vector3>? first,
        IReadOnlyList<Vector3>? second)
    {
        if (ReferenceEquals(first, second))
        {
            return true;
        }

        return first is not null && second is not null && first.SequenceEqual(second);
    }

    internal static (Vector3 Position, float Angle) ResolveTransform(
        Vector3 sourcePosition,
        float sourceAngle,
        Vector3? transformCenter,
        float? transformRotation,
        bool keepX,
        bool keepY)
    {
        if (transformCenter is null && transformRotation is null && keepX && keepY)
        {
            return (sourcePosition, sourceAngle);
        }

        var center = transformCenter ?? Vector3.Zero;
        var rotation = transformRotation ?? MathF.PI;
        var sourceX = sourcePosition.X * (keepX ? 1 : -1);
        var sourceY = sourcePosition.Z * (keepY ? 1 : -1);
        var sin = MathF.Sin(rotation);
        var cos = MathF.Cos(rotation);
        var transformed = new Vector3(
            -sourceX * cos - sourceY * sin + center.X,
            sourcePosition.Y + center.Y,
            sourceX * sin - sourceY * cos + center.Z);
        var angle = sourceAngle;
        if (!keepX)
        {
            angle *= -1;
        }

        if (!keepY)
        {
            angle = MathF.PI - angle;
        }

        return (transformed, angle + rotation - MathF.PI);
    }

    internal static (float Ground, float Spatial)? TargetDistances(Vector3 source, Vector3? target)
        => target is { } value
            ? (
                Vector2.Distance(
                    new Vector2(source.X, source.Z),
                    new Vector2(value.X, value.Z)),
                Vector3.Distance(source, value))
            : null;

    internal static float DirectionTo(Vector3 source, Vector3 target)
        => MathF.Atan2(target.X - source.X, target.Z - source.Z);
}
