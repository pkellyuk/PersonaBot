using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;

namespace Automaton.Cli.Widgets;

/// <summary>
/// A single renderable entry in the transcript (one message or one rollup group).
/// </summary>
internal readonly record struct TranscriptRenderEntry(string Role, string Prefix, string Text, TAttribute PrefixAttribute, TAttribute TextAttribute, string? ToggleId);

/// <summary>
/// Read-only, role-aware chat transcript: word wrap, scroll, selection, copy, and click-to-toggle rollup groups.
/// </summary>
internal sealed class TranscriptView : View
{
    // Re-flipped by Shell.CliTheme.Apply for light themes (dark text on light).
    internal static TAttribute TranscriptBackgroundAttribute = TAttribute.Make(Color.White, Color.Black);
    private readonly record struct WrappedTranscriptLine(string Prefix, string Text, TAttribute PrefixAttribute, TAttribute TextAttribute, string? ToggleId, bool ToggleOnClick);

    private static readonly TAttribute TranscriptSelectionAttribute = TAttribute.Make(Color.Black, Color.Gray);
    private readonly record struct UnicodeTextElement(int Utf16Start, int Utf16Length, global::System.Rune Rune);

    /// <summary>
    /// Applies the transcript background for the active palette (dark-on-light
    /// for light themes, light-on-dark otherwise). Called by
    /// <see cref="Shell.CliTheme.Apply"/>; the attribute is read per frame, so
    /// the change takes effect on the next redraw.
    /// </summary>
    internal static void ApplyTheme(bool isLight)
    {
        TranscriptBackgroundAttribute = isLight
            ? TAttribute.Make(Color.Black, Color.White)
            : TAttribute.Make(Color.White, Color.Black);
    }

    private List<TranscriptRenderEntry> _entries = [];
    private List<WrappedTranscriptLine> _wrappedLines = [];
    private int _wrappedWidth = -1;
    private TranscriptSelectionPosition? _selectionAnchor;
    private TranscriptSelectionPosition? _selectionHead;
    private bool _isSelecting;

    public int TopRow { get; set; }
    public Func<string, bool>? ToggleEntryRequested { get; set; }

    /// <summary>
    /// Gets the total number of visible lines in the transcript (after wrapping).
    /// </summary>
    public int TotalLineCount
    {
        get
        {
            RewrapIfNeeded(force: false);
            return _wrappedLines.Count;
        }
    }

    private readonly record struct TranscriptSelectionPosition(int LineIndex, int Column);

    public TranscriptView()
    {
        WantMousePositionReports = true;
        WantContinuousButtonPressed = true;
    }

    public void SetEntries(IReadOnlyList<TranscriptRenderEntry> entries)
    {
        _entries = entries.ToList();
        RewrapIfNeeded(force: true);
        ClearSelection();
        SetNeedsDisplay();
    }

    public void MoveToEnd()
    {
        RewrapIfNeeded(force: false);
        TopRow = GetMaxTopRow();
        SetNeedsDisplay();
    }

    public void SetTopRow(int topRow)
    {
        RewrapIfNeeded(force: false);
        TopRow = Math.Clamp(topRow, 0, GetMaxTopRow());
        SetNeedsDisplay();
    }

    public void ScrollLines(int delta)
    {
        SetTopRow(TopRow + delta);
    }

    public void ScrollPage(int direction)
    {
        var pageSize = Math.Max(Bounds.Height - 1, 1);
        ScrollLines(direction * pageSize);
    }

    public bool IsScrolledToEnd()
    {
        RewrapIfNeeded(force: false);
        return TopRow >= GetMaxTopRow();
    }

    public bool HasSelection
    {
        get
        {
            return TryGetNormalizedSelection(out _, out _);
        }
    }

    public void CopySelection()
    {
        var selectedText = GetSelectedText();
        if (!string.IsNullOrEmpty(selectedText))
        {
            Clipboard.TrySetClipboardData(selectedText);
        }
    }

    public void CopyAll()
    {
        RewrapIfNeeded(force: false);
        var transcriptText = string.Join(Environment.NewLine, _wrappedLines.Select(GetLineText));
        if (!string.IsNullOrEmpty(transcriptText))
        {
            Clipboard.TrySetClipboardData(transcriptText);
        }
    }

