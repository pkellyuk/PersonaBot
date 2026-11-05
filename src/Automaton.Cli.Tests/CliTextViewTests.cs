using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class CliTextViewTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    public CliTextViewTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static CliTextView Editor(bool wrap = true)
    {
        var field = new CliTextView { Width = 12, Height = 4, WordWrap = wrap, AllowsTab = false, Text = "ab" };
        Tui.Top.Add(field); Tui.Top.LayoutSubviews(); field.SetFocus(); field.CursorPosition = new(1, 0);
        return field;
    }
    private static void Press(Key key)
    {
        var input = new KeyEvent(key, new KeyModifiers { Ctrl = (key & Key.CtrlMask) != 0 });
        if (!Tui.Top.ProcessHotKey(input)) Tui.Top.ProcessKey(input);
        Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Paired_input_retains_selection_undo_and_readonly_editor_behavior(bool wrap)
    {
        var field = Editor(wrap);
        Press((Key)0xd83d); Assert.Equal("ab", field.Text.ToString());
        Press((Key)0xde00); Assert.Equal("a😀b", field.Text.ToString());
        field.SelectAll(); Press((Key)0xd83d); Press((Key)0xde42);
        Assert.Equal("🙂", field.Text.ToString());
        Press(Key.Z | Key.CtrlMask);
        Assert.Equal("a😀b", field.Text.ToString());
        field.ReadOnly = true; Press((Key)0xd83d); Press((Key)0xde00);
        Assert.Equal("a😀b", field.Text.ToString());
        field.Redraw(field.Bounds);
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("text")]
    [InlineData("selection")]
    [InlineData("focus")]
    [InlineData("readonly")]
    [InlineData("key")]
    public void Incomplete_pairs_do_not_cross_an_edit_context_change(string change)
    {
        var field = Editor();
        Press((Key)0xd83d);
        switch (change)
        {
            case "cursor": field.CursorPosition = new(0, 0); break;
            case "text": field.Text = "changed"; break;
            case "selection": field.SelectAll(); break;
            case "focus":
                var button = new Button("Other") { Y = 6 }; Tui.Top.Add(button); button.SetFocus();
                Assert.False(field.HasFocus); field.SetFocus(); break;
            case "readonly": field.ReadOnly = true; break;
            case "key": Press((Key)'x'); break;
        }
        Press((Key)0xde00);
        Assert.Equal(change == "text" ? "changed" : change == "key" ? "axb" : "ab", field.Text.ToString());
        field.ReadOnly = false; field.SelectAll();
        Press((Key)0xd83d); Press((Key)0xde42);
        Assert.Equal("🙂", field.Text.ToString());
    }
}
