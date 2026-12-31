using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.UI;

namespace TigerACT.Overlay;

/// <summary>
/// Renders offscreen WebView2 HTML overlays directly inside Dalamud's ImGui pipeline
/// using DX11 textures via ITextureProvider, eliminating top-level WinForms windows,
/// focus stealing, fullscreen incompatibilities, and OS cursor fights.
/// </summary>
internal sealed class InGameOverlayRenderer : IDisposable
{
    private const float UtilityHeaderHeight = 30f;
    private const float EditHeaderHeight = 28f;
    internal const int TextureDisposeDelayFrames = 3;

    private readonly ITextureProvider textureProvider;
    private readonly UiText text;
    private readonly Action saveConfiguration;
    private readonly Action<string> closeCactbotModule;
    private readonly IPluginLog? log;
    private readonly NativeCactbotOverlayRenderer nativeCactbotRenderer;
    private readonly Dictionary<IHtmlOverlayHost, TextureSlot> textures = [];
    private readonly Dictionary<IHtmlOverlayHost, bool> lastShowHeaderState = [];
    private readonly HashSet<HtmlOverlayWindowSettings> dirtyBounds = [];
    private readonly Queue<(IDalamudTextureWrap Wrap, long DisposeAfterFrame)> deferredDisposals = [];
    private readonly HashSet<IHtmlOverlayHost> activeThisFrame = [];
    private readonly Dictionary<IHtmlOverlayHost, (float X, float Y, int Buttons)> lastMouseStates = [];
    private long frameIndex;
    private bool disposed;

    public InGameOverlayRenderer(
        ITextureProvider textureProvider,
        UiText text,
        Action saveConfiguration,
        Action<string> closeCactbotModule,
        IPluginLog? log = null)
    {
        this.textureProvider = textureProvider;
        this.text = text;
        this.saveConfiguration = saveConfiguration;
        this.closeCactbotModule = closeCactbotModule;
        this.log = log;
        nativeCactbotRenderer = new NativeCactbotOverlayRenderer(text, saveConfiguration);
    }

    public int ActiveNativeWindowCount { get; private set; }

    internal void DrawRaidboss(NativeCactbotSnapshot snapshot, HtmlOverlayWindowSettings settings, string name,
        TigerACT.Plugin.CactbotAppearance appearance)
    {
        nativeCactbotRenderer.Appearance = appearance;
        nativeCactbotRenderer.Draw(snapshot, settings, name);
        ActiveNativeWindowCount++;
    }

    public void Draw(
        IReadOnlyList<IHtmlOverlayHost> hosts,
        GameUiFusionSettings fusionSettings,
        bool suppressOverlays)
    {
        if (disposed)
        {
            return;
        }

        frameIndex++;
        FlushDeferredDisposals(force: false);
        activeThisFrame.Clear();
        var drawnCount = 0;

        for (var index = 0; index < hosts.Count; index++)
        {
            var host = hosts[index];
            var settings = host.Settings;
            var isEditing = settings?.IsEditing == true;

            // Editing stays visible so the player can always finish positioning.
            if (!isEditing && (suppressOverlays || host.IsSuppressedOrHidden))
            {
                continue;
            }

            drawnCount++;
            try
            {
                if (fusionSettings.NativeCactbotRaidboss &&
                    host.IsCactbotRaidboss &&
                    host.IsOverlayMode &&
                    settings is not null)
                {
                    nativeCactbotRenderer.Draw(host.LatestCactbotSnapshot, settings, host.OverlayTitle);
                    continue;
                }

                activeThisFrame.Add(host);
                DrawWebViewHost(host, settings);
            }
            catch (Exception ex)
            {
                log?.Error(ex, $"In-game overlay render failed for '{host.OverlayTitle}'.");
            }
        }

        if (dirtyBounds.Count > 0 && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            dirtyBounds.Clear();
            saveConfiguration();
        }

        ActiveNativeWindowCount = drawnCount;
        CleanupStaleTextures();
    }

