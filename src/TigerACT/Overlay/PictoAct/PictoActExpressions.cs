using System.Globalization;

namespace TigerACT.Overlay;

internal static class PictoActExpressions
{
    private const double Tolerance = 1e-9;

    internal static bool IsZero(double value) => Math.Abs(value) < Tolerance;

    internal static float[] ParseNumbers(
        string value,
        int minimum,
        int maximum,
        string name)
    {
        var parts = SplitTopLevel(value);
        if (parts.Length < minimum || parts.Length > maximum)
        {
            throw new InvalidDataException(
                $"PictoACT {name} requires {minimum}-{maximum} comma-separated numbers.");
        }

        return parts.Select(part => ParseSingle(part, name)).ToArray();
    }

    private static string[] SplitTopLevel(string value)
    {
        var parts = new List<string>();
        var start = 0;
        var depth = 0;
        for (var index = 0; index < value.Length; index++)
        {
            depth += value[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth < 0)
            {
                throw new InvalidDataException("PictoACT number expression has unmatched parentheses.");
            }

            if (value[index] != ',' || depth != 0)
            {
                continue;
            }

            parts.Add(value[start..index].Trim());
            start = index + 1;
        }

        if (depth != 0)
        {
            throw new InvalidDataException("PictoACT number expression has unmatched parentheses.");
        }

        parts.Add(value[start..].Trim());
        return parts.Where(part => part.Length > 0).ToArray();
    }

    internal static float ParseSingle(string value, string name)
    {
        var result = (float)ParseNumberExpression(value, name);
        if (!float.IsFinite(result)) throw new InvalidDataException($"PictoACT {name} is not finite.");
        return result;
    }

    internal static double ParseNumberExpression(string value, string name)
    {
        try
        {
            return EvaluateNumericExpression(value);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new InvalidDataException(
                $"PictoACT {name} contains an invalid number expression.",
                ex);
        }
    }

    // Triggernometry's MathParser evaluates blank text as 0, so a resource line such as
    // "delay: " still draws upstream instead of rejecting the whole payload.
    internal static double EvaluateNumericExpression(string value)
        => string.IsNullOrWhiteSpace(value) ? 0 : new NumericExpressionParser(value).Parse();

    private sealed class NumericExpressionParser(string text)
    {
        private int position;

        internal double Parse()
        {
            var result = ParseConditional();
            SkipWhiteSpace();
            if (position != text.Length)
            {
                throw new FormatException($"Unexpected token at position {position}.");
            }

            if (!double.IsFinite(result)) throw new FormatException("Number expression must be finite.");
            return result;
        }

        private double ParseConditional()
        {
            var condition = ParseLogicalOr();
            SkipWhiteSpace();
            if (!Take('?'))
            {
                return condition;
            }

            var whenTrue = ParseConditional();
            SkipWhiteSpace();
            if (!Take(':'))
            {
                throw new FormatException("Conditional expression is missing ':'.");
            }

            var whenFalse = ParseConditional();
            return !IsZero(condition) ? whenTrue : whenFalse;
        }

        private double ParseLogicalOr()
        {
            var result = ParseLogicalAnd();
            while (true)
            {
                SkipWhiteSpace();
                if (!TakeString("||")) return result;
                var right = ParseLogicalAnd();
                result = !IsZero(result) || !IsZero(right) ? 1 : 0;
            }
        }

        private double ParseLogicalAnd()
        {
            var result = ParseBitwiseAnd();
            while (true)
            {
                SkipWhiteSpace();
                if (!TakeString("&&")) return result;
                // Parse both operands even when the first decides the result, so
                // malformed trailing input cannot bypass command validation.
                var right = ParseBitwiseAnd();
                result = !IsZero(result) && !IsZero(right) ? 1 : 0;
            }
        }

        private double ParseBitwiseAnd()
        {
            var result = ParseComparison();
            while (true)
            {
                SkipWhiteSpace();
                if (text.AsSpan(position).StartsWith("&&") || !Take('&')) return result;
                var right = ParseComparison();
                result = Truncate(result) & Truncate(right);
            }
        }

