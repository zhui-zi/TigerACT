using System.Globalization;
using System.Numerics;
using static TigerACT.Overlay.PictoActCoordinates;

namespace TigerACT.Overlay;

internal static class PictoActEntityResolver
{
    // Dalamud ObjectKind values, which match ACT's combatant Type for Pc and BattleNpc.
    private const byte PlayerObjectKind = 1;
    private const byte BattleNpcObjectKind = 2;

    internal static (Vector3 Position, float Heading)? ResolveEntityState(
        string value,
        IEnumerable<PictoActEntity> entities)
    {
        if (TryParseEntitySelector(value, out var selector))
        {
            if (SelectEntity(selector, entities) is not { } selected)
            {
                return null;
            }

            // Axis overrides replace the chosen entity's coordinates only after selection;
            // Near/Far ranking still measures from the unmodified reference point.
            return (
                new Vector3(
                    selector.OverrideX ?? selected.Position.X,
                    selector.OverrideHeight ?? selected.Position.Y,
                    selector.OverrideGroundY ?? selected.Position.Z),
                selected.Heading);
        }

        return FindEntity(value, entities) is { } entity
            ? (entity.Position, entity.Heading)
            : null;
    }

    private static PictoActEntity? FindEntity(string value, IEnumerable<PictoActEntity> entities)
    {
        var candidates = new HashSet<uint>();
        var normalized = value.Trim();
        if (uint.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decimalId))
        {
            candidates.Add(decimalId);
        }

        var hexadecimal = normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? normalized[2..]
            : normalized;
        if (uint.TryParse(hexadecimal, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexId))
        {
            // Trigger resources use both decimal entity IDs and ACT-style hexadecimal IDs.
            candidates.Add(hexId);
        }

        foreach (var entity in entities)
        {
            if (candidates.Contains(entity.EntityId))
            {
                return entity;
            }
        }

        return null;
    }

    private static PictoActEntity? FindEntity(uint entityId, IEnumerable<PictoActEntity> entities)
    {
        if (!IsSelectableEntityId(entityId))
        {
            return null;
        }

        foreach (var entity in entities)
        {
            if (entity.EntityId == entityId)
            {
                return entity;
            }
        }

        return null;
    }

    private static PictoActEntity? SelectEntity(
        PictoActEntitySelector selector,
        IEnumerable<PictoActEntity> entities)
    {
        PictoActEntity? source = null;
        if (selector.ReferenceEntity is { } reference)
        {
            source = FindEntity(reference, entities);
            if (source is null)
            {
                return null;
            }
        }

        switch (selector.Mode)
        {
            case PictoActEntitySelectMode.Direct:
                return source;
            case PictoActEntitySelectMode.Target:
                return source is { } targeter
                    ? FindEntity(targeter.TargetId, entities)
                    : null;
        }

        // Triggernometry ranks on the ground plane from the reference entity's live
        // position, or from an absolute coordinate that O/θ transforms do not affect.
        var origin = source?.Position ?? selector.ReferencePoint;
        var excludedId = source?.EntityId;
        var eligible = entities
            .Where(entity =>
                IsSelectableEntityId(entity.EntityId) &&
                entity.EntityId != excludedId &&
                entity.CurrentHp > 0 &&
                MatchesSelectType(entity, selector.Type))
            // Actor transitions can briefly duplicate one object-table entry; upstream's
            // entity map collapses those, so one actor must not occupy two ranks here.
            .DistinctBy(entity => entity.EntityId)
            .Select(entity => (
                Entity: entity,
                DistanceSquared: Vector2.DistanceSquared(
                    new Vector2(entity.Position.X, entity.Position.Z),
                    new Vector2(origin.X, origin.Z))));
        var ordered = selector.Mode == PictoActEntitySelectMode.Near
            ? eligible.OrderBy(pair => pair.DistanceSquared).ThenBy(pair => pair.Entity.EntityId)
            : eligible.OrderByDescending(pair => pair.DistanceSquared).ThenBy(pair => pair.Entity.EntityId);
        return ordered
            .Skip(selector.Index - 1)
            .Select(pair => (PictoActEntity?)pair.Entity)
            .FirstOrDefault();
    }

    private static bool MatchesSelectType(PictoActEntity entity, PictoActEntitySelectType? type)
    {
        var role = JobRole(entity.ClassJob);
        return type switch
        {
            PictoActEntitySelectType.Player => entity.ObjectKind == PlayerObjectKind,
            PictoActEntitySelectType.Tank => role == PictoActJobRole.Tank,
            PictoActEntitySelectType.Healer => role == PictoActJobRole.Healer,
            PictoActEntitySelectType.NonTank =>
                entity.ObjectKind == PlayerObjectKind && role != PictoActJobRole.Tank,
            PictoActEntitySelectType.Dps => role == PictoActJobRole.Dps,
            // ACT reports an unowned actor's owner as 0, while the client keeps the
            // invalid-ID sentinel; both mean the BattleNpc is not a pet or summon.
            PictoActEntitySelectType.Enemy =>
                entity.ObjectKind == BattleNpcObjectKind &&
                entity.OwnerId is 0 or InvalidEntityId,
            _ => false,
        };
    }

    // Mirrors Triggernometry 2.2.1.0 JobList roles, including its placeholder jobs 44/45,
    // so Tank/Healer/DPS selectors classify the same actors as the upstream plugin.
    private static PictoActJobRole JobRole(uint classJob)
        => classJob switch
        {
            1 or 3 or 19 or 21 or 32 or 37 or 44 => PictoActJobRole.Tank,
            6 or 24 or 28 or 33 or 40 => PictoActJobRole.Healer,
            2 or 4 or 5 or 7 or 20 or 22 or 23 or 25 or 26 or 27 or 29 or 30 or 31 or
                34 or 35 or 36 or 38 or 39 or 41 or 42 or 43 or 45 => PictoActJobRole.Dps,
            _ => PictoActJobRole.None,
        };

    private static bool IsSelectableEntityId(uint entityId)
        => entityId is not 0 and not InvalidEntityId;
}
