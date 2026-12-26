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
    public static Vector4 TextSecondary => Vector4.Lerp(TextPrimary, TextMuted, 0.45f);
    public static Vector4 TextMuted => Readable(Color(ImGuiCol.TextDisabled));
    public static Vector4 Accent => Readable(Color(ImGuiCol.CheckMark));
    public static Vector4 Success => Readable(ImGuiColors.SuccessForeground);
    public static Vector4 Warning => Readable(ImGuiColors.WarningForeground);
    public static Vector4 Error => Readable(ImGuiColors.ErrorForeground);

    public static uint Col(Vector4 color) => ImGui.GetColorU32(color);
    public static Vector4 WithAlpha(Vector4 color, float alpha) => color with { W = alpha };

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

    public static void DrawCardBackground(ImDrawListPtr draw, Vector2 start, Vector2 end, bool inset = false)
    {
        var style = ImGui.GetStyle();
        var fill = inset ? Color(ImGuiCol.FrameBg) : Color(ImGuiCol.ChildBg);
        if (inset) fill.W *= 0.35f;
        else if (fill.W == 0) fill = Color(ImGuiCol.TableRowBgAlt);
        draw.AddRectFilled(start, end, Col(fill), style.ChildRounding);
        if (style.ChildBorderSize > 0)
            draw.AddRect(start, end, Col(Border), style.ChildRounding, ImDrawFlags.None, style.ChildBorderSize);
    }
}
