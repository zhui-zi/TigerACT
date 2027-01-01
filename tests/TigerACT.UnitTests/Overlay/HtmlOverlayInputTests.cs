using System.Drawing;
using TigerACT.ActRuntime;
using static TigerACT.ActRuntime.HtmlOverlayInput;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public sealed class HtmlOverlayInputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingAndFinishingLayoutKeepTheSavedClickThroughChoice(bool clickThrough)
    {
        var settings = new HtmlOverlayWindowSettings();
        settings.SetClickThrough(clickThrough);
        settings.SetEditing(false);
        Assert.Equal(clickThrough, settings.IsClickThrough);

        settings.SetEditing(true);
        settings.SetEditing(true);
        Assert.True(settings.IsEditing);
        Assert.False(settings.IsLocked);
        Assert.False(settings.IsClickThroughActive);
        Assert.Equal(clickThrough, settings.IsClickThrough);
        var saved = Newtonsoft.Json.JsonConvert.SerializeObject(settings);
        var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<HtmlOverlayWindowSettings>(saved)!;
        Assert.False(restored.IsEditing);
        Assert.Equal(clickThrough, restored.IsClickThrough);

        settings.SetEditing(false);
        settings.SetEditing(false);
        Assert.True(settings.IsLocked);
        Assert.Equal(clickThrough, settings.IsClickThrough);
        Assert.Equal(clickThrough, settings.IsClickThroughActive);
    }

    [Fact]
    public void AnExplicitChoiceDuringEditingSurvivesLockingAndReload()
    {
        var settings = new HtmlOverlayWindowSettings();
        Assert.True(settings.IsClickThrough);
        settings.SetEditing(true);
        settings.SetClickThrough(false);
        settings.SetEditing(false);
        var saved = System.Text.Json.JsonSerializer.Serialize(settings);
        var restored = System.Text.Json.JsonSerializer.Deserialize<HtmlOverlayWindowSettings>(saved)!;
        Assert.False(restored.IsClickThrough);
        Assert.True(restored.IsLocked);

        restored.SetEditing(true);
        restored.SetClickThrough(true);
        Assert.False(restored.IsEditing);
        Assert.True(restored.IsLocked);
        Assert.True(restored.IsClickThrough);
        restored.SetClickThrough(false);
        restored.ResetRegistration();
        Assert.True(restored.IsClickThrough);
    }

    [Fact]
    public void HitRegionsClipBeforeScalingAndPadOutwardWithoutEscapingTheWindow()
    {
        var region = ParseRegion("""
            { "viewportWidth": 100, "viewportHeight": 50,
              "rectangles": [[-5, -2, 10.25, 5.5], [97.25, 49, 8, 4], [10.2, 4.7, 5, 3],
                             [10, 10, -2, 4], [0, 0, 0, 1], [110, 4, 5, 5], [1, 2], null] }
            """);
        Assert.NotNull(region);
        Assert.Equal(3, region.Rectangles.Length);
        var bounds = CalculateInputProxyRectangles(new Size(150, 100), region.ViewportSize, region.Rectangles);
        Assert.Equal(
            [Rectangle.FromLTRB(0, 0, 10, 9), Rectangle.FromLTRB(143, 96, 150, 100), Rectangle.FromLTRB(13, 7, 25, 18)],
            bounds);
    }

    [Fact]
    public void EmptyPageClearsHitRegionsButInvalidPageDoesNotReplaceThem()
    {
        var empty = ParseRegion("""{"viewportWidth": 1, "viewportHeight": 1, "rectangles": []}""");
        Assert.NotNull(empty);
        Assert.Empty(empty.Rectangles);
        Assert.Null(ParseRegion("""{"viewportWidth": 0, "viewportHeight": 1, "rectangles": []}"""));
        Assert.Null(ParseRegion("""{"viewportWidth": 1, "viewportHeight": 100001, "rectangles": []}"""));
        Assert.Null(ParseRegion("""{"viewportWidth": 1, "viewportHeight": 1}"""));
        var oversized = string.Join(',', Enumerable.Repeat("[0,0,1,1]", 2049));
        Assert.Null(ParseRegion($$"""{"viewportWidth": 1, "viewportHeight": 1, "rectangles": [{{oversized}}]}"""));
    }

    [Fact]
    public void PointerCoordinatesUseTheCurrentViewportAndStayInsideItsLastPixel()
    {
        var window = new Size(800, 600);
        var viewport = new SizeF(400, 450);
        Assert.Equal(new PointF(200, 225), CalculateBrowserInputPoint(window, viewport, new(400, 300)));
        Assert.Equal(new PointF(0, 449), CalculateBrowserInputPoint(window, viewport, new(-5, 700)));
        Assert.Equal(PointF.Empty, CalculateBrowserInputPoint(Size.Empty, viewport, new(5, 5)));
        Assert.Empty(CalculateInputProxyRectangles(window, SizeF.Empty, [new(1, 1, 2, 3)]));
    }

    [Fact]
    public void EditingStartsOnANewPressAndOnlyTheBottomCornerResizes()
    {
        Assert.True(ShouldBeginOverlayInteraction(true, true, true, false, true));
        Assert.False(ShouldBeginOverlayInteraction(true, true, true, true, true));
        Assert.False(ShouldBeginOverlayInteraction(false, true, true, false, true));
        Assert.False(ShouldBeginOverlayInteraction(true, false, true, false, true));
        Assert.False(ShouldBeginOverlayInteraction(true, true, true, false, false));
        Assert.False(HasExceededDragThreshold(Point.Empty, new(5, -5)));
        Assert.True(HasExceededDragThreshold(Point.Empty, new(-6, 0)));
        var start = new Rectangle(20, 30, 320, 240);
        var move = GetOverlayInteraction(start.Size, new(283, 220));
        var resize = GetOverlayInteraction(start.Size, new(284, 204));
        Assert.Equal(new Rectangle(28, 17, 320, 240),
            CalculateInteractionBounds(start, new(1, 14), new(9, 1), move));
        Assert.Equal(new Rectangle(20, 30, 120, 80),
            CalculateInteractionBounds(start, new(300, 200), Point.Empty, resize));
    }
}
