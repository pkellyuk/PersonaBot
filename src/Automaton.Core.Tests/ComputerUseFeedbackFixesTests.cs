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
}
