using System;
using System.Collections.Generic;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Widgets;

/// <summary>
/// Multi-line text input with cursor, selection, wrapping, scroll, and mouse support.
/// </summary>
internal sealed class ComposerView : View
{
    private static readonly TAttribute InputBackgroundAttribute = TAttribute.Make(Color.White, Color.Black);
    private static readonly TAttribute InputSelectionAttribute = TAttribute.Make(Color.Black, Color.Gray);

    private readonly record struct WrappedComposerLine(int StartIndex, int Length);

    private string _text = string.Empty;
    private List<WrappedComposerLine> _wrappedLines = [new WrappedComposerLine(0, 0)];
    private int _wrappedWidth = -1;
    private int _cursorRow;
    private int _cursorColumn;
    private int _topRow;
    private int _preferredColumn = -1;
    private int? _selectionAnchor;
    private int? _selectionHead;

    public event Action? TextChanged;

    public Action<int, int>? ContextMenuRequested { get; set; }

    public CursorVisibility DesiredCursorVisibility { get; set; } = CursorVisibility.Default;

    public ContextMenu? ContextMenu { get; set; }

    public ComposerView()
    {
        CanFocus = true;
        WantMousePositionReports = true;
        WantContinuousButtonPressed = true;
    }

    public new string Text
    {
        get => _text;
        set => SetText(value ?? string.Empty, moveCursorToEnd: false);
    }

    public Point CursorPosition
    {
        get => new(_cursorColumn, _cursorRow);
        set
        {
            RewrapIfNeeded(force: false);
            _cursorRow = Math.Clamp(value.Y, 0, _wrappedLines.Count - 1);
            _cursorColumn = Math.Clamp(value.X, 0, _wrappedLines[_cursorRow].Length);
            _preferredColumn = -1;
            EnsureCursorVisible();
            SetNeedsDisplay();
        }
    }

    public int WrappedLineCount
    {
        get
        {
            RewrapIfNeeded(force: false);
            return _wrappedLines.Count;
        }
    }

    public int SelectedStart => TryGetSelectionRange(out var start, out _) ? start : GetCursorIndex();

    public int SelectedLength => TryGetSelectionRange(out var start, out var end) ? end - start : 0;

    public void SetText(string text, bool moveCursorToEnd)
    {
        var normalized = NormalizeText(text);
        var nextCursorIndex = moveCursorToEnd ? normalized.Length : Math.Min(GetCursorIndex(), normalized.Length);
        _text = normalized;
        RewrapIfNeeded(force: true);
        ClearAllSelection();
        SetCursorIndex(nextCursorIndex);
        RaiseTextChanged();
    }

    public void ReplaceSelection(string replacementText)
    {
        RewrapIfNeeded(force: false);
        var normalizedReplacement = NormalizeText(replacementText);
        var (start, end) = GetSelectionOrCursorRange();
        var updatedText = string.Concat(
            _text[..start],
            normalizedReplacement,
            _text[end..]);

        ApplyTextChange(updatedText, start + normalizedReplacement.Length);
    }

    public void DeleteBackward()
    {
        RewrapIfNeeded(force: false);
        if (TryGetSelectionRange(out var start, out var end))
        {
            ApplyTextChange(string.Concat(_text[..start], _text[end..]), start);
            return;
        }

        var cursorIndex = GetCursorIndex();
        if (cursorIndex <= 0)
        {
            return;
        }

        ApplyTextChange(string.Concat(_text[..(cursorIndex - 1)], _text[cursorIndex..]), cursorIndex - 1);
    }

    public void DeleteForward()
    {
        RewrapIfNeeded(force: false);
        if (TryGetSelectionRange(out var start, out var end))
        {
            ApplyTextChange(string.Concat(_text[..start], _text[end..]), start);
            return;
        }

        var cursorIndex = GetCursorIndex();
        if (cursorIndex >= _text.Length)
        {
            return;
        }

        ApplyTextChange(string.Concat(_text[..cursorIndex], _text[(cursorIndex + 1)..]), cursorIndex);
    }

