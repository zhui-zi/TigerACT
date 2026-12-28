using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using static TigerACT.Overlay.PictoActExpressions;

namespace TigerACT.Overlay;

internal static partial class PictoActCoordinates
{
    internal const uint InvalidEntityId = 0xE0000000;

    internal static PictoActCoordinateArg ParseCoordinateArg(
        string value,
        string name,
        Func<string, Vector3?>? entityResolver)
    {
        var normalized = value.Trim();
        if (TryParseEntityReference(normalized, out var entityReference))
        {
            // Keep the ID as source state even when the actor is temporarily absent. The
            // framework refresh can then acquire it later, matching upstream PictoACT.
            return new PictoActCoordinateArg(
                entityResolver?.Invoke(entityReference) ?? Vector3.Zero,
                entityReference);
        }

        if (TryParseEntitySelector(normalized, out _))
        {
            // Triggernometry 2.2.1.0 selectors (.Target, .NearEnemy1, ", y=100") are
            // re-resolved on every refresh, so the whole text is the dynamic reference.
            return new PictoActCoordinateArg(
                entityResolver?.Invoke(normalized) ?? Vector3.Zero,
                normalized);
        }

        return new PictoActCoordinateArg(
            ParseVector3(value, name, entityResolver),
            null);
    }

    internal static bool TryParseEntityReference(string value, out string entityReference)
    {
        entityReference = value.Trim();
        var raw = entityReference.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? entityReference[2..]
            : entityReference;
        // Triggernometry 2.3.0.0 (ef2c917) also treats hex E0000000, the ID the game reports for
        // "no target", as an entity so θ no longer misreads it as an angle. It never resolves to
        // a game object, so the shape keeps its previous facing like any absent entity.
        if (uint.TryParse(
                raw,
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out var hexadecimalId) &&
            (IsPictoActEntityId(hexadecimalId) || hexadecimalId == InvalidEntityId))
        {
            return true;
        }

        // Keep accepting decimal IDs used by older local resources even though current
        // upstream exports normally format these actor IDs as hexadecimal text.
        return uint.TryParse(
                   raw,
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out var decimalId) &&
               IsPictoActEntityId(decimalId);
    }

    private static bool IsPictoActEntityId(uint entityId)
        => entityId is >= 0x10000000 and <= 0x10FFFFFF or
           >= 0x40000000 and <= 0x40FFFFFF;

    internal static Vector3 ParseVector3(
        string value,
        string name,
        Func<string, Vector3?>? entityResolver = null)
    {
        var normalized = TrimCoordinateWrapper(value.Trim());
        if (!normalized.Contains(',') && entityResolver?.Invoke(normalized) is { } entityPosition)
        {
            return entityPosition;
        }

        var keywords = CoordinateKeyword().Matches(normalized);
        if (keywords.Count > 0)
        {
            return ParseCoordinateChain(normalized, keywords, name, entityResolver);
        }

        var numbers = ParseNumbers(normalized, 2, 3, name);
        // PictoACT follows ACT/FFXIV log coordinates: X/Y are the ground plane and Z is height.
        // Dalamud's world vector follows the client layout: X/Z are the ground plane and Y is height.
        var result = new Vector3(numbers[0], numbers.Length > 2 ? numbers[2] : 0, numbers[1]);
        return ValidateCoordinate(result, name);
    }