        private static long Truncate(double value)
            => checked((long)(value + (value > 0 ? Tolerance : -Tolerance)));

        private readonly record struct ComparisonOperand(double? Number, string Text)
        {
            internal double RequireNumber()
                => Number ?? throw new FormatException($"Unknown number name '{Text}'.");
        }

        private ComparisonOperand ParseComparisonOperand()
        {
            SkipWhiteSpace();
            var start = position;
            if (char.IsLetter(Current))
            {
                var identifier = ParseIdentifier();
                SkipWhiteSpace();
                if (Current != '(' && identifier.ToLowerInvariant() is not ("pi" or "π" or "true" or "false"))
                    return new(null, identifier);
                position = start;
            }
            var number = ParseExpression();
            if (!double.IsFinite(number)) throw new FormatException("Number expression must be finite.");
            var raw = text[start..position].Trim();
            // Upstream '==' compares strings (including leading zeroes), whereas
            // '=' compares numbers with tolerance. Arithmetic results are canonical.
            return new(number, double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? raw : number.ToString("R", CultureInfo.InvariantCulture));
        }

        private double ParseComparison()
        {
            var left = ParseComparisonOperand();
            while (true)
            {
                SkipWhiteSpace();
                double result;
                if (TakeString("<="))
                {
                    result = left.RequireNumber() <= ParseComparisonOperand().RequireNumber() + Tolerance ? 1 : 0;
                }
                else if (TakeString(">="))
                {
                    result = left.RequireNumber() + Tolerance >= ParseComparisonOperand().RequireNumber() ? 1 : 0;
                }
                else if (TakeString("=="))
                {
                    result = left.Text == ParseComparisonOperand().Text ? 1 : 0;
                }
                else if (Take('='))
                {
                    result = IsZero(left.RequireNumber() - ParseComparisonOperand().RequireNumber()) ? 1 : 0;
                }
                else if (TakeString("!="))
                {
                    result = !IsZero(left.RequireNumber() - ParseComparisonOperand().RequireNumber()) ? 1 : 0;
                }
                else if (Take('<'))
                {
                    result = left.RequireNumber() + Tolerance < ParseComparisonOperand().RequireNumber() ? 1 : 0;
                }
                else if (Take('>'))
                {
                    result = left.RequireNumber() > ParseComparisonOperand().RequireNumber() + Tolerance ? 1 : 0;
                }
                else
                {
                    return left.RequireNumber();
                }
                left = new(result, result.ToString("R", CultureInfo.InvariantCulture));
            }
        }

        private double ParseExpression()
        {
            var result = ParseTerm();
            while (true)
            {
                SkipWhiteSpace();
                if (Take('+'))
                {
                    result += ParseTerm();
                }
                else if (Take('-'))
                {
                    result -= ParseTerm();
                }
                else
                {
                    return result;
                }
            }
        }

        private double ParseTerm()
        {
            var result = ParseImplicitProduct();
            while (true)
            {
                SkipWhiteSpace();
                if (Take('*'))
                {
                    result *= ParseImplicitProduct();
                }
                else if (Take('/'))
                {
                    result /= ParseImplicitProduct();
                }
                else if (TakeString("%%"))
                {
                    var divisor = ParseImplicitProduct();
                    result = ((result % divisor) + divisor) % divisor;
                }
                else if (Take('%'))
                {
                    result %= ParseImplicitProduct();
                }
                else if (CanStartPrimary())
                {
                    // PictoACT resources commonly write 5√2 and 2π without '*'.
                    result *= ParseUnary();
                }
                else
                {
                    return result;
                }
            }
        }

        private double ParseImplicitProduct()
        {
            var result = ParseUnary();
            while (true)
            {
                SkipWhiteSpace();
                // Triggernometry's lexer inserts its highest-priority " *" before '(' and '√',
                // so "-${l} / 2√2" in online resources means -l / (2√2), not (-l / 2)√2.
                if (Current is not ('(' or '√'))
                {
                    return result;
                }

                result *= ParseUnary();
            }
        }

