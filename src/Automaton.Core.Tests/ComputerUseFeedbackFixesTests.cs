using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// Fixes from the Worms install run: a change report that lists ninety areas, region
/// names taken from the tool's own position vocabulary, and the stale note printed for
/// text labels.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(GdiRenderingCollection.Name)]
public sealed class ComputerUseFeedbackFixesTests
{
    private static readonly ScreenRect Desktop = new(0, 0, 3840, 2160);

    private static ScreenChangeReport ReportWith(params ScreenRect[] areas) => new()
    {
        Desktop = Desktop,
        Areas = areas.Select(a => new ScreenChangeArea { Bounds = a, ChangedPixels = (long)a.Width * a.Height }).ToList(),
        Waited = TimeSpan.FromMilliseconds(900)
    };

    [Fact]
    public void ManyChangedAreasAreSummarisedByWhereTheBulkWas()
    {
        // A Start-menu result list repainting: one big panel and a scatter of small
        // rows inside it, plus one stray change far away that must not stretch the box.
        var areas = new List<ScreenRect> { new(1200, 700, 700, 900) };
        for (var i = 0; i < 12; i++)
        {
            areas.Add(new ScreenRect(1240, 740 + i * 60, 600, 40));
        }

        areas.Add(new ScreenRect(3700, 2100, 40, 20));

        var text = ReportWith(areas.ToArray()).Describe("the typing", actionPoint: null, view: null);

        Assert.Contains("14 areas of the screen changed", text);
        Assert.Contains("mostly within the middle-centre of the desktop", text);
        Assert.DoesNotContain("(4)", text);
        Assert.DoesNotContain("Plus ", text);
        Assert.Contains("changed:1", text);
    }

    [Fact]
    public void AFewChangedAreasAreStillListedOneByOne()
    {
        var text = ReportWith(new ScreenRect(100, 100, 400, 40), new ScreenRect(900, 900, 40, 40)).Describe("the click", new ScreenPoint(300, 120), null);

        Assert.Contains("(1)", text);
        Assert.Contains("(2)", text);
        Assert.Contains("where you acted", text);
        Assert.DoesNotContain("mostly within", text);
    }

    [Theory]
    [InlineData("T1", true)]
    [InlineData("t12", true)]
    [InlineData("T", false)]
    [InlineData("C4", false)]
    [InlineData("TB", false)]
    [InlineData("", false)]
    public void TextLabelsAreTFollowedByDigits(string label, bool expected)
    {
        Assert.Equal(expected, ComputerUseSession.IsTextLabel(label));
    }

    [Fact]
    public void PositionVocabularyWorksAsRegionNames()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var capture = new DesktopCaptureService();
        using var session = new ComputerUseSession(capture, new GridOverlayRenderer(), new DesktopInputService(capture));
        session.Begin("region alias test");

        // "the middle-left of the desktop" is what results call it; the model handed
        // that straight back as a region and was refused.
        Assert.Equal(session.ParseRegion("left").ToString(), session.ParseRegion("middle-left").ToString());
        Assert.Equal(session.ParseRegion("right").ToString(), session.ParseRegion("middle-right").ToString());
        Assert.Equal(session.ParseRegion("top").ToString(), session.ParseRegion("top-centre").ToString());
        Assert.Equal(session.ParseRegion("bottom").ToString(), session.ParseRegion("bottom-centre").ToString());
        Assert.Equal(session.ParseRegion("centre").ToString(), session.ParseRegion("middle-centre").ToString());

