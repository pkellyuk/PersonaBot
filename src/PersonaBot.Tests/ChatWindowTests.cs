using Avalonia;
using PersonaBot;
using Xunit;

/// <summary>The floating chat resized from any edge or corner, like a desktop window.</summary>
public sealed class ChatWindowTests
{
    private static readonly Size Body = new(1200, 800);
    private static readonly Rect Window = new(600, 100, 460, 600);

    [Fact]
    public void TheLeftEdgeGrowsLeftAndKeepsTheRightEdge()
    {
        var rect = ChatLayout.Resize(Window, new Vector(-150, 40), left: true, top: false, right: false, bottom: false, Body);
        Assert.Equal(new Rect(450, 100, 610, 600), rect);
    }

    [Fact]
    public void TheTopLeftCornerMovesBothEdges()
    {
        var rect = ChatLayout.Resize(Window, new Vector(-100, -50), left: true, top: true, right: false, bottom: false, Body);
        Assert.Equal(new Rect(500, 50, 560, 650), rect);
    }

    [Fact]
    public void ResizingStopsAtTheMinimumAndTheBodysEdges()
    {
        var shrunk = ChatLayout.Resize(Window, new Vector(400, 500), left: true, top: true, right: false, bottom: false, Body);
        Assert.Equal((ChatLayout.MinWidth, ChatLayout.MinHeight), (shrunk.Width, shrunk.Height));
        Assert.Equal((Window.Right, Window.Bottom), (shrunk.Right, shrunk.Bottom));
        var grown = ChatLayout.Resize(Window, new Vector(900, 900), left: false, top: false, right: true, bottom: true, Body);
        Assert.Equal(new Rect(600, 100, 600, 700), grown);
        var pastLeft = ChatLayout.Resize(Window, new Vector(-2000, 0), left: true, top: false, right: false, bottom: false, Body);
        Assert.Equal(0, pastLeft.X);
    }

    [Theory]
    [InlineData(450, 100, 610, 600)]
    [InlineData(0, 0, 400, 300)]
    [InlineData(800, 500, 400, 300)]
    public void SavedSettingsPlaceTheWindowBackWhereItWas(double x, double y, double width, double height)
    {
        var rect = new Rect(x, y, width, height);
        var (w, h, fx, fy) = ChatLayout.FromRect(Body, rect);
        var placed = ChatLayout.OverlayBounds(Body, w, h, fx, fy);
        Assert.Equal(rect.X, placed.X, 6);
        Assert.Equal(rect.Y, placed.Y, 6);
        Assert.Equal(rect.Width, placed.Width, 6);
        Assert.Equal(rect.Height, placed.Height, 6);
    }
}
