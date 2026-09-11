using System;
using System.Runtime.Versioning;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The "you have looked here N times" counter must only count looking without acting.
///
/// These drive a real session against the real desktop, capture only: nothing here
/// clicks, types or moves the pointer.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(GdiRenderingCollection.Name)]
public sealed class ComputerUseRepeatCounterTests : IDisposable
{
    private static readonly ScreenRect Spot = new(0, 0, 320, 240);

    private readonly ComputerUseSession _session;

    public ComputerUseRepeatCounterTests()
    {
        var capture = new DesktopCaptureService();
        _session = new ComputerUseSession(capture, new GridOverlayRenderer(), new DesktopInputService(capture));
    }

    public void Dispose() => _session.Dispose();

    [Fact]
    public void LookingAgainWithoutActingCounts()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("repeat counter test");
        _session.Grid(Spot, 3, 4, pushZoom: true);
        _session.Grid(Spot, 3, 4, pushZoom: true);

        Assert.Equal(2, _session.TimesVisited(Spot));
        _session.End("test done");
    }

    [Fact]
    public void ActingOnTheScreenStartsTheCountAgain()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("repeat counter test");
        _session.Grid(Spot, 3, 4, pushZoom: true);
        _session.Grid(Spot, 3, 4, pushZoom: true);

        // What every click, drag, scroll, hover, key press and typed string calls.
        _session.MarkScreenChanged();
        _session.Grid(Spot, 3, 4, pushZoom: true);

        Assert.Equal(1, _session.TimesVisited(Spot));
        _session.End("test done");
    }

    [Fact]
    public void AnActionThatChangedNothingLeavesTheViewFreshAndTheCountAlone()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("repeat counter test");
        _session.Grid(Spot, 3, 4, pushZoom: true);
        _session.Grid(Spot, 3, 4, pushZoom: true);

        // A missed click: the report says nothing changed.
        _session.RecordActionOutcome(new ScreenChangeReport());

        // The view still shows exactly what is on screen, so it is not stale, and
        // looking at the same place again is still looking without progress.
        Assert.False(_session.ViewIsStale);
        Assert.Equal(2, _session.TimesVisited(Spot));
        _session.End("test done");
    }

    [Fact]
    public void AnActionWithNoReportCountsAsAChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("repeat counter test");
        _session.Grid(Spot, 3, 4, pushZoom: true);

        // The capture failed, so there is no evidence either way: assume the screen moved.
        _session.RecordActionOutcome(null);

        Assert.True(_session.ViewIsStale);
        Assert.Equal(0, _session.TimesVisited(Spot));
        _session.End("test done");
    }

    [Fact]
    public void AChangedAreaCanBeNamedAsARegion()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("changed area test");

        var row = new ScreenRect(400, 300, 576, 152);
        _session.RecordActionOutcome(new ScreenChangeReport
        {
            Areas = new[]
            {
                new ScreenChangeArea { Bounds = row, ChangedPixels = 576L * 152 },
                new ScreenChangeArea { Bounds = new ScreenRect(40, 40, 100, 100), ChangedPixels = 10000 }
            }
        });

        var first = _session.ParseRegion("changed:1");
        Assert.True(first.X <= row.X && first.Y <= row.Y && first.Right >= row.Right && first.Bottom >= row.Bottom, $"{first} should contain {row}");
        Assert.True(first.Width <= row.Width + 64 && first.Height <= row.Height + 64, $"{first} should only be a small margin bigger than {row}");

        // Bare "changed" means the first, most significant area.
        Assert.Equal(first.ToString(), _session.ParseRegion("changed").ToString());

        Assert.Throws<ArgumentException>(() => _session.ParseRegion("changed:3"));

        // It has a colon, but it is not two labels.
        Assert.False(ComputerUseSession.IsLabelPairRegion("changed:1"));
        _session.End("test done");
    }

    [Fact]
    public void ATextLabelWithNoMatchesInPlaySaysWhereTheyComeFrom()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("text label test");
        _session.Grid(Spot, 3, 4, pushZoom: true);

        // Not "not a label in the current view, rows are letters…" — that would send the
        // model looking at the grid for something that was never on it.
        var error = Assert.Throws<ArgumentException>(() => _session.ResolveLabel("T1"));
        Assert.Contains("cu_find_text", error.Message);

        // Grid labels are untouched by the T-label check.
        Assert.Equal("B2", _session.ResolveLabel("B2").Label);
        _session.End("test done");
    }

    [Fact]
    public void ANewSessionDoesNotInheritTheLastOnesCount()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _session.Begin("first task");
        _session.Grid(Spot, 3, 4, pushZoom: true);
        _session.Grid(Spot, 3, 4, pushZoom: true);
        _session.End("first task done");

        _session.Begin("second task");
        Assert.Equal(0, _session.TimesVisited(Spot));

        _session.Grid(Spot, 3, 4, pushZoom: true);
        Assert.Equal(1, _session.TimesVisited(Spot));
        _session.End("second task done");
    }
}