    public void SelectAll()
    {
        RewrapIfNeeded(force: false);
        if (_wrappedLines.Count == 0)
        {
            return;
        }

        _selectionAnchor = new TranscriptSelectionPosition(0, 0);
        _selectionHead = new TranscriptSelectionPosition(_wrappedLines.Count - 1, GetLineText(_wrappedLines[^1]).Length);
        SetNeedsDisplay();
    }

    public void ClearSelection()
    {
        _selectionAnchor = null;
        _selectionHead = null;
        _isSelecting = false;
        SetNeedsDisplay();
    }

    public override void Redraw(Rect bounds)
    {
        RewrapIfNeeded(force: false);
        TopRow = Math.Clamp(TopRow, 0, Math.Max(_wrappedLines.Count - bounds.Height, 0));

        Driver.SetAttribute(TranscriptBackgroundAttribute);
        Clear();

        for (var row = 0; row < bounds.Height; row++)
        {
            var lineIndex = TopRow + row;
            if (lineIndex >= _wrappedLines.Count)
            {
                continue;
            }

            var line = _wrappedLines[lineIndex];
            Move(0, row);
            DrawLine(line, lineIndex, bounds.Width);
        }
    }

    public override bool MouseEvent(MouseEvent mouseEvent)
    {
        if ((mouseEvent.Flags & MouseFlags.WheeledUp) != 0)
        {
            ScrollLines(-3);
            return true;
        }

        if ((mouseEvent.Flags & MouseFlags.WheeledDown) != 0)
        {
            ScrollLines(3);
            return true;
        }

        if ((mouseEvent.Flags & (MouseFlags.Button2Clicked | MouseFlags.Button3Clicked)) != 0)
        {
            ShowContextMenu(mouseEvent.X, mouseEvent.Y);
            return true;
        }

        if ((mouseEvent.Flags & MouseFlags.Button1Released) != 0)
        {
            if (_isSelecting)
            {
                if (TryGetSelectionPosition(mouseEvent.X, mouseEvent.Y, out var releasedPosition))
                {
                    _selectionHead = releasedPosition;
                }

                _isSelecting = false;
                SetNeedsDisplay();
                return true;
            }

            return base.MouseEvent(mouseEvent);
        }

        RewrapIfNeeded(force: false);

        if (!TryGetSelectionPosition(mouseEvent.X, mouseEvent.Y, out var position))
        {
            return base.MouseEvent(mouseEvent);
        }

        if (_isSelecting && (mouseEvent.Flags & (MouseFlags.ReportMousePosition | MouseFlags.Button1Pressed)) != 0)
        {
            _selectionHead = position;
            SetNeedsDisplay();
            return true;
        }

        if ((mouseEvent.Flags & MouseFlags.Button1Pressed) != 0)
        {
            _selectionAnchor = position;
            _selectionHead = position;
            _isSelecting = true;
            SetNeedsDisplay();
            return true;
        }

        if ((mouseEvent.Flags & MouseFlags.Button1Clicked) == 0)
        {
            return base.MouseEvent(mouseEvent);
        }

        _isSelecting = false;
        _selectionHead = position;

        if (!TryGetNormalizedSelection(out var selectionStart, out var selectionEnd))
        {
            if (TryToggleRollup(position))
            {
                return true;
            }

            ClearSelection();
            return true;
        }

        if (selectionStart.Equals(selectionEnd))
        {
            if (TryToggleRollup(position))
            {
                return true;
            }

            ClearSelection();
            return true;
        }

        SetNeedsDisplay();
        return true;
    }

    private void RewrapIfNeeded(bool force)
    {
        var width = Math.Max(Bounds.Width, 1);
        if (!force && width == _wrappedWidth)
        {
            return;
        }

        _wrappedWidth = width;
        _wrappedLines = WrapEntries(_entries, width);
        TopRow = Math.Clamp(TopRow, 0, GetMaxTopRow());
    }

    private int GetMaxTopRow()
    {
        return Math.Max(_wrappedLines.Count - Math.Max(Bounds.Height, 1), 0);
    }

