using System.Drawing;
using System.Drawing.Imaging;
using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public sealed class WebOverlayRenderingTests
{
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
