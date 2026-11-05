using NStack;
using Terminal.Gui;

namespace Automaton.Cli.Widgets;

/// <summary>Accepts the UTF-16 key pairs emitted by NetDriver as one Unicode scalar.</summary>
internal sealed class CliTextField : TextField
{
    private char? _highSurrogate;
    private ustring? _pendingText;
    private int _pendingCursor, _pendingSelectionStart, _pendingSelectionLength;

    public CliTextField(ustring text) : base(text)
    {
        Leave += _ => ClearPending();
    }

    public override bool ProcessKey(KeyEvent keyEvent)
    {
        var value = (uint)keyEvent.Key;
        if (value is >= 0xd800 and <= 0xdfff && !keyEvent.IsCtrl && !keyEvent.IsAlt)
        {
            var high = _highSurrogate;
            var unchanged = Text.Equals(_pendingText) && CursorPosition == _pendingCursor &&
                SelectedStart == _pendingSelectionStart && SelectedLength == _pendingSelectionLength;
            ClearPending();
            if (!Enabled || ReadOnly || !HasFocus) return true;
            if (char.IsHighSurrogate((char)value))
            {
                _highSurrogate = (char)value;
                _pendingText = Text;
                _pendingCursor = CursorPosition;
                _pendingSelectionStart = SelectedStart;
                _pendingSelectionLength = SelectedLength;
            }
            else if (high.HasValue && unchanged)
            {
                return base.ProcessKey(new KeyEvent((Key)char.ConvertToUtf32(high.Value, (char)value), new()));
            }
            return true;
        }
        ClearPending();
        return base.ProcessKey(keyEvent);
    }

    private void ClearPending()
    {
        _highSurrogate = null;
        _pendingText = null;
    }
}
