using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using static TigerACT.Overlay.PictoActCoordinates;
using static TigerACT.Overlay.PictoActExpressions;
using static TigerACT.Overlay.PictoActTransforms;

namespace TigerACT.Overlay;

internal static partial class PictoActCommandParser
{
    internal static IReadOnlyList<PictoActOverlayCommand> Parse(
        string payload,
        Func<string, Vector3?>? entityResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        if (payload.Length > 32_768)
        {
            throw new InvalidDataException("PictoACT payload exceeds 32768 characters.");
        }

        var commands = new List<PictoActOverlayCommand>();
        foreach (var segment in CommandSeparator().Split(payload))
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                continue;
            }

            var values = ParseFields(segment);
            var tag = Optional(values, "Tag");
            if (tag?.Length > 128)
            {
                throw new InvalidDataException("PictoACT Tag exceeds 128 characters.");
            }

            var regexText = Optional(values, "Regex");
            if (regexText?.Length > 512)
            {
                throw new InvalidDataException("PictoACT Regex exceeds 512 characters.");
            }

            var action = values.GetValueOrDefault("Action", "Create").Trim();
            var regex = ParseRegex(regexText);
            if (string.Equals(action, "Remove", StringComparison.OrdinalIgnoreCase))
            {
                commands.Add(new PictoActOverlayCommand(
                    tag,
                    regex,
                    PictoActOverlayAction.Remove,
                    null,
                    null)
                {
                    ExecuteAt = ParseExecuteAt(values),
                    RemovalScope = ParseRemovalScope(values),
                });
                continue;
            }

            if (string.Equals(action, "Change", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(action, "Modify", StringComparison.OrdinalIgnoreCase))
            {
                commands.Add(new PictoActOverlayCommand(
                    tag,
                    regex,
                    PictoActOverlayAction.Change,
                    null,
                    ParsePatch(values, entityResolver))
                {
                    ExecuteAt = ParseExecuteAt(values),
                });
                continue;
            }

            if (string.Equals(action, "ExaFlare", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(action, "地火", StringComparison.OrdinalIgnoreCase))
            {
                commands.AddRange(ParseExaFlare(values, tag, entityResolver));
                continue;
            }

            if (string.Equals(action, "Triangulate", StringComparison.OrdinalIgnoreCase) ||
                action is "△" or "Δ" or "∆")
            {
                commands.Add(ParsePolygon(values, tag, entityResolver));
                continue;
            }

            if (!string.Equals(action, "Create", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"PictoACT action '{action}' is unsupported.");
            }

            commands.Add(ParseCreate(values, tag, entityResolver));
        }

        return commands.Count > 0
            ? commands
            : throw new InvalidDataException("PictoACT payload contains no commands.");
    }

    private static PictoActOverlayCommand ParsePolygon(
        IReadOnlyDictionary<string, string> values,
        string? tag,
        Func<string, Vector3?>? entityResolver)
    {
        var rawPoints = Required(values, "Points")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rawPoints.Length is < 3 or > 256)
        {
            throw new InvalidDataException("PictoACT polygon requires 3-256 points.");
        }

        var sourcePoints = rawPoints
            .Select(point => ParseVector3(point, "Points", entityResolver))
            .ToList();
        for (var index = 2; index < sourcePoints.Count - 1; index++)
        {
            if (Vector3.DistanceSquared(sourcePoints[0], sourcePoints[index]) > 0.0001f)
            {
                continue;
            }

            // Some resources append one Delaunay seed after explicitly closing the
            // boundary. The renderer needs only the ordered boundary vertices.
            sourcePoints.RemoveRange(index, sourcePoints.Count - index);
            break;
        }

        if (sourcePoints.Count < 3)
        {
            throw new InvalidDataException("PictoACT polygon boundary has fewer than three points.");
        }

        var transform = ParseTransform(values, entityResolver);
        var transformed = sourcePoints
            .Select(point => ResolveTransform(
                point,
                MathF.PI,
                transform.Center,
                transform.Rotation,
                transform.KeepX ?? true,
                transform.KeepY ?? true).Position)
            .ToArray();
        var colorText = Optional(values, "Color");
        var color = ParseColor(colorText);
        var delay = ParseDelay(values);
        var duration = ParseDuration(values);

