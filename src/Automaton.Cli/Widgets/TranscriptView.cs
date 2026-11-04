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
internal readonly record struct TranscriptRenderEntry(string Role, string Prefix, string Text, TAttribute PrefixAttribute, TAttribute TextAttribute, string? ToggleId, bool Markdown = false);

/// <summary>
/// Read-only, role-aware chat transcript: word wrap, scroll, selection, copy, and click-to-toggle rollup groups.
/// </summary>
internal sealed class TranscriptView : View
{
    // Re-flipped by Shell.CliTheme.Apply for light themes (dark text on light).
    internal static TAttribute TranscriptBackgroundAttribute = TAttribute.Make(Color.White, Color.Black);
    internal readonly record struct WrappedTranscriptLine(string Prefix, string Text, TAttribute PrefixAttribute, TAttribute TextAttribute, string? ToggleId, bool ToggleOnClick,
        IReadOnlyList<TranscriptStyleSpan>? Styles = null);

    private static TAttribute TranscriptSelectionAttribute => Shell.CliTheme.UsesExtendedPalette
        ? TAttribute.Make(Color.White, Color.Magenta) : TAttribute.Make(Color.Black, Color.Gray);
    private readonly record struct UnicodeTextElement(int Utf16Start, int Utf16Length, global::System.Rune Rune);

    /// <summary>
    /// Applies the transcript background for the active palette (dark-on-light
    /// for light themes, light-on-dark otherwise). Called by
    /// <see cref="Shell.CliTheme.Apply"/>; the attribute is read per frame, so
    /// the change takes effect on the next redraw.
    /// </summary>
    internal static void ApplyTheme(bool isLight)
    {
        TranscriptBackgroundAttribute = Shell.CliTheme.UsesExtendedPalette ? TAttribute.Make(Color.White, Color.Black) : isLight
            ? TAttribute.Make(Color.Black, Color.White)
            : TAttribute.Make(Color.White, Color.Black);
    }

