using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;

namespace TigerACT.UI;

public sealed class UiText
{
    public string Language => "zh-CN";
    public bool IsChinese => true;
    public string Get(string chinese, string english) => chinese;
    public string Format(string chinese, FormattableString english) => chinese;
}

internal static class Palette
{
    public static Vector4 Surface => ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
    public static Vector4 Muted => UiTheme.TextMuted;
    public static Vector4 Accent => UiTheme.Success;
    public static Vector4 Info => UiTheme.Accent;
    public static Vector4 Warning => UiTheme.Warning;
    public static Vector4 Error => UiTheme.Error;
}
