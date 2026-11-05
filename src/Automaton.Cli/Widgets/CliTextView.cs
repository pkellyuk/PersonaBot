using NStack;
using Terminal.Gui;

namespace Automaton.Cli.Widgets;

/// <summary>Keeps split UTF-16 input out of the toolkit's multiline/wrapping model.</summary>
internal sealed class CliTextView : TextView
{
    private char? _highSurrogate;
    private ustring? _pendingText;
    private Point _pendingCursor, _pendingSelectionStart;
    private bool _pendingSelecting;

    public CliTextView()
    {
        Leave += _ => ClearPending();
    }

    public override bool ProcessKey(KeyEvent keyEvent)
    {
        var value = (uint)keyEvent.Key;
        if (value is >= 0xd800 and <= 0xdfff && !keyEvent.IsCtrl && !keyEvent.IsAlt)
        {
            var high = _highSurrogate;
            var selectionStart = new Point(SelectionStartColumn, SelectionStartRow);
            var unchanged = Text.Equals(_pendingText) && CursorPosition == _pendingCursor &&
                selectionStart == _pendingSelectionStart && Selecting == _pendingSelecting;
            ClearPending();
            if (!Enabled || ReadOnly || !HasFocus) return true;
            if (char.IsHighSurrogate((char)value))
            {
                _highSurrogate = (char)value;
                _pendingText = Text;
                _pendingCursor = CursorPosition;
                _pendingSelectionStart = selectionStart;
                _pendingSelecting = Selecting;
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
