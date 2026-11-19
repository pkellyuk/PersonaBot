using Avalonia;
using PersonaBot;
using Xunit;

public sealed class MarkCaptionLayoutTests
{
    [Theory]
    [InlineData(1279, 799)]
    [InlineData(1279, 0)]
    [InlineData(0, 799)]
    [InlineData(0, 0)]
    public void CaptionsStayInsideEveryEdge(double x, double y)
    {
        var viewport = new Rect(6, 6, 1268, 788);
        var result = MarkCaptionLayout.Place(new Rect(x, y, 0, 0), new Size(324, 64), viewport, [], []);
        Assert.True(viewport.Contains(result));
    }

    [Fact]
    public void NearbyCaptionsStackWithoutCoveringTheirTarget()
    {
        var viewport = new Rect(0, 0, 640, 400);
        var target = new Rect(80, 100, 400, 50);
        var occupied = new List<Rect>();
        for (var i = 0; i < 3; i++)
        {
            var result = MarkCaptionLayout.Place(target, new Size(240, 40), viewport, occupied, [target]);
            Assert.True(viewport.Contains(result));
            Assert.False(result.Intersects(target));
            Assert.All(occupied, previous => Assert.False(result.Intersects(previous)));
            occupied.Add(result);
        }
    }

    [Fact]
    public void CaptionMovesAboveATargetAtTheBottomEdge()
    {
        var target = new Rect(100, 350, 400, 50);
        var result = MarkCaptionLayout.Place(target, new Size(240, 60), new Rect(0, 0, 640, 400), [], [target]);
        Assert.True(result.Bottom < target.Top);
    }

    [Fact]
    public void CaptionStaysNearItsTargetWhenThePreferredSpotIsBlocked()
    {
        var target = new Rect(40, 325, 200, 15);
        Rect[] occupied = [new(40, 361, 158, 33), new(350, 338, 112, 33)];
        var result = MarkCaptionLayout.Place(target, new Size(130, 33), new Rect(6, 6, 628, 388), occupied, [target]);
        // Above and below are both valid: the caption should remain close without covering the target.
        Assert.True(target.Inflate(12).Intersects(result));
        Assert.False(result.Intersects(target));
        Assert.All(occupied, previous => Assert.False(result.Intersects(previous)));
    }

    [Fact]
    public void OversizeCaptionFitsASmallViewport()
    {
        var viewport = new Rect(6, 6, 100, 40);
        var result = MarkCaptionLayout.Place(new Rect(100, 40, 0, 0), new Size(324, 116), viewport, [], []);
        Assert.Equal(viewport, result);
    }
}
