using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The window half of an action report: what opened, closed, was renamed or came to the
/// front. Pure comparison of two window lists, so no real windows are involved.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowChangesTests
{
    private static DesktopWindowInfo Window(int handle, string title, string process = "steamwebhelper") => new()
    {
        Handle = new IntPtr(handle),
        Title = title,
        ProcessName = process
    };

    private static WindowSnapshot Snapshot(DesktopWindowInfo? foreground, params DesktopWindowInfo[] windows) => new()
    {
        Windows = new List<DesktopWindowInfo>(windows),
        Foreground = foreground,
        ForegroundHandle = foreground?.Handle ?? IntPtr.Zero
    };

    [Fact]
    public void ADialogOpeningIsNamedAndSaidToHaveTakenTheForeground()
    {
        var steam = Window(1, "Steam");
        var properties = Window(2, "No Man's Sky - Properties");

        var changes = WindowChanges.Compare(
            Snapshot(steam, steam),
            Snapshot(properties, properties, steam));

        Assert.True(changes.HasChanges);
        Assert.Single(changes.Opened);

        var text = changes.Describe();
        Assert.Contains("a new window opened: 'No Man's Sky - Properties' (steamwebhelper)", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("the foreground window is now 'No Man's Sky - Properties'", text, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Windows: A new window opened", text);
    }

    [Fact]
    public void NoChangeDescribesAsNothing()
    {
        var steam = Window(1, "Steam");

        var changes = WindowChanges.Compare(Snapshot(steam, steam), Snapshot(steam, steam));

        Assert.False(changes.HasChanges);
        Assert.Equal(string.Empty, changes.Describe());
    }

    [Fact]
    public void ARenamedWindowIsTheSameWindowRetitledNotOneClosedAndOneOpened()
    {
        var before = Window(7, "Library - Steam");
        var after = Window(7, "Downloads - Steam");

        var changes = WindowChanges.Compare(Snapshot(before, before), Snapshot(after, after));

        Assert.Empty(changes.Opened);
        Assert.Empty(changes.Closed);
        Assert.Single(changes.Retitled);
        Assert.False(changes.ForegroundChanged);
        Assert.Contains("'Library - Steam' is now titled 'Downloads - Steam'", changes.Describe());
    }

    [Fact]
    public void AReportWithOnlyAWindowChangeIsNotNothing()
    {
        // Focus moving to a window that was already fully visible can change almost no
        // pixels. The report must not then claim nothing happened.
        var steam = Window(1, "Steam");
        var notepad = Window(2, "notes.txt - Notepad", "notepad");

        var report = new ScreenChangeReport
        {
            Windows = WindowChanges.Compare(Snapshot(notepad, notepad, steam), Snapshot(steam, notepad, steam)),
            Waited = TimeSpan.FromMilliseconds(600)
        };

        Assert.True(report.AnythingChanged);

        var text = report.Describe("focusing the window", actionPoint: null, view: null);
        Assert.DoesNotContain("NOTHING", text);
        Assert.Contains("the foreground window is now 'Steam'", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No area of the screen visibly changed", text);
    }
}