    private void DrawLine(WrappedTranscriptLine line, int lineIndex, int width)
    {
        var fullText = GetLineText(line);
        if (fullText.Length == 0)
        {
            return;
        }

        var availableWidth = Math.Max(width, 0);
        if (availableWidth <= 0)
        {
            return;
        }

        var prefixLength = line.Prefix.Length;
        var selection = GetSelectionColumns(lineIndex, fullText.Length);
        var column = 0;
        foreach (var element in EnumerateUnicodeTextElements(fullText))
        {
            if (column >= availableWidth)
            {
                break;
            }

            var attribute = element.Utf16Start < prefixLength
                ? line.PrefixAttribute
                : line.TextAttribute;

            if (selection.HasValue && element.Utf16Start >= selection.Value.Start && element.Utf16Start < selection.Value.End)
            {
                attribute = TranscriptSelectionAttribute;
            }

            Driver.SetAttribute(attribute);
            Driver.AddRune(element.Rune);
            column++;
        }
    }

    private (int Start, int End)? GetSelectionColumns(int lineIndex, int visibleLength)
    {
        if (!TryGetNormalizedSelection(out var start, out var end))
        {
            return null;
        }

        if (lineIndex < start.LineIndex || lineIndex > end.LineIndex)
        {
            return null;
        }

        var selectionStart = lineIndex == start.LineIndex ? start.Column : 0;
        var selectionEnd = lineIndex == end.LineIndex ? end.Column : visibleLength;
        selectionStart = Math.Clamp(selectionStart, 0, visibleLength);
        selectionEnd = Math.Clamp(selectionEnd, 0, visibleLength);
        return selectionEnd > selectionStart ? (selectionStart, selectionEnd) : null;
    }

    private bool TryGetSelectionPosition(int x, int y, out TranscriptSelectionPosition position)
    {
        var lineIndex = TopRow + y;
        if (lineIndex < 0 || lineIndex >= _wrappedLines.Count)
        {
            position = default;
            return false;
        }

        var column = Math.Clamp(x, 0, GetLineText(_wrappedLines[lineIndex]).Length);
        position = new TranscriptSelectionPosition(lineIndex, column);
        return true;
    }

    private bool TryGetNormalizedSelection(out TranscriptSelectionPosition start, out TranscriptSelectionPosition end)
    {
        if (!_selectionAnchor.HasValue || !_selectionHead.HasValue)
        {
            start = default;
            end = default;
            return false;
        }

        start = _selectionAnchor.Value;
        end = _selectionHead.Value;
        if (CompareSelectionPositions(start, end) > 0)
        {
            (start, end) = (end, start);
        }

        return CompareSelectionPositions(start, end) != 0;
    }

    private static int CompareSelectionPositions(TranscriptSelectionPosition left, TranscriptSelectionPosition right)
    {
        var lineComparison = left.LineIndex.CompareTo(right.LineIndex);
        return lineComparison != 0
            ? lineComparison
            : left.Column.CompareTo(right.Column);
    }

    private string GetSelectedText()
    {
        if (!TryGetNormalizedSelection(out var start, out var end))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        for (var lineIndex = start.LineIndex; lineIndex <= end.LineIndex; lineIndex++)
        {
            var lineText = GetLineText(_wrappedLines[lineIndex]);
            var sliceStart = lineIndex == start.LineIndex ? start.Column : 0;
            var sliceEnd = lineIndex == end.LineIndex ? end.Column : lineText.Length;
            sliceStart = Math.Clamp(sliceStart, 0, lineText.Length);
            sliceEnd = Math.Clamp(sliceEnd, sliceStart, lineText.Length);

            if (lineIndex > start.LineIndex)
            {
                builder.AppendLine();
            }

            if (sliceEnd > sliceStart)
            {
                builder.Append(lineText[sliceStart..sliceEnd]);
            }
        }

        return builder.ToString();
    }

    private bool TryToggleRollup(TranscriptSelectionPosition position)
    {
        if (position.LineIndex < 0 || position.LineIndex >= _wrappedLines.Count)
        {
            return false;
        }

        var line = _wrappedLines[position.LineIndex];
        if (!line.ToggleOnClick || string.IsNullOrWhiteSpace(line.ToggleId))
        {
            return false;
        }

        return ToggleEntryRequested?.Invoke(line.ToggleId) == true;
    }

