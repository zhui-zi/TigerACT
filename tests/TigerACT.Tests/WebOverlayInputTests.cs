using System.Collections;
using System.Drawing;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.Overlay;
using TigerACT.UI;

internal static class WebOverlayInputTests
{
    internal static void Run()
    {
        var io = ImGui.GetIO();
        io.DisplaySize = new(1280, 900);
        var settings = new HtmlOverlayWindowSettings
        {
            Left = 60, Top = 80, Width = 665, Height = 652, IsClickThrough = false,
        };
        var pixels = new byte[665 * 652 * 4];
        for (var y = 10; y < 50; y++)
        for (var x = 10; x < 150; x++)
            pixels[(y * 665 + x) * 4 + 3] = 160;
        pixels[(200 * 665 + 450) * 4 + 3] = 255;
        var frame = new OffscreenFrameSnapshot(pixels, 665, 652, 1);
        var buttons = new List<(bool Down, int Button, float X, float Y)>();
        var wheel = 0;
        var host = DispatchProxy.Create<IHtmlOverlayHost, UiFixtureProxy>();
        ((UiFixtureProxy)host).Handler = (method, args) =>
        {
            switch (method.Name)
            {
                case "get_IsOverlayMode": return true;
                case "get_IsSuppressedOrHidden": case "get_IsCactbotRaidboss": return false;
                case "get_Settings": return settings;
                case "get_OverlayTitle": return "web-input";
                case "get_DefaultSize": return new Size(665, 652);
                case "get_ViewportWidth": return 665;
                case "get_ViewportHeight": return 652;
                case "get_Status": return OffscreenOverlayStatus.Ready;
                case "TryGetLatestFrame": args[0] = frame; return true;
                case "ForwardMouseButton":
                    buttons.Add(((bool)args[0]!, (int)args[1]!, (float)args[2]!, (float)args[3]!));
                    break;
                case "ForwardMouseWheel": wheel++; break;
            }
            return null;
        };

        using var renderer = new InGameOverlayRenderer(DispatchProxy.Create<ITextureProvider, UiFixtureProxy>(),
            new UiText(), () => { }, _ => { });
        var fusion = new GameUiFusionSettings();
        var wrap = DispatchProxy.Create<IDalamudTextureWrap, UiFixtureProxy>();
        ((UiFixtureProxy)(object)wrap).Handler = (method, _) => method.Name switch
        {
            "get_Width" => 665, "get_Height" => 652, "get_Handle" => new ImTextureID(42), _ => null,
        };
        // Stand in for the uploaded DX11 texture without creating a graphics device.
        var textures = (IDictionary)typeof(InGameOverlayRenderer)
            .GetField("textures", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        void Upload() => textures[host] = Activator.CreateInstance(
            textures.GetType().GenericTypeArguments[1], wrap, frame.FrameId, false);

        var behind = false;
        var clickedBehind = false;
        bool Draw(int x, int y, bool? down = null, int button = 0, bool scroll = false)
        {
            io.AddMousePosEvent(x + 60, y + 80);
            if (down is { } pressed) io.AddMouseButtonEvent(button, pressed);
            if (scroll) io.AddMouseWheelEvent(0, 1);
            ImGui.NewFrame();
            if (behind)
            {
                ImGui.SetNextWindowPos(new(350, 350));
                ImGui.SetNextWindowSize(new(100, 100));
                if (ImGui.Begin("##behind-web", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoFocusOnAppearing))
                    clickedBehind |= ImGui.InvisibleButton("underneath", new(64, 64));
                ImGui.End();
            }
            renderer.Draw([host], fusion, false);
            ImGui.Render();
            return io.WantCaptureMouse;
        }

        Upload();
        for (var i = 0; i < 3; i++) Draw(320, 300);
        if (Draw(320, 300, true) || Draw(320, 300, false) || Draw(320, 300, scroll: true) ||
            buttons.Count != 0 || wheel != 0)
            throw new Exception("Transparent web content captured game input.");
        if (!Draw(450, 200) || Draw(451, 200) || Draw(450, 201) ||
            !Draw(149, 49) || Draw(150, 49) || Draw(149, 50))
            throw new Exception("Web input extended beyond the last painted pixel.");
        if (!Draw(30, 20, true) || buttons is not [(true, 0, 30, 20)])
            throw new Exception("A visible web control missed the first click.");
        Draw(320, 300);
        Draw(320, 300, false);
        if (buttons is not [_, (false, 0, 320, 300)] || Draw(320, 300))
            throw new Exception("A drag outside the control lost its release or held the mouse.");
        Draw(30, 20, scroll: true);
        Draw(30, 20, true, 1);
        Draw(30, 20, false, 1);
        Draw(30, 20); // ImGui queues the wheel separately from motion and button events.
        if (wheel != 1 || buttons is not [_, _, (true, 1, 30, 20), (false, 1, 30, 20)])
            throw new Exception($"A visible web control missed the wheel or right click: wheel={wheel}, buttons={string.Join(',', buttons)}.");
        if (Draw(320, 300, true) || Draw(320, 300, false) || buttons.Count != 4)
            throw new Exception("Leaving a web control blocked a same-frame click on the game.");
        buttons.Clear();
        Draw(30, 20, true, 2);
        settings.SetClickThrough(true);
        Draw(30, 20);
        Draw(30, 20, false, 2);
        if (buttons is not [(true, 2, 30, 20), (false, 2, -1, -1)])
            throw new Exception("Toggling click-through left the middle button pressed.");
        buttons.Clear();
        if (Draw(30, 20, true) || Draw(30, 20, false) || buttons.Count != 0)
            throw new Exception("Full click-through kept a web control active.");
        settings.SetEditing(true);
        Draw(320, 300);
        if (!Draw(320, 300) || !settings.IsClickThrough)
            throw new Exception("Layout editing did not temporarily override full click-through.");
        settings.SetEditing(false);
        Draw(30, 20);
        if (Draw(30, 20) || !settings.IsClickThrough)
            throw new Exception("Leaving layout editing lost full click-through.");
        settings.SetClickThrough(false);
        Draw(30, 20);
        if (!Draw(30, 20)) throw new Exception("Disabling click-through did not restore controls.");
        behind = true;
        Draw(320, 300);
        Draw(320, 300, true);
        Draw(320, 300, false);
        if (!clickedBehind || buttons.Count != 0)
            throw new Exception("A transparent area blocked the ImGui window underneath.");
        behind = false;
        frame = frame with { FrameId = 2, RgbaPixels = new byte[pixels.Length] };
        Upload();
        Draw(30, 20);
        if (Draw(30, 20, true) || Draw(30, 20, false) || buttons.Count != 0)
            throw new Exception("An empty repaint retained a web input area.");
        settings.SetEditing(true);
        Draw(320, 300);
        if (!Draw(320, 300) || buttons.Count != 0)
            throw new Exception("An empty page prevented layout editing.");
        settings.SetEditing(false);
        Draw(320, 300);
        if (Draw(320, 300) || settings.IsClickThrough)
            throw new Exception("Finishing layout editing lost the interactive overlay preference.");
        io.AddMousePosEvent(-1, -1);
        Console.WriteLine("PASS  Native web input, blank clicks, drag release, wheel, click-through and editing");
    }
}
