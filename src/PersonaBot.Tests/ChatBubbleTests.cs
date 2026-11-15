using Avalonia;
using PersonaBot;
using Xunit;

/// <summary>The floating chat minimised to the bot: where it sits, which way its bubbles grow, what they show.</summary>
public sealed class ChatBubbleTests
{
    private static readonly Size Body = new(1600, 900);

    [Fact]
    public void BottomRightBotGrowsBubblesUpAndLeft()
    {
        var (bot, right, below) = ChatBubbleLayout.Place(Body, 1, 1);
        Assert.Equal(new Rect(1600 - 64, 900 - 64, 64, 64), bot);
        Assert.True(right);
        Assert.False(below);
    }

    [Fact]
    public void TopLeftBotGrowsBubblesDownAndRight()
    {
        var (bot, right, below) = ChatBubbleLayout.Place(Body, 0, 0);
        Assert.Equal(new Rect(0, 0, 64, 64), bot);
        Assert.False(right);
        Assert.True(below);
    }

    [Theory]
    [InlineData(double.NaN, double.PositiveInfinity)]
    [InlineData(-3, 7)]
    public void BadPositionsStayOnScreen(double x, double y)
    {
        var (bot, _, _) = ChatBubbleLayout.Place(Body, x, y);
        Assert.InRange(bot.X, 0, Body.Width - 64);
        Assert.InRange(bot.Y, 0, Body.Height - 64);
    }

    [Fact]
    public void DraggingStoresAShareOfTheFreeSpaceThatPlacesItBack()
    {
        var (x, y) = ChatBubbleLayout.FromTopLeft(Body, new Point(768, 418));
        Assert.Equal(new Rect(768, 418, 64, 64), ChatBubbleLayout.Place(Body, x, y).Bot);
        // Dragged past an edge: held at it.
        Assert.Equal((1d, 0d), ChatBubbleLayout.FromTopLeft(Body, new Point(5000, -40)));
        // A window no bigger than the bot.
        Assert.Equal((0d, 0d), ChatBubbleLayout.FromTopLeft(new Size(64, 64), new Point(10, 10)));
    }

    [Fact]
    public void SpeechShowsTheStartOfAReplyOnOneFlowingLine()
    {
        Assert.Equal("Done. The **basket** works.".Replace("**", ""), ChatBubbleLayout.Excerpt("Done.\n\nThe **basket**   works."));
        var long_ = string.Join(' ', Enumerable.Repeat("checkout", 60));
        var excerpt = ChatBubbleLayout.Excerpt(long_, 100);
        Assert.EndsWith("…", excerpt);
        Assert.True(excerpt.Length <= 100);
        Assert.DoesNotContain("checkou…", excerpt);
        Assert.Throws<ArgumentOutOfRangeException>(() => ChatBubbleLayout.Excerpt("x", 5));
    }
}