    private void ShowContextMenu(int x, int y)
    {
        var position = GetScreenPoint(x, y);
        var menu = new ContextMenu(position.X, position.Y, new MenuBarItem(new[]
        {
            new MenuItem("_Copy", string.Empty, CopySelection, () => HasSelection),
            new MenuItem("Copy _All", string.Empty, CopyAll),
            new MenuItem("Select _All", string.Empty, SelectAll),
            new MenuItem("C_lear Selection", string.Empty, ClearSelection, () => HasSelection)
        }))
        {
            MouseFlags = MouseFlags.Button2Clicked | MouseFlags.Button3Clicked
        };

        menu.Show();
    }

    private Point GetScreenPoint(int x, int y)
    {
        var screenX = x;
        var screenY = y;

        View? current = this;
        while (current != null)
        {
            screenX += current.Frame.X;
            screenY += current.Frame.Y;
            current = current.SuperView;
        }

        return new Point(screenX, screenY);
    }

    private static string GetLineText(WrappedTranscriptLine line)
    {
        return string.Concat(line.Prefix, line.Text);
    }

    private static List<WrappedTranscriptLine> WrapEntries(IReadOnlyList<TranscriptRenderEntry> entries, int width)
    {
        var wrappedLines = new List<WrappedTranscriptLine>();
        string? previousRole = null;
        foreach (var entry in entries)
        {
            if (previousRole != null && !string.Equals(previousRole, entry.Role, StringComparison.Ordinal))
            {
                wrappedLines.Add(new WrappedTranscriptLine(string.Empty, string.Empty, TranscriptBackgroundAttribute, TranscriptBackgroundAttribute, null, false));
            }

            wrappedLines.AddRange(WrapEntry(entry, width));
            previousRole = entry.Role;
        }

        return wrappedLines;
    }

    private static IEnumerable<WrappedTranscriptLine> WrapEntry(TranscriptRenderEntry entry, int width)
    {
        var prefix = entry.Prefix ?? string.Empty;
        var continuationPrefix = new string(' ', prefix.Length);
        var remaining = entry.Text ?? string.Empty;
        var isFirstLine = true;

        if (remaining.Length == 0)
        {
            yield return new WrappedTranscriptLine(prefix, string.Empty, entry.PrefixAttribute, entry.TextAttribute, entry.ToggleId, true);
            yield break;
        }

        while (remaining.Length > 0)
        {
            var currentPrefix = isFirstLine ? prefix : continuationPrefix;
            var availableWidth = Math.Max(1, width - currentPrefix.Length);
            var takeLength = GetWrapLength(remaining, availableWidth);
            var segment = remaining[..takeLength].TrimEnd();
            if (segment.Length == 0)
            {
                segment = remaining[..Math.Min(remaining.Length, availableWidth)];
                takeLength = segment.Length;
            }

            yield return new WrappedTranscriptLine(
                currentPrefix,
                segment,
                entry.PrefixAttribute,
                entry.TextAttribute,
                isFirstLine ? entry.ToggleId : null,
                isFirstLine && entry.ToggleId != null);

            remaining = remaining[takeLength..].TrimStart();
            isFirstLine = false;
        }
    }

    private static int GetWrapLength(string text, int maxWidth)
    {
        if (maxWidth <= 0 || string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var consumedColumns = 0;
        var lastBreakStart = -1;
        var endIndex = 0;

        foreach (var element in EnumerateUnicodeTextElements(text))
        {
            if (consumedColumns == maxWidth)
            {
                break;
            }

            if (element.Rune.Value == ' ')
            {
                lastBreakStart = element.Utf16Start;
            }

            consumedColumns++;
            endIndex = element.Utf16Start + element.Utf16Length;
        }

        if (endIndex >= text.Length)
        {
            return text.Length;
        }

        return lastBreakStart > 0 ? lastBreakStart : endIndex;
    }

    private static IEnumerable<UnicodeTextElement> EnumerateUnicodeTextElements(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var utf16Index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            yield return new UnicodeTextElement(utf16Index, rune.Utf16SequenceLength, new global::System.Rune((uint)rune.Value));
            utf16Index += rune.Utf16SequenceLength;
        }
    }
}