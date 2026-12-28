using System.Numerics;
using System.Text.RegularExpressions;

namespace TigerACT.Overlay;

internal sealed record PictoActOverlayCommand(
    string? Tag,
    Regex? Regex,
    PictoActOverlayAction Action,
    PictoActShape? Shape,
    PictoActShapePatch? Patch)
{
    internal DateTimeOffset ExecuteAt { get; init; } = DateTimeOffset.UtcNow;

    internal PictoActRemovalScope RemovalScope { get; init; } = PictoActRemovalScope.All;

    internal bool Remove => Action == PictoActOverlayAction.Remove;

    internal bool Change => Action == PictoActOverlayAction.Change;
}

internal enum PictoActRemovalScope
{
    Static,
    Actor,
    All,
}

internal enum PictoActOverlayAction
{
    Create,
    Change,
    Remove,
}

internal sealed record PictoActShapePatch(
    Vector3? Position,
    Vector3? Target,
    bool TargetSpecified,
    string? ScaleExpression,
    bool ScaleIsCylindrical,
    float? Angle,
    float? Pitch,
    float? Yaw,
    Vector4? Color,
    Vector3? TransformCenter,
    bool TransformCenterSpecified,
    float? TransformRotation,
    bool TransformRotationSpecified,
    Vector3? TransformRotationTarget,
    bool? KeepX,
    bool? KeepY)
{
    internal string? PositionEntity { get; init; }

    internal string? TargetEntity { get; init; }

    internal string? TransformCenterEntity { get; init; }

    internal PictoActTransformRotationMode TransformRotationMode { get; init; }

    internal string? TransformRotationTargetEntity { get; init; }
}

internal sealed record PictoActTransform(
    Vector3? Center,
    bool CenterSpecified,
    float? Rotation,
    bool RotationSpecified,
    Vector3? RotationTarget,
    bool? KeepX,
    bool? KeepY)
{
    internal string? CenterEntity { get; init; }

    internal PictoActTransformRotationMode RotationMode { get; init; }

    internal string? RotationTargetEntity { get; init; }
}

internal sealed record PictoActShape(
    string VfxPath,
    PictoActShapeKind Kind,
    Vector3 Position,
    float PrimaryScale,
    float SecondaryScale,
    float Angle,
    float Pitch,
    float Yaw,
    float FanRadians,
    Vector4 Color,
    bool HasExplicitColor,
    DateTimeOffset StartsAt,
    DateTimeOffset ExpiresAt,
    float TertiaryScale,
    Vector3 SourcePosition,
    Vector3? SourceTarget,
    float SourceAngle,
    Vector3? TransformCenter,
    float? TransformRotation,
    bool KeepX,
    bool KeepY,
    IReadOnlyList<Vector3>? SourcePolygon,
    IReadOnlyList<Vector3>? Polygon)
{
    internal static readonly Vector4 DefaultColor = new(1f, 0.82f, 0.18f, 0.85f);

    internal string? SourcePositionEntity { get; init; }

    internal string? SourceTargetEntity { get; init; }

    internal string? TransformCenterEntity { get; init; }

    internal PictoActTransformRotationMode TransformRotationMode { get; init; }

    internal Vector3? TransformRotationTarget { get; init; }

    internal string? TransformRotationTargetEntity { get; init; }

    internal string? ScaleExpression { get; init; }

    internal bool ScaleIsCylindrical { get; init; }

    internal bool RequiresDynamicRefresh =>
        SourcePositionEntity is not null ||
        SourceTargetEntity is not null ||
        TransformCenterEntity is not null ||
        TransformRotationTargetEntity is not null;
}

internal sealed record PictoActCoordinateArg(Vector3 Value, string? EntityReference);

// One object-table entry with only the fields PictoACT entity selectors read.
// Position and the target's ground distance use Dalamud axes (X/Z ground, Y height).
internal readonly record struct PictoActEntity(
    uint EntityId,
    Vector3 Position,
    float Heading,
    byte ObjectKind,
    uint ClassJob,
    uint CurrentHp,
    uint OwnerId,
    uint TargetId);

// Override axes are named after Triggernometry's ACT axes: x/y ground and z height.
internal sealed record PictoActEntitySelector(
    string? ReferenceEntity,
    Vector3 ReferencePoint,
    PictoActEntitySelectMode Mode,
    PictoActEntitySelectType? Type,
    int Index,
    float? OverrideX,
    float? OverrideGroundY,
    float? OverrideHeight);

internal enum PictoActEntitySelectMode
{
    Direct,
    Target,
    Near,
    Far,
}

internal enum PictoActEntitySelectType
{
    Player,
    Tank,
    Healer,
    NonTank,
    Dps,
    Enemy,
}

internal enum PictoActJobRole
{
    None,
    Tank,
    Healer,
    Dps,
}

internal enum PictoActTransformRotationMode
{
    Unspecified,
    Default,
    Fixed,
    Target,
}

internal enum PictoActShapeKind
{
    Circle,
    Rectangle,
    BidirectionalRectangle,
    Fan,
    Polygon,
    NativeOnly,
}

internal sealed class StoredPictoActShape(string semanticTag, PictoActShape shape)
{
    internal string SemanticTag { get; } = semanticTag;

    internal PictoActShape Shape { get; set; } = shape;

    internal List<nint> NativeHandles { get; } = [];

    internal IReadOnlyList<PictoActShape>? NativeShapes { get; set; }

    internal bool NativeDirty { get; set; }

    internal bool NativeCreationFailed { get; set; }

    internal bool DynamicRefreshFailed { get; set; }
}
