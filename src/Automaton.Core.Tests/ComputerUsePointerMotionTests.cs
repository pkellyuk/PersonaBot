using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The ghost cursor's motion model, and the zoom-centring rule it arrived with.
///
/// The session waits the travel time before a real click, and the ghost animates the
/// same path over the same time, so the properties worth pinning are the ones both
/// sides rely on: the path starts and ends exactly where it says, the same seed gives
/// the same path, and the travel time behaves.
/// </summary>
[Collection(GdiRenderingCollection.Name)]
public sealed class ComputerUsePointerMotionTests
{
    [Theory]
    [InlineData(0, 0, 3000, 1800, 7, true)]
    [InlineData(500, 500, 540, 520, 3, true)]
    [InlineData(-1920, 200, 1000, 900, 11, false)]
    public void APathStartsAtItsOriginAndEndsExactlyOnTheTarget(int fx, int fy, int tx, int ty, int seed, bool overshoot)
    {
        var from = new ScreenPoint(fx, fy);
        var to = new ScreenPoint(tx, ty);
        var path = HumanPointerMotion.Plan(from, to, seed, overshoot);

        var (sx, sy) = path.Sample(0);
        Assert.Equal(fx, sx, 6);
        Assert.Equal(fy, sy, 6);

        // Exactly, not nearly: a drag releases at this point and a click lands on it.
        var (ex, ey) = path.Sample(1);
        Assert.Equal(tx, ex);
        Assert.Equal(ty, ey);
    }

    [Fact]
    public void TheSameSeedGivesTheSamePath()
    {
        // The session and the ghost plan independently from the seed in the event, so
        // any nondeterminism would put the ghost on a different line from the real drag.
        var a = HumanPointerMotion.Plan(new ScreenPoint(10, 20), new ScreenPoint(2400, 1300), 42);
        var b = HumanPointerMotion.Plan(new ScreenPoint(10, 20), new ScreenPoint(2400, 1300), 42);

        for (var t = 0.0; t <= 1.0; t += 0.05)
        {
            Assert.Equal(a.Sample(t), b.Sample(t));
        }
    }

    [Fact]
    public void APathArcsButStaysNearTheStraightLine()
    {
        var from = new ScreenPoint(0, 0);
        var to = new ScreenPoint(2000, 0);
        var path = HumanPointerMotion.Plan(from, to, 5);

        var maxAside = 0.0;
        var furthestAlong = 0.0;

        for (var t = 0.0; t <= 1.0; t += 0.01)
        {
            var (x, y) = path.Sample(t);
            maxAside = Math.Max(maxAside, Math.Abs(y));
            furthestAlong = Math.Max(furthestAlong, x);
        }

        // A hand's reach bows a little; it does not wander.
        Assert.True(maxAside < 2000 * 0.08, $"strayed {maxAside:0}px off the line");

        // Long moves overshoot slightly and come back, but never so far it reads as a miss.
        Assert.True(furthestAlong <= 2000 + 36 + 1, $"overshot to {furthestAlong:0}");
    }

    [Fact]
    public void ADragPathNeverOvershootsTheDropPoint()
    {
        var path = HumanPointerMotion.Plan(new ScreenPoint(0, 0), new ScreenPoint(1500, 0), 9, overshoot: false);

        for (var t = 0.0; t <= 1.0; t += 0.01)
        {
            Assert.True(path.Sample(t).X <= 1500.0001);
        }
    }

    [Fact]
    public void TravelTimeGrowsWithDistanceAndStaysInBounds()
    {
        var origin = new ScreenPoint(0, 0);

        Assert.Equal(TimeSpan.Zero, HumanPointerMotion.TravelTime(origin, origin));

        var near = HumanPointerMotion.TravelTime(origin, new ScreenPoint(30, 0));
        var mid = HumanPointerMotion.TravelTime(origin, new ScreenPoint(600, 0));
        var far = HumanPointerMotion.TravelTime(origin, new ScreenPoint(3840, 2160));

        Assert.True(near < mid && mid <= far);
        Assert.True(near >= HumanPointerMotion.MinimumTravel);
        Assert.True(far <= HumanPointerMotion.MaximumTravel);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(11, 12)]
    [InlineData(12, 12)]
    public void ZoomDivisionsRoundUpToEven(int requested, int expected)
    {
        Assert.Equal(expected, GridView.EvenDivisions(requested));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ZoomingAroundALabelPutsAFreshMarkerOnThatPoint()
    {
        // GDI is Windows-only; on anything else there is nothing to assert.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var desktop = new ScreenRect(0, 0, 3840, 2160);
        var renderer = new GridOverlayRenderer();

        using var screen = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppArgb);
        var top = renderer.Render(screen, desktop, 3, 4);

        // An interior label, so the crop is not slid back inside the desktop.
        var aimed = top.Labels["B2"];
        var cell = top.CellAround(aimed, desktop);

        using var crop = new Bitmap(cell.Width, cell.Height, PixelFormat.Format32bppArgb);

        // The default 3 rows is what used to leave the point between two marker rows.
        var zoomed = renderer.Render(crop, cell, GridView.EvenDivisions(3), GridView.EvenDivisions(4));
        var nearest = zoomed.NearestLabel(aimed.Point);

        Assert.NotNull(nearest);
        Assert.True(Math.Abs(nearest!.Point.X - aimed.Point.X) <= 1, $"x off by {nearest.Point.X - aimed.Point.X}");
        Assert.True(Math.Abs(nearest.Point.Y - aimed.Point.Y) <= 1, $"y off by {nearest.Point.Y - aimed.Point.Y}");

        // ...and the odd grid really did miss it, or this test proves nothing.
        var oddGrid = renderer.Render(crop, cell, 3, 4).NearestLabel(aimed.Point)!;
        Assert.True(Math.Abs(oddGrid.Point.Y - aimed.Point.Y) > 50);
    }
}