        session.End("test done");
    }

    [Fact]
    public void OnlyTheLabelsUnderAChangeGoStale()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var capture = new DesktopCaptureService();
        using var session = new ComputerUseSession(capture, new GridOverlayRenderer(), new DesktopInputService(capture));
        session.Begin("per-label stale test");

        // 3x4 cells over (0,0)-(400,300): labels at x in {0,100,200,300,399}, y in {0,100,200,299}.
        var view = session.Grid(new ScreenRect(0, 0, 400, 300), 3, 4, pushZoom: true);
        Assert.Equal(20, view.Labels.Count);

        // A dialog opened over the top-left corner only: covers A1, A2, B1, B2.
        session.RecordActionOutcome(new ScreenChangeReport
        {
            Desktop = Desktop,
            Areas = new[] { new ScreenChangeArea { Bounds = new ScreenRect(0, 0, 120, 120), ChangedPixels = 120 * 120 } }
        });

        Assert.True(session.ViewIsStale);
        Assert.True(session.IsLabelStale("A1"));
        Assert.True(session.IsLabelStale("B2"));
        Assert.False(session.IsLabelStale("C3"));
        Assert.False(session.IsLabelStale("D5"));

        var validity = session.DescribeLabelValidity();
        Assert.Contains("A1, A2, B1, B2 are over changed pixels", validity);
        Assert.Contains("the other 16 are still over what you saw", validity);

        // A second change elsewhere adds to the stale set without clearing it.
        session.RecordActionOutcome(new ScreenChangeReport
        {
            Desktop = Desktop,
            Areas = new[] { new ScreenChangeArea { Bounds = new ScreenRect(380, 280, 20, 20), ChangedPixels = 400 } }
        });
        Assert.True(session.IsLabelStale("A1"));
        Assert.True(session.IsLabelStale("D5"));
        Assert.False(session.IsLabelStale("C3"));

        // A change that touches no label — a focus move — leaves everything as it was.
        session.Grid(new ScreenRect(0, 0, 400, 300), 3, 4, pushZoom: true);
        Assert.False(session.ViewIsStale);
        session.RecordActionOutcome(new ScreenChangeReport { Desktop = Desktop, Windows = new WindowChanges { ForegroundChanged = true } });
        Assert.False(session.ViewIsStale);
        Assert.Contains("all 20 grid labels are still over what you saw", session.DescribeLabelValidity());

        // No report at all: no evidence, everything stale.
        session.RecordActionOutcome(null);
        Assert.True(session.IsLabelStale("C3"));
        Assert.Contains("treat every label as stale", session.DescribeLabelValidity());

        session.End("test done");
    }

    [Fact]
    public void TheGridViewIsOnlyStaleWhenThereIsOne()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var capture = new DesktopCaptureService();
        using var session = new ComputerUseSession(capture, new GridOverlayRenderer(), new DesktopInputService(capture));
        session.Begin("stale test");

        // A key press with no grid view in play: nothing the model holds can be stale.
        session.MarkScreenChanged();
        Assert.True(session.ViewIsStale);
        Assert.False(session.GridViewIsStale);

        session.Grid(new ScreenRect(0, 0, 320, 240), 3, 4, pushZoom: true);
        Assert.False(session.GridViewIsStale);

        session.MarkScreenChanged();
        Assert.True(session.GridViewIsStale);

        session.End("test done");
    }

    [Theory]
    [InlineData(0.0, 0.0, 100, 200)]
    [InlineData(1.0, 1.0, 499, 499)]
    [InlineData(0.5, 0.5, 300, 350)]
    [InlineData(-1.0, 2.0, 100, 499)]
    public void AFractionOfARegionIsAScreenPoint(double fx, double fy, int expectedX, int expectedY)
    {
        // 400x300 at (100,200): the far edge is the last pixel inside, not one past it,
        // so 1.0 is clickable rather than landing on the next window.
        var region = new ScreenRect(100, 200, 400, 300);
        var point = ComputerUseSession.PointFromFraction(region, fx, fy);

        Assert.Equal(expectedX, point.X);
        Assert.Equal(expectedY, point.Y);
    }

    [Fact]
    public void TheFrameForFractionsIsTheLastImageShown()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var capture = new DesktopCaptureService();
        using var session = new ComputerUseSession(capture, new GridOverlayRenderer(), new DesktopInputService(capture));
        session.Begin("frame test");

        Assert.Null(session.LastViewed);

        var grid = new ScreenRect(200, 100, 640, 480);
        session.Grid(grid, 3, 4, pushZoom: true);
        Assert.Equal(grid.ToString(), session.LastViewed!.Value.Region.ToString());
        Assert.Contains("grid view", session.LastViewed.Value.Description);

        // A peek must NOT become the frame. cu_click_at verify=true peeks and then tells
        // the model to call again with the same at=, which would land somewhere else if
        // the peek had moved the frame under it — measured 17px off before this.
        session.PeekAt(new ScreenPoint(400, 300), 120);
        Assert.Equal(grid.ToString(), session.LastViewed!.Value.Region.ToString());

        var shot = new ScreenRect(0, 0, 800, 600);
        session.Screenshot(shot);
        Assert.Equal(shot.ToString(), session.LastViewed!.Value.Region.ToString());

        session.End("test done");
    }
}
