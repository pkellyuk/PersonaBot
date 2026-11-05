namespace Automaton.Cli.Pages;

internal sealed partial class ChatPage
{
    internal Guid? TerminalPasteScope
    {
        get
        {
            lock (_lock)
                return _disposed || _isConversationSwitching || _inputField?.Enabled != true || !_inputField.HasFocus || HasModalUi
                    ? null : _inputScope;
        }
    }

    internal bool TryPasteTerminalText(string text, Guid scope)
    {
        lock (_lock)
        {
            if (_disposed || _isConversationSwitching || _inputScope != scope ||
                _inputField?.Enabled != true || !_inputField.HasFocus || HasModalUi) return false;
            InsertClipboardText(text);
            return true;
        }
    }
}
