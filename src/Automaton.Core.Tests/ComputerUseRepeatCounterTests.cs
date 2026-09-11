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
