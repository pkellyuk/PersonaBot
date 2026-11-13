using Avalonia;
using PersonaBot;
using Xunit;

public sealed class ChatLayoutTests
{
    [Theory]
    [InlineData(1200, 800, 460, 600, .95, .12)]
    [InlineData(280, 200, 460, 600, 1, 1)]
    [InlineData(600, 400, -200, 900, -2, 8)]
    [InlineData(0, 0, 460, 600, 1, 1)]
    [InlineData(1200, 800, double.NaN, double.PositiveInfinity, double.NaN, double.NegativeInfinity)]
    public void OverlayRemainsReachableAfterResizing(double w, double h, double width, double height, double x, double y)
    {
        var rect = ChatLayout.OverlayBounds(new Size(w, h), width, height, x, y);
        Assert.InRange(rect.Left, 0, w); Assert.InRange(rect.Top, 0, h);
        Assert.InRange(rect.Right, 0, w); Assert.InRange(rect.Bottom, 0, h);
        Assert.True(double.IsFinite(rect.Width) && double.IsFinite(rect.Height));
    }
    [Theory]
    [InlineData("left", "Left")]
    [InlineData("Top", "Top")]
    [InlineData(null, "Right")]
    [InlineData("unexpected", "Right")]
    public void DockPreferenceHandlesOldOrInvalidSettings(string? saved, string expected) => Assert.Equal(expected, ChatLayout.NormalizePosition(saved));
}
