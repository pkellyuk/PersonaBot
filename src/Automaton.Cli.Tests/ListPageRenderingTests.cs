using Automaton.Cli.Pages;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ListPageRenderingTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    public ListPageRenderingTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(60)]
    public void Blank_page_separator_renders_without_invalid_substring_offsets(int width)
    {
        var separator = new PageListItem("");
        using var list = new ListView(new[] { new PageListItem("Before"), separator, new PageListItem("After") })
        { Frame = new Rect(0, 0, width, 3), ColorScheme = Colors.Base };
        Tui.Top.Add(list); Tui.Top.LayoutSubviews();
        list.Redraw(list.Bounds);
        Assert.Empty(separator.Text); // Display safety must not mutate domain content.
    }
}
