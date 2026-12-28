using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;

namespace TigerACT.UI;

internal static class UiTheme
{
    public static Vector4 Color(ImGuiCol slot) => ImGui.GetStyle().Colors[(int)slot];
    public static Vector4 WindowBg => Color(ImGuiCol.WindowBg);
    public static Vector4 Border => Color(ImGuiCol.Border);
    public static Vector4 Divider => Color(ImGuiCol.Separator);
    public static Vector4 TextPrimary => Color(ImGuiCol.Text);
    public static Vector4 TextSecondary => Vector4.Lerp(TextPrimary, TextMuted, 0.42f);
    public static Vector4 TextMuted => Readable(Color(ImGuiCol.TextDisabled));
    public static Vector4 Accent => Readable(Color(ImGuiCol.CheckMark));
    public static Vector4 Success => Readable(ImGuiColors.SuccessForeground);
    public static Vector4 Warning => Readable(ImGuiColors.WarningForeground);
    public static Vector4 Error => Readable(ImGuiColors.ErrorForeground);

    public static float Luminance(Vector4 color) =>
        0.299f * color.X + 0.587f * color.Y + 0.114f * color.Z;

    public static bool IsLightTheme => Luminance(WindowBg) > 0.5f;

    public static Vector4 SoftDivider =>
        WithAlpha(Divider, IsLightTheme ? 0.42f : 0.46f);

    public static float CardRounding(float uiScale = 1f) =>
        MathF.Max(ImGui.GetStyle().ChildRounding, 6f * uiScale);

    public static float ControlRounding(float uiScale = 1f) =>
        MathF.Max(ImGui.GetStyle().FrameRounding, 4f * uiScale);

    public static uint Col(Vector4 color) => ImGui.GetColorU32(color);
    public static Vector4 WithAlpha(Vector4 color, float alpha) => color with { W = alpha };

    public static Vector4 ContrastTextOn(Vector4 background) =>
        Luminance(background) > 0.54f
            ? new Vector4(0.08f, 0.09f, 0.12f, 1f)
            : new Vector4(0.98f, 0.99f, 1f, 1f);

    public static Vector4 CardSurface(bool inset = false)
    {
        if (IsLightTheme)
        {
            return inset
                ? new Vector4(0f, 0f, 0f, 0.042f)
                : new Vector4(1f, 1f, 1f, 0.68f);
        }

        // Use subtle translucent overlays so cards respect both opaque and frosted-glass Dalamud themes.
        return inset
            ? new Vector4(0f, 0f, 0f, 0.16f)
            : new Vector4(1f, 1f, 1f, 0.038f);
    }

    public static Vector4 CardBorder(bool inset = false)
    {
        if (IsLightTheme)
            return WithAlpha(Border, inset ? 0.28f : 0.38f);
        return new Vector4(1f, 1f, 1f, inset ? 0.09f : 0.12f);
    }

    public static Vector4 TableRowAltSurface =>
        IsLightTheme
            ? new Vector4(0f, 0f, 0f, 0.026f)
            : new Vector4(1f, 1f, 1f, 0.022f);

    public static (Vector4 Base, Vector4 Hover, Vector4 Active, Vector4 Border, Vector4 Text) SecondaryButtonColors()
    {
        if (IsLightTheme)
        {
            var baseCol = new Vector4(1f, 1f, 1f, 0.72f);
            var hoverCol = WithAlpha(Vector4.Lerp(Vector4.One, Accent, 0.14f), 0.90f);
            var activeCol = WithAlpha(Vector4.Lerp(Vector4.One, Accent, 0.24f), 0.95f);
            var borderCol = WithAlpha(Border, 0.45f);
            return (baseCol, hoverCol, activeCol, borderCol, TextPrimary);
        }
        else
        {
            var baseCol = new Vector4(1f, 1f, 1f, 0.065f);
            var hoverCol = new Vector4(1f, 1f, 1f, 0.135f);
            var activeCol = new Vector4(1f, 1f, 1f, 0.20f);
            var borderCol = new Vector4(1f, 1f, 1f, 0.15f);
            return (baseCol, hoverCol, activeCol, borderCol, TextPrimary);
        }
    }

