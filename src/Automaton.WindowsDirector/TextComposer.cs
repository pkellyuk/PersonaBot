using Automaton.Core.Services;

namespace Automaton.WindowsDirector;

/// <summary>
/// The message being composed, and a caret.
///
/// MonoGame supplies a <c>TextInput</c> event carrying already-translated characters and
/// nothing else - no text box, no caret, no editing. This is that missing model: a string
/// and an insertion point, with the editing keys that a person expects to work. Selection
/// is deliberately absent; the composer is a few dictated sentences that are cleared as a
/// whole far more often than they are partially edited.
///
/// It holds no rendering and no key state, so what it does is testable and what it looks
/// like is not its problem.
/// </summary>
public sealed class TextComposer
{
    private string _text = string.Empty;
    private int _caret;

    /// <summary>Raised whenever the text changes, so the auto-send countdown can restart.</summary>
    public event Action? TextChanged;

    public string Text => _text;

    /// <summary>Where the next character goes. Always within [0, length].</summary>
    public int Caret => _caret;

    public bool IsEmpty => string.IsNullOrWhiteSpace(_text);

    /// <summary>Replaces everything, putting the caret at the end.</summary>
    public void SetText(string? text)
    {
        var replacement = text ?? string.Empty;
        if (string.Equals(_text, replacement, StringComparison.Ordinal))
        {
            return;
        }

        _text = replacement;
        _caret = _text.Length;
        TextChanged?.Invoke();
    }

    public void Clear()
    {
        if (_text.Length == 0)
        {
            return;
        }

        AutomatonDebug.LogInfo("TextComposer.Clear: the composed message was discarded");
        _text = string.Empty;
        _caret = 0;
        TextChanged?.Invoke();
    }

    /// <summary>Inserts one typed character at the caret.</summary>
    public void Insert(char character)
    {
        // Control characters arrive through the same TextInput event as printable ones -
        // backspace, tab, escape and the rest - and inserting them literally puts unusable
        // bytes into a message that is about to be sent to a model.
        if (char.IsControl(character) && character != '\n')
        {
            return;
        }

        _text = _text.Insert(_caret, character.ToString());
        _caret++;
        TextChanged?.Invoke();
    }

    /// <summary>
    /// Appends dictated words, with a separating space when there is already something
    /// there. The words go at the end rather than at the caret: they were spoken as a
    /// continuation, not typed into the middle of a sentence.
    /// </summary>
    public void AppendDictation(string? words)
    {
        if (string.IsNullOrWhiteSpace(words))
        {
            return;
        }

        var trimmed = words.Trim();
        var separator = _text.Length == 0 || _text.EndsWith(' ') || _text.EndsWith('\n')
            ? string.Empty
            : " ";

        _text += separator + trimmed;
        _caret = _text.Length;

        AutomatonDebug.LogInfo($"TextComposer.AppendDictation: appended {trimmed.Length} char(s)");
        TextChanged?.Invoke();
    }

    /// <summary>Deletes the character before the caret.</summary>
    public void Backspace()
    {
        if (_caret <= 0)
        {
            return;
        }

        _text = _text.Remove(_caret - 1, 1);
        _caret--;
        TextChanged?.Invoke();
    }

    /// <summary>Deletes the character after the caret.</summary>
    public void Delete()
    {
        if (_caret >= _text.Length)
        {
            return;
        }

        _text = _text.Remove(_caret, 1);
        TextChanged?.Invoke();
    }

    /// <summary>Deletes the word before the caret, as Ctrl+Backspace does everywhere else.</summary>
    public void BackspaceWord()
    {
        if (_caret <= 0)
        {
            return;
        }

        var end = _caret;

        // The run of spaces immediately behind the caret belongs to the word being
        // deleted, or Ctrl+Backspace after a word leaves a trailing space behind.
        var start = end;
        while (start > 0 && char.IsWhiteSpace(_text[start - 1]))
        {
            start--;
        }

        while (start > 0 && !char.IsWhiteSpace(_text[start - 1]))
        {
            start--;
        }

        _text = _text.Remove(start, end - start);
        _caret = start;
        TextChanged?.Invoke();
    }

    public void MoveLeft()
    {
        if (_caret > 0)
        {
            _caret--;
        }
    }

    public void MoveRight()
    {
        if (_caret < _text.Length)
        {
            _caret++;
        }
    }

    public void MoveToStart() => _caret = 0;

    public void MoveToEnd() => _caret = _text.Length;

    /// <summary>Inserts a literal newline, for Shift+Enter.</summary>
    public void InsertNewLine()
    {
        _text = _text.Insert(_caret, "\n");
        _caret++;
        TextChanged?.Invoke();
    }

    /// <summary>
    /// Takes the composed message and empties the composer, so a send cannot race a
    /// keystroke into sending the same words twice.
    /// </summary>
    public string Take()
    {
        var taken = _text.Trim();
        _text = string.Empty;
        _caret = 0;
        TextChanged?.Invoke();
        return taken;
    }
}
