using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Text.Json;
using TigerACT.ActRuntime;
using TigerACT.Overlay;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public sealed class WebOverlayRenderingTests
{
    [Fact]
    public void LateExpandedFrameCannotReplaceCollapsedOrHiddenContent()
    {
        double latest = 0;
        string? Read(string data, double timestamp) => OffscreenHtmlOverlayHost.ReadScreencastData(
            JsonSerializer.SerializeToElement(new { data, metadata = new { timestamp } }), ref latest);
        Assert.Equal("collapsed", Read("collapsed", 100.932));
        Assert.Null(Read("expanded", 100.914));
        Assert.Null(Read("expanded", 100.920));
        Assert.Equal("hidden", Read("hidden", 101));
        Assert.Null(Read("collapsed", 100.998));
        Assert.Equal("no-time", OffscreenHtmlOverlayHost.ReadScreencastData(
            JsonSerializer.SerializeToElement(new { data = "no-time" }), ref latest));
        Assert.Equal("restored", Read("restored", 102));
    }

    [Fact]
    public void PointerRegionsIntersectAlphaAndExcludeDpiPadding()
    {
        var hit = new WebOverlayHitTest();
        var pixels = new byte[11 * 7 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
            if (i / 4 % 11 != 5) pixels[i + 3] = 128;
        }
        var frame = new OffscreenFrameSnapshot(pixels, 11, 7, 1);
        var visible = new Size(10, 6);
        var region = new HtmlOverlayInput.BrowserInputRegion(new SizeF(5, 3), [new(1, 1, 4, 2)]);
        Assert.Equal([new Rectangle(2, 2, 3, 4), new Rectangle(6, 2, 4, 4)],
            hit.GetAreas(frame, visible, region, Vector2.Zero).ToArray());
        Assert.True(hit.GetAreas(frame, visible, region with { Rectangles = [] }, Vector2.Zero).IsEmpty);
        Assert.Equal(2, hit.GetAreas(frame, visible, region, Vector2.Zero).Length);
        var empty = frame with { FrameId = 2, RgbaPixels = new byte[pixels.Length] };
        Assert.True(hit.GetAreas(empty, visible, region, Vector2.Zero).IsEmpty);
        Assert.True(hit.GetAreas(default, visible, null, Vector2.Zero).IsEmpty);
        Assert.True(hit.GetAreas(frame, new Size(12, 8), region, Vector2.Zero).IsEmpty);
    }

    [Fact]
    public void FragmentedCanvasKeepsExactCoverageAroundThePointer()
    {
        var hit = new WebOverlayHitTest();
        var pixels = new byte[128 * 128 * 4];
        for (var i = 0; i < 128 * 128; i++)
            if ((i % 128 + i / 128) % 2 == 0) pixels[i * 4 + 3] = 255;
        var frame = new OffscreenFrameSnapshot(pixels, 128, 128, 1);
        var visible = new Size(128, 128);
        var region = new HtmlOverlayInput.BrowserInputRegion(visible, [new(0, 0, 100, 128)]);
        foreach (var point in new[] { new Point(0, 0), new Point(63, 61), new Point(100, 100), new Point(98, 127) })
        {
            var areas = hit.GetAreas(frame, visible, region, new(point.X, point.Y)).ToArray();
            Assert.True(areas.Length <= 96);
            Assert.Equal(point.X < 100 && (point.X + point.Y) % 2 == 0, areas.Any(area => area.Contains(point)));
            Assert.All(areas, area =>
            {
                Assert.Equal(new Size(1, 1), area.Size);
                Assert.True(area.Left < 100 && (area.Left + area.Top) % 2 == 0);
            });
        }
        Assert.True(hit.GetAreas(frame, visible, region, new(float.NaN, 0)).IsEmpty);
        Assert.True(hit.GetAreas(frame, visible, region, new(128, 64)).IsEmpty);
    }

    [Theory]
    [InlineData(683, 684, 1.5)]
    [InlineData(731, 732, 1.5)]
    [InlineData(500, 501, 1.5)]
    [InlineData(683, 685, 1.75)]
    [InlineData(424, 426, 1.75)]
    [InlineData(732, 733, 1.25)]
    [InlineData(681, 684, 4.0)]
    [InlineData(683, 683, 1.0)]
    public void DpiRoundingKeepsOneSourcePixelPerScreenPixel(int viewport, int frame, double dpi)
    {
        var uv = (float)OffscreenHtmlOverlayHost.VisibleFrameFraction(viewport, frame, dpi);

        Assert.Equal(viewport, frame * uv, 3);
    }

    [Fact]
    public void ResizePreviewUsesTheWholePreviousFrame()
    {
        Assert.Equal(1.0, OffscreenHtmlOverlayHost.VisibleFrameFraction(640, 800, 1.5));
        Assert.Equal(1.0, OffscreenHtmlOverlayHost.VisibleFrameFraction(480, 400, 1.5));
        Assert.Equal(1.0, OffscreenHtmlOverlayHost.VisibleFrameFraction(684, 685, 1.5));
    }

    [Theory]
    [InlineData(0, 0, 1.5)]
    [InlineData(456, 488, 1.5)]
    [InlineData(391.4285888671875, 418.2857360839844, 1.75)]
    public void MouseCoordinatesMatchVisiblePixelsWithOrWithoutFrameMetadata(double width, double height, double dpi)
    {
        var (x, y) = OffscreenHtmlOverlayHost.MapPhysicalToCssPoint(682, 730, 683, 731, width, height, dpi, 1.25);

        Assert.Equal(682 / (dpi * 1.25), x, 6);
        Assert.Equal(730 / (dpi * 1.25), y, 6);
    }

    [Fact]
    public void LeavingAControlClearsHoverWithoutMovingDragsToTheOppositeEdge()
    {
        Assert.Equal((-1d, -1d), OffscreenHtmlOverlayHost.MapPhysicalToCssPoint(-1, -1, 600, 400, 0, 0, 2, 2.5));
        Assert.Equal((120d, 20d), OffscreenHtmlOverlayHost.MapPhysicalToCssPoint(650, 100, 600, 400, 0, 0, 2, 2.5));
    }

    [Theory]
    [InlineData(-10, 15)]
    [InlineData(16, 30)]
    [InlineData(30, 30)]
    [InlineData(34, 60)]
    [InlineData(60, 60)]
    public void CaptureAndSettingsAgreeOnFrameRate(int requested, int expected)
    {
        var settings = new GameUiFusionSettings { OffscreenOverlayTargetFps = requested };
        settings.Normalize();
        var stream = new OffscreenFrameStream { TargetFps = requested };
        Assert.Equal(expected, settings.OffscreenOverlayTargetFps);
        Assert.Equal(expected, stream.TargetFps);
        Assert.Equal(expected, settings.Clone().OffscreenOverlayTargetFps);
    }

    [Fact]
    public async Task CoalescingProtectsReadersAndSkipsUnchangedTextures()
    {
        static string Frame(Color color)
        {
            using var image = new Bitmap(8, 4);
            image.SetPixel(0, 0, color);
            using var output = new MemoryStream();
            image.Save(output, ImageFormat.Png);
            return Convert.ToBase64String(output.ToArray());
        }

        var red = Frame(Color.Red);
        var blue = Frame(Color.Blue);
        var frames = new OffscreenFrameStream { TargetFps = 15 };
        var delay = System.Diagnostics.Stopwatch.StartNew();
        await frames.Submit(red);
        using var first = frames.Acquire(0);
        Assert.NotNull(first);
        var before = frames.Revision;
        for (var i = 0; i < 100; i++) _ = frames.Submit(red);
        await frames.Submit(blue);
        Assert.True(delay.ElapsedMilliseconds >= 40);
        await frames.Submit(red, before);
        Assert.Equal(255, first.Frame.RgbaPixels[0]);
        Assert.Equal(0, first.Frame.RgbaPixels[2]);
        first.Dispose();
        using var second = frames.Acquire(first.Frame.FrameId);
        Assert.NotNull(second);
        Assert.Equal(first.Frame.FrameId + 1, second.Frame.FrameId);
        Assert.Equal(255, second.Frame.RgbaPixels[2]);
        second.Dispose();
        await frames.Submit(blue);
        Assert.Null(frames.Acquire(second.Frame.FrameId));
        await frames.Submit("bad frame");
        await frames.Submit(Convert.ToBase64String([1, 2, 3]));
        Assert.Null(frames.Acquire(second.Frame.FrameId));
        Assert.Throws<ArgumentNullException>(() => OffscreenFrameDecoder.DecodePngToStraightRgba(null!, out _, out _));
        await frames.Submit(red);
        using var third = frames.Acquire(second.Frame.FrameId);
        Assert.NotNull(third);
        Assert.Same(first.Frame.RgbaPixels, third.Frame.RgbaPixels);
        frames.Reset();
        Assert.False(frames.TryCopy(out _));
        await frames.Submit(red, before);
        Assert.False(frames.TryCopy(out _));
    }

    [Fact]
    public void ScreenshotAndScreencastProduceTheSameTranslucentColor()
    {
        static byte[] Png(Color color)
        {
            using var bitmap = new Bitmap(1, 1);
            bitmap.SetPixel(0, 0, color);
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        var screenshot = Png(Color.FromArgb(128, 32, 64, 96));
        var screencast = Png(Color.FromArgb(128, 16, 32, 48));
        var still = OffscreenFrameDecoder.DecodeScreenshotToStraightRgba(screenshot, out _, out _);
        var live = OffscreenFrameDecoder.DecodePngToStraightRgba(screencast, out _, out _);

        Assert.Equal(new byte[] { 32, 64, 96, 128 }, still);
        Assert.Equal(still, live);
    }
}
