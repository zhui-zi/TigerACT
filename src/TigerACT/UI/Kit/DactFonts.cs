using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;

namespace TigerACT.UI.Kit;

internal static class DactFonts
{
    public const int Body = 13;
    public const int RaidbossInfo = 22, RaidbossAlert = 30, RaidbossAlarm = 38;

    private static readonly int[] CrispLookupOrder = [Body, RaidbossInfo, RaidbossAlert, RaidbossAlarm];
    private static readonly Dictionary<int, IFontHandle> Handles = new();
    private static IUiBuilder? uiBuilder;

    public static void Initialize(IUiBuilder ui)
    {
        uiBuilder = ui;
    }

    public static void Dispose()
    {
        foreach (var handle in Handles.Values) handle.Dispose();
        Handles.Clear();
        uiBuilder = null;
    }

    private static void AddHandle(int size)
    {
        var ui = uiBuilder!;
        var pixels = ui.FontDefaultSizePx * size / Body;
        Handles[size] = ui.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk => tk.AddDalamudDefaultFont(pixels)));
    }

    private static void EnsureRaidbossSizes()
    {
        if (Handles.ContainsKey(RaidbossInfo) || uiBuilder?.FontAtlas is null)
        {
            return;
        }

        foreach (var size in new[] { RaidbossInfo, RaidbossAlert, RaidbossAlarm })
        {
            AddHandle(size);
        }
    }

    public static IDisposable? PushBestForPixels(float desiredPixels, float? baseBodyPixels = null)
    {
        EnsureRaidbossSizes();
        if (Handles.Count == 0)
        {
            return null;
        }

        var bodyPixels = MathF.Max(1f, baseBodyPixels ?? ImGui.GetFontSize());
        IFontHandle? bestHandle = null;
        var bestDistance = float.MaxValue;
        var bestIsBody = false;

        for (var i = 0; i < CrispLookupOrder.Length; i++)
        {
            var tier = CrispLookupOrder[i];
            IFontHandle? candidate = null;
            if (tier != Body && (!Handles.TryGetValue(tier, out candidate) || !candidate.Available))
            {
                continue;
            }

            var bakedPixels = bodyPixels * tier / Body;
            var distance = MathF.Abs(bakedPixels - desiredPixels);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestHandle = candidate;
                bestIsBody = tier == Body;
            }
        }

        return bestIsBody ? null : bestHandle?.Push();
    }
}
