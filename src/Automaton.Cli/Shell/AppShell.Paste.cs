using System.Text;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Shell;

internal sealed partial class AppShell
{
    private ITerminalPasteDriver? _terminalPasteDriver;
    private sealed record PasteOwner(View Top, View Field, object State, Guid? ChatScope);
    private PasteOwner? _pasteOwner;

    private void ConfigureTerminalPaste()
    {
        if (Tui.Driver is not ITerminalPasteDriver driver) return;
        _terminalPasteDriver = driver;
        driver.Paste += HandleTerminalPaste;
        driver.PasteDecoder = new CliTerminalPasteDecoder();
    }

    private void DetachTerminalPaste()
    {
        if (_terminalPasteDriver != null) _terminalPasteDriver.Paste -= HandleTerminalPaste;
        _terminalPasteDriver = null; _pasteOwner = null;
        // The driver disables the terminal mode when its input worker stops.
    }

    internal void HandleTerminalPaste(TerminalPasteEvent value)
    {
        if (_disposed) return;
        var top = Tui.Current ?? Tui.Top;
        if (value.Kind == TerminalPasteKind.Started)
        {
            _pasteOwner = null;
            var field = top?.MostFocused;
            if (field == null || !field.Enabled || !field.Visible || !field.HasFocus) return;
            if (ReferenceEquals(top, _top) && ForegroundModalView is { } modal && !IsWithinForegroundModal(field, modal)) return;
            var chatScope = field is ComposerView ? Chat.TerminalPasteScope : null;
            if (field is ComposerView && chatScope == null) return;
            if (PasteState(field) is { } state)
                _pasteOwner = new(top!, field, state, chatScope);
            return;
        }

        var owner = _pasteOwner; _pasteOwner = null;
        if (value.Kind == TerminalPasteKind.Rejected)
        {
            _statusBar?.SetStatus("Paste exceeds 1 Mi characters; nothing inserted."); return;
        }
        if (owner == null || !ReferenceEquals(top, owner.Top) || !ReferenceEquals(top?.MostFocused, owner.Field) ||
            !owner.Field.Enabled || !owner.Field.Visible || !owner.Field.HasFocus || !Equals(owner.State, PasteState(owner.Field)))
        {
            _statusBar?.SetStatus("Paste target changed; select the field and paste again."); return;
        }
        if (ReferenceEquals(top, _top) && ForegroundModalView is { } activeModal && !IsWithinForegroundModal(owner.Field, activeModal))
        {
            _statusBar?.SetStatus("Paste target changed; select the field and paste again."); return;
        }

        var text = NormalizeTerminalPaste(value.Text ?? "");
        if (text.Length == 0) return;
        if (owner.ChatScope is { } scope)
        {
            if (!Chat.TryPasteTerminalText(text, scope)) _statusBar?.SetStatus("Chat changed; paste again in the selected chat.");
        }
        else
        {
            // Reuse widget validation, selection, Unicode and wrap handling;
            // the scoped source does not access the OS clipboard or its cache.
            using var literal = Clipboard.UseInMemoryText(text);
            if (owner.Field is TextField field) field.Paste();
            else if (owner.Field is TextView view) view.Paste();
        }
    }

    private static object? PasteState(View field) => field switch
    {
        ComposerView c => (c.Text, c.GetCursorIndex(), c.SelectedStart, c.SelectedLength),
        TextField { ReadOnly: false } f => (f.Text.ToString(), f.CursorPosition, f.SelectedStart, f.SelectedLength),
        TextView { ReadOnly: false } v => (v.Text.ToString(), v.CursorPosition, v.SelectionStartColumn, v.SelectionStartRow, v.Selecting),
        _ => null
    };

    internal static string NormalizeTerminalPaste(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').EnumerateRunes())
            if (rune.Value is '\n' or '\t' || !System.Text.Rune.IsControl(rune)) result.Append(rune.ToString());
        return result.ToString();
    }
}