    private static Vector3 ParseCoordinateChain(
        string normalized,
        MatchCollection keywords,
        string name,
        Func<string, Vector3?>? entityResolver)
    {
        // Triggernometry's XIVCoord sums keyword-delimited groups. The leading group keeps
        // DACT's wider base syntax (entity IDs, wrappers, a trailing comma) unchanged.
        var baseText = normalized[..keywords[0].Index].Trim().TrimEnd(',');
        var result = string.IsNullOrWhiteSpace(baseText)
            ? Vector3.Zero
            : ParseVector3(baseText, name, entityResolver);
        for (var index = 0; index < keywords.Count; index++)
        {
            var keyword = keywords[index];
            var end = index + 1 < keywords.Count ? keywords[index + 1].Index : normalized.Length;
            var group = ParseNumbers(
                normalized[(keyword.Index + keyword.Length)..end].Trim().TrimEnd(','),
                2,
                3,
                name);
            var third = group.Length > 2 ? group[2] : 0;
            if (keyword.Groups["segments"].Success)
            {
                if (!int.TryParse(
                        keyword.Groups["segments"].Value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var segments) ||
                    segments <= 0)
                {
                    throw new InvalidDataException(
                        $"PictoACT {name} polardir segment count must be a positive integer.");
                }

                // polardirN shifts the index by half a step, the same rule as DirN fields.
                var direction = group[1] + (keyword.Groups["negative"].Success ? 0.5 : 0);
                var angle = (float)(
                    ((direction % segments) + segments) % segments / segments * Math.Tau - Math.PI);
                result += PolarOffset(group[0], angle, third);
                continue;
            }

            result += keyword.Groups["operation"].Value.ToLowerInvariant() switch
            {
                "plus" => new Vector3(group[0], third, group[1]),
                "minus" => -new Vector3(group[0], third, group[1]),
                "polar" => PolarOffset(group[0], group[1], third),
                // Triggernometry 2.3.0.0 (1ddaa44) negates the whole polar term, height included;
                // 2.2.1.0 only turned θ by π and still added the height.
                _ => -PolarOffset(group[0], group[1], third),
            };
        }

        return ValidateCoordinate(result, name);
    }

    private static Vector3 PolarOffset(float radius, float angle, float height)
        => new(MathF.Sin(angle) * radius, height, MathF.Cos(angle) * radius);

    private static string TrimCoordinateWrapper(string value)
    {
        // Strip only a wrapper around the entire vector. Trimming individual end
        // characters corrupts coordinates like "0, (condition ? -11.35 : -4.63)".
        while (value.Length >= 2)
        {
            var close = value[0] switch { '(' => ')', '[' => ']', '<' => '>', _ => '\0' };
            if (close == '\0' || value[^1] != close) break;
            if (value[0] == '(')
            {
                var depth = 0;
                var wrapsAll = true;
                for (var index = 0; index < value.Length - 1; index++)
                {
                    if (value[index] == '(') depth++;
                    else if (value[index] == ')') depth--;
                    if (depth == 0) { wrapsAll = false; break; }
                }
                if (!wrapsAll) break;
            }
            value = value[1..^1].Trim();
        }
        return value;
    }

    private static Vector3 ValidateCoordinate(Vector3 result, string name)
    {
        if (!float.IsFinite(result.X) || !float.IsFinite(result.Y) ||
            !float.IsFinite(result.Z) || result.LengthSquared() > 30_000_000_000f)
        {
            throw new InvalidDataException($"PictoACT {name} is outside the safe coordinate range.");
        }

        return result;
    }

    internal static string FormatVector3(Vector3 value)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{value.X:R}, {value.Z:R}, {value.Y:R}");