        var startsAt = DateTimeOffset.UtcNow.AddSeconds(delay);
        return new PictoActOverlayCommand(
            tag,
            null,
            PictoActOverlayAction.Create,
            new PictoActShape(
                string.Empty,
                PictoActShapeKind.Polygon,
                transformed[0],
                1,
                1,
                0,
                0,
                0,
                0,
                color,
                colorText is not null,
                startsAt,
                // Upstream Triangulate treats an omitted or zero duration as persistent,
                // unlike ordinary Create where an explicit t: 0 removes immediately.
                duration is > 0 ? startsAt.AddSeconds(duration.Value) : DateTimeOffset.MaxValue,
                1,
                sourcePoints[0],
                null,
                0,
                transform.Center,
                transform.Rotation,
                transform.KeepX ?? true,
                transform.KeepY ?? true,
                sourcePoints,
                transformed)
            {
                TransformCenterEntity = transform.CenterEntity,
                TransformRotationMode = transform.RotationMode ==
                                        PictoActTransformRotationMode.Unspecified
                    ? PictoActTransformRotationMode.Default
                    : transform.RotationMode,
                TransformRotationTarget = transform.RotationTarget,
                TransformRotationTargetEntity = transform.RotationTargetEntity,
            },
            null)
        {
            ExecuteAt = startsAt,
        };
    }

    private static PictoActOverlayCommand ParseCreate(
        IReadOnlyDictionary<string, string> values,
        string? tag,
        Func<string, Vector3?>? entityResolver)
    {
        var (vfxPath, kind, fanRadians) = ParseVfx(values);
        var sourcePositionArg = ParseCoordinateArg(
            values.GetValueOrDefault("Pos", "0, 0, 0"),
            "Pos",
            entityResolver);
        var sourceTargetArg = Optional(values, "Target") is { } target
            ? ParseCoordinateArg(target, "Target", entityResolver)
            : null;
        var sourcePosition = sourcePositionArg.Value;
        var sourceTarget = sourceTargetArg?.Value;
        if (sourceTargetArg is not null &&
            (Optional(values, "Angle") is not null || Optional(values, "Angle3D") is not null))
        {
            throw new InvalidDataException(
                "PictoACT Target and Angle/Angle3D cannot both be set.");
        }
        var (scaleExpression, scaleIsCylindrical) = GetScaleExpression(values);
        var scale = ParseScale(
            scaleExpression ?? "1",
            scaleIsCylindrical,
            TargetDistances(sourcePosition, sourceTarget));
        var colorText = Optional(values, "Color");
        var color = ParseColor(colorText);
        var duration = ParseDuration(values);

        var delay = ParseDelay(values);
        var sourceAngles = ParseAngles(values, sourceTargetArg is not null
            ? DirectionTo(sourcePosition, sourceTargetArg.Value)
            : MathF.PI);
        var transform = ParseTransform(values, entityResolver);
        var transformRotationMode = transform.RotationMode ==
                                    PictoActTransformRotationMode.Unspecified
            ? PictoActTransformRotationMode.Default
            : transform.RotationMode;
        if (transformRotationMode == PictoActTransformRotationMode.Target &&
            transform.Center is null)
        {
            throw new InvalidDataException(
                "PictoACT θ as a coordinate or entity requires O/Center.");
        }

        var (position, transformedAngle) = ResolveTransform(
            sourcePosition,
            sourceAngles.X,
            transform.Center,
            transform.Rotation,
            transform.KeepX ?? true,
            transform.KeepY ?? true);
        var startsAt = DateTimeOffset.UtcNow.AddSeconds(delay);
        return new PictoActOverlayCommand(
            tag,
            null,
            PictoActOverlayAction.Create,
            new PictoActShape(
                vfxPath,
                kind,
                position,
                scale.X,
                scale.Y,
                transformedAngle,
                sourceAngles.Y,
                sourceAngles.Z,
                fanRadians,
                color,
                colorText is not null,
                startsAt,
                duration.HasValue ? startsAt.AddSeconds(duration.Value) : DateTimeOffset.MaxValue,
                scale.Z,
                sourcePosition,
                sourceTarget,
                sourceAngles.X,
                transform.Center,
                transform.Rotation,
                transform.KeepX ?? true,
                transform.KeepY ?? true,
                null,
                null)
            {
                SourcePositionEntity = sourcePositionArg.EntityReference,
                SourceTargetEntity = sourceTargetArg?.EntityReference,
                TransformCenterEntity = transform.CenterEntity,
                TransformRotationMode = transformRotationMode,
                TransformRotationTarget = transform.RotationTarget,
                TransformRotationTargetEntity = transform.RotationTargetEntity,
                ScaleExpression = scaleExpression ?? "1",
                ScaleIsCylindrical = scaleIsCylindrical,
            },
            null)
        {
            ExecuteAt = startsAt,
        };
    }

    private static IReadOnlyList<PictoActOverlayCommand> ParseExaFlare(
        IReadOnlyDictionary<string, string> values,
        string? tag,
        Func<string, Vector3?>? entityResolver)
    {
        var countValue = ParseSingle(
            TryGetAny(values, out var rawCount, "n", "count")
                ? rawCount
                : throw new InvalidDataException("PictoACT ExaFlare requires 'n'."),
            "n");
        var count = checked((int)countValue);
        if (countValue != count || count is <= 0 or > 128)
        {
            throw new InvalidDataException("PictoACT ExaFlare n must be an integer from 1-128.");
        }

        var deltaTime = ParseSingle(Required(values, "dt"), "dt");
        var initialIndex = Optional(values, "n0") is { } rawInitialIndex
            ? ParseSingle(rawInitialIndex, "n0")
            : 0;
        var initialDelay = TryGetAny(values, out var rawInitialDelay, "Delay0")
            ? ParseSingle(rawInitialDelay, "Delay0")
            : 0;
        var outerDelay = Optional(values, "Delay") is { } rawOuterDelay
            ? ParseSingle(rawOuterDelay, "Delay")
            : 0;
        var basePosition = Optional(values, "Pos") is { } rawPosition
            ? ParseVector3(rawPosition, "Pos", entityResolver)
            : Vector3.Zero;
        var deltaPosition = TryGetAny(values, out var rawDeltaPosition, "dPos")
            ? ParseVector3(rawDeltaPosition, "dPos", entityResolver)
            : Vector3.Zero;
        var deltaRotation = TryGetAny(values, out var rawDeltaRotation, "dθ", "dTheta")
            ? ParseSingle(rawDeltaRotation, "dTheta")
            : (float?)null;
        var baseRotation = TryGetAny(values, out var rawBaseRotation, "θ", "Theta")
            ? ParseSingle(rawBaseRotation, "Theta")
            : -MathF.PI;
        var duration = ParseSingle(
            TryGetAny(values, out var rawDuration, "Time", "t")
                ? rawDuration
                : throw new InvalidDataException("PictoACT ExaFlare requires 't'."),
            "t");

        var commands = new List<PictoActOverlayCommand>(count);
        for (var step = 0; step < count; step++)
        {
            var index = initialIndex + step;
            var stepDelay = outerDelay + initialDelay + step * deltaTime;
            var stepDuration = duration;
            if (stepDelay < 0)
            {
                stepDuration += stepDelay;
                stepDelay = 0;
            }

            if (stepDuration < 0)
            {
                continue;
            }

            var expanded = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase)
            {
                ["Action"] = "Create",
                ["Delay"] = stepDelay.ToString("R", CultureInfo.InvariantCulture),
                ["t"] = stepDuration.ToString("R", CultureInfo.InvariantCulture),
                ["Pos"] = FormatVector3(basePosition + deltaPosition * index),
            };
            if (deltaRotation.HasValue)
            {
                expanded["θ"] = (baseRotation + deltaRotation.Value * index)
                    .ToString("R", CultureInfo.InvariantCulture);
            }

            commands.Add(ParseCreate(expanded, tag, entityResolver));
        }

        return commands;
    }

    private static Regex? ParseRegex(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? null
            : new Regex(
                value,
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(100));

    private static float? ParseDuration(IReadOnlyDictionary<string, string> values)
    {
        if (!TryGetAny(values, out var value, "Time", "t"))
        {
            return null;
        }

        var duration = ParseSingle(value, "t");
        return duration is >= 0 and <= 3600
            ? duration
            : throw new InvalidDataException("PictoACT duration is outside 0-3600 seconds.");
    }

    private static float ParseDelay(IReadOnlyDictionary<string, string> values)
    {
        var delay = ParseSingle(values.GetValueOrDefault("Delay", "0"), "Delay");
        return delay <= 3600
            ? Math.Max(0, delay)
            : throw new InvalidDataException("PictoACT delay is outside 0-3600 seconds.");
    }

    private static DateTimeOffset ParseExecuteAt(IReadOnlyDictionary<string, string> values)
        => DateTimeOffset.UtcNow.AddSeconds(ParseDelay(values));

    private static PictoActRemovalScope ParseRemovalScope(
        IReadOnlyDictionary<string, string> values)
        => values.GetValueOrDefault("Type", "All").Trim().ToLowerInvariant() switch
        {
            "" or "all" => PictoActRemovalScope.All,
            "static" or "staticvfx" => PictoActRemovalScope.Static,
            "actor" or "actorvfx" => PictoActRemovalScope.Actor,
            var value => throw new InvalidDataException(
                $"PictoACT Remove VFX type '{value}' is invalid."),
        };

    private static PictoActShapePatch ParsePatch(
        IReadOnlyDictionary<string, string> values,
        Func<string, Vector3?>? entityResolver)
    {
        var transform = ParseTransform(values, entityResolver);
        var (scaleExpression, scaleIsCylindrical) = GetScaleExpression(values);
        var angles = Optional(values, "Angle3D") is { } angle3D
            ? ParseAngle3D(angle3D)
            : (Vector3?)null;
        var targetSpecified = values.ContainsKey("Target");
        var targetArg = Optional(values, "Target") is { } targetText &&
                        !string.Equals(targetText, "clear", StringComparison.OrdinalIgnoreCase)
            ? ParseCoordinateArg(targetText, "Target", entityResolver)
            : null;
        if (targetSpecified && (angles.HasValue || values.ContainsKey("Angle")))
        {
            throw new InvalidDataException(
                "PictoACT Target and Angle/Angle3D cannot both be set.");
        }

        var positionArg = Optional(values, "Pos") is { } position
            ? ParseCoordinateArg(position, "Pos", entityResolver)
            : null;
        return new PictoActShapePatch(
            positionArg?.Value,
            targetArg?.Value,
            targetSpecified,
            scaleExpression,
            scaleIsCylindrical,
            angles?.X ?? (Optional(values, "Angle") is { } angle
                ? ParseSingle(angle, "Angle")
                : null),
            angles?.Y,
            angles?.Z,
            Optional(values, "Color") is { } color
                ? ParseColor(color)
                : null,
            transform.Center,
            transform.CenterSpecified,
            transform.Rotation,
            transform.RotationSpecified,
            transform.RotationTarget,
            transform.KeepX,
            transform.KeepY)
        {
            PositionEntity = positionArg?.EntityReference,
            TargetEntity = targetArg?.EntityReference,
            TransformCenterEntity = transform.CenterEntity,
            TransformRotationMode = transform.RotationMode,
            TransformRotationTargetEntity = transform.RotationTargetEntity,
        };
    }

    private static PictoActTransform ParseTransform(
        IReadOnlyDictionary<string, string> values,
        Func<string, Vector3?>? entityResolver)
    {
        var centerSpecified = TryGetAny(values, out var centerText, "O", "Center");
        var rotationSpecified = TryGetAny(values, out var rotationText, "θ", "Theta");
        var centerArg = centerSpecified &&
                        !string.Equals(centerText, "clear", StringComparison.OrdinalIgnoreCase)
            ? ParseCoordinateArg(centerText, "Center", entityResolver)
            : null;
        var center = centerArg?.Value;
        var directionFields = values
            .Select(pair => (Pair: pair, Match: DirectionField().Match(pair.Key)))
            .Where(candidate => candidate.Match.Success)
            .ToArray();
        if (directionFields.Length > 1)
        {
            throw new InvalidDataException("PictoACT accepts only one Dir field per command.");
        }

        var directionField = directionFields.FirstOrDefault();
        if (rotationSpecified && directionFields.Length == 1)
        {
            throw new InvalidDataException("PictoACT θ and Dir fields cannot both be set.");
        }

        float? rotation = null;
        Vector3? rotationTarget = null;
        string? rotationTargetEntity = null;
        var rotationMode = PictoActTransformRotationMode.Unspecified;
        if (rotationSpecified &&
            !string.Equals(rotationText.Trim(), "clear", StringComparison.OrdinalIgnoreCase))
        {
            (rotation, rotationTarget, rotationTargetEntity, rotationMode) = ParseRotation(
                rotationText,
                center ?? Vector3.Zero,
                entityResolver);
        }
        else if (rotationSpecified)
        {
            rotationMode = PictoActTransformRotationMode.Default;
        }
        else if (directionFields.Length == 1)
        {
            var divisions = int.Parse(
                directionField.Match.Groups["divisions"].Value,
                CultureInfo.InvariantCulture);
            if (divisions is 0 or > 360)
            {
                throw new InvalidDataException("PictoACT Dir divisions must be from 1-360.");
            }

            var directionIndex = ParseSingle(
                directionField.Pair.Value,
                directionField.Pair.Key);
            if (directionField.Match.Groups["negative"].Success)
            {
                // PictoACT's DirN form addresses the half-step between two normal
                // direction indices; it is not a negative division count.
                directionIndex += 0.5f;
            }

            directionIndex = ((directionIndex % divisions) + divisions) % divisions;
            rotation = directionIndex / divisions * MathF.Tau - MathF.PI;
            rotationSpecified = true;
            rotationMode = PictoActTransformRotationMode.Fixed;
        }

        return new PictoActTransform(
            center,
            centerSpecified,
            rotation,
            rotationSpecified,
            rotationTarget,
            TryGetAny(values, out var keepX, "+X", "KeepX")
                ? ParseBoolean(keepX, "KeepX")
                : null,
            TryGetAny(values, out var keepY, "+Y", "KeepY")
                ? ParseBoolean(keepY, "KeepY")
                : null)
        {
            CenterEntity = centerArg?.EntityReference,
            RotationMode = rotationMode,
            RotationTargetEntity = rotationTargetEntity,
        };
    }

    private static (
        float Rotation,
        Vector3? Target,
        string? TargetEntity,
        PictoActTransformRotationMode Mode) ParseRotation(
        string value,
        Vector3 center,
        Func<string, Vector3?>? entityResolver)
    {
        var normalized = value.Trim();
        if (TryParseEntityReference(normalized, out var entityReference))
        {
            // Legacy PictoACT overloads θ with an entity ID to mean "face this entity".
            // Resolve it before numeric parsing so all-digit ACT IDs remain compatible too.
            var target = entityResolver?.Invoke(entityReference) ?? Vector3.Zero;
            return (
                DirectionTo(center, target),
                target,
                entityReference,
                PictoActTransformRotationMode.Target);
        }

        try
        {
            return (
                ParseSingle(value, "Theta"),
                null,
                null,
                PictoActTransformRotationMode.Fixed);
        }
        catch (InvalidDataException)
        {
            if (TryParseEntitySelector(normalized, out _))
            {
                // Since 2.2.1.0 θ parses non-angle text as a dynamic coordinate, so the
                // frame can face a selected entity such as "10ABCDEF.Target".
                var selected = entityResolver?.Invoke(normalized) ?? Vector3.Zero;
                return (
                    DirectionTo(center, selected),
                    selected,
                    normalized,
                    PictoActTransformRotationMode.Target);
            }

            // Current PictoACT accepts a world coordinate here in addition to an angle
            // expression. Angle parsing runs first because expressions can contain commas.
            var target = ParseVector3(value, "Theta", entityResolver);
            return (
                DirectionTo(center, target),
                target,
                null,
                PictoActTransformRotationMode.Target);
        }
    }

    private static bool TryGetAny(
        IReadOnlyDictionary<string, string> values,
        out string value,
        params string[] names)
    {
        foreach (var name in names)
        {
            if (values.TryGetValue(name, out value!) && !string.IsNullOrWhiteSpace(value))
            {
                value = value.Trim();
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool ParseBoolean(string value, string name)
    {
        if (bool.TryParse(value.Trim(), out var literal)) return literal;
        // Online resources leave expressions such as !00 and 0x08 & 0x8 for
        // PictoACT to evaluate after Triggernometry has expanded its variables.
        return !IsZero(ParseNumberExpression(value, name));
    }

    private static (string VfxPath, PictoActShapeKind Kind, float FanRadians) ParseVfx(
        IReadOnlyDictionary<string, string> values)
    {
        var omen = Optional(values, "Omen");
        var isOmen = omen is not null;
        var rawPath = omen ?? Required(values, "StaticVfx");
        var normalizedName = isOmen && OmenAbbreviations.TryGetValue(rawPath, out var expanded)
            ? expanded
            : rawPath;
        var vfxPath = normalizedName.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
            ? normalizedName
            : isOmen
                ? $"vfx/omen/eff/{normalizedName}.avfx"
                : throw new InvalidDataException("PictoACT StaticVfx path must end with .avfx.");
        var (kind, fanRadians) = ParseFallbackShape(rawPath);
        return (vfxPath, kind, fanRadians);
    }

    private static (PictoActShapeKind Kind, float FanRadians) ParseFallbackShape(string omen)
    {
        if (string.Equals(omen, "Circle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(omen, "general_1bf", StringComparison.OrdinalIgnoreCase))
        {
            return (PictoActShapeKind.Circle, 0);
        }

        if (string.Equals(omen, "Rect", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(omen, "general02f", StringComparison.OrdinalIgnoreCase))
        {
            return (PictoActShapeKind.Rectangle, 0);
        }

        if (string.Equals(omen, "Rect2", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(omen, "general_x02f", StringComparison.OrdinalIgnoreCase))
        {
            return (PictoActShapeKind.BidirectionalRectangle, 0);
        }

        var fanMatch = FanOmen().Match(omen);
        if (fanMatch.Success &&
            int.TryParse(
                fanMatch.Groups["degrees"].Value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var fanDegrees) &&
            fanDegrees is > 0 and <= 360)
        {
            return (PictoActShapeKind.Fan, fanDegrees * MathF.PI / 180);
        }

        return (PictoActShapeKind.NativeOnly, 0);
    }

    private static readonly IReadOnlyDictionary<string, string> OmenAbbreviations =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Rect"] = "general02f",
            ["Rect2"] = "general_x02f",
            ["Circle"] = "general_1bf",
            ["Cross"] = "n4fg_betaest_o0p",
            ["Fan15"] = "gl_fan015_0x",
            ["Fan20"] = "gl_fan020_0f",
            ["Fan30"] = "gl_fan030_1bf",
            ["Fan40"] = "z5fc_fan40_o0g",
            ["Fan45"] = "gl_fan045_1bf",
            ["Fan60"] = "gl_fan060_1bf",
            ["Fan80"] = "gl_fan80_o0g",
            ["Fan90"] = "gl_fan090_1bf",
            ["Fan100"] = "er_gl_fan100_o0v",
            ["Fan120"] = "gl_fan120_1bf",
            ["Fan130"] = "gl_fan130_0x",
            ["Fan135"] = "gl_fan135_c0g",
            ["Fan145"] = "m0501_fan145_d1",
            ["Fan150"] = "gl_fan150_1bf",
            ["Fan180"] = "gl_fan180_1bf",
            ["Fan210"] = "gl_fan210_1bf",
            ["Fan225"] = "gl_fan225_c0k1",
            ["Fan240"] = "x6d3_b1_fan240_p1",
            ["Fan270"] = "gl_fan270_0100af",
        };

    private static Dictionary<string, string> ParseFields(string segment)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in segment.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                // Upstream PictoACT treats free-form lines as annotations, so old trigger
                // packs can keep their inline descriptions without invalidating a command.
                continue;
            }

            var key = line[..separator].Trim();
            if (!result.TryAdd(key, line[(separator + 1)..].Trim()))
            {
                throw new InvalidDataException($"PictoACT key '{key}' is duplicated.");
            }
        }

        return result;
    }

    private static string? Optional(IReadOnlyDictionary<string, string> values, string name)
        => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static string Required(IReadOnlyDictionary<string, string> values, string name)
        => Optional(values, name)
           ?? throw new InvalidDataException($"PictoACT requires '{name}'.");

    private static (string? Expression, bool Cylindrical) GetScaleExpression(
        IReadOnlyDictionary<string, string> values)
    {
        var scale = Optional(values, "Scale");
        var cylindrical = Optional(values, "ScaleCyl");
        if (scale is not null && cylindrical is not null)
        {
            throw new InvalidDataException("PictoACT Scale and ScaleCyl cannot both be set.");
        }

        return (scale ?? cylindrical, cylindrical is not null);
    }

    private static Vector3 ParseAngles(
        IReadOnlyDictionary<string, string> values,
        float defaultAngle)
    {
        if (Optional(values, "Angle3D") is { } angle3D)
        {
            if (Optional(values, "Angle") is not null)
            {
                throw new InvalidDataException("PictoACT Angle and Angle3D cannot both be set.");
            }

            return ParseAngle3D(angle3D);
        }

        var angle = Optional(values, "Angle") is { } angleText
            ? ParseSingle(angleText, "Angle")
            : defaultAngle;
        if (!float.IsFinite(angle))
        {
            throw new InvalidDataException("PictoACT Angle is not finite.");
        }

        return new Vector3(angle, 0, 0);
    }

    private static Vector3 ParseAngle3D(string value)
    {
        var components = ParseNumbers(value, 1, 3, "Angle3D");
        var result = new Vector3(
            components[0],
            components.Length > 1 ? components[1] : 0,
            components.Length > 2 ? components[2] : 0);
        if (!float.IsFinite(result.X) || !float.IsFinite(result.Y) || !float.IsFinite(result.Z))
        {
            throw new InvalidDataException("PictoACT Angle3D is not finite.");
        }

        return result;
    }

    private static Vector4 ParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return PictoActShape.DefaultColor;
        }

        var colorValues = ParseNumbers(value, 3, 4, "Color");
        var color = new Vector4(
            colorValues[0],
            colorValues[1],
            colorValues[2],
            colorValues.Length > 3 ? colorValues[3] : 1f);
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) ||
            !float.IsFinite(color.Z) || !float.IsFinite(color.W) ||
            color.X is < 0 or > 32 || color.Y is < 0 or > 32 ||
            color.Z is < 0 or > 32 || color.W is < 0 or > 32)
        {
            throw new InvalidDataException("PictoACT Color is outside 0-32.");
        }

        // Values above one encode relative VFX intensity. Preserve their hue here and
        // normalize only while drawing the SDR ImGui fallback.
        return color;
    }

    [GeneratedRegex(@"(?:\r\n|\n|\r)\s*---\s*(?:\r\n|\n|\r)", RegexOptions.CultureInvariant)]
    private static partial Regex CommandSeparator();

    [GeneratedRegex(@"^Fan(?<degrees>\d{1,3})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FanOmen();

    [GeneratedRegex(@"^Dir(?<negative>N)?(?<divisions>\d{1,3})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DirectionField();
}
