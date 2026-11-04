using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class ComposerUnicodeTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    public ComposerUnicodeTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    private static ComposerView Composer(string text, int width = 20)
    {
        var composer = new ComposerView { Frame = new Rect(0, 0, width, 5) };
        Tui.Top.Add(composer); composer.SetText(text, true); return composer;
    }

    [Theory]
    [InlineData("😀", 2)]
    [InlineData("界", 2)]
    [InlineData("e\u0301", 1)]
    public void Cursor_and_backspace_keep_a_unicode_text_element_whole(string text, int cells)
    {
        using var composer = Composer("A" + text + "B");
        composer.MoveCursorLeft(); Assert.Equal(1 + text.Length, composer.GetCursorIndex());
        Assert.Equal(1 + cells, composer.CursorPosition.X);
        composer.MoveCursorLeft(); Assert.Equal(1, composer.GetCursorIndex());
        composer.MoveCursorRight(); Assert.Equal(1 + text.Length, composer.GetCursorIndex());
        composer.DeleteBackward(); Assert.Equal("AB", composer.Text); Assert.Equal(1, composer.GetCursorIndex());
        composer.SetText("A" + text + "B", true); composer.SetCursorIndex(1);
        composer.DeleteForward(); Assert.Equal("AB", composer.Text); Assert.Equal(1, composer.GetCursorIndex());
    }

    [Fact]
    public void Wrap_uses_terminal_cells_and_never_splits_a_surrogate_or_combining_sequence()
    {
        using var composer = Composer("A界😀e\u0301Z", 4);
        Assert.Equal(2, composer.WrappedLineCount);
        composer.SetCursorIndex(2); Assert.Equal(2, composer.GetCursorIndex());
        composer.SetCursorIndex(3); Assert.Equal(2, composer.GetCursorIndex());
        composer.SetCursorIndex(4); Assert.Equal(new Point(2, 1), composer.CursorPosition);
        composer.SetCursorIndex(5); Assert.Equal(4, composer.GetCursorIndex());
        composer.SetCursorIndex(6); Assert.Equal(new Point(3, 1), composer.CursorPosition);
        composer.SelectAll(); Assert.Equal("A界😀e\u0301Z", composer.GetSelectedText());
    }

    [Fact]
    public void Vertical_and_mouse_navigation_preserve_display_columns_and_valid_element_boundaries()
    {
        using var composer = Composer("界ab\nx😀z");
        composer.CursorPosition = new Point(2, 0); Assert.Equal(1, composer.GetCursorIndex());
        composer.MoveCursorDown(); Assert.Equal(5, composer.GetCursorIndex()); // middle of emoji snaps before it
        composer.MoveCursorUp(); Assert.Equal(1, composer.GetCursorIndex());
        composer.MouseEvent(new MouseEvent { X = 1, Y = 0, Flags = MouseFlags.Button1Clicked }); Assert.Equal(0, composer.GetCursorIndex());
        composer.MouseEvent(new MouseEvent { X = 2, Y = 0, Flags = MouseFlags.Button1Clicked }); Assert.Equal(1, composer.GetCursorIndex());
    }

    [Fact]
    public void Rendering_emits_an_emoji_scalar_and_composes_combining_display_without_changing_source()
    {
        using var composer = Composer("😀界e\u0301"); composer.Redraw(composer.Bounds);
        Assert.Equal(0x1F600, Tui.Driver.Contents[0, 0, 0]);
        Assert.Equal((int)'界', Tui.Driver.Contents[0, 2, 0]);
        Assert.Equal((int)'é', Tui.Driver.Contents[0, 4, 0]);
        Assert.Equal("😀界e\u0301", composer.Text); Assert.Equal(5, composer.CursorPosition.X);
    }

    [Fact]
    public void Pasted_tabs_and_controls_have_safe_display_cells_without_changing_copied_source()
    {
        using var composer = Composer("one\t界", 8);
        Assert.Equal(2, composer.WrappedLineCount); Assert.Equal(new Point(2, 1), composer.CursorPosition);
        composer.SelectAll(); Assert.Equal("one\t界", composer.GetSelectedText()); composer.ClearAllSelection();
        composer.DeleteBackward(); Assert.Equal("one\t", composer.Text); Assert.Equal(7, composer.CursorPosition.X);
        composer.SetText("\u001bX", true); composer.Redraw(composer.Bounds);
        Assert.Equal(0x241B, Tui.Driver.Contents[0, 0, 0]); Assert.Equal((int)'X', Tui.Driver.Contents[0, 1, 0]);
        Assert.Equal("\u001bX", composer.Text);
    }

    [Fact]
    public void A_scalar_key_and_split_surrogate_keys_reach_the_composer_without_truncation()
    {
        using var shell = new AppShell(); shell.InitializeUi();
        for (var i = 0; i < 8; i++) Tui.MainLoop.MainIteration();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var input = (ComposerView)typeof(ChatPage).GetField("_inputField", flags)!.GetValue(shell.Chat)!;
        var handler = typeof(ChatPage).GetMethod("OnInputKeyPress", flags)!;
        foreach (var key in new[] { (Key)0x1F600, (Key)' ', (Key)'\ud83d', (Key)'\ude00' })
        {
            var args = new View.KeyEventEventArgs(new(key, new())); handler.Invoke(shell.Chat, [args]); Assert.True(args.Handled);
        }
        Assert.Equal("😀 😀", input.Text);
    }

    [Theory]
    [InlineData('a')]
    [InlineData('c')]
    [InlineData('v')]
    [InlineData('x')]
    public void ComposerClipboard_shortcuts_accept_driver_modifier_bits_and_flag_representations(char letter)
    {
        Assert.IsType<FakeDriver.FakeClipboard>(Tui.Driver.Clipboard); // Verify the clipboard itself, not just the driver.
        using var shell = new AppShell(); shell.InitializeUi();
        for (var i = 0; i < 8; i++) Tui.MainLoop.MainIteration();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var input = (ComposerView)typeof(ChatPage).GetField("_inputField", flags)!.GetValue(shell.Chat)!;
        var handler = typeof(ChatPage).GetMethod("OnInputKeyPress", flags)!;
        const string source = "First α 😀\nSecond";
        foreach (var (mask, modifier, lower) in new[] { (true, true, false), (true, false, false),
                     (false, true, false), (true, true, true), (false, true, true) })
        {
            input.SetText(source, true);
            if (letter != 'a') input.SelectAll();
            Assert.True(Clipboard.TrySetClipboardData("Replacement α 😀\r\nnext"));
            var key = (Key)(lower ? letter : char.ToUpperInvariant(letter)) | (mask ? Key.CtrlMask : 0);
            var args = new View.KeyEventEventArgs(new(key, new KeyModifiers { Ctrl = modifier }));
            handler.Invoke(shell.Chat, [args]);
            Assert.True(args.Handled, $"Ctrl+{letter} was not handled (mask={mask}, flag={modifier}, lower={lower}).");
            switch (letter)
            {
                case 'a': Assert.Equal(source, input.GetSelectedText()); break;
                case 'c': Assert.True(Clipboard.TryGetClipboardData(out var copied)); Assert.Equal(source, copied); Assert.Equal(source, input.Text); break;
                case 'v': Assert.Equal("Replacement α 😀\nnext", input.Text); break;
                case 'x': Assert.Equal("", input.Text); Assert.True(Clipboard.TryGetClipboardData(out var cut)); Assert.Equal(source, cut); break;
            }
        }
    }

    [Theory]
    [InlineData(Key.Enter | Key.CtrlMask, false)]
    [InlineData(Key.Enter | Key.CtrlMask, true)]
    [InlineData(Key.Enter, true)]
    [InlineData(Key.J | Key.CtrlMask, false)]
    [InlineData(Key.J | Key.CtrlMask, true)]
    [InlineData(Key.J, true)]
    public void ComposerNewline_accepts_control_J_and_the_Linux_control_Enter_mapping(Key key, bool ctrlFlag)
    {
        using var shell = new AppShell(); shell.InitializeUi();
        for (var i = 0; i < 8; i++) Tui.MainLoop.MainIteration();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var input = (ComposerView)typeof(ChatPage).GetField("_inputField", flags)!.GetValue(shell.Chat)!;
        input.SetText("First α 😀", true);
        var args = new View.KeyEventEventArgs(new(key, new KeyModifiers { Ctrl = ctrlFlag }));
        typeof(ChatPage).GetMethod("OnInputKeyPress", flags)!.Invoke(shell.Chat, [args]);
        Assert.True(args.Handled); Assert.Equal("First α 😀\n", input.Text);
    }
}