    public void MoveCursorLeft()
    {
        RewrapIfNeeded(force: false);
        if (TryGetSelectionRange(out var start, out _))
        {
            ClearAllSelection();
            SetCursorIndex(start);
            return;
        }

        if (_cursorColumn > 0)
        {
            _cursorColumn--;
        }
        else if (_cursorRow > 0)
        {
            _cursorRow--;
            _cursorColumn = _wrappedLines[_cursorRow].Length;
        }

        _preferredColumn = -1;
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public void MoveCursorRight()
    {
        RewrapIfNeeded(force: false);
        if (TryGetSelectionRange(out _, out var end))
        {
            ClearAllSelection();
            SetCursorIndex(end);
            return;
        }

        var currentLine = _wrappedLines[_cursorRow];
        if (_cursorColumn < currentLine.Length)
        {
            _cursorColumn++;
        }
        else if (_cursorRow + 1 < _wrappedLines.Count)
        {
            _cursorRow++;
            _cursorColumn = 0;
        }

        _preferredColumn = -1;
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public void MoveCursorUp()
    {
        RewrapIfNeeded(force: false);
        if (_cursorRow <= 0)
        {
            return;
        }

        if (_preferredColumn < 0)
        {
            _preferredColumn = _cursorColumn;
        }

        _cursorRow--;
        _cursorColumn = Math.Min(_preferredColumn, _wrappedLines[_cursorRow].Length);
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public void MoveCursorDown()
    {
        RewrapIfNeeded(force: false);
        if (_cursorRow >= _wrappedLines.Count - 1)
        {
            return;
        }

        if (_preferredColumn < 0)
        {
            _preferredColumn = _cursorColumn;
        }

        _cursorRow++;
        _cursorColumn = Math.Min(_preferredColumn, _wrappedLines[_cursorRow].Length);
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public void MoveCursorHome()
    {
        RewrapIfNeeded(force: false);
        _cursorColumn = 0;
        _preferredColumn = -1;
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public void MoveCursorEnd()
    {
        RewrapIfNeeded(force: false);
        _cursorColumn = _wrappedLines[_cursorRow].Length;
        _preferredColumn = -1;
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public void SetCursorIndex(int absoluteIndex)
    {
        RewrapIfNeeded(force: false);

        var index = Math.Clamp(absoluteIndex, 0, _text.Length);
        var targetRow = 0;
        for (var row = 0; row < _wrappedLines.Count; row++)
        {
            if (_wrappedLines[row].StartIndex > index)
            {
                break;
            }

            targetRow = row;
        }

        if (targetRow + 1 < _wrappedLines.Count && _wrappedLines[targetRow + 1].StartIndex == index)
        {
            _cursorRow = targetRow + 1;
            _cursorColumn = 0;
        }
        else
        {
            _cursorRow = targetRow;
            _cursorColumn = Math.Clamp(index - _wrappedLines[targetRow].StartIndex, 0, _wrappedLines[targetRow].Length);
        }

        _preferredColumn = -1;
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    public int GetCursorIndex()
    {
        RewrapIfNeeded(force: false);
        var line = _wrappedLines[Math.Clamp(_cursorRow, 0, _wrappedLines.Count - 1)];
        return Math.Clamp(line.StartIndex + Math.Min(_cursorColumn, line.Length), 0, _text.Length);
    }

    public void SelectAll()
    {
        RewrapIfNeeded(force: false);
        _selectionAnchor = 0;
        _selectionHead = _text.Length;
        SetNeedsDisplay();
    }

    public void ClearAllSelection()
    {
        RewrapIfNeeded(force: false);
        _selectionAnchor = null;
        _selectionHead = null;
        SetNeedsDisplay();
    }

    public string GetSelectedText()
    {
        RewrapIfNeeded(force: false);
        return TryGetSelectionRange(out var start, out var end)
            ? _text[start..end]
            : string.Empty;
    }

    public override void Redraw(Rect bounds)
    {
        RewrapIfNeeded(force: false);
        Driver.SetAttribute(InputBackgroundAttribute);
        Clear();

        var hasSelection = TryGetSelectionRange(out var selectionStart, out var selectionEnd);

        for (var row = 0; row < bounds.Height; row++)
        {
            var lineIndex = _topRow + row;
            if (lineIndex >= _wrappedLines.Count)
            {
                continue;
            }

            var wrappedLine = _wrappedLines[lineIndex];
            var lineText = wrappedLine.Length == 0
                ? string.Empty
                : _text.Substring(wrappedLine.StartIndex, wrappedLine.Length);

            Move(0, row);
            for (var column = 0; column < Math.Min(lineText.Length, bounds.Width); column++)
            {
                var textIndex = wrappedLine.StartIndex + column;
                var attribute = hasSelection && textIndex >= selectionStart && textIndex < selectionEnd
                    ? InputSelectionAttribute
                    : InputBackgroundAttribute;

                Driver.SetAttribute(attribute);
                Driver.AddStr(lineText[column].ToString());
            }
        }
    }

    public override void PositionCursor()
    {
        TuiApplication.Driver?.SetCursorVisibility(DesiredCursorVisibility);

        if (DesiredCursorVisibility == CursorVisibility.Invisible)
        {
            return;
        }

        RewrapIfNeeded(force: false);
        EnsureCursorVisible();
        Move(Math.Clamp(_cursorColumn, 0, Math.Max(Bounds.Width - 1, 0)), Math.Clamp(_cursorRow - _topRow, 0, Math.Max(Bounds.Height - 1, 0)));
        TuiApplication.Driver?.EnsureCursorVisibility();
    }

    public override bool MouseEvent(MouseEvent mouseEvent)
    {
        RewrapIfNeeded(force: false);

        if ((mouseEvent.Flags & MouseFlags.WheeledUp) != 0)
        {
            Scroll(-1);
            return true;
        }

        if ((mouseEvent.Flags & MouseFlags.WheeledDown) != 0)
        {
            Scroll(1);
            return true;
        }

        if ((mouseEvent.Flags & (MouseFlags.Button2Pressed | MouseFlags.Button2Released | MouseFlags.Button2Clicked | MouseFlags.Button3Pressed | MouseFlags.Button3Released | MouseFlags.Button3Clicked)) != 0)
        {
            ContextMenuRequested?.Invoke(mouseEvent.X, mouseEvent.Y);
            return true;
        }

        if ((mouseEvent.Flags & (MouseFlags.Button1Pressed | MouseFlags.Button1Clicked)) != 0)
        {
            SetFocus();
            ClearAllSelection();
            SetCursorFromScreenPosition(mouseEvent.X, mouseEvent.Y);
            return true;
        }

        return base.MouseEvent(mouseEvent);
    }

    private void ApplyTextChange(string text, int cursorIndex)
    {
        _text = NormalizeText(text);
        RewrapIfNeeded(force: true);
        ClearAllSelection();
        SetCursorIndex(cursorIndex);
        RaiseTextChanged();
    }

    private void RaiseTextChanged()
    {
        TextChanged?.Invoke();
        SetNeedsDisplay();
    }

    private (int Start, int End) GetSelectionOrCursorRange()
    {
        if (TryGetSelectionRange(out var start, out var end))
        {
            return (start, end);
        }

        var cursorIndex = GetCursorIndex();
        return (cursorIndex, cursorIndex);
    }

    private bool TryGetSelectionRange(out int start, out int end)
    {
        if (!_selectionAnchor.HasValue || !_selectionHead.HasValue || _selectionAnchor.Value == _selectionHead.Value)
        {
            start = 0;
            end = 0;
            return false;
        }

        start = Math.Min(_selectionAnchor.Value, _selectionHead.Value);
        end = Math.Max(_selectionAnchor.Value, _selectionHead.Value);
        return true;
    }

    private void RewrapIfNeeded(bool force)
    {
        var width = Math.Max(Bounds.Width, 1);
        if (!force && width == _wrappedWidth)
        {
            return;
        }

        var cursorIndex = GetCursorIndexUnsafe();
        _wrappedWidth = width;
        BuildWrappedLines(width);
        SetCursorIndexUnsafe(cursorIndex);
        EnsureCursorVisible();
    }

    private void BuildWrappedLines(int width)
    {
        _wrappedLines.Clear();

        if (_text.Length == 0)
        {
            _wrappedLines.Add(new WrappedComposerLine(0, 0));
            return;
        }

        var lineStart = 0;
        var column = 0;
        for (var index = 0; index < _text.Length; index++)
        {
            var character = _text[index];
            if (character == '\n')
            {
                _wrappedLines.Add(new WrappedComposerLine(lineStart, index - lineStart));
                lineStart = index + 1;
                column = 0;

                if (lineStart == _text.Length)
                {
                    _wrappedLines.Add(new WrappedComposerLine(lineStart, 0));
                }

                continue;
            }

            if (column == width)
            {
                _wrappedLines.Add(new WrappedComposerLine(lineStart, index - lineStart));
                lineStart = index;
                column = 0;
            }

            column++;
        }

        if (_wrappedLines.Count == 0 || _wrappedLines[^1].StartIndex != lineStart)
        {
            _wrappedLines.Add(new WrappedComposerLine(lineStart, _text.Length - lineStart));
        }
    }

    private void EnsureCursorVisible()
    {
        var height = Math.Max(Bounds.Height, 1);
        _topRow = Math.Clamp(_topRow, 0, GetMaxTopRow(height));

        if (_cursorRow < _topRow)
        {
            _topRow = _cursorRow;
        }
        else if (_cursorRow >= _topRow + height)
        {
            _topRow = _cursorRow - height + 1;
        }
    }

    private int GetMaxTopRow(int height)
    {
        return Math.Max(_wrappedLines.Count - Math.Max(height, 1), 0);
    }

    private void Scroll(int delta)
    {
        var height = Math.Max(Bounds.Height, 1);
        _topRow = Math.Clamp(_topRow + delta, 0, GetMaxTopRow(height));
        SetNeedsDisplay();
    }

    private void SetCursorFromScreenPosition(int x, int y)
    {
        RewrapIfNeeded(force: false);
        var lineIndex = Math.Clamp(_topRow + y, 0, _wrappedLines.Count - 1);
        _cursorRow = lineIndex;
        _cursorColumn = Math.Clamp(x, 0, _wrappedLines[lineIndex].Length);
        _preferredColumn = -1;
        EnsureCursorVisible();
        SetNeedsDisplay();
    }

    private int GetCursorIndexUnsafe()
    {
        if (_wrappedLines.Count == 0)
        {
            return 0;
        }

        var line = _wrappedLines[Math.Clamp(_cursorRow, 0, _wrappedLines.Count - 1)];
        return Math.Clamp(line.StartIndex + Math.Min(_cursorColumn, line.Length), 0, _text.Length);
    }

    private void SetCursorIndexUnsafe(int absoluteIndex)
    {
        var index = Math.Clamp(absoluteIndex, 0, _text.Length);
        var targetRow = 0;
        for (var row = 0; row < _wrappedLines.Count; row++)
        {
            if (_wrappedLines[row].StartIndex > index)
            {
                break;
            }

            targetRow = row;
        }

        if (targetRow + 1 < _wrappedLines.Count && _wrappedLines[targetRow + 1].StartIndex == index)
        {
            _cursorRow = targetRow + 1;
            _cursorColumn = 0;
        }
        else
        {
            _cursorRow = targetRow;
            _cursorColumn = Math.Clamp(index - _wrappedLines[targetRow].StartIndex, 0, _wrappedLines[targetRow].Length);
        }
    }

    private static string NormalizeText(string text)
    {
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }
}