    internal static bool TryParseEntitySelector(
        string value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PictoActEntitySelector? selector)
    {
        selector = null;
        // Only split before axis assignments; any other comma still belongs to the
        // coordinate or expression text, exactly like Triggernometry's DynamicCoordArg.
        var parts = AxisOverrideSeparator().Split(value.Trim());
        var source = parts[0].Trim();
        string? referenceEntity = null;
        var referencePoint = Vector3.Zero;
        var mode = PictoActEntitySelectMode.Direct;
        PictoActEntitySelectType? type = null;
        var index = 1;
        var match = EntitySelectorSuffix().Match(source);
        if (match.Success)
        {
            var reference = source[..match.Index].Trim();
            var isTarget = match.Groups["target"].Success;
            if (TryParseEntityReference(reference, out var entityReference))
            {
                referenceEntity = entityReference;
            }
            else if (isTarget)
            {
                throw new InvalidDataException(
                    "PictoACT Target selector requires an entity ID reference.");
            }
            else
            {
                referencePoint = ParseVector3(reference, "Selector");
            }

            if (isTarget)
            {
                mode = PictoActEntitySelectMode.Target;
            }
            else
            {
                mode = string.Equals(
                    match.Groups["order"].Value,
                    "Near",
                    StringComparison.OrdinalIgnoreCase)
                    ? PictoActEntitySelectMode.Near
                    : PictoActEntitySelectMode.Far;
                type = Enum.Parse<PictoActEntitySelectType>(match.Groups["type"].Value, true);
                if (!int.TryParse(
                        match.Groups["index"].Value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out index) ||
                    index <= 0)
                {
                    throw new InvalidDataException(
                        "PictoACT entity distance rank must be a positive integer.");
                }
            }
        }
        else if (parts.Length > 1 && TryParseEntityReference(source, out var entityReference))
        {
            referenceEntity = entityReference;
        }
        else
        {
            // Plain IDs keep the established fast path; fixed coordinates ignore the split.
            return false;
        }

        float? overrideX = null;
        float? overrideGroundY = null;
        float? overrideHeight = null;
        for (var part = 1; part < parts.Length; part++)
        {
            var separator = parts[part].IndexOf('=');
            var axis = parts[part][..separator].Trim();
            var axisValue = ParseSingle(parts[part][(separator + 1)..], $"{axis} override");
            // Triggernometry's axes are ACT log axes: x/y form the ground plane, z is height.
            switch (char.ToLowerInvariant(axis[0]))
            {
                case 'x':
                    overrideX = axisValue;
                    break;
                case 'y':
                    overrideGroundY = axisValue;
                    break;
                default:
                    overrideHeight = axisValue;
                    break;
            }
        }

        selector = new PictoActEntitySelector(
            referenceEntity,
            referencePoint,
            mode,
            type,
            index,
            overrideX,
            overrideGroundY,
            overrideHeight);
        return true;
    }

    internal static Vector3 ParseScale(
        string value,
        bool cylindrical = false,
        (float Ground, float Spatial)? targetDistance = null)
    {
        if (value.Contains("_d", StringComparison.OrdinalIgnoreCase))
        {
            if (targetDistance is not { } distance)
            {
                throw new InvalidDataException("PictoACT Scale uses _d or _d3 without a Target.");
            }

            // Triggernometry 2.2.1.0 keeps _d on the ground plane and adds _d3 for the
            // full Pos-Target distance, which matters for targets at a different height.
            value = DistanceToken().Replace(
                value,
                match => (match.Groups["spatial"].Success ? distance.Spatial : distance.Ground)
                    .ToString("R", CultureInfo.InvariantCulture));
        }

        var components = ParseNumbers(value, 1, cylindrical ? 2 : 3, "Scale");
        var scale = cylindrical
            ? new Vector3(
                MathF.Abs(components[0]),
                MathF.Abs(components[0]),
                MathF.Abs(components.Length > 1 ? components[1] : components[0]))
            : new Vector3(
                MathF.Abs(components[0]),
                MathF.Abs(components.Length > 1 ? components[1] : components[0]),
                MathF.Abs(components.Length > 2 ? components[2] : 1));
        if (!float.IsFinite(scale.X) || scale.X is < 0 or > 1000 ||
            !float.IsFinite(scale.Y) || scale.Y is < 0 or > 1000 ||
            !float.IsFinite(scale.Z) || scale.Z is < 0 or > 1000 ||
            scale == Vector3.Zero)
        {
            throw new InvalidDataException("PictoACT Scale is outside 0-1000.");
        }

        return scale;
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])_d(?<spatial>3)?(?![\p{L}\p{N}_])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DistanceToken();

    // Letters must not touch a keyword, but digits may: older DACT accepted "0polar 5, 0".
    [GeneratedRegex(
        @"(?<![\p{L}_])(?:(?<operation>minuspolar|polar|plus|minus)|polardir(?<negative>N)?(?<segments>\d+))(?![\p{L}_])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CoordinateKeyword();

    // Anchored at the end so decimal points inside the reference coordinate are not selectors.
    [GeneratedRegex(
        @"\.\s*(?:(?<target>Target)|(?<order>Near|Far)\s*(?<type>NonTank|Player|Tank|Healer|DPS|Enemy)\s*(?<index>\d+))$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EntitySelectorSuffix();

    [GeneratedRegex(@",\s*(?=[xyz]\s*=)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AxisOverrideSeparator();
}