        private double ParseUnary()
        {
            SkipWhiteSpace();
            if (Take('+'))
            {
                return ParseUnary();
            }

            if (Take('-'))
            {
                return -ParseUnary();
            }

            if (Take('!'))
            {
                return IsZero(ParseUnary()) ? 1 : 0;
            }

            if (Take('√'))
            {
                var result = Math.Sqrt(ParseUnary());
                if (!double.IsFinite(result)) throw new FormatException("Square root must be finite.");
                return result;
            }

            return ParsePower();
        }

        private double ParsePower()
        {
            var result = ParsePrimary();
            SkipWhiteSpace();
            return Take('^')
                ? Math.Pow(result, ParseUnary())
                : result;
        }

        private double ParsePrimary()
        {
            SkipWhiteSpace();
            double result;
            if (Take('('))
            {
                result = ParseConditional();
                SkipWhiteSpace();
                if (!Take(')'))
                {
                    throw new FormatException("Missing closing parenthesis.");
                }
            }
            else if (char.IsLetter(Current))
            {
                var identifier = ParseIdentifier();
                if (string.Equals(identifier, "pi", StringComparison.OrdinalIgnoreCase) ||
                    identifier == "π")
                {
                    result = Math.PI;
                }
                else if (string.Equals(identifier, "true", StringComparison.OrdinalIgnoreCase))
                {
                    result = 1;
                }
                else if (string.Equals(identifier, "false", StringComparison.OrdinalIgnoreCase))
                {
                    result = 0;
                }
                else
                {
                    result = ParseFunction(identifier);
                }
            }
            else
            {
                result = ParseNumber();
            }

            SkipWhiteSpace();
            if (Take('°'))
            {
                result *= Math.PI / 180;
            }

            if (!double.IsFinite(result)) throw new FormatException("Number expression must be finite.");
            return result;
        }

        private double ParseFunction(string name)
        {
            SkipWhiteSpace();
            if (!Take('('))
            {
                throw new FormatException($"Unknown number name '{name}'.");
            }

            var arguments = new List<double>();
            SkipWhiteSpace();
            if (!Take(')'))
            {
                while (true)
                {
                    arguments.Add(ParseConditional());
                    SkipWhiteSpace();
                    if (Take(')'))
                    {
                        break;
                    }

                    if (!Take(','))
                    {
                        throw new FormatException($"Function '{name}' has an invalid argument list.");
                    }
                }
            }

            var normalized = name.ToLowerInvariant();
            return (normalized, arguments.Count) switch
            {
                ("sqrt", 1) => Math.Sqrt(arguments[0]),
                ("abs", 1) => Math.Abs(arguments[0]),
                ("sin", 1) => Math.Sin(arguments[0]),
                ("cos", 1) => Math.Cos(arguments[0]),
                ("tan", 1) => Math.Tan(arguments[0]),
                ("asin", 1) or ("arcsin", 1) => Math.Asin(arguments[0]),
                ("atan", 1) or ("arctan", 1) => Math.Atan(arguments[0]),
                ("atan2", 2) or ("arctan2", 2) => Math.Atan2(arguments[0], arguments[1]),
                ("min", 2) => Math.Min(arguments[0], arguments[1]),
                ("max", 2) => Math.Max(arguments[0], arguments[1]),
                ("floor", 1) => Math.Floor(arguments[0]),
                ("ceil", 1) or ("ceiling", 1) => Math.Ceiling(arguments[0]),
                ("round", 1) => Math.Round(arguments[0]),
                ("round", 2) => Math.Round(arguments[0], checked((int)arguments[1])),
                ("dir2rad", 2) or ("dirtorad", 2) => DirectionToRadians(
                    arguments[0],
                    arguments[1]),
                ("deg2rad", 1) or ("degtorad", 1) => arguments[0] * Math.PI / 180,
                ("rad2deg", 1) or ("radtodeg", 1) => arguments[0] * 180 / Math.PI,
                ("d", 4) => Math.Sqrt(
                    Math.Pow(arguments[2] - arguments[0], 2) +
                    Math.Pow(arguments[3] - arguments[1], 2)),
                ("θ", 4) => Math.Atan2(
                    arguments[2] - arguments[0],
                    arguments[3] - arguments[1]),
                ("roundir", 2) => RadiansToDirection(arguments[0], arguments[1]),
                ("mod", 2) => PositiveModulo(arguments[0], arguments[1]),
                // Triggernometry 2.2.1.0 mod(x, y, min) maps into [min, min + y), e.g. a
                // direction index into -4..3 rather than 0..7.
                ("mod", 3) => PositiveModulo(arguments[0] - arguments[2], arguments[1]) + arguments[2],
                _ => throw new FormatException(
                    $"Unknown function '{name}' with {arguments.Count} arguments."),
            };
        }

