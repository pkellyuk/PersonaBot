using PersonaBot;
using Xunit;

/// <summary>
/// When the view moves to another screen it names it ("Helper Frank Chat Screen", "alex Screen") in large text for
/// about two seconds, then the name fades away and is gone.
/// </summary>
public sealed class ScreenNameTests
{
    [Fact]
    public void AScreensNameHoldsForTwoSecondsThenFadesAway()
    {
        var hold = DesktopSurface.ScreenNameHold;
        var fade = DesktopSurface.ScreenNameFade;
        Assert.Equal(TimeSpan.FromSeconds(2), hold);
        Assert.True(fade > TimeSpan.Zero && fade < hold, "The fade is short next to the hold.");

        Assert.Equal(1, DesktopSurface.ScreenNameOpacity(TimeSpan.Zero));
        Assert.Equal(1, DesktopSurface.ScreenNameOpacity(hold));
        Assert.Equal(0.5, DesktopSurface.ScreenNameOpacity(hold + fade / 2), 3);
        Assert.Equal(0, DesktopSurface.ScreenNameOpacity(hold + fade));
        Assert.Equal(0, DesktopSurface.ScreenNameOpacity(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void TheFadeOnlyEverDims()
    {
        var previous = 1.0;
        for (var ms = 0; ms <= 3000; ms += 25)
        {
            var opacity = DesktopSurface.ScreenNameOpacity(TimeSpan.FromMilliseconds(ms));
            Assert.InRange(opacity, 0, 1);
            Assert.True(opacity <= previous, $"The name brightened again at {ms} ms.");
            previous = opacity;
        }
    }
}
