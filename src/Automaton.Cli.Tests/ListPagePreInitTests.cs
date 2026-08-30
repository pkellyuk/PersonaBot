using Automaton.Cli.Pages;
using Xunit;

namespace Automaton.Cli.Tests;

/// <summary>
/// Regression: <c>ListPageBase</c> used to set <c>View.Visible=false</c> in its
/// constructor, which crashes before <c>TuiApplication.Init()</c> (gui.cs
/// <c>View.Clear → View.Move</c> against a null driver) — the CLI died at
/// startup with an NRE in <c>AppShell</c>'s constructor. The pages must
/// construct with no TUI initialized at all. Deliberately NOT in the "Tui"
/// collection so no Init has run.
/// </summary>
public sealed class ListPagePreInitTests
{
    [Fact]
    public void ListPages_construct_without_tui_init()
    {
        var inbox = new InboxPage();
        Assert.Equal("inbox", inbox.Id);
        Assert.NotNull(inbox.Root);

        var goals = new GoalsPage();
        Assert.Equal("goals", goals.Id);
        Assert.NotNull(goals.Root);

        var devices = new DevicePage();
        Assert.Equal("devices", devices.Id);
        Assert.NotNull(devices.Root);
    }

    [Fact]
    public void AppShell_pages_construct_without_tui_init()
    {
        // AppShell's constructor builds every page before the TUI initializes.
        var shell = new global::Automaton.Cli.Shell.AppShell();
        Assert.NotNull(shell.Chat);
        Assert.NotNull(shell.Inbox);
        Assert.NotNull(shell.Goals);
        Assert.NotNull(shell.Devices);
        Assert.NotNull(shell.Settings);
        Assert.NotNull(shell.Provider);
    }
}
