using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Shell;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class TerminalPasteTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private AppShell? _shell;
    private Tui.RunState? _run;
    public TerminalPasteTests() { Tui.Init(new FakeDriver()); SynchronizationContext.SetSynchronizationContext(_previous); }
    public void Dispose() { _shell?.Dispose(); if (_run != null) Tui.End(_run); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private static void Pump() { for (var i = 0; i < 8; i++) { Tui.Top.LayoutSubviews(); Tui.MainLoop.MainIteration(); } }
    private static ConsoleKeyInfo MakeKey(char value) => new(value, 0, false, false, false);
    private static void Feed(CliTerminalPasteDecoder decoder, string text, List<ConsoleKeyInfo> keys, List<TerminalPasteEvent> events)
    { foreach (var value in text) decoder.Process(MakeKey(value), keys.Add, events.Add); }

    [Fact]
    public void Paste_is_one_literal_event_with_all_markers_split_across_input_reads()
    {
        var decoder = new CliTerminalPasteDecoder(); List<ConsoleKeyInfo> keys = []; List<TerminalPasteEvent> events = [];
        const string text = "first α 😀\r\nsecond\tline\u0011\u001b[200x";
        Feed(decoder, "before\u001b[200~" + text + "\u001b[201~after", keys, events);
        Assert.Equal("beforeafter", new string(keys.Select(key => key.KeyChar).ToArray()));
        Assert.Equal([TerminalPasteKind.Started, TerminalPasteKind.Completed], events.Select(value => value.Kind));
        Assert.Equal(text, events[1].Text); Assert.Equal(0, decoder.RetainedCharacters);
    }

    [Fact]
    public void Non_paste_escape_sequences_and_modifiers_are_forwarded_without_loss()
    {
        long clock = 0; var decoder = new CliTerminalPasteDecoder(clock: () => clock);
        List<ConsoleKeyInfo> keys = []; List<TerminalPasteEvent> events = [];
        Feed(decoder, "\u001b[A\u001b[2~\u001b", keys, events);
        var modified = new ConsoleKeyInfo('a', ConsoleKey.A, true, true, true);
        decoder.Process(modified, keys.Add, events.Add);
        Feed(decoder, "\u001b", keys, events); clock = 101; decoder.FlushPending(keys.Add);
        Assert.Equal("\u001b[A\u001b[2~\u001ba\u001b", new string(keys.Select(key => key.KeyChar).ToArray()));
        Assert.Equal(modified, keys[^2]); Assert.Empty(events);
    }

    [Fact]
    public void Oversized_or_unterminated_paste_never_replays_text_as_commands()
    {
        var decoder = new CliTerminalPasteDecoder(8); List<ConsoleKeyInfo> keys = []; List<TerminalPasteEvent> events = [];
        Feed(decoder, "\u001b[200~123456789\r\u0011n s q", keys, events);
        decoder.FlushPending(keys.Add);
        Assert.Empty(keys); Assert.Single(events); Assert.True(decoder.RetainedCharacters <= 8 + 5);
        Feed(decoder, "\u001b[201~x", keys, events);
        Assert.Equal(TerminalPasteKind.Rejected, events[1].Kind); Assert.Null(events[1].Text);
        Assert.Equal('x', Assert.Single(keys).KeyChar);
    }

    [Fact]
    public void Literal_clipboard_scope_never_reads_writes_or_replaces_hardware_or_fallback_contents()
    {
        var hardware = Assert.IsType<FakeDriver.FakeClipboard>(Tui.Driver.Clipboard);
        Assert.True(Clipboard.TrySetClipboardData("sentinel")); hardware.FakeException = new IOException("Hardware must not be accessed");
        using (Clipboard.UseInMemoryText("literal α 😀"))
        {
            Assert.Equal("literal α 😀", Clipboard.Contents.ToString());
            Assert.True(Clipboard.TryGetClipboardData(out var text)); Assert.Equal("literal α 😀", text);
            Assert.False(Clipboard.TrySetClipboardData("must not replace sentinel"));
            Clipboard.Contents = "also must not replace sentinel";
            using (Clipboard.UseInMemoryText("nested")) Assert.Equal("nested", Clipboard.Contents.ToString());
            Assert.Equal("literal α 😀", Clipboard.Contents.ToString());
        }
        Assert.Equal("sentinel", Clipboard.Contents.ToString()); // Hardware failure falls back to the unchanged cache.
        hardware.FakeException = null;
        Assert.True(Clipboard.TryGetClipboardData(out var original)); Assert.Equal("sentinel", original);
    }

    private ComposerView OpenShell()
    {
        _shell = new(); _shell.InitializeUi(); _run = Tui.Begin(Tui.Top); Pump();
        var input = (ComposerView)typeof(ChatPage).GetField("_inputField", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_shell.Chat)!;
        input.SetFocus(); return input;
    }
    private void Paste(string text)
    {
        _shell!.HandleTerminalPaste(new(TerminalPasteKind.Started));
        _shell.HandleTerminalPaste(new(TerminalPasteKind.Completed, text));
    }

    [Fact]
    public async Task Composer_paste_replaces_selection_as_data_and_only_plain_Enter_submits()
    {
        var input = OpenShell(); var read = _shell!.Chat.ReadLineAsync(); Pump(); input.SetFocus();
        input.SetText("replace this", true); input.SelectAll();
        Paste("first α 😀\r\nsecond\tline\u0011\u001b");
        Assert.Equal("first α 😀\nsecond\tline", input.Text); Assert.False(read.IsCompleted);
        Tui.Top.ProcessKey(new(Key.Enter, new()));
        Assert.Equal("first α 😀\nsecond\tline", await read.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Changed_draft_or_focus_rejects_a_stale_paste()
    {
        var input = OpenShell(); input.SetText("before", true);
        _shell!.HandleTerminalPaste(new(TerminalPasteKind.Started)); input.SetText("new owner draft", true);
        _shell.HandleTerminalPaste(new(TerminalPasteKind.Completed, "should not insert"));
        Assert.Equal("new owner draft", input.Text);
        _shell.HandleTerminalPaste(new(TerminalPasteKind.Started));
        var button = new Button("Fixture"); Tui.Top.Add(button); button.SetFocus();
        _shell.HandleTerminalPaste(new(TerminalPasteKind.Completed, "\r\nshould not invoke"));
        Assert.Equal("new owner draft", input.Text);
    }

    [Fact]
    public void Switching_chat_rejects_paste_even_when_the_reused_editor_has_identical_text_and_focus()
    {
        var input = OpenShell(); input.SetText("same draft", true);
        _shell!.HandleTerminalPaste(new(TerminalPasteKind.Started));
        _shell.Chat.ClearConversation(); Pump(); input.SetText("same draft", true); input.SetFocus();
        _shell.HandleTerminalPaste(new(TerminalPasteKind.Completed, "old owner text"));
        Assert.Equal("same draft", input.Text);
    }

    [Fact]
    public void Widget_paste_preserves_Unicode_and_single_or_multiline_field_behavior()
    {
        _ = OpenShell();
        var field = new CliTextField("prefix ") { Frame = new Rect(0, 0, 30, 1) };
        Tui.Top.Add(field); field.SetFocus(); field.CursorPosition = 7;
        Paste("one α 😀\r\ntwo"); Assert.Equal("prefix one α 😀", field.Text.ToString());
        var view = new CliTextView { Frame = new Rect(0, 2, 20, 4), WordWrap = true };
        Tui.Top.Add(view); view.SetFocus();
        Paste("one α 😀\r\ntwo\tline"); Assert.Equal("one α 😀\ntwo\tline", view.Text.ToString().Replace("\r\n", "\n"));
    }
}
