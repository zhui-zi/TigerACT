using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace TigerACT.UI;

internal static class UiTheme
{
    // Dark-slate & cyan-teal palette unified with MeterOverlay.
    public static readonly Vector4 WindowBg = new(0.082f, 0.098f, 0.122f, 0.98f);
    public static readonly Vector4 SidebarBg = new(0.063f, 0.075f, 0.098f, 1.00f);
    public static readonly Vector4 CardBg = new(0.110f, 0.133f, 0.169f, 1.00f);
    public static readonly Vector4 SubCardBg = new(0.090f, 0.110f, 0.141f, 1.00f);
    public static readonly Vector4 InputBg = new(0.071f, 0.086f, 0.114f, 1.00f);
    public static readonly Vector4 InputHoverBg = new(0.098f, 0.122f, 0.157f, 1.00f);
    public static readonly Vector4 InputActiveBg = new(0.118f, 0.149f, 0.192f, 1.00f);

    public static readonly Vector4 Border = new(0.180f, 0.216f, 0.271f, 0.90f);
    public static readonly Vector4 Divider = new(0.165f, 0.200f, 0.251f, 0.80f);

    public static readonly Vector4 Accent = new(0.220f, 0.839f, 0.875f, 1.00f);       // #38d6df
    public static readonly Vector4 AccentSoft = new(0.220f, 0.839f, 0.875f, 0.15f);
    public static readonly Vector4 AccentFill = new(0.118f, 0.388f, 0.439f, 1.00f);   // #1e6370
    public static readonly Vector4 AccentHover = new(0.153f, 0.490f, 0.553f, 1.00f);  // #277d8d
    public static readonly Vector4 AccentActive = new(0.094f, 0.314f, 0.357f, 1.00f);

    public static readonly Vector4 ButtonBg = new(0.157f, 0.192f, 0.243f, 1.00f);
    public static readonly Vector4 ButtonHover = new(0.208f, 0.255f, 0.322f, 1.00f);
    public static readonly Vector4 ButtonActive = new(0.129f, 0.161f, 0.204f, 1.00f);

    public static readonly Vector4 DangerFill = new(0.420f, 0.169f, 0.196f, 1.00f);
    public static readonly Vector4 DangerHover = new(0.541f, 0.216f, 0.247f, 1.00f);
    public static readonly Vector4 DangerActive = new(0.341f, 0.133f, 0.157f, 1.00f);

    public static readonly Vector4 HeaderBg = new(0.133f, 0.165f, 0.212f, 1.00f);
    public static readonly Vector4 HeaderHover = new(0.173f, 0.216f, 0.275f, 1.00f);
    public static readonly Vector4 HeaderActive = new(0.145f, 0.255f, 0.298f, 1.00f);

    public static readonly Vector4 TextPrimary = new(0.933f, 0.949f, 0.969f, 1.00f);
    public static readonly Vector4 TextSecondary = new(0.741f, 0.784f, 0.839f, 1.00f);
    public static readonly Vector4 TextMuted = new(0.553f, 0.608f, 0.678f, 1.00f);

    public static readonly Vector4 Success = new(0.298f, 0.831f, 0.584f, 1.00f);      // #4cd495
    public static readonly Vector4 Warning = new(0.941f, 0.745f, 0.298f, 1.00f);      // #f0be4c
    public static readonly Vector4 Error = new(0.937f, 0.420f, 0.451f, 1.00f);        // #ef6b73

    public static readonly Vector4 TableHeaderBg = new(0.129f, 0.161f, 0.208f, 1.00f);
    public static readonly Vector4 TableRowAlt = new(1.00f, 1.00f, 1.00f, 0.025f);

    public static ThemeScope PushMainTheme()
    {
        var scale = MathF.Max(0.85f, ImGui.GetFontSize() / 17f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 5f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 3f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.TabRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 6f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14f, 11f) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9f, 4f) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemInnerSpacing, new Vector2(6f, 4f) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(8f, 4.5f) * scale);

        ImGui.PushStyleColor(ImGuiCol.Text, TextPrimary);
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, TextMuted);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, WindowBg);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0.098f, 0.118f, 0.149f, 0.98f));
        ImGui.PushStyleColor(ImGuiCol.Border, Border);
        ImGui.PushStyleColor(ImGuiCol.BorderShadow, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, InputBg);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, InputHoverBg);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, InputActiveBg);
        ImGui.PushStyleColor(ImGuiCol.TitleBg, new Vector4(0.067f, 0.082f, 0.106f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, new Vector4(0.094f, 0.125f, 0.165f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.TitleBgCollapsed, new Vector4(0.067f, 0.082f, 0.106f, 0.85f));
        ImGui.PushStyleColor(ImGuiCol.CheckMark, Accent);
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, AccentFill);
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, Accent);
        ImGui.PushStyleColor(ImGuiCol.Button, ButtonBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ButtonHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, ButtonActive);
        ImGui.PushStyleColor(ImGuiCol.Header, HeaderBg);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, HeaderHover);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, HeaderActive);
        ImGui.PushStyleColor(ImGuiCol.Separator, Divider);
        ImGui.PushStyleColor(ImGuiCol.Tab, new Vector4(0.114f, 0.141f, 0.180f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.TabHovered, AccentHover);
        ImGui.PushStyleColor(ImGuiCol.TabActive, AccentFill);
        ImGui.PushStyleColor(ImGuiCol.TableHeaderBg, TableHeaderBg);
        ImGui.PushStyleColor(ImGuiCol.TableBorderStrong, Border);
        ImGui.PushStyleColor(ImGuiCol.TableBorderLight, Divider);
        ImGui.PushStyleColor(ImGuiCol.TableRowBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.TableRowBgAlt, TableRowAlt);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, new Vector4(0.055f, 0.067f, 0.086f, 0.60f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab, new Vector4(0.220f, 0.267f, 0.333f, 0.90f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabHovered, new Vector4(0.290f, 0.353f, 0.435f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabActive, AccentFill);
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, AccentFill);

        return new ThemeScope(15, 36);
    }

    public readonly struct ThemeScope(int vars, int colors) : IDisposable
    {
        public void Dispose()
        {
            ImGui.PopStyleColor(colors);
            ImGui.PopStyleVar(vars);
        }
    }

    public static uint Col(Vector4 color) => ImGui.ColorConvertFloat4ToU32(color);

    public static Vector4 WithAlpha(Vector4 color, float alpha) => new(color.X, color.Y, color.Z, alpha);
}