        private static double PositiveModulo(double value, double divisor)
            => ((value % divisor) + divisor) % divisor;

        private static double RadiansToDirection(double radians, double divisions)
        {
            // PictoACT directions start at north (-pi), with a half-step for
            // negative division counts; a south-based index rotates safe spots.
            var direction = (radians / Math.PI + 1) / 2 * Math.Abs(divisions);
            if (divisions < 0) direction -= 0.5;
            return Math.Round(PositiveModulo(direction + 0.5, Math.Abs(divisions)) - 0.5);
        }

        private static double DirectionToRadians(double direction, double divisions)
        {
            if (divisions < 0)
            {
                // Triggernometry uses a negative division count for the half-step
                // between normal directions, so the sign cannot be treated as arithmetic only.
                divisions = -divisions;
                direction += 0.5;
            }

            return -Math.PI + Math.Tau * PositiveModulo(direction / divisions, 1);
        }

        private double ParseNumber()
        {
            SkipWhiteSpace();
            var start = position;
            if (TakeString("0x") || TakeString("0X"))
            {
                var hexStart = position;
                while (position < text.Length && Uri.IsHexDigit(text[position])) position++;
                if (hexStart == position || !long.TryParse(text.AsSpan(hexStart, position - hexStart),
                        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var integer))
                    throw new FormatException($"Invalid hexadecimal number at position {start}.");
                return integer;
            }
            var hasExponent = false;
            while (position < text.Length)
            {
                var character = text[position];
                if (char.IsDigit(character) || character == '.')
                {
                    position++;
                    continue;
                }

                if (!hasExponent && (character == 'e' || character == 'E'))
                {
                    hasExponent = true;
                    position++;
                    if (position < text.Length && text[position] is '+' or '-')
                    {
                        position++;
                    }
                    continue;
                }

                break;
            }

            if (start == position ||
                !double.TryParse(
                    text.AsSpan(start, position - start),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var result))
            {
                throw new FormatException($"Expected number at position {start}.");
            }

            return result;
        }

        private string ParseIdentifier()
        {
            var start = position;
            while (position < text.Length &&
                   (char.IsLetterOrDigit(text[position]) || text[position] == '_'))
            {
                position++;
            }

            return text[start..position];
        }

        private bool CanStartPrimary()
        {
            SkipWhiteSpace();
            return char.IsDigit(Current) ||
                   Current is '.' or '(' or '√' or 'π' ||
                   char.IsLetter(Current);
        }

        private bool TakeString(string expected)
        {
            if (position + expected.Length > text.Length ||
                !text.AsSpan(position, expected.Length).SequenceEqual(expected))
            {
                return false;
            }

            position += expected.Length;
            return true;
        }

        private bool Take(char expected)
        {
            if (position >= text.Length || text[position] != expected)
            {
                return false;
            }

            position++;
            return true;
        }

        private void SkipWhiteSpace()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position]))
            {
                position++;
            }
        }

        private char Current => position < text.Length ? text[position] : '\0';
    }
}