    private void DrawWebViewHost(IHtmlOverlayHost host, HtmlOverlayWindowSettings? settings)
    {
        var isOverlay = host.IsOverlayMode;
        var isEditing = isOverlay && settings?.IsEditing == true;
        var isLocked = isOverlay && settings?.IsLocked == true && !isEditing;
        var isClickThrough = isOverlay && settings?.IsClickThrough == true && !isEditing;
        var showHeader = !isOverlay || isEditing;
        var headerHeight = isOverlay ? EditHeaderHeight : UtilityHeaderHeight;

        var viewport = ImGui.GetMainViewport();
        if (viewport.Size.X <= 1f || viewport.Size.Y <= 1f)
        {
            return;
        }

        var uiScale = MathF.Max(1f, (float)OffscreenHtmlOverlayHost.ResolveProcessDpiScale());
        var maxViewportWidth = Math.Max(80, (int)MathF.Floor(viewport.Size.X));
        var maxViewportHeight = Math.Max(60, (int)MathF.Floor(viewport.Size.Y));
        var defaultWidth = Math.Min((int)MathF.Round(Math.Max(200, host.DefaultSize.Width) * uiScale), Math.Max(80, (int)(maxViewportWidth * 0.85f)));
        var defaultHeight = Math.Min((int)MathF.Round(Math.Max(120, host.DefaultSize.Height) * uiScale), Math.Max(60, (int)(maxViewportHeight * 0.85f)));
        var width = Math.Clamp(settings?.Width ?? defaultWidth, 80, maxViewportWidth);
        var height = Math.Clamp(settings?.Height ?? defaultHeight, 60, maxViewportHeight);
        var maxPosX = viewport.Pos.X + MathF.Max(0f, viewport.Size.X - 80f);
        var maxPosY = viewport.Pos.Y + MathF.Max(0f, viewport.Size.Y - 60f);
        var posX = settings?.Left is { } savedLeft
            ? Math.Clamp((float)savedLeft, viewport.Pos.X, maxPosX)
            : viewport.Pos.X + ((viewport.Size.X - width) * 0.5f);
        var posY = settings?.Top is { } savedTop
            ? Math.Clamp((float)savedTop, viewport.Pos.Y, maxPosY)
            : viewport.Pos.Y + ((viewport.Size.Y - height) * 0.5f);

        var flags = ImGuiWindowFlags.NoTitleBar |
                    ImGuiWindowFlags.NoCollapse |
                    ImGuiWindowFlags.NoScrollbar |
                    ImGuiWindowFlags.NoScrollWithMouse |
                    ImGuiWindowFlags.NoSavedSettings;

        if (isOverlay && !isEditing)
        {
            flags |= ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav;
        }

        if (isLocked)
        {
            flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize;
        }

        if (isClickThrough)
        {
            flags |= ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoBringToFrontOnFocus;
        }

        var headerToggled = !lastShowHeaderState.TryGetValue(host, out var prevShowHeader) || prevShowHeader != showHeader;
        lastShowHeaderState[host] = showHeader;

        if (isEditing && headerToggled) ImGui.SetNextWindowFocus();
        var needsBounds = settings is { Left: null } or { Top: null } or { Width: null } or { Height: null };
        var posCond = isOverlay && (needsBounds || isLocked) ? ImGuiCond.Always : ImGuiCond.Appearing;
        var sizeCond = headerToggled || (isOverlay && needsBounds) ? ImGuiCond.Always : posCond;
        var minWindowWidth = 80f;
        var minWindowHeight = 60f + (showHeader ? headerHeight : 0f);
        var maxWindowWidth = MathF.Max(minWindowWidth, viewport.Size.X);
        var maxWindowHeight = MathF.Max(minWindowHeight, viewport.Size.Y);
        ImGui.SetNextWindowPos(new Vector2(posX, posY), posCond);
        ImGui.SetNextWindowSize(new Vector2(width, height + (showHeader ? headerHeight : 0f)), sizeCond);
        ImGui.SetNextWindowSizeConstraints(
            new Vector2(minWindowWidth, minWindowHeight),
            new Vector2(maxWindowWidth, maxWindowHeight));

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        if (isEditing)
        {
            ImGui.SetNextWindowBgAlpha(0.28f);
            ImGui.PushStyleColor(ImGuiCol.Border, UiTheme.Accent);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, MathF.Max(1f, ImGui.GetStyle().WindowBorderSize));
        }
        else if (isOverlay)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        }

        var windowId = $"###dact-native-web-{host.OverlayTitle}";
        var opened = ImGui.Begin(windowId, flags);
        try
        {
            if (opened)
            {
                var windowOrigin = ImGui.GetCursorScreenPos();
                var windowAvail = ImGui.GetContentRegionAvail();
                if (showHeader)
                {
                    DrawHeader(host, settings, isOverlay, windowOrigin, windowAvail.X, headerHeight);
                }

                var rawOrigin = showHeader
                    ? windowOrigin + new Vector2(0f, headerHeight)
                    : windowOrigin;
                var contentOrigin = new Vector2(MathF.Floor(rawOrigin.X), MathF.Floor(rawOrigin.Y));
                var contentSize = new Vector2(
                    MathF.Max(0f, windowAvail.X),
                    MathF.Max(0f, windowAvail.Y - (showHeader ? headerHeight : 0f)));
                var targetWidth = Math.Max(80, (int)MathF.Round(contentSize.X));
                var targetHeight = Math.Max(60, (int)MathF.Round(contentSize.Y));
                host.ResizeViewport(targetWidth, targetHeight);

                if (settings is not null && (!isLocked || isEditing) && !headerToggled)
                {
                    PersistBoundsIfChanged(settings, showHeader ? headerHeight : 0f);
                }

                var wrap = SyncTexture(host);
                var draw = ImGui.GetWindowDrawList();
                var contentMax = contentOrigin + new Vector2(targetWidth, targetHeight);

                if (wrap is not null)
                {
                    var uvMax = new Vector2(
                        (float)OffscreenHtmlOverlayHost.VisibleFrameFraction(host.ViewportWidth, wrap.Width, uiScale),
                        (float)OffscreenHtmlOverlayHost.VisibleFrameFraction(host.ViewportHeight, wrap.Height, uiScale));
                    draw.AddImage(wrap.Handle, contentOrigin, contentMax, Vector2.Zero, uvMax);
                }
                else if (showHeader || host.Status == OffscreenOverlayStatus.Error)
                {
                    DrawStatusPlaceholder(draw, host, contentOrigin, contentMax);
                }

                // Forward interactive mouse/keyboard/IME input when not click-through and not in layout edit mode.
                if (!isClickThrough && !isEditing)
                {
                    DrawInteractiveInputSurface(host, contentOrigin, new Vector2(targetWidth, targetHeight));
                }
            }
        }
        finally
        {
            ImGui.End();
            if (isEditing) ImGui.PopStyleColor();
            ImGui.PopStyleVar(isOverlay ? 2 : 1);
        }
    }

    private void DrawHeader(
        IHtmlOverlayHost host,
        HtmlOverlayWindowSettings? settings,
        bool isOverlay,
        Vector2 start,
        float width,
        float headerHeight)
    {
        var draw = ImGui.GetWindowDrawList();
        var clampedWidth = MathF.Max(1f, width);

        draw.AddRectFilled(
            start,
            start + new Vector2(clampedWidth, headerHeight),
            ImGui.GetColorU32(UiTheme.WithAlpha(UiTheme.WindowBg, 0.94f)),
            ImGui.GetStyle().WindowRounding, ImDrawFlags.RoundCornersTop);

        var rightX = clampedWidth - 8f;
        var buttonPadding = MathF.Max(16f, 2f * ImGui.GetStyle().FramePadding.X);
        var closeLabel = text.Get("关闭", "Close");
        var closeWidth = ImGui.CalcTextSize(closeLabel).X + buttonPadding;
        rightX -= closeWidth;
        if (rightX >= 4f)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(rightX, 4f));
            if (ImGui.SmallButton($"{closeLabel}##native-close-{host.OverlayTitle}"))
            {
                if (isOverlay && SelfHostedActRuntime.IsCactbotOverlayName(host.OverlayTitle) && !host.IsCactbotRaidboss)
                    closeCactbotModule(host.OverlayTitle);
                else
                {
                    host.Hide();
                    if (settings != null) saveConfiguration();
                }
            }
        }

        var reloadLabel = text.Get("刷新", "Reload");
        var reloadWidth = ImGui.CalcTextSize(reloadLabel).X + buttonPadding;
        rightX -= reloadWidth + 6f;
        if (rightX >= 8f)
        {
            ImGui.SetCursorScreenPos(start + new Vector2(rightX, 4f));
            if (ImGui.SmallButton($"{reloadLabel}##native-reload-{host.OverlayTitle}"))
            {
                host.Reload();
            }
        }

        if (isOverlay && settings is not null)
        {
            var lockLabel = text.Get("完成并锁定", "Lock");
            var lockWidth = ImGui.CalcTextSize(lockLabel).X + buttonPadding;
            rightX -= lockWidth + 6f;
            if (rightX >= 8f)
            {
                ImGui.SetCursorScreenPos(start + new Vector2(rightX, 4f));
                if (ImGui.SmallButton($"{lockLabel}##native-lock-{host.OverlayTitle}"))
                {
                    settings.SetEditing(false);
                    saveConfiguration();
                    host.ApplySettings();
                }
            }
        }

        var displayTitle = !string.IsNullOrWhiteSpace(settings?.DisplayName)
            ? settings.DisplayName
            : host.OverlayTitle;
        var titleText = isOverlay
            ? $"{displayTitle}  ({text.Get("原生融合 · 拖拽调整", "Native · Drag/Resize")})"
            : $"{displayTitle}  ({text.Get("游戏内窗口", "In-Game")})";
        var titleMaxX = MathF.Max(start.X + 10f, start.X + rightX - 6f);
        if (titleMaxX > start.X + 16f)
        {
            draw.PushClipRect(start + new Vector2(8f, 0f), new Vector2(titleMaxX, start.Y + headerHeight), true);
            try
            {
                draw.AddText(
                    start + new Vector2(10f, (headerHeight - ImGui.GetTextLineHeight()) * 0.5f),
                    ImGui.GetColorU32(UiTheme.TextPrimary),
                    titleText);
            }
            finally
            {
                draw.PopClipRect();
            }
        }
    }

    private void DrawStatusPlaceholder(
        ImDrawListPtr draw,
        IHtmlOverlayHost host,
        Vector2 min,
        Vector2 max)
    {
        draw.AddRectFilled(min, max, ImGui.GetColorU32(UiTheme.WithAlpha(UiTheme.WindowBg, 0.85f)));
        var message = host.Status == OffscreenOverlayStatus.Error
            ? $"{text.Get("悬浮窗渲染异常", "Overlay error")}: {host.StatusDetail}"
            : text.Get("正在初始化游戏内原生 WebView2 渲染…", "Initializing in-game native WebView2 renderer…");
        var padding = 12f;
        var wrapWidth = MathF.Max(60f, (max.X - min.X) - (padding * 2f));
        var msgSize = ImGui.CalcTextSize(message, false, wrapWidth);
        var center = new Vector2(
            MathF.Max(min.X + padding, min.X + ((max.X - min.X - msgSize.X) * 0.5f)),
            MathF.Max(min.Y + padding, min.Y + ((max.Y - min.Y - msgSize.Y) * 0.5f)));
        draw.PushClipRect(min + new Vector2(padding, padding), max - new Vector2(padding, padding), true);
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), center, ImGui.GetColorU32(UiTheme.TextSecondary), message, wrapWidth);
        draw.PopClipRect();
    }

    private void DrawInteractiveInputSurface(
        IHtmlOverlayHost host,
        Vector2 origin,
        Vector2 size)
    {
        if (size.X <= 0 || size.Y <= 0)
        {
            return;
        }

        ImGui.SetCursorScreenPos(origin);
        ImGui.InvisibleButton(
            $"###native-web-surface-{host.OverlayTitle}",
            size,
            ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);

        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var windowFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        var io = ImGui.GetIO();
        var scaleX = host.ViewportWidth > 0 ? host.ViewportWidth / size.X : 1f;
        var scaleY = host.ViewportHeight > 0 ? host.ViewportHeight / size.Y : 1f;
        var rawLocal = io.MousePos - origin;
        var local = new Vector2(rawLocal.X * scaleX, rawLocal.Y * scaleY);
        var buttonsMask = BuildButtonsMask();

        var releasedOutside = lastMouseStates.TryGetValue(host, out var last) && (last.Buttons & ~buttonsMask) != 0;
        if (hovered || active || releasedOutside)
        {
            if (!lastMouseStates.TryGetValue(host, out var prev) ||
                MathF.Abs(prev.X - local.X) >= 0.5f ||
                MathF.Abs(prev.Y - local.Y) >= 0.5f ||
                prev.Buttons != buttonsMask)
            {
                lastMouseStates[host] = (local.X, local.Y, buttonsMask);
                host.ForwardMouseMove(local.X, local.Y, buttonsMask);
            }

            ForwardButtonTransition(host, ImGuiMouseButton.Left, 0, local, buttonsMask);
            ForwardButtonTransition(host, ImGuiMouseButton.Right, 1, local, buttonsMask);
            ForwardButtonTransition(host, ImGuiMouseButton.Middle, 2, local, buttonsMask);

            if (hovered && (MathF.Abs(io.MouseWheel) > 0.001f || MathF.Abs(io.MouseWheelH) > 0.001f))
            {
                // Chromium wheel deltas are inverted relative to ImGui scroll direction.
                host.ForwardMouseWheel(local.X, local.Y, -io.MouseWheelH * 100f, -io.MouseWheel * 100f);
            }
        }

        if (windowFocused && (hovered || active))
        {
            ImGui.SetNextFrameWantCaptureKeyboard(true);
            ForwardKeyboardAndImeInput(host, io);
        }
    }

    private static void ForwardButtonTransition(
        IHtmlOverlayHost host,
        ImGuiMouseButton imguiButton,
        int cdpButton,
        Vector2 local,
        int buttonsMask)
    {
        if (ImGui.IsMouseClicked(imguiButton))
        {
            var clicks = ImGui.IsMouseDoubleClicked(imguiButton) ? 2 : 1;
            host.ForwardMouseButton(true, cdpButton, local.X, local.Y, clicks, buttonsMask);
        }

        if (ImGui.IsMouseReleased(imguiButton))
        {
            host.ForwardMouseButton(false, cdpButton, local.X, local.Y, 1, buttonsMask);
        }
    }

    private static unsafe void ForwardKeyboardAndImeInput(IHtmlOverlayHost host, ImGuiIOPtr io)
    {
        var modifiers = (io.KeyAlt ? 1 : 0) |
                        (io.KeyCtrl ? 2 : 0) |
                        (io.KeyShift ? 8 : 0);

        // Handle clipboard paste seamlessly via Input.insertText
        if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.V))
        {
            var clip = ImGui.GetClipboardText();
            if (!string.IsNullOrEmpty(clip))
            {
                host.ForwardTextInput(clip);
            }
        }

        foreach (var mapping in SpecialKeys)
        {
            if (ImGui.IsKeyPressed(mapping.ImGuiKey))
            {
                host.ForwardKeyEvent(true, mapping.VirtualKey, mapping.Key, mapping.Code, modifiers);
            }

            if (ImGui.IsKeyReleased(mapping.ImGuiKey))
            {
                host.ForwardKeyEvent(false, mapping.VirtualKey, mapping.Key, mapping.Code, modifiers);
            }
        }

        // Forward typed Unicode characters (including Chinese IME composition results).
        var queue = io.InputQueueCharacters;
        if (queue.Size > 0)
        {
            var chars = new char[queue.Size];
            var count = 0;
            for (var i = 0; i < queue.Size; i++)
            {
                var ch = (char)queue.Data[i];
                if (ch >= 0x20 && ch != 0x7F)
                {
                    chars[count++] = ch;
                }
            }

            if (count > 0)
            {
                host.ForwardTextInput(new string(chars, 0, count));
            }
        }
    }

    private static int BuildButtonsMask()
        => (ImGui.IsMouseDown(ImGuiMouseButton.Left) ? 1 : 0) |
           (ImGui.IsMouseDown(ImGuiMouseButton.Right) ? 2 : 0) |
           (ImGui.IsMouseDown(ImGuiMouseButton.Middle) ? 4 : 0);

    private void PersistBoundsIfChanged(HtmlOverlayWindowSettings settings, float headerHeight)
    {
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var left = (int)MathF.Round(pos.X);
        var top = (int)MathF.Round(pos.Y);
        var width = Math.Max(80, (int)MathF.Round(size.X));
        var height = Math.Max(60, (int)MathF.Round(size.Y - headerHeight));

        if (settings.Left != left || settings.Top != top || settings.Width != width || settings.Height != height)
        {
            settings.Left = left;
            settings.Top = top;
            settings.Width = width;
            settings.Height = height;
            dirtyBounds.Add(settings);
        }
    }

    private IDalamudTextureWrap? SyncTexture(IHtmlOverlayHost host)
    {
        if (host.Status is OffscreenOverlayStatus.Error or OffscreenOverlayStatus.Initializing)
        {
            RetireTexture(host);
            return null;
        }

        textures.TryGetValue(host, out var slot);
        var stream = (host as OffscreenHtmlOverlayHost)?.Frames;
        using var lease = stream?.Acquire(slot?.FrameId ?? 0);
        OffscreenFrameSnapshot frame;
        if (lease != null) frame = lease.Frame;
        else if (stream != null || !host.TryGetLatestFrame(out frame) || slot?.FrameId == frame.FrameId)
            return slot?.Wrap;
        if (frame.Width <= 0 || frame.Height <= 0 ||
            (long)frame.Width * frame.Height * 4 != frame.RgbaPixels.Length) return slot?.Wrap;

        var sameSize = slot != null && slot.Wrap.Width == frame.Width && slot.Wrap.Height == frame.Height;
        var spec = RawImageSpecification.Rgba32(frame.Width, frame.Height);
        if (!sameSize || slot!.Dynamic || frameIndex >= slot.RetryAt)
        {
            IDalamudTextureWrap? candidate = null;
            try
            {
                var target = sameSize && slot!.Dynamic ? slot!.Wrap :
                    candidate = textureProvider.CreateEmpty(spec, false, true, $"TigerACT.NativeOverlay.{host.OverlayTitle}");
                if (OverlayTextureUpload.TryWrite((nint)target.Handle.Handle, frame))
                {
                    if (candidate != null)
                    {
                        RetireTexture(host);
                        textures[host] = new(candidate, frame.FrameId, true);
                        candidate = null;
                    }
                    else slot!.FrameId = frame.FrameId;
                    return target;
                }
            }
            catch (Exception ex)
            {
                log?.Warning($"Dynamic overlay texture unavailable: {ex.Message}");
            }
            finally { candidate?.Dispose(); }
        }

        try
        {
            var next = textureProvider.CreateFromRaw(spec, frame.RgbaPixels, $"TigerACT.NativeOverlay.{host.OverlayTitle}");
            RetireTexture(host);
            textures[host] = new(next, frame.FrameId, false)
            {
                RetryAt = sameSize && !slot!.Dynamic && slot.RetryAt > frameIndex ? slot.RetryAt : frameIndex + 60,
            };
            return next;
        }
        catch { return slot?.Wrap; }
    }

    private void RetireTexture(IHtmlOverlayHost host)
    {
        if (textures.Remove(host, out var slot))
            deferredDisposals.Enqueue((slot.Wrap, frameIndex + TextureDisposeDelayFrames));
    }

    private void FlushDeferredDisposals(bool force)
    {
        while (deferredDisposals.Count > 0)
        {
            if (!force && deferredDisposals.Peek().DisposeAfterFrame > frameIndex)
            {
                break;
            }

            try
            {
                deferredDisposals.Dequeue().Wrap.Dispose();
            }
            catch
            {
            }
        }
    }

    private void CleanupStaleTextures()
    {
        foreach (var host in lastMouseStates.Keys)
            if (!activeThisFrame.Contains(host)) lastMouseStates.Remove(host);
        if (textures.Count == 0 && lastShowHeaderState.Count == 0)
        {
            return;
        }

        List<IHtmlOverlayHost>? stale = null;
        foreach (var host in textures.Keys)
        {
            if (!activeThisFrame.Contains(host))
            {
                stale ??= [];
                stale.Add(host);
            }
        }

        if (stale is not null)
        {
            foreach (var host in stale)
            {
                RetireTexture(host);
            }
        }

        List<IHtmlOverlayHost>? staleStates = null;
        foreach (var host in lastShowHeaderState.Keys)
        {
            if (!activeThisFrame.Contains(host))
            {
                staleStates ??= [];
                staleStates.Add(host);
            }
        }

        if (staleStates is not null)
        {
            foreach (var host in staleStates)
            {
                lastShowHeaderState.Remove(host);
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        lastMouseStates.Clear();
        foreach (var slot in textures.Values)
        {
            try
            {
                slot.Wrap.Dispose();
            }
            catch
            {
            }
        }

        textures.Clear();
        lastShowHeaderState.Clear();
        dirtyBounds.Clear();
        FlushDeferredDisposals(force: true);
    }

    private sealed class TextureSlot(IDalamudTextureWrap wrap, long frameId, bool dynamic)
    {
        public IDalamudTextureWrap Wrap { get; } = wrap;
        public bool Dynamic { get; } = dynamic;
        public long RetryAt { get; init; }
        public long FrameId { get; set; } = frameId;
    }

    private readonly record struct KeyMapping(ImGuiKey ImGuiKey, int VirtualKey, string Key, string Code);

    private static readonly KeyMapping[] SpecialKeys =
    [
        new(ImGuiKey.Backspace, 0x08, "Backspace", "Backspace"),
        new(ImGuiKey.Tab, 0x09, "Tab", "Tab"),
        new(ImGuiKey.Enter, 0x0D, "Enter", "Enter"),
        new(ImGuiKey.KeypadEnter, 0x0D, "Enter", "NumpadEnter"),
        new(ImGuiKey.Escape, 0x1B, "Escape", "Escape"),
        new(ImGuiKey.PageUp, 0x21, "PageUp", "PageUp"),
        new(ImGuiKey.PageDown, 0x22, "PageDown", "PageDown"),
        new(ImGuiKey.End, 0x23, "End", "End"),
        new(ImGuiKey.Home, 0x24, "Home", "Home"),
        new(ImGuiKey.LeftArrow, 0x25, "ArrowLeft", "ArrowLeft"),
        new(ImGuiKey.UpArrow, 0x26, "ArrowUp", "ArrowUp"),
        new(ImGuiKey.RightArrow, 0x27, "ArrowRight", "ArrowRight"),
        new(ImGuiKey.DownArrow, 0x28, "ArrowDown", "ArrowDown"),
        new(ImGuiKey.Delete, 0x2E, "Delete", "Delete"),
        new(ImGuiKey.A, 0x41, "a", "KeyA"),
        new(ImGuiKey.C, 0x43, "c", "KeyC"),
        new(ImGuiKey.X, 0x58, "x", "KeyX"),
        new(ImGuiKey.Z, 0x5A, "z", "KeyZ"),
    ];
}