    public static (Vector4 Base, Vector4 Hover, Vector4 Active, Vector4 Border, Vector4 Text) PrimaryButtonColors()
    {
        var accent = Accent;
        var baseCol = WithAlpha(accent, IsLightTheme ? 0.92f : 0.88f);
        var hoverCol = WithAlpha(Vector4.Lerp(accent, Vector4.One, IsLightTheme ? 0.12f : 0.16f), 0.98f);
        var activeCol = WithAlpha(Vector4.Lerp(accent, Vector4.Zero, 0.14f), 0.96f);
        var borderCol = WithAlpha(Vector4.Lerp(accent, Vector4.One, 0.22f), 0.55f);
        var textCol = ContrastTextOn(baseCol);
        return (baseCol, hoverCol, activeCol, borderCol, textCol);
    }

    public static (Vector4 Base, Vector4 Hover, Vector4 Active, Vector4 Border, Vector4 Text) DangerButtonColors()
    {
        var err = Error;
        if (IsLightTheme)
        {
            var baseCol = WithAlpha(Vector4.Lerp(Vector4.One, err, 0.14f), 0.92f);
            var hoverCol = WithAlpha(Vector4.Lerp(Vector4.One, err, 0.25f), 0.98f);
            var activeCol = WithAlpha(Vector4.Lerp(Vector4.One, err, 0.36f), 1f);
            var borderCol = WithAlpha(err, 0.52f);
            var textCol = Vector4.Lerp(err, TextPrimary, 0.18f);
            return (baseCol, hoverCol, activeCol, borderCol, textCol);
        }
        else
        {
            var baseCol = WithAlpha(err, 0.18f);
            var hoverCol = WithAlpha(err, 0.30f);
            var activeCol = WithAlpha(err, 0.44f);
            var borderCol = WithAlpha(err, 0.52f);
            var textCol = Vector4.Lerp(err, TextPrimary, 0.62f);
            return (baseCol, hoverCol, activeCol, borderCol, textCol);
        }
    }

    // Status colors and check marks can be too faint as text on a custom background.
    private static Vector4 Readable(Vector4 color)
    {
        var background = WindowBg;
        var text = TextPrimary;
        var weights = new Vector4(0.299f, 0.587f, 0.114f, 0);
        var target = Vector4.Dot(text - background, weights) * text.W;
        var contrast = Vector4.Dot(color - background, weights) * color.W * MathF.Sign(target);
        var minimum = MathF.Min(0.46f, MathF.Abs(target) * 0.75f);
        if (contrast >= minimum) return color;
        return Vector4.Lerp(color, text, (minimum - contrast) / (MathF.Abs(target) - contrast));
    }

    public static ThemeScope PushMainTheme()
    {
        // Keep centered progress labels readable over the theme's histogram fill.
        var fill = Color(ImGuiCol.PlotHistogram);
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, WithAlpha(fill, MathF.Min(fill.W, 0.5f)));
        return new ThemeScope();
    }

    public readonly struct ThemeScope : IDisposable
    {
        public void Dispose() => ImGui.PopStyleColor();
    }

    public static void DrawCardBackground(ImDrawListPtr draw, Vector2 start, Vector2 end, bool inset = false, float uiScale = 1f)
    {
        var rounding = CardRounding(uiScale);
        if (IsLightTheme && !inset)
        {
            draw.AddRectFilled(start + new Vector2(0, 1.5f * uiScale), end + new Vector2(0, 1.5f * uiScale),
                Col(new Vector4(0f, 0f, 0f, 0.045f)), rounding);
        }

        draw.AddRectFilled(start, end, Col(CardSurface(inset)), rounding);

        if (!IsLightTheme && !inset && end.X - start.X > rounding * 2 + 4f)
        {
            draw.AddLine(
                new Vector2(start.X + rounding, start.Y + 0.5f),
                new Vector2(end.X - rounding, start.Y + 0.5f),
                Col(new Vector4(1f, 1f, 1f, 0.055f)), 1f);
        }

        draw.AddRect(start, end, Col(CardBorder(inset)), rounding, ImDrawFlags.None, 1f);
    }
}