    private List<TranscriptRenderEntry> _entries = [];
    private Dictionary<(string Role, string Text, bool Markdown, int Width), IReadOnlyList<TranscriptTextLine>> _formatCache = [];
    private List<WrappedTranscriptLine> _wrappedLines = [];
    private int _wrappedWidth = -1;
    private int _wrappedHeight = -1;
    private TranscriptSelectionPosition? _selectionAnchor;
    private TranscriptSelectionPosition? _selectionHead;
    private bool _isSelecting;
    private int? _keyboardRow;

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
        // Copy source rather than terminal padding, decoration and soft wraps.
        var transcriptText = string.Join(Environment.NewLine + Environment.NewLine, _entries.Select(entry => entry.Text));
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
            if (HasFocus && _keyboardRow == lineIndex && bounds.Width > 0)
            {
                Move(0, row);
                Driver.SetAttribute(line.PrefixAttribute);
                Driver.AddRune('›');
            }
        }
    }

    public override bool ProcessKey(KeyEvent keyEvent)
    {
        RewrapIfNeeded(force: false);
        if (_wrappedLines.Count == 0) return base.ProcessKey(keyEvent);
        if (keyEvent.Key is Key.CursorUp or Key.CursorDown)
        {
            var row = _keyboardRow ?? Math.Clamp(TopRow, 0, _wrappedLines.Count - 1);
            _keyboardRow = Math.Clamp(row + (keyEvent.Key == Key.CursorUp ? -1 : 1), 0, _wrappedLines.Count - 1);
            if (_keyboardRow < TopRow) TopRow = _keyboardRow.Value;
            if (_keyboardRow >= TopRow + Math.Max(Bounds.Height, 1)) TopRow = _keyboardRow.Value - Math.Max(Bounds.Height, 1) + 1;
            SetNeedsDisplay();
            return true;
        }
        if (keyEvent.Key == Key.Enter)
        {
            var row = Math.Clamp(_keyboardRow ?? TopRow, 0, _wrappedLines.Count - 1);
            var toggle = _wrappedLines[row].ToggleId;
            if (toggle != null) { ToggleEntryRequested?.Invoke(toggle); return true; }
        }
        return base.ProcessKey(keyEvent);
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
        var height = Math.Max(Bounds.Height, 1);
        if (!force && width == _wrappedWidth && height == _wrappedHeight)
        {
            return;
        }

        // Bounds already contain the new viewport here. Determine whether the
        // reader followed the end using the previous viewport, before reflow.
        var followedEnd = !force && (_wrappedHeight < 0 || TopRow >= Math.Max(_wrappedLines.Count - _wrappedHeight, 0));
        var needsWrap = force || width != _wrappedWidth;
        _wrappedWidth = width;
        _wrappedHeight = height;
        if (needsWrap)
        {
            var nextCache = new Dictionary<(string Role, string Text, bool Markdown, int Width), IReadOnlyList<TranscriptTextLine>>();
            _wrappedLines = WrapEntries(_entries, width, (entry, innerWidth) =>
            {
                var key = (entry.Role, entry.Text, entry.Markdown, innerWidth);
                if (nextCache.TryGetValue(key, out var formatted)) return formatted;
                if (!_formatCache.TryGetValue(key, out formatted)) formatted = FormatEntry(entry, innerWidth);
                nextCache.Add(key, formatted);
                return formatted;
            });
            // Reuse unchanged messages during streaming, but retain only the current
            // entries at the current width. No history of old drafts/widths survives.
            _formatCache = nextCache;
        }
        if (_keyboardRow.HasValue) _keyboardRow = Math.Clamp(_keyboardRow.Value, 0, Math.Max(0, _wrappedLines.Count - 1));
        TopRow = followedEnd ? GetMaxTopRow() : Math.Clamp(TopRow, 0, GetMaxTopRow());
    }

    private int GetMaxTopRow()
    {
        return Math.Max(_wrappedLines.Count - Math.Max(Bounds.Height, 1), 0);
    }

    private void DrawLine(WrappedTranscriptLine line, int lineIndex, int width)
    {
        Driver.SetAttribute(line.TextAttribute);
        Driver.AddStr(new string(' ', Math.Max(0, width)));
        Move(0, lineIndex - TopRow);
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
        var styleIndex = 0;
        foreach (var element in EnumerateUnicodeTextElements(fullText))
        {
            var cellWidth = Math.Max(0, global::System.Rune.ColumnWidth(element.Rune));
            if (column + cellWidth > availableWidth)
            {
                break;
            }

            var attribute = element.Utf16Start < prefixLength
                ? line.PrefixAttribute
                : line.TextAttribute;
            if (element.Utf16Start >= prefixLength && line.Styles is { } styles)
            {
                var offset = element.Utf16Start - prefixLength;
                while (styleIndex < styles.Count && styles[styleIndex].Start + styles[styleIndex].Length <= offset) styleIndex++;
                if (styleIndex < styles.Count && styles[styleIndex].Start <= offset)
                    attribute = InlineAttribute(attribute, styles[styleIndex].Style);
            }

            if (selection.HasValue && element.Utf16Start >= selection.Value.Start && element.Utf16Start < selection.Value.End)
            {
                attribute = TranscriptSelectionAttribute;
            }

            Driver.SetAttribute(attribute);
            Driver.AddRune(element.Rune);
            column += cellWidth;
        }
    }

    internal static TAttribute InlineAttribute(TAttribute original, TranscriptInlineStyle style)
    {
        var light = Shell.CliTheme.IsLight;
        var foreground = style.HasFlag(TranscriptInlineStyle.Keyword) ? (light ? Color.Magenta : Color.BrightMagenta)
            : style.HasFlag(TranscriptInlineStyle.String) ? (light ? Color.Green : Color.BrightGreen)
            : style.HasFlag(TranscriptInlineStyle.Number) ? (light ? Color.Brown : Color.BrightYellow)
            : style.HasFlag(TranscriptInlineStyle.Comment) ? (light ? Color.DarkGray : Color.BrightCyan)
            : style.HasFlag(TranscriptInlineStyle.Property) ? (light ? Color.Blue : Color.BrightCyan)
            : style.HasFlag(TranscriptInlineStyle.Added) ? (light ? Color.Green : Color.BrightGreen)
            : style.HasFlag(TranscriptInlineStyle.Removed) ? (light ? Color.Red : Color.BrightRed)
            : style.HasFlag(TranscriptInlineStyle.Link) ? (light ? Color.Blue : Color.BrightBlue)
            : style.HasFlag(TranscriptInlineStyle.Code) ? (light ? Color.Brown : Color.BrightYellow)
            : style.HasFlag(TranscriptInlineStyle.Strong) ? Colors.Menu.HotNormal.Foreground
            : style.HasFlag(TranscriptInlineStyle.Emphasis) ? (light ? Color.DarkGray : Color.BrightCyan) : original.Foreground;
        var background = style.HasFlag(TranscriptInlineStyle.Code) ? (light ? Color.Gray : Color.DarkGray) : original.Background;
        return TAttribute.Make(foreground, background);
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

        var text = GetLineText(_wrappedLines[lineIndex]);
        var cells = 0;
        var column = text.Length;
        foreach (var element in EnumerateUnicodeTextElements(text))
        {
            var cellWidth = Math.Max(0, global::System.Rune.ColumnWidth(element.Rune));
            if (cells + cellWidth > Math.Max(0, x)) { column = element.Utf16Start; break; }
            cells += cellWidth;
        }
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

    internal static List<WrappedTranscriptLine> WrapEntries(IReadOnlyList<TranscriptRenderEntry> entries, int width,
        Func<TranscriptRenderEntry, int, IReadOnlyList<TranscriptTextLine>>? formatter = null)
    {
        var wrappedLines = new List<WrappedTranscriptLine>();
        var first = true;
        foreach (var entry in entries)
        {
            if (!first)
            {
                wrappedLines.Add(new WrappedTranscriptLine(string.Empty, string.Empty, TranscriptBackgroundAttribute, TranscriptBackgroundAttribute, null, false));
            }

            var title = TranscriptMarkdown.SafeText(entry.Role);
            var background = entry.PrefixAttribute.Foreground switch
            {
                Color.BrightYellow => Color.Brown, Color.BrightBlue => Color.Blue,
                Color.BrightGreen => Color.Green, Color.BrightCyan => Color.Cyan,
                Color.BrightMagenta => Color.Magenta, Color.BrightRed => Color.Red,
                Color.Gray or Color.White or Color.Black => Color.DarkGray,
                var color => color
            };
            var header = TAttribute.Make(Color.White, background);
            wrappedLines.Add(new WrappedTranscriptLine("", " " + title + (entry.ToggleId != null ? " · Enter to expand/collapse" : ""), header, header, entry.ToggleId, entry.ToggleId != null));
            wrappedLines.AddRange(WrapEntry(entry, width, formatter ?? FormatEntry));
            first = false;
        }

        return wrappedLines;
    }

    private static IReadOnlyList<TranscriptTextLine> FormatEntry(TranscriptRenderEntry entry, int width) => entry.Role == "Tool"
        ? TranscriptMarkdown.FormatTool(entry.Text ?? "", width)
        : TranscriptMarkdown.Format(entry.Text ?? "", entry.Markdown, width);

    private static IEnumerable<WrappedTranscriptLine> WrapEntry(TranscriptRenderEntry entry, int width,
        Func<TranscriptRenderEntry, int, IReadOnlyList<TranscriptTextLine>> formatter)
    {
        var prefix = width >= 3 ? "│ " : "";
        var availableWidth = Math.Max(1, width - prefix.Length);
        var lines = formatter(entry, availableWidth);
        foreach (var line in lines)
        {
            var remaining = line.Text;
            var sourceOffset = 0;
            var attribute = line.Kind switch
            {
                TranscriptLineKind.Heading => entry.PrefixAttribute,
                TranscriptLineKind.Code => TAttribute.Make(entry.TextAttribute.Foreground, Shell.CliTheme.IsLight ? Color.Gray : Color.DarkGray),
                TranscriptLineKind.Quote or TranscriptLineKind.Rule => entry.PrefixAttribute,
                _ => entry.TextAttribute
            };
            do
            {
                var take = GetWrapLength(remaining, availableWidth);
                if (take == 0 && remaining.Length > 0) take = char.IsSurrogatePair(remaining, 0) ? 2 : 1;
                // Code is hard-wrapped without stripping indentation or trailing spaces.
                var segment = remaining[..take];
                yield return new WrappedTranscriptLine(prefix, segment, entry.PrefixAttribute, attribute, entry.ToggleId, entry.ToggleId != null,
                    TranscriptMarkdown.SliceStyles(line.Styles, sourceOffset, take));
                sourceOffset += take;
                remaining = remaining[take..];
                if (line.Kind != TranscriptLineKind.Code)
                {
                    var trimmed = remaining.TrimStart(); sourceOffset += remaining.Length - trimmed.Length; remaining = trimmed;
                }
            } while (remaining.Length > 0);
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
            var cellWidth = Math.Max(0, global::System.Rune.ColumnWidth(element.Rune));
            if (consumedColumns + cellWidth > maxWidth && endIndex > 0)
            {
                break;
            }

            if (element.Rune.Value == ' ')
            {
                lastBreakStart = element.Utf16Start;
            }

            consumedColumns += cellWidth;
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
