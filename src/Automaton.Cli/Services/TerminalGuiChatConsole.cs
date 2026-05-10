using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Microsoft.Extensions.Logging;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;
using TuiApplication = Terminal.Gui.Application;

namespace Automaton.Cli.Services;

internal sealed class TerminalGuiChatConsole : IDisposable
{
    private static readonly ILoggerFactory LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Debug));
    private static readonly ILogger Logger = LoggerFactory.CreateLogger<TerminalGuiChatConsole>();

    private const int RightPanePercent = 35;
    private const int TranscriptPercent = 100 - RightPanePercent;
    private const int ControlsFrameHeight = 5;
    private const int InputFrameHeight = 6;
    private const int InputMinVisibleLines = 1;
    private const int InputMaxVisibleLines = 3;
    private const int QueueFrameHeight = 6;
    private const int QueueVisibleRows = 3;
    private const int QueueCancelButtonWidth = 10;
    private const int QueueImmediateButtonWidth = 13;
    private const int QueueActionButtonSpacing = 1;
    private const int MaxPersistedInputHistoryEntries = 200;
    private const int CompactionDialogWidth = 48;
    private const int CompactionDialogHeight = 6;
    private const string DefaultCompactionStatusText = "Compaction in process.";
    private static readonly TimeSpan EscapeCancellationWindow = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan StreamUpdateInterval = TimeSpan.FromMilliseconds(33); // ~30fps
    private static readonly ColorScheme TextAreaScheme = CreateColorScheme(Color.White, Color.Black, Color.White, Color.Black);
    private static readonly ColorScheme TranscriptScheme = CreateColorScheme(Color.White, Color.Black, Color.White, Color.Black, Color.White, Color.Black);
    private static readonly TAttribute TranscriptBackgroundAttribute = TAttribute.Make(Color.White, Color.Black);

    private readonly object _lock = new();
    private readonly Channel<string?> _inputChannel = Channel.CreateUnbounded<string?>();
    private readonly List<ChatEntry> _history = [];
    private readonly List<string> _inputHistory = [];
    private readonly List<QueuedInputItem> _queuedInputs = [];
    private readonly HashSet<string> _expandedTranscriptGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RuntimeWidgetState> _runtimeWidgets = new(StringComparer.OrdinalIgnoreCase);

    private bool _disposed;
    private bool _initialized;
    private bool _automationEnabled;
    private bool _fullPermissionMode;
    private bool _isCodePreviewDismissed;
    private bool _isAssistantBusy;
    private bool _isCompactionInProgress;
    private bool _inputRequestedEnabled = true;
    private string _streamingAssistantText = string.Empty;
    private string? _transientStatus;
    private string _busyIndicatorText = "LLM busy";
    private string _compactionStatusText = DefaultCompactionStatusText;
    private int _contextEstimatedTokens;
    private int _contextTriggerTokens;
    private int _contextLimitTokens;
    private ConversationCompressionMode _compressionMode = ConversationCompressionMode.Summary;
    private string? _latestAssistantCodeLanguage;
    private string? _latestAssistantCodeText;
    private CancellationTokenSource? _modelCancellation;
    private Exception? _backgroundException;
    private object? _busyPulseToken;
    private object? _streamUpdateTimerToken;
    private DateTimeOffset? _lastEscapePressAt;
    private int _inputHistoryIndex = -1;
    private int _inputVisibleLineCount = InputMinVisibleLines;
    private string _inputHistoryDraft = string.Empty;

    private Toplevel? _top;
    private ResizableFrameView? _transcriptFrame;
    private RoleAwareTranscriptView? _transcriptView;
    private ScrollBarView? _transcriptScrollBar;
    private ComposerInputView? _inputField;
    private FrameView? _inputFrame;
    private FrameView? _queueFrame;
    private View? _queueHost;
    private Button? _automationButton;
    private Button? _permissionButton;
    private DraggableFrameView? _controlsFrame;
    private Label? _busyLabel;
    private ProgressBar? _busyIndicator;
    private Label? _statusLabel;
    private Button? _pageUpButton;
    private Button? _pageDownButton;
    private Button? _compressionButton;
    private Button? _settingsButton;
    private Button? _remoteButton;
    private Button? _projectsButton;
    private View? _compactionOverlay;
    private Dialog? _compactionDialog;
    private Label? _compactionDialogLabel;
    private DraggableFrameView? _codeFrame;
    private TextView? _codeView;
    private View? _widgetHost;
    private Func<Task>? _automationToggleHandler;
    private Func<Task>? _compressionModeToggleHandler;
    private Func<Task>? _settingsHandler;
    private Func<Task>? _remoteSettingsHandler;
    private Func<Task>? _projectsHandler;

    private readonly record struct ChatEntry(string Id, string Timestamp, string Role, string Text);
    private readonly record struct QueuedInputItem(string Id, string Text, DateTimeOffset CreatedAt);
    private readonly record struct AssistantCodeBlock(string Language, string Code);
    private readonly record struct TranscriptRoleStyle(string Prefix, TAttribute PrefixAttribute, TAttribute TextAttribute);
    private readonly record struct TranscriptRenderEntry(string Role, string Prefix, string Text, TAttribute PrefixAttribute, TAttribute TextAttribute, string? ToggleId);
    private readonly record struct WrappedTranscriptLine(string Prefix, string Text, TAttribute PrefixAttribute, TAttribute TextAttribute, string? ToggleId, bool ToggleOnClick);

    private sealed class RuntimeWidgetState
    {
        public required string Id { get; init; }
        public required string Type { get; init; }
        public required View View { get; init; }
        public string? Text { get; set; }
        public string? Title { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool? IsChecked { get; set; }
        public bool? IsReadOnly { get; set; }
        public int EventCount { get; set; }
        public string? LastEvent { get; set; }
        public DateTimeOffset? LastEventAt { get; set; }
    }

    private sealed class RoleAwareTranscriptView : View
    {
        private static readonly TAttribute TranscriptSelectionAttribute = TAttribute.Make(Color.Black, Color.Gray);
        private readonly record struct UnicodeTextElement(int Utf16Start, int Utf16Length, global::System.Rune Rune);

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

        public RoleAwareTranscriptView()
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

    private sealed class ComposerInputView : View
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

        public ComposerInputView()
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

    private sealed class BlockingOverlayView : View
    {
        public BlockingOverlayView()
        {
            CanFocus = true;
            WantMousePositionReports = true;
            WantContinuousButtonPressed = true;
        }

        public override void Redraw(Rect bounds)
        {
        }

        public override void PositionCursor()
        {
            TuiApplication.Driver?.SetCursorVisibility(CursorVisibility.Invisible);
        }

        public override bool MouseEvent(MouseEvent mouseEvent)
        {
            return true;
        }
    }

    public async Task RunAsync(Func<Task> appLoop)
    {
        if (_initialized)
        {
            throw new InvalidOperationException("The Terminal.Gui chat console is already running.");
        }

        LoadPersistedInputHistory();
        InitializeUi();
        _initialized = true;

        var workerTask = Task.Run(async () =>
        {
            try
            {
                await appLoop();
            }
            catch (Exception ex)
            {
                _backgroundException = ex;
                AddErrorMessage(ex.Message);
            }
            finally
            {
                RequestStop();
            }
        });

        try
        {
            TuiApplication.Run();
        }
        finally
        {
            _inputChannel.Writer.TryWrite(null);
            await workerTask;

            try
            {
                TuiApplication.Shutdown();
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError("Exception in RunAsync(): " + ex.Message + ex.InnerException + ex.StackTrace);
            }
        }

        if (_backgroundException != null)
        {
            ExceptionDispatchInfo.Capture(_backgroundException).Throw();
        }
    }

    public void AddSystemMessage(string message) => AddLines("System", message);

    public void AddUserMessage(string message) => AddLines("You", message);

    public void AddAssistantMessage(string message)
    {
        lock (_lock)
        {
            AddAssistantContentUnsafe(message);
        }

        UpdateUi();
    }

    public void AddThinkingMessage(string message) => AddLines("Thinking", message);

    public void AddToolMessage(string message) => AddLines("Tool", message);

    public void AddErrorMessage(string message) => AddLines("Error", message);

    public void SetTransientStatus(string? status)
    {
        lock (_lock)
        {
            _transientStatus = status;
        }

        UpdateUi();
    }

    public void SetModelCancellation(CancellationTokenSource? modelCancellation)
    {
        lock (_lock)
        {
            _modelCancellation = modelCancellation;
        }
    }

    public void BeginAssistantStream()
    {
        AutomatonDebug.Log("[STREAM] BeginAssistantStream called");
        lock (_lock)
        {
            _streamingAssistantText = string.Empty;
        }

        // Stop any existing timer and start a fresh one for streaming updates
        StopStreamUpdateTimer();
        StartStreamUpdateTimer();
        UpdateUi();
        AutomatonDebug.Log("[STREAM] BeginAssistantStream completed - timer started");
    }

    public void AppendAssistantStream(string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        // Just append to buffer - UI update happens via timer
        lock (_lock)
        {
            var previousLength = _streamingAssistantText.Length;
            _streamingAssistantText += delta;
            AutomatonDebug.Log($"[STREAM] AppendAssistantStream: delta={delta.Length} chars, total={_streamingAssistantText.Length} chars");
        }
        // NO UpdateUi() call here - batching via timer
    }

    public void CommitAssistantStream(string? finalText)
    {
        AutomatonDebug.Log($"[STREAM] CommitAssistantStream called: finalText={finalText != null}");
        StopStreamUpdateTimer();

        lock (_lock)
        {
            var message = string.IsNullOrWhiteSpace(finalText) ? _streamingAssistantText : finalText;
            var streamedLength = _streamingAssistantText.Length;
            _streamingAssistantText = string.Empty;

            if (!string.IsNullOrWhiteSpace(message))
            {
                AutomatonDebug.Log($"[STREAM] Committing message: length={message.Length}, streamedFromBuffer={string.IsNullOrWhiteSpace(finalText) && streamedLength > 0}");
                AddAssistantContentUnsafe(message);
            }
            else
            {
                AutomatonDebug.Log("[STREAM] No message to commit (empty)");
            }
        }

        UpdateUi();
        AutomatonDebug.Log("[STREAM] CommitAssistantStream completed");
    }

    public void ClearAssistantStream()
    {
        AutomatonDebug.Log("[STREAM] ClearAssistantStream called");
        StopStreamUpdateTimer();

        lock (_lock)
        {
            _streamingAssistantText = string.Empty;
        }

        UpdateUi();
        AutomatonDebug.Log("[STREAM] ClearAssistantStream completed");
    }

    private void StartStreamUpdateTimer()
    {
        RunOnUiThread(() =>
        {
            if (_disposed || TuiApplication.MainLoop == null || _streamUpdateTimerToken != null)
            {
                return;
            }

            _streamUpdateTimerToken = TuiApplication.MainLoop.AddTimeout(StreamUpdateInterval, _ =>
            {
                if (_disposed)
                {
                    AutomatonDebug.Log("[TIMER] Stream update timer fired but disposed");
                    _streamUpdateTimerToken = null;
                    return false;
                }

                // Check if there's streaming text to display
                bool hasStreamingText;
                int textLength;
                lock (_lock)
                {
                    hasStreamingText = !string.IsNullOrEmpty(_streamingAssistantText);
                    textLength = _streamingAssistantText.Length;
                }

                if (hasStreamingText)
                {
                    AutomatonDebug.Log($"[TIMER] Stream update: triggering UI update for {textLength} chars");
                    UpdateUi();
                }
                else
                {
                    AutomatonDebug.Log("[TIMER] Stream update: no text to display");
                }

                // Return false to stop timer (will be restarted on next AppendAssistantStream if needed)
                _streamUpdateTimerToken = null;
                return false;
            });
        });
    }

    private void StopStreamUpdateTimer()
    {
        if (_streamUpdateTimerToken == null || TuiApplication.MainLoop == null)
        {
            _streamUpdateTimerToken = null;
            return;
        }

        RunOnUiThread(() =>
        {
            if (_streamUpdateTimerToken != null)
            {
                TuiApplication.MainLoop.RemoveTimeout(_streamUpdateTimerToken);
                _streamUpdateTimerToken = null;
            }
        });
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        EnableInput(true);
        return await _inputChannel.Reader.ReadAsync(cancellationToken);
    }

    public bool TryDequeueQueuedInput(out string? text)
    {
        text = null;
        var removed = false;

        lock (_lock)
        {
            if (_queuedInputs.Count == 0)
            {
                return false;
            }

            text = _queuedInputs[0].Text;
            _queuedInputs.RemoveAt(0);
            removed = true;
        }

        if (removed)
        {
            UpdateUi();
        }

        return true;
    }

    public void WakeInputLoop()
    {
        _inputChannel.Writer.TryWrite(string.Empty);
    }

    public void SetAutomationEnabled(bool isEnabled)
    {
        lock (_lock)
        {
            _automationEnabled = isEnabled;
        }

        UpdateUi();
    }

    public void SetContextUsage(int estimatedTokens, int triggerTokens, int limitTokens)
    {
        lock (_lock)
        {
            _contextEstimatedTokens = Math.Max(0, estimatedTokens);
            _contextTriggerTokens = Math.Max(0, triggerTokens);
            _contextLimitTokens = Math.Max(0, limitTokens);
        }

        UpdateUi();
    }

    public void SetCompressionMode(ConversationCompressionMode mode)
    {
        lock (_lock)
        {
            _compressionMode = mode;
        }

        UpdateUi();
    }

    public void SetCompactionInProgress(bool isInProgress, string? message = null)
    {
        lock (_lock)
        {
            _isCompactionInProgress = isInProgress;
            _compactionStatusText = isInProgress
                ? string.IsNullOrWhiteSpace(message)
                    ? DefaultCompactionStatusText
                    : NormalizeInputText(message)
                : DefaultCompactionStatusText;
        }

        UpdateUi();
    }

    public void SetAutomationToggleHandler(Func<Task> handler)
    {
        _automationToggleHandler = handler;
    }

    public void SetCompressionModeToggleHandler(Func<Task> handler)
    {
        _compressionModeToggleHandler = handler;
    }

    public void SetSettingsHandler(Func<Task> handler)
    {
        _settingsHandler = handler;
    }

    public void SetRemoteSettingsHandler(Func<Task> handler)
    {
        _remoteSettingsHandler = handler;
    }

    public void SetProjectsHandler(Func<Task> handler)
    {
        _projectsHandler = handler;
    }

    public async Task<RemoteSettingsDialogResult> ShowRemoteSettingsAsync(
        Automaton.Core.Models.ConnectionConfig config,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = new RemoteSettingsDialog(config);
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<SettingsDialogResult> ShowSettingsDialogAsync(
        Automaton.Core.Models.AppConfig appConfig,
        Automaton.Core.Models.ConnectionConfig connectionConfig,
        Automaton.Core.Services.SyslogConfig syslogConfig,
        string configPath,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = new SettingsDialog(appConfig, connectionConfig, syslogConfig, configPath);
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<ProjectsDialogResult> ShowProjectsDialogAsync(
        Core.Services.RemoteSessionService? remoteSessionService = null,
        Core.Services.DeviceTopologyService? deviceTopologyService = null,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = remoteSessionService != null
                ? new ProjectsDialog(remoteSessionService, deviceTopologyService)
                : new ProjectsDialog();
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<ProviderSettingsDialogResult> ShowProviderSettingsAsync(
        Automaton.Core.Models.AppConfig config,
        string configPath,
        bool isInitialSetup,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            var dialog = new ProviderSettingsDialog(config, configPath, isInitialSetup);
            return dialog.Show();
        }, cancellationToken);
    }

    public async Task<bool> RequestPermissionAsync(string permission)
    {
        lock (_lock)
        {
            if (_fullPermissionMode)
            {
                AddLinesUnsafe("System", $"Permission auto-approved (FULL): {permission}");
                UpdateUi();
                return true;
            }
        }

        AddSystemMessage($"Permission requested: {permission}");

        var permissionResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            var result = MessageBox.Query(70, 10, "Permission Request", permission, "Allow", "Deny", "Full Permission");
            if (result == 2)
            {
                SetPermissionMode(isFullPermission: true, announce: true, message: "Permission mode: FULL (auto-approve).");
                permissionResult.TrySetResult(true);
                return;
            }

            permissionResult.TrySetResult(result == 0);
        });

        var granted = await permissionResult.Task;
        AddSystemMessage(granted ? "Permission granted." : "Permission denied.");
        return granted;
    }

    public void ClearCodePreview()
    {
        DismissCodePreview();
    }

    public void ClearConversation()
    {
        lock (_lock)
        {
            _history.Clear();
            _queuedInputs.Clear();
            _expandedTranscriptGroups.Clear();
            _streamingAssistantText = string.Empty;
            _latestAssistantCodeLanguage = null;
            _latestAssistantCodeText = null;
            _isCodePreviewDismissed = false;
            _lastEscapePressAt = null;
            ResetInputHistoryNavigationUnsafe();

            if (_widgetHost != null)
            {
                foreach (var widget in _runtimeWidgets.Values)
                {
                    _widgetHost.Remove(widget.View);
                }
            }

            _runtimeWidgets.Clear();
        }

        UpdateUi();
    }

    public async Task<IReadOnlyList<UiWidgetSnapshot>> ListRuntimeWidgetsAsync(CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            lock (_lock)
            {
                return (IReadOnlyList<UiWidgetSnapshot>)_runtimeWidgets.Values
                    .OrderBy(widget => widget.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(CreateSnapshotUnsafe)
                    .ToList()
                    .AsReadOnly();
            }
        }, cancellationToken);
    }

    public async Task<UiWidgetSnapshot> CreateRuntimeWidgetAsync(UiWidgetCreateRequest request, CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(request);

            lock (_lock)
            {
                var widgetId = request.Id?.Trim();
                if (string.IsNullOrWhiteSpace(widgetId))
                {
                    throw new ArgumentException("Widget id is required.", nameof(request));
                }

                if (_runtimeWidgets.ContainsKey(widgetId))
                {
                    throw new InvalidOperationException($"A widget with id '{widgetId}' already exists.");
                }

                var widgetType = NormalizeWidgetType(request.Type);
                var state = CreateRuntimeWidgetStateUnsafe(widgetId, widgetType, request);

                _runtimeWidgets.Add(widgetId, state);
                _widgetHost?.Add(state.View);
                UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());

                return CreateSnapshotUnsafe(state);
            }
        }, cancellationToken);
    }

    public async Task<UiWidgetSnapshot> UpdateRuntimeWidgetAsync(
        string widgetId,
        UiWidgetUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            ArgumentNullException.ThrowIfNull(request);

            lock (_lock)
            {
                if (!_runtimeWidgets.TryGetValue(widgetId, out var state))
                {
                    throw new InvalidOperationException($"Widget '{widgetId}' was not found.");
                }

                if (request.Text != null)
                {
                    state.Text = request.Text;
                }

                if (request.Title != null)
                {
                    state.Title = request.Title;
                }

                if (request.X.HasValue)
                {
                    state.X = request.X.Value;
                }

                if (request.Y.HasValue)
                {
                    state.Y = request.Y.Value;
                }

                if (request.Width.HasValue)
                {
                    state.Width = request.Width.Value;
                }

                if (request.Height.HasValue)
                {
                    state.Height = request.Height.Value;
                }

                if (request.IsChecked.HasValue)
                {
                    state.IsChecked = request.IsChecked.Value;
                }

                if (request.IsReadOnly.HasValue)
                {
                    state.IsReadOnly = request.IsReadOnly.Value;
                }

                ApplyStateToViewUnsafe(state);
                UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());

                return CreateSnapshotUnsafe(state);
            }
        }, cancellationToken);
    }

    public async Task<bool> RemoveRuntimeWidgetAsync(string widgetId, CancellationToken cancellationToken = default)
    {
        return await InvokeOnUiThreadAsync(() =>
        {
            lock (_lock)
            {
                if (!_runtimeWidgets.TryGetValue(widgetId, out var state))
                {
                    return false;
                }

                _widgetHost?.Remove(state.View);
                _runtimeWidgets.Remove(widgetId);
                UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
                return true;
            }
        }, cancellationToken);
    }

    public void RequestStop()
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        _inputChannel.Writer.TryWrite(null);
        RunOnUiThread(() => TuiApplication.RequestStop());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        StopBusyPulse();
        _disposed = true;
        _inputChannel.Writer.TryComplete();
        GC.SuppressFinalize(this);
    }

    private void InitializeUi()
    {
        // Use the NetDriver on all platforms for better terminal compatibility
        // Curses driver on Linux can cause terminal corruption issues
        TuiApplication.UseSystemConsole = true;

        TuiApplication.Init();
        ApplyAmberGreenTheme();
        _top = TuiApplication.Top;
        _top.KeyPress += OnTopLevelKeyPress;

        _statusLabel = new Label("Ready")
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            ColorScheme = Colors.Menu
        };

        _permissionButton = new Button(GetPermissionButtonText())
        {
            X = 1,
            Y = 0,
            Width = 14,
            ColorScheme = Colors.Base
        };
        _permissionButton.Clicked += TogglePermissionMode;
        _permissionButton.KeyPress += OnNonInputKeyPress;

        _automationButton = new Button(GetAutomationButtonText())
        {
            X = Pos.Right(_permissionButton) + 1,
            Y = 0,
            Width = 12,
            ColorScheme = Colors.Base
        };
        _automationButton.Clicked += ToggleAutomationMode;
        _automationButton.KeyPress += OnNonInputKeyPress;

        _controlsFrame = new DraggableFrameView("Controls")
        {
            X = Pos.Percent(TranscriptPercent),
            Y = 1,
            Width = Dim.Fill(),
            Height = ControlsFrameHeight,
            ColorScheme = Colors.Base
        };

        _transcriptFrame = new ResizableFrameView("Chat")
        {
            X = 0,
            Y = 1,
            Width = Dim.Percent(TranscriptPercent),
            Height = Dim.Fill(5),
            ColorScheme = Colors.Base
        };

        _transcriptView = new RoleAwareTranscriptView
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(),
            ColorScheme = TranscriptScheme,
            CanFocus = true
        };
        _transcriptFrame.Add(_transcriptView);
        _transcriptView.KeyPress += OnTranscriptKeyPress;
        _transcriptView.ToggleEntryRequested = ToggleTranscriptGroup;

        // Add scrollbar for the transcript view
        _transcriptScrollBar = new ScrollBarView(_transcriptView, isVertical: true, showBothScrollIndicator: false)
        {
            X = Pos.AnchorEnd(1),
            Y = 1,
            Width = 1,
            Height = Dim.Fill(),
            Size = 1  // Will be updated in UpdateUi
        };
        _transcriptScrollBar.ChangedPosition += () =>
        {
            if (_transcriptView != null)
            {
                _transcriptView.SetTopRow(_transcriptScrollBar.Position);
            }
        };
        _transcriptFrame.Add(_transcriptScrollBar);

        _codeFrame = new DraggableFrameView("Code")
        {
            X = Pos.Percent(65),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(InputFrameHeight),
            ColorScheme = Colors.Base,
            Visible = false
        };

        _codeView = new TextView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = false,
            ColorScheme = TextAreaScheme,
            WantMousePositionReports = true,
            WantContinuousButtonPressed = true
        };
        _codeView.KeyPress += OnNonInputKeyPress;
        _codeFrame.Add(_codeView);

        _widgetHost = new View
        {
            X = Pos.Percent(65),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(InputFrameHeight),
            ColorScheme = TranscriptScheme,
            CanFocus = false,
            Visible = false
        };

        _queueFrame = new FrameView("Queue")
        {
            X = 0,
            Y = Pos.AnchorEnd(InputFrameHeight + QueueFrameHeight),
            Width = Dim.Fill(),
            Height = QueueFrameHeight,
            ColorScheme = Colors.Base,
            Visible = false
        };

        _queueHost = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = TranscriptScheme,
            CanFocus = false
        };
        _queueFrame.Add(_queueHost);

        _inputFrame = new FrameView
        {
            X = 0,
            Y = Pos.AnchorEnd(InputFrameHeight),
            Width = Dim.Fill(),
            Height = InputFrameHeight,
            ColorScheme = Colors.Base
        };

        _busyLabel = new Label(_busyIndicatorText)
        {
            X = 1,
            Y = 0,
            Width = 12,
            ColorScheme = Colors.Base,
            Visible = false
        };

        _busyIndicator = new ProgressBar
        {
            X = Pos.Right(_busyLabel) + 1,
            Y = 0,
            Width = Dim.Percent(12),
            Height = 1,
            ColorScheme = Colors.Base,
            ProgressBarStyle = ProgressBarStyle.MarqueeContinuous,
            ProgressBarFormat = ProgressBarFormat.Simple,
            BidirectionalMarquee = true,
            Visible = false
        };

        _inputField = new ComposerInputView
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = InputMinVisibleLines,
            ColorScheme = TextAreaScheme,
            DesiredCursorVisibility = CursorVisibility.Default,
            WantMousePositionReports = true,
            WantContinuousButtonPressed = true
        };
        if (_inputField.ContextMenu != null)
        {
            _inputField.ContextMenu.MouseFlags =
                MouseFlags.Button2Pressed |
                MouseFlags.Button2Released |
                MouseFlags.Button2Clicked |
                MouseFlags.Button3Pressed |
                MouseFlags.Button3Released |
                MouseFlags.Button3Clicked;
        }
        _inputField.ContextMenuRequested = ShowInputContextMenu;
        _inputField.KeyPress += OnInputKeyPress;
        _inputField.TextChanged += UpdateInputFieldHeight;

        _compactionOverlay = new BlockingOverlayView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = Colors.Dialog,
            Visible = false
        };
        _compactionOverlay.KeyPress += args => args.Handled = true;

        _compactionDialog = new Dialog("Compaction", CompactionDialogWidth, CompactionDialogHeight)
        {
            ColorScheme = Colors.Dialog,
            CanFocus = false,
            Modal = true,
            Visible = false
        };

        _compactionDialogLabel = new Label(DefaultCompactionStatusText)
        {
            X = 1,
            Y = 0,
            Width = Dim.Fill(1),
            Height = 2,
            ColorScheme = Colors.Dialog,
            CanFocus = false
        };
        _compactionDialog.Add(_compactionDialogLabel);

        _pageUpButton = new Button("PgUp")
        {
            X = 1,
            Y = 1,
            Width = 8,
            ColorScheme = Colors.Base
        };
        _pageUpButton.Clicked += () =>
        {
            PageTranscript(-1);
            FocusInput();
        };
        _pageUpButton.KeyPress += OnNonInputKeyPress;

        _compressionButton = new Button(GetCompressionButtonText())
        {
            X = Pos.Right(_pageUpButton) + 1,
            Y = 1,
            Width = 11,
            ColorScheme = Colors.Base
        };
        _compressionButton.Clicked += ToggleCompressionMode;
        _compressionButton.KeyPress += OnNonInputKeyPress;

        _pageDownButton = new Button("PgDown")
        {
            X = Pos.Right(_compressionButton) + 1,
            Y = 1,
            Width = 10,
            ColorScheme = Colors.Base
        };
        _pageDownButton.Clicked += () =>
        {
            PageTranscript(1);
            FocusInput();
        };
        _pageDownButton.KeyPress += OnNonInputKeyPress;

        _settingsButton = new Button("Settings")
        {
            X = 1,
            Y = 2,
            Width = 10,
            ColorScheme = Colors.Base
        };
        _settingsButton.Clicked += OpenSettings;
        _settingsButton.KeyPress += OnNonInputKeyPress;

        _projectsButton = new Button("Projects")
        {
            X = Pos.Right(_settingsButton) + 1,
            Y = 2,
            Width = 10,
            ColorScheme = Colors.Base
        };
        _projectsButton.Clicked += OpenProjects;
        _projectsButton.KeyPress += OnNonInputKeyPress;

        _controlsFrame.Add(_permissionButton, _automationButton, _pageUpButton, _compressionButton, _pageDownButton, _settingsButton, _projectsButton);
        _inputFrame.Add(_busyLabel, _busyIndicator, _inputField);
        _top.Add(_statusLabel, _transcriptFrame, _controlsFrame, _codeFrame, _widgetHost, _queueFrame, _inputFrame, _compactionOverlay, _compactionDialog);

        UpdateInputFieldHeight();
        UpdateSidePaneLayoutUnsafe(false);
        UpdateUi();
    }

    private static void ApplyAmberGreenTheme()
    {
        Colors.TopLevel = CreateColorScheme(Color.BrightYellow, Color.Black, Color.Black, Color.Brown);
        Colors.Base = CreateColorScheme(Color.BrightGreen, Color.Black, Color.Black, Color.Brown);
        Colors.Dialog = CreateColorScheme(Color.BrightYellow, Color.Black, Color.Black, Color.Green);
        Colors.Menu = CreateColorScheme(Color.BrightYellow, Color.Black, Color.Black, Color.Green);
        Colors.Error = CreateColorScheme(Color.BrightRed, Color.Black, Color.White, Color.Red);
    }

    private static ColorScheme CreateColorScheme(Color foreground, Color background, Color focusForeground, Color focusBackground)
    {
        return CreateColorScheme(foreground, background, focusForeground, focusBackground, Color.DarkGray, background);
    }

    private static ColorScheme CreateColorScheme(
        Color foreground,
        Color background,
        Color focusForeground,
        Color focusBackground,
        Color disabledForeground,
        Color disabledBackground)
    {
        return new ColorScheme
        {
            Normal = Terminal.Gui.Attribute.Make(foreground, background),
            Focus = Terminal.Gui.Attribute.Make(focusForeground, focusBackground),
            HotNormal = Terminal.Gui.Attribute.Make(Color.BrightYellow, background),
            HotFocus = Terminal.Gui.Attribute.Make(Color.White, focusBackground),
            Disabled = Terminal.Gui.Attribute.Make(disabledForeground, disabledBackground)
        };
    }

    private void TogglePermissionMode()
    {
        SetPermissionMode(
            isFullPermission: !_fullPermissionMode,
            announce: true,
            message: !_fullPermissionMode
                ? "Permission mode: FULL (auto-approve)."
                : "Permission mode: ASK (confirmation required).");
    }

    private void OpenSettings()
    {
        if (_settingsHandler == null)
        {
            return;
        }

        _ = Task.Run(_settingsHandler);
    }

    private void OpenRemoteSettings()
    {
        if (_remoteSettingsHandler == null)
        {
            return;
        }

        _ = Task.Run(_remoteSettingsHandler);
    }

    private void OpenProjects()
    {
        if (_projectsHandler == null)
        {
            return;
        }

        _ = Task.Run(_projectsHandler);
    }

    private void OnInputKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (TryHandleInputClipboardShortcut(args))
        {
            return;
        }

        if (TryHandleTranscriptNavigation(args))
        {
            return;
        }

        if (TryClearInputOnEscape(args))
        {
            return;
        }

        if (TryHandleEscapeCancellation(args))
        {
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorUp, requireCtrl: true))
        {
            NavigateInputHistory(-1);
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorDown, requireCtrl: true))
        {
            NavigateInputHistory(1);
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorLeft))
        {
            _inputField?.MoveCursorLeft();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorRight))
        {
            _inputField?.MoveCursorRight();
            args.Handled = true;
            return;
        }

        if (TryHandleBoundaryHistoryNavigation(args))
        {
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorUp))
        {
            _inputField?.MoveCursorUp();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorDown))
        {
            _inputField?.MoveCursorDown();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.Home))
        {
            _inputField?.MoveCursorHome();
            args.Handled = true;
            return;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.End))
        {
            _inputField?.MoveCursorEnd();
            args.Handled = true;
            return;
        }

        if (args.KeyEvent.KeyValue == 8)
        {
            _inputField?.DeleteBackward();
            args.Handled = true;
            return;
        }

        if (args.KeyEvent.Key == Key.Delete || args.KeyEvent.KeyValue == 127)
        {
            _inputField?.DeleteForward();
            args.Handled = true;
            return;
        }

        if (args.KeyEvent.Key == Key.Enter)
        {
            SubmitInput();
            args.Handled = true;
            return;
        }

        if (TryHandleDirectInputTyping(args))
        {
            return;
        }

        if (ShouldResetInputHistoryNavigation(args.KeyEvent))
        {
            lock (_lock)
            {
                if (_inputHistoryIndex >= 0 && _inputField != null)
                {
                    _inputHistoryDraft = _inputField.Text?.ToString() ?? string.Empty;
                    _inputHistoryIndex = -1;
                }
            }
        }

        TryRedirectTypingToInput(args);
    }

    private void OnTopLevelKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (TryHandleTranscriptNavigation(args))
        {
            return;
        }

        if (TryClearInputOnEscape(args))
        {
            return;
        }

        if (TryHandleEscapeCancellation(args))
        {
            return;
        }

        if (args.KeyEvent.Key == Key.F4)
        {
            DismissCodePreview();
            args.Handled = true;
            return;
        }

        TryRedirectTypingToInput(args);
    }

    private void OnNonInputKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (TryHandleTranscriptNavigation(args))
        {
            return;
        }

        if (TryClearInputOnEscape(args))
        {
            return;
        }

        if (TryHandleEscapeCancellation(args))
        {
            return;
        }

        TryRedirectTypingToInput(args);
    }

    private void OnTranscriptKeyPress(View.KeyEventEventArgs args)
    {
        if (TryHandleCompactionDialogKeyPress(args))
        {
            return;
        }

        if (_transcriptView != null && TryHandleTranscriptClipboardShortcut(args, _transcriptView))
        {
            return;
        }

        OnNonInputKeyPress(args);
    }

    private void OnInputMouseClick(View.MouseEventArgs args)
    {
        if (_inputField == null)
        {
            return;
        }

        var flags = args.MouseEvent.Flags;
        if ((flags & (MouseFlags.Button2Pressed |
                      MouseFlags.Button2Released |
                      MouseFlags.Button2Clicked |
                      MouseFlags.Button3Pressed |
                      MouseFlags.Button3Released |
                      MouseFlags.Button3Clicked)) == 0)
        {
            return;
        }

        ShowInputContextMenu(args.MouseEvent.X, args.MouseEvent.Y);
        args.Handled = true;
    }

    private void SubmitInput()
    {
        if (IsCompactionInProgress())
        {
            return;
        }

        var text = _inputField?.Text?.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        RecordInputHistory(text);

        if (_inputField != null)
        {
            _inputField.Text = string.Empty;
            SetInputCursorPosition(0);
            UpdateInputFieldHeight();
        }

        if (IsAssistantBusy())
        {
            lock (_lock)
            {
                _queuedInputs.Add(new QueuedInputItem(Guid.NewGuid().ToString(), text, DateTimeOffset.Now));
            }

            UpdateUi();
            FocusInput();
            return;
        }

        _inputChannel.Writer.TryWrite(text);
        FocusInput();
    }

    private void AddLines(string role, string message)
    {
        lock (_lock)
        {
            AddLinesUnsafe(role, message);
        }

        UpdateUi();
    }

    private void AddLinesUnsafe(string role, string message)
    {
        foreach (var line in message.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            _history.Add(new ChatEntry(Guid.NewGuid().ToString(), DateTime.Now.ToString("HH:mm:ss"), role, line));
        }

        if (_history.Count > 2000)
        {
            _history.RemoveRange(0, _history.Count - 2000);
        }
    }

    private void AddAssistantContentUnsafe(string message)
    {
        var transcriptMessage = PrepareAssistantTranscriptUnsafe(message, out var codeBlock);
        if (codeBlock.HasValue)
        {
            _isCodePreviewDismissed = false;
        }

        _latestAssistantCodeLanguage = codeBlock?.Language;
        _latestAssistantCodeText = codeBlock?.Code;
        AddLinesUnsafe("Assistant", transcriptMessage);
    }

    private void DismissCodePreview()
    {
        lock (_lock)
        {
            _isCodePreviewDismissed = true;
        }

        UpdateUi();
    }

    private RuntimeWidgetState CreateRuntimeWidgetStateUnsafe(string widgetId, string widgetType, UiWidgetCreateRequest request)
    {
        var text = request.Text ?? string.Empty;
        var title = request.Title;
        var x = Math.Max(0, request.X ?? 0);
        var y = Math.Max(0, request.Y ?? 0);
        var width = Math.Max(1, request.Width ?? GetDefaultWidth(widgetType, text));
        var height = Math.Max(1, request.Height ?? GetDefaultHeight(widgetType));
        var isChecked = request.IsChecked;
        var isReadOnly = request.IsReadOnly;

        View view = widgetType switch
        {
            "label" => new Label(text)
            {
                ColorScheme = TranscriptScheme,
                CanFocus = false
            },
            "button" => new Button(text)
            {
                ColorScheme = Colors.Base
            },
            "checkbox" => new CheckBox
            {
                ColorScheme = Colors.Base
            },
            "textfield" => new TextField(text)
            {
                ColorScheme = TextAreaScheme,
                WantMousePositionReports = true,
                WantContinuousButtonPressed = true
            },
            "textarea" => new TextView
            {
                Text = text,
                WordWrap = true,
                ColorScheme = TextAreaScheme,
                WantMousePositionReports = true,
                WantContinuousButtonPressed = true
            },
            "frame" => new FrameView
            {
                ColorScheme = Colors.Base
            },
            _ => throw new InvalidOperationException($"Unsupported widget type '{widgetType}'.")
        };

        var state = new RuntimeWidgetState
        {
            Id = widgetId,
            Type = widgetType,
            View = view,
            Text = text,
            Title = title,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            IsChecked = isChecked,
            IsReadOnly = isReadOnly
        };

        ApplyStateToViewUnsafe(state);
        HookWidgetEventsUnsafe(state);

        return state;
    }

    private void HookWidgetEventsUnsafe(RuntimeWidgetState state)
    {
        state.View.KeyPress += OnNonInputKeyPress;

        if (state.View is Button button)
        {
            button.Clicked += () => OnRuntimeWidgetEvent(state.Id, "clicked");
        }

        if (state.View is CheckBox checkBox)
        {
            checkBox.Toggled += isChecked =>
            {
                lock (_lock)
                {
                    if (_runtimeWidgets.TryGetValue(state.Id, out var widgetState))
                    {
                        widgetState.IsChecked = isChecked;
                        RecordWidgetEventUnsafe(widgetState, isChecked ? "checked" : "unchecked");
                    }
                }

                AddSystemMessage($"UI widget event: {state.Id} {(isChecked ? "checked" : "unchecked")}.");
            };
        }
    }

    private void ApplyStateToViewUnsafe(RuntimeWidgetState state)
    {
        state.X = Math.Max(0, state.X);
        state.Y = Math.Max(0, state.Y);
        state.Width = Math.Max(1, state.Width);
        state.Height = Math.Max(1, state.Height);

        var view = state.View;
        view.X = state.X;
        view.Y = state.Y;
        view.Width = state.Width;
        view.Height = state.Height;

        switch (view)
        {
            case Label label:
                label.Text = state.Text ?? string.Empty;
                break;

            case Button button:
                button.Text = state.Text ?? string.Empty;
                break;

            case CheckBox checkBox:
                checkBox.Text = state.Text ?? string.Empty;
                checkBox.Checked = state.IsChecked ?? false;
                break;

            case TextField textField:
                textField.Text = state.Text ?? string.Empty;
                textField.ReadOnly = state.IsReadOnly ?? false;
                break;

            case TextView textView:
                textView.Text = state.Text ?? string.Empty;
                textView.ReadOnly = state.IsReadOnly ?? false;
                break;

            case FrameView frameView:
                frameView.Title = state.Title ?? state.Text ?? string.Empty;
                break;
        }

        _top?.SetNeedsDisplay();
    }

    private void UpdateSidePaneLayoutUnsafe(bool hasCode)
    {
        if (_transcriptView == null || _widgetHost == null || _codeFrame == null || _inputFrame == null || _queueFrame == null || _controlsFrame == null)
        {
            return;
        }

        var hasWidgets = _runtimeWidgets.Count > 0;
        var bottomReservedHeight = GetBottomReservedHeightUnsafe();
        var hasSidePane = hasCode || hasWidgets;
        var sidePaneTop = Pos.Bottom(_controlsFrame);
        var sidePaneBottomReservedHeight = bottomReservedHeight + ControlsFrameHeight;

        _transcriptView.Width = Dim.Percent(TranscriptPercent);
        _transcriptView.Height = Dim.Fill(bottomReservedHeight);
        _controlsFrame.X = Pos.Percent(TranscriptPercent);
        _controlsFrame.Y = 1;
        _controlsFrame.Width = Dim.Fill();
        _controlsFrame.Height = ControlsFrameHeight;
        _codeFrame.Visible = hasCode;
        _widgetHost.Visible = hasWidgets;
        _queueFrame.Visible = _queuedInputs.Count > 0;
        _queueFrame.Y = Pos.AnchorEnd(bottomReservedHeight);
        _inputFrame.Y = Pos.AnchorEnd(InputFrameHeight);

        if (!hasSidePane)
        {
            _top?.SetNeedsDisplay();
            return;
        }

        if (hasCode && hasWidgets)
        {
            _codeFrame.X = Pos.Percent(TranscriptPercent);
            _codeFrame.Y = sidePaneTop;
            _codeFrame.Width = Dim.Fill();
            _codeFrame.Height = Dim.Fill(sidePaneBottomReservedHeight + 1);

            _widgetHost.X = Pos.Percent(TranscriptPercent);
            _widgetHost.Y = Pos.Bottom(_codeFrame);
            _widgetHost.Width = Dim.Fill();
            _widgetHost.Height = Dim.Fill(bottomReservedHeight);
        }
        else if (hasCode)
        {
            _codeFrame.X = Pos.Percent(TranscriptPercent);
            _codeFrame.Y = sidePaneTop;
            _codeFrame.Width = Dim.Fill();
            _codeFrame.Height = Dim.Fill(sidePaneBottomReservedHeight);
        }
        else
        {
            _widgetHost.X = Pos.Percent(TranscriptPercent);
            _widgetHost.Y = sidePaneTop;
            _widgetHost.Width = Dim.Fill();
            _widgetHost.Height = Dim.Fill(sidePaneBottomReservedHeight);
        }

        _top?.SetNeedsDisplay();
    }

    private void UpdateQueueUiUnsafe(IReadOnlyList<QueuedInputItem> queuedInputs)
    {
        if (_queueFrame == null || _queueHost == null)
        {
            return;
        }

        _queueFrame.Title = queuedInputs.Count == 0 ? "Queue" : $"Queue ({queuedInputs.Count})";
        _queueFrame.Visible = queuedInputs.Count > 0;
        _queueHost.RemoveAll();

        var visibleItems = queuedInputs.Take(QueueVisibleRows).ToList();
        for (var index = 0; index < visibleItems.Count; index++)
        {
            var queuedItem = visibleItems[index];
            var row = index;

            var label = new Label(BuildQueuedInputLabel(index, queuedItem.Text))
            {
                X = 0,
                Y = row,
                Width = Dim.Fill(QueueCancelButtonWidth + QueueImmediateButtonWidth + QueueActionButtonSpacing + 2),
                ColorScheme = TranscriptScheme,
                CanFocus = false
            };

            var cancelButton = new Button("Cancel")
            {
                X = Pos.AnchorEnd(QueueCancelButtonWidth + QueueImmediateButtonWidth + QueueActionButtonSpacing + 1),
                Y = row,
                Width = QueueCancelButtonWidth,
                ColorScheme = Colors.Base
            };
            cancelButton.Clicked += () => CancelQueuedInput(queuedItem.Id);
            cancelButton.KeyPress += OnNonInputKeyPress;

            var immediateButton = new Button("Immediate")
            {
                X = Pos.AnchorEnd(QueueImmediateButtonWidth + 1),
                Y = row,
                Width = QueueImmediateButtonWidth,
                ColorScheme = Colors.Base
            };
            immediateButton.Clicked += () => MakeQueuedInputImmediate(queuedItem.Id);
            immediateButton.KeyPress += OnNonInputKeyPress;

            _queueHost.Add(label, cancelButton, immediateButton);
        }

        if (queuedInputs.Count > QueueVisibleRows)
        {
            _queueHost.Add(new Label($"... {queuedInputs.Count - QueueVisibleRows} more queued")
            {
                X = 0,
                Y = QueueVisibleRows,
                Width = Dim.Fill(),
                ColorScheme = TranscriptScheme,
                CanFocus = false
            });
        }
    }

    private static string BuildQueuedInputLabel(int index, string text)
    {
        var cleaned = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (cleaned.Length > 44)
        {
            cleaned = cleaned[..44] + "...";
        }

        return $"{index + 1}. {cleaned}";
    }

    private int GetBottomReservedHeightUnsafe()
    {
        return InputFrameHeight + (_queuedInputs.Count > 0 ? QueueFrameHeight : 0);
    }

    private UiWidgetSnapshot CreateSnapshotUnsafe(RuntimeWidgetState state)
    {
        return new UiWidgetSnapshot
        {
            Id = state.Id,
            Type = state.Type,
            Text = GetWidgetTextUnsafe(state),
            Title = state.Type == "frame" ? state.Title : null,
            X = state.X,
            Y = state.Y,
            Width = state.Width,
            Height = state.Height,
            IsChecked = state.View is CheckBox checkBox ? checkBox.Checked : state.IsChecked,
            IsReadOnly = state.IsReadOnly,
            EventCount = state.EventCount,
            LastEvent = state.LastEvent,
            LastEventAt = state.LastEventAt
        };
    }

    private static string GetWidgetTextUnsafe(RuntimeWidgetState state)
    {
        return state.View switch
        {
            TextField textField => textField.Text?.ToString() ?? string.Empty,
            TextView textView => textView.Text?.ToString() ?? string.Empty,
            Label label => label.Text?.ToString() ?? string.Empty,
            Button button => button.Text?.ToString() ?? string.Empty,
            CheckBox checkBox => checkBox.Text?.ToString() ?? string.Empty,
            _ => state.Text ?? string.Empty
        };
    }

    private void OnRuntimeWidgetEvent(string widgetId, string eventName)
    {
        lock (_lock)
        {
            if (_runtimeWidgets.TryGetValue(widgetId, out var state))
            {
                RecordWidgetEventUnsafe(state, eventName);
            }
        }

        AddSystemMessage($"UI widget event: {widgetId} {eventName}.");
    }

    private static void RecordWidgetEventUnsafe(RuntimeWidgetState state, string eventName)
    {
        state.EventCount++;
        state.LastEvent = eventName;
        state.LastEventAt = DateTimeOffset.Now;
    }

    private static string NormalizeWidgetType(string widgetType)
    {
        var normalized = widgetType?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "label" or "button" or "checkbox" or "textfield" or "textarea" or "frame" => normalized,
            _ => throw new InvalidOperationException("Widget type must be one of: label, button, checkbox, textfield, textarea, frame.")
        };
    }

    private static int GetDefaultWidth(string widgetType, string text)
    {
        return widgetType switch
        {
            "label" => Math.Max(1, text.Length),
            "button" => Math.Max(10, text.Length + 4),
            "checkbox" => Math.Max(12, text.Length + 4),
            "textfield" => 32,
            "textarea" => 40,
            "frame" => 40,
            _ => 20
        };
    }

    private static int GetDefaultHeight(string widgetType)
    {
        return widgetType switch
        {
            "textarea" => 6,
            "frame" => 8,
            _ => 1
        };
    }

    private AssistantCodeBlock? GetCurrentAssistantCodeUnsafe()
    {
        var streamingCode = ExtractLatestAssistantCodeBlockUnsafe(_streamingAssistantText);
        if (streamingCode.HasValue)
        {
            return streamingCode;
        }

        return string.IsNullOrWhiteSpace(_latestAssistantCodeText)
            ? null
            : new AssistantCodeBlock(_latestAssistantCodeLanguage ?? string.Empty, _latestAssistantCodeText);
    }

    private bool HasVisibleCodeUnsafe() => GetCurrentAssistantCodeUnsafe().HasValue;

    private bool ShouldShowCodeUnsafe() => !_isCodePreviewDismissed && HasVisibleCodeUnsafe();

    private static string PrepareAssistantTranscriptUnsafe(string message, out AssistantCodeBlock? latestCodeBlock)
    {
        latestCodeBlock = null;
        if (string.IsNullOrWhiteSpace(message) || !message.Contains("```", StringComparison.Ordinal))
        {
            return message;
        }

        var transcript = new StringBuilder();
        var cursor = 0;

        while (cursor < message.Length)
        {
            var fenceStart = message.IndexOf("```", cursor, StringComparison.Ordinal);
            if (fenceStart < 0)
            {
                transcript.Append(message.AsSpan(cursor));
                break;
            }

            transcript.Append(message.AsSpan(cursor, fenceStart - cursor));

            var fenceLineEnd = message.IndexOf('\n', fenceStart + 3);
            if (fenceLineEnd < 0)
            {
                transcript.Append(message.AsSpan(fenceStart));
                break;
            }

            var closingFence = message.IndexOf("```", fenceLineEnd + 1, StringComparison.Ordinal);
            if (closingFence < 0)
            {
                transcript.Append(message.AsSpan(fenceStart));
                break;
            }

            var language = message.Substring(fenceStart + 3, fenceLineEnd - fenceStart - 3).Trim();
            var code = message.Substring(fenceLineEnd + 1, closingFence - fenceLineEnd - 1).Trim('\r', '\n');
            latestCodeBlock = new AssistantCodeBlock(language, code);

            transcript.Append(string.IsNullOrWhiteSpace(language)
                ? "[code shown in panel]"
                : $"[code shown in panel: {language}]");

            cursor = closingFence + 3;
        }

        return transcript.ToString();
    }

    private static AssistantCodeBlock? ExtractLatestAssistantCodeBlockUnsafe(string message)
    {
        PrepareAssistantTranscriptUnsafe(message, out var latestCodeBlock);
        return latestCodeBlock;
    }

    private void UpdateUi(bool preserveScrollPosition = false)
    {
        RunOnUiThread(() =>
        {
            if (_transcriptView == null || _statusLabel == null || _codeFrame == null || _codeView == null)
            {
                return;
            }

            var previousTopRow = _transcriptView.TopRow;
            var shouldStickToBottom = _transcriptView.IsScrolledToEnd();

            IReadOnlyList<TranscriptRenderEntry> transcriptEntries;
            IReadOnlyList<QueuedInputItem> queuedInputs;
            string status;
            string compactionStatusText;
            bool isCompactionInProgress;
            bool inputRequestedEnabled;
            AssistantCodeBlock? codeBlock;

            lock (_lock)
            {
                transcriptEntries = BuildTranscriptEntriesUnsafe();
                queuedInputs = _queuedInputs.ToList();
                status = BuildStatusTextUnsafe();
                compactionStatusText = _compactionStatusText;
                isCompactionInProgress = _isCompactionInProgress;
                inputRequestedEnabled = _inputRequestedEnabled;
                codeBlock = GetCurrentAssistantCodeUnsafe();
            }

            _transcriptView.SetEntries(transcriptEntries);
            if (preserveScrollPosition || !shouldStickToBottom)
            {
                _transcriptView.SetTopRow(previousTopRow);
            }
            else
            {
                _transcriptView.MoveToEnd();
            }
            
            // Update scrollbar size and position
            if (_transcriptScrollBar != null)
            {
                _transcriptScrollBar.Size = Math.Max(_transcriptView.TotalLineCount, 1);
                _transcriptScrollBar.Position = _transcriptView.TopRow;
            }
            
            _statusLabel.Text = status;
            UpdateBusyIndicatorUnsafe();
            UpdateQueueUiUnsafe(queuedInputs);
            if (_automationButton != null)
            {
                _automationButton.Text = GetAutomationButtonText();
            }
            if (_compressionButton != null)
            {
                _compressionButton.Text = GetCompressionButtonText();
            }
            if (_permissionButton != null)
            {
                _permissionButton.Text = GetPermissionButtonText();
            }
            _codeFrame.Title = string.IsNullOrWhiteSpace(codeBlock?.Language)
                ? "Code"
                : $"Code ({codeBlock.Value.Language})";
            _codeView.Text = codeBlock?.Code ?? string.Empty;
            _codeView.MoveHome();
            UpdateSidePaneLayoutUnsafe(ShouldShowCodeUnsafe());
            UpdateCompactionDialogUnsafe(isCompactionInProgress, compactionStatusText, inputRequestedEnabled);
            _top?.SetNeedsDisplay();
        });
    }

    private IReadOnlyList<TranscriptRenderEntry> BuildTranscriptEntriesUnsafe()
    {
        var lines = new List<TranscriptRenderEntry>();

        for (var index = 0; index < _history.Count; index++)
        {
            var entry = _history[index];
            if (!ShouldRollUpRole(entry.Role))
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, entry.Text));
                continue;
            }

            var groupedEntries = new List<ChatEntry> { entry };
            while (index + 1 < _history.Count && string.Equals(_history[index + 1].Role, entry.Role, StringComparison.Ordinal))
            {
                groupedEntries.Add(_history[index + 1]);
                index++;
            }

            if (groupedEntries.Count == 1)
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, entry.Text));
                continue;
            }

            var groupId = groupedEntries[0].Id;
            var isExpanded = _expandedTranscriptGroups.Contains(groupId);
            lines.Add(CreateRollupEntry(entry.Role, groupedEntries, groupId, isExpanded));

            if (!isExpanded)
            {
                continue;
            }

            foreach (var groupedEntry in groupedEntries)
            {
                lines.Add(CreateTranscriptRenderEntry(entry.Role, $"  {groupedEntry.Text}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(_streamingAssistantText))
        {
            var streamingTranscript = PrepareAssistantTranscriptUnsafe(_streamingAssistantText, out _);
            foreach (var line in streamingTranscript.Replace("\r\n", "\n").Split('\n'))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    lines.Add(CreateTranscriptRenderEntry("Assistant", line));
                }
            }
        }

        return lines;
    }

    private bool ToggleTranscriptGroup(string groupId)
    {
        lock (_lock)
        {
            if (!_expandedTranscriptGroups.Add(groupId))
            {
                _expandedTranscriptGroups.Remove(groupId);
            }
        }

        UpdateUi(preserveScrollPosition: true);
        return true;
    }

    private static bool ShouldRollUpRole(string role)
    {
        return string.Equals(role, "Tool", StringComparison.Ordinal) ||
               string.Equals(role, "System", StringComparison.Ordinal) ||
               string.Equals(role, "Thinking", StringComparison.Ordinal);
    }

    private string BuildStatusTextUnsafe()
    {
        var permission = _fullPermissionMode ? "Permissions: FULL" : "Permissions: ASK";
        var activity = string.IsNullOrWhiteSpace(_transientStatus) ? "Ready" : _transientStatus!;
        var contextUsage = BuildContextUsageTextUnsafe();
        return string.IsNullOrWhiteSpace(contextUsage)
            ? $"{permission} | {activity}"
            : $"{permission} | {activity} | {contextUsage}";
    }

    private string BuildContextUsageTextUnsafe()
    {
        if (_contextTriggerTokens <= 0)
        {
            return string.Empty;
        }

        var percentage = Math.Clamp((int)Math.Round((_contextEstimatedTokens / (double)_contextTriggerTokens) * 100), 0, 999);
        if (_contextLimitTokens > 0)
        {
            return $"Ctx {_contextEstimatedTokens:n0}/{_contextTriggerTokens:n0} ({percentage}%, limit {_contextLimitTokens:n0})";
        }

        return $"Ctx {_contextEstimatedTokens:n0}/{_contextTriggerTokens:n0} ({percentage}%)";
    }

    private void SetPermissionMode(bool isFullPermission, bool announce, string? message = null)
    {
        lock (_lock)
        {
            _fullPermissionMode = isFullPermission;
            if (announce && !string.IsNullOrWhiteSpace(message))
            {
                AddLinesUnsafe("System", message);
            }
        }

        UpdateUi();
    }

    private string GetPermissionButtonText()
    {
        return _fullPermissionMode ? "Perm: FULL" : "Perm: ASK";
    }

    private string GetAutomationButtonText()
    {
        return _automationEnabled ? "Auto: ON" : "Auto: OFF";
    }

    private string GetCompressionButtonText()
    {
        return _compressionMode == ConversationCompressionMode.Shorthand
            ? "Cmp: SH"
            : "Cmp: SUM";
    }

    public void SetAssistantBusy(bool isBusy, string? message = null)
    {
        lock (_lock)
        {
            _isAssistantBusy = isBusy;
            if (!isBusy)
            {
                _lastEscapePressAt = null;
            }
            if (!string.IsNullOrWhiteSpace(message))
            {
                _busyIndicatorText = message!;
            }
        }

        if (isBusy)
        {
            StartBusyPulse();
        }
        else
        {
            StopBusyPulse();
        }

        UpdateUi();
        if (isBusy)
        {
            FocusInput();
        }
    }

    private void ToggleAutomationMode()
    {
        var handler = _automationToggleHandler;
        if (handler == null)
        {
            AddErrorMessage("Automation toggle is not configured.");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await handler();
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to toggle automation: {ex.Message}");
            }
        });
    }

    private void ToggleCompressionMode()
    {
        var handler = _compressionModeToggleHandler;
        if (handler == null)
        {
            AddErrorMessage("Compression toggle is not configured.");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await handler();
            }
            catch (Exception ex)
            {
                AddErrorMessage($"Failed to toggle compression mode: {ex.Message}");
            }
        });
    }

    private static TranscriptRenderEntry CreateTranscriptRenderEntry(string role, string text)
    {
        var style = GetTranscriptRoleStyle(role);
        return new TranscriptRenderEntry(role, style.Prefix, text, style.PrefixAttribute, style.TextAttribute, null);
    }

    private static TranscriptRenderEntry CreateRollupEntry(string role, IReadOnlyList<ChatEntry> entries, string groupId, bool isExpanded)
    {
        var style = GetTranscriptRoleStyle(role);
        var firstDetail = entries[0].Text;
        if (firstDetail.Length > 80)
        {
            firstDetail = firstDetail[..80] + "...";
        }

        string summary;
        if (string.Equals(role, "Tool", StringComparison.Ordinal))
        {
            var toolCallCount = entries.Count(entry => entry.Text.StartsWith("Tool call:", StringComparison.OrdinalIgnoreCase));
            var toolResultCount = entries.Count(entry => entry.Text.StartsWith("Result:", StringComparison.OrdinalIgnoreCase));
            summary = $"{(isExpanded ? "[-]" : "[+]")} {entries.Count} tool updates";
            if (toolCallCount > 0 || toolResultCount > 0)
            {
                summary += $" ({toolCallCount} calls, {toolResultCount} results)";
            }
        }
        else
        {
            var label = role switch
            {
                "System" => "system messages",
                "Thinking" => "thinking messages",
                _ => $"{role.ToLowerInvariant()} messages"
            };
            summary = $"{(isExpanded ? "[-]" : "[+]")} {entries.Count} {label}";
        }

        summary += $": {firstDetail}";
        summary += isExpanded ? " Click to collapse." : " Click to expand.";

        return new TranscriptRenderEntry(role, style.Prefix, summary, style.PrefixAttribute, style.TextAttribute, groupId);
    }

    private static TranscriptRoleStyle GetTranscriptRoleStyle(string role)
    {
        return role switch
        {
            "You" => new TranscriptRoleStyle("> ", TAttribute.Make(Color.BrightYellow, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            "Assistant" => new TranscriptRoleStyle("AI ", TAttribute.Make(Color.BrightGreen, Color.Black), TAttribute.Make(Color.BrightCyan, Color.Black)),
            "Thinking" => new TranscriptRoleStyle("[thinking] ", TAttribute.Make(Color.Gray, Color.Black), TAttribute.Make(Color.Gray, Color.Black)),
            "Tool" => new TranscriptRoleStyle("[tool] ", TAttribute.Make(Color.BrightBlue, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            "System" => new TranscriptRoleStyle("[system] ", TAttribute.Make(Color.BrightYellow, Color.Black), TAttribute.Make(Color.Gray, Color.Black)),
            "Error" => new TranscriptRoleStyle("[error] ", TAttribute.Make(Color.BrightRed, Color.Black), TAttribute.Make(Color.White, Color.Black)),
            _ => new TranscriptRoleStyle(string.Empty, TAttribute.Make(Color.White, Color.Black), TAttribute.Make(Color.White, Color.Black))
        };
    }

    private void EnableInput(bool enabled)
    {
        lock (_lock)
        {
            _inputRequestedEnabled = enabled;
        }

        RunOnUiThread(() =>
        {
            var isCompactionInProgress = IsCompactionInProgressUnsafe();
            ApplyInputEnabledStateUnsafe(enabled, isCompactionInProgress);

            if (isCompactionInProgress)
            {
                _compactionDialog?.SetFocus();
            }
            else if (enabled)
            {
                _inputField?.SetFocus();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private void PageTranscript(int direction)
    {
        RunOnUiThread(() =>
        {
            if (_transcriptView == null)
            {
                return;
            }

            _transcriptView.ScrollPage(direction);
            _top?.SetNeedsDisplay();
        });
    }

    private bool TryHandleTranscriptNavigation(View.KeyEventEventArgs args)
    {
        switch (args.KeyEvent.Key)
        {
            case Key.PageUp:
                PageTranscript(-1);
                args.Handled = true;
                return true;

            case Key.PageDown:
                PageTranscript(1);
                args.Handled = true;
                return true;
        }

        return false;
    }

    private bool TryHandleBoundaryHistoryNavigation(View.KeyEventEventArgs args)
    {
        if (_inputField == null)
        {
            return false;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorUp))
        {
            if (_inputField.CursorPosition.Y > 0)
            {
                return false;
            }

            NavigateInputHistory(-1);
            args.Handled = true;
            return true;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.CursorDown))
        {
            if (_inputField.CursorPosition.Y < _inputField.WrappedLineCount - 1)
            {
                return false;
            }

            NavigateInputHistory(1);
            args.Handled = true;
            return true;
        }

        return false;
    }

    private bool TryHandleCompactionDialogKeyPress(View.KeyEventEventArgs args)
    {
        if (!IsCompactionInProgress())
        {
            return false;
        }

        _compactionDialog?.SetFocus();
        _top?.SetNeedsDisplay();
        args.Handled = true;
        return true;
    }

    private static bool TryHandleTranscriptClipboardShortcut(View.KeyEventEventArgs args, RoleAwareTranscriptView transcriptView)
    {
        if (!args.KeyEvent.IsCtrl)
        {
            if (args.KeyEvent.Key == Key.Esc && transcriptView.HasSelection)
            {
                transcriptView.ClearSelection();
                args.Handled = true;
                return true;
            }

            return false;
        }

        switch (args.KeyEvent.Key)
        {
            case Key.C:
            case Key.c:
                if (!transcriptView.HasSelection)
                {
                    return false;
                }

                transcriptView.CopySelection();
                args.Handled = true;
                return true;

            case Key.A:
            case Key.a:
                transcriptView.SelectAll();
                args.Handled = true;
                return true;

            default:
                return false;
        }
    }

    private void CancelQueuedInput(string queuedInputId)
    {
        lock (_lock)
        {
            _queuedInputs.RemoveAll(item => string.Equals(item.Id, queuedInputId, StringComparison.Ordinal));
        }

        UpdateUi();
        FocusInput();
    }

    private void MakeQueuedInputImmediate(string queuedInputId)
    {
        CancellationTokenSource? cancellation = null;
        var shouldCancelCurrentResponse = false;

        lock (_lock)
        {
            var index = _queuedInputs.FindIndex(item => string.Equals(item.Id, queuedInputId, StringComparison.Ordinal));
            if (index < 0)
            {
                return;
            }

            var item = _queuedInputs[index];
            _queuedInputs.RemoveAt(index);
            _queuedInputs.Insert(0, item);

            shouldCancelCurrentResponse = _isAssistantBusy && _modelCancellation != null;
            if (shouldCancelCurrentResponse)
            {
                cancellation = _modelCancellation;
                _lastEscapePressAt = null;
            }
        }

        if (shouldCancelCurrentResponse)
        {
            cancellation?.Cancel();
            AddSystemMessage("Queued message moved to the front. Stopping the current LLM response.");
        }

        UpdateUi();
        FocusInput();
    }

    private bool TryHandleEscapeCancellation(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key != Key.Esc)
        {
            lock (_lock)
            {
                _lastEscapePressAt = null;
            }

            return false;
        }

        CancellationTokenSource? cancellation = null;
        var shouldAnnounceArm = false;

        lock (_lock)
        {
            if (!_isAssistantBusy || _modelCancellation == null)
            {
                _lastEscapePressAt = null;
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            if (_lastEscapePressAt.HasValue && now - _lastEscapePressAt.Value <= EscapeCancellationWindow)
            {
                cancellation = _modelCancellation;
                _lastEscapePressAt = null;
            }
            else
            {
                _lastEscapePressAt = now;
                shouldAnnounceArm = true;
            }
        }

        if (cancellation != null)
        {
            cancellation.Cancel();
            AddSystemMessage("Stopping the current LLM response.");
        }
        else if (shouldAnnounceArm)
        {
            AddSystemMessage("Press Esc again to stop the current LLM response.");
        }

        args.Handled = true;
        return true;
    }

    private bool TryClearInputOnEscape(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key != Key.Esc)
        {
            return false;
        }

        var cleared = false;
        lock (_lock)
        {
            if (_inputField == null)
            {
                return false;
            }

            var currentText = _inputField.Text?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(currentText) && _inputHistoryIndex < 0)
            {
                return false;
            }

            _inputField.Text = string.Empty;
            SetInputCursorPosition(0);
            UpdateInputFieldHeight();
            ResetInputHistoryNavigationUnsafe();
            _lastEscapePressAt = null;
            cleared = true;
        }

        if (cleared)
        {
            FocusInput();
            args.Handled = true;
        }

        return cleared;
    }

    private void NavigateInputHistory(int direction)
    {
        RunOnUiThread(() =>
        {
            if (_inputField == null)
            {
                return;
            }

            lock (_lock)
            {
                if (_inputHistory.Count == 0)
                {
                    return;
                }

                if (_inputHistoryIndex < 0)
                {
                    if (direction < 0)
                    {
                        _inputHistoryDraft = _inputField.Text?.ToString() ?? string.Empty;
                        _inputHistoryIndex = _inputHistory.Count - 1;
                    }
                    else
                    {
                        return;
                    }
                }
                else
                {
                    _inputHistoryIndex = Math.Clamp(_inputHistoryIndex + direction, -1, _inputHistory.Count - 1);
                }

                var nextText = _inputHistoryIndex >= 0
                    ? _inputHistory[_inputHistoryIndex]
                    : _inputHistoryDraft;

                _inputField.Text = nextText;
                SetInputCursorPosition(nextText.Length);
                UpdateInputFieldHeight();
            }

            _inputField.SetFocus();
            _top?.SetNeedsDisplay();
        });
    }

    private void RecordInputHistory(string text)
    {
        var normalized = text.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        lock (_lock)
        {
            if (_inputHistory.Count == 0 || !string.Equals(_inputHistory[^1], normalized, StringComparison.Ordinal))
            {
                _inputHistory.Add(normalized);
                if (_inputHistory.Count > MaxPersistedInputHistoryEntries)
                {
                    _inputHistory.RemoveRange(0, _inputHistory.Count - MaxPersistedInputHistoryEntries);
                }

                SavePersistedInputHistoryUnsafe();
            }

            ResetInputHistoryNavigationUnsafe();
        }
    }

    private bool TryHandleInputClipboardShortcut(View.KeyEventEventArgs args)
    {
        if (_inputField == null)
        {
            return false;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.InsertChar, requireShift: true))
        {
            PasteIntoInput();
            args.Handled = true;
            return true;
        }

        if (MatchesSpecialKey(args.KeyEvent, Key.InsertChar, requireCtrl: true))
        {
            CopyInputSelectionOrAll();
            args.Handled = true;
            return true;
        }

        if (!args.KeyEvent.IsCtrl)
        {
            return false;
        }

        switch (args.KeyEvent.Key)
        {
            case Key.X:
            case Key.x:
                CutInputSelection();
                args.Handled = true;
                return true;

            case Key.A:
            case Key.a:
                SelectEntireInput();
                args.Handled = true;
                return true;

            case Key.V:
            case Key.v:
                PasteIntoInput();
                args.Handled = true;
                return true;

            case Key.C:
            case Key.c:
                CopyInputSelectionOrAll();
                args.Handled = true;
                return true;

            default:
                return false;
        }
    }

    private void PasteIntoInput()
    {
        if (_inputField == null || !Clipboard.TryGetClipboardData(out var clipboardText))
        {
            return;
        }

        var textToInsert = NormalizeClipboardInput(clipboardText);
        if (textToInsert.Length == 0)
        {
            return;
        }

        ReplaceSelectedInputText(textToInsert);
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void CopyInputSelectionOrAll()
    {
        if (_inputField == null)
        {
            return;
        }

        var textToCopy = _inputField.SelectedLength > 0
            ? _inputField.GetSelectedText()
            : _inputField.Text?.ToString() ?? string.Empty;

        if (string.IsNullOrEmpty(textToCopy))
        {
            return;
        }

        Clipboard.TrySetClipboardData(textToCopy);
    }

    private void ClearInputSelection()
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.ClearAllSelection();
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void CutInputSelection()
    {
        if (_inputField == null)
        {
            return;
        }

        var currentText = _inputField.Text?.ToString() ?? string.Empty;
        var (selectionStart, selectionLength) = GetInputSelection(currentText);
        if (selectionLength <= 0)
        {
            return;
        }

        var textToCut = currentText.Substring(selectionStart, selectionLength);
        if (!Clipboard.TrySetClipboardData(textToCut))
        {
            return;
        }

        ReplaceSelectedInputText(string.Empty);
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void SelectEntireInput()
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.SelectAll();
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
    }

    private void ShowInputContextMenu(int x, int y)
    {
        if (_inputField == null)
        {
            return;
        }

        var position = GetScreenPoint(_inputField, x, y);
        var menu = new ContextMenu(position.X, position.Y, new MenuBarItem(new[]
        {
            new MenuItem("Cu_t", string.Empty, CutInputSelection, () => _inputField.SelectedLength > 0),
            new MenuItem("_Copy", string.Empty, CopyInputSelectionOrAll, () => !string.IsNullOrEmpty(_inputField.Text?.ToString())),
            new MenuItem("_Paste", string.Empty, PasteIntoInput),
            new MenuItem("Select _All", string.Empty, SelectEntireInput),
            new MenuItem("C_lear Selection", string.Empty, ClearInputSelection, () => _inputField.SelectedLength > 0)
        }))
        {
            MouseFlags =
                MouseFlags.Button2Pressed |
                MouseFlags.Button2Released |
                MouseFlags.Button2Clicked |
                MouseFlags.Button3Pressed |
                MouseFlags.Button3Released |
                MouseFlags.Button3Clicked
        };

        menu.Show();
    }

    private static Point GetScreenPoint(View view, int x, int y)
    {
        var screenX = x;
        var screenY = y;

        View? current = view;
        while (current != null)
        {
            screenX += current.Frame.X;
            screenY += current.Frame.Y;
            current = current.SuperView;
        }

        return new Point(screenX, screenY);
    }

    private void ReplaceSelectedInputText(string replacementText)
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.ReplaceSelection(replacementText);
    }

    private (int Start, int Length) GetInputSelection(string currentText)
    {
        if (_inputField == null)
        {
            return (0, 0);
        }

        return (_inputField.SelectedStart, _inputField.SelectedLength);
    }

    private static string NormalizeClipboardInput(string clipboardText)
    {
        return NormalizeInputText(clipboardText);
    }

    private static string NormalizeInputText(string text)
    {
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }

    private int GetInputCursorIndex(string currentText)
    {
        if (_inputField == null)
        {
            return 0;
        }

        return _inputField.GetCursorIndex();
    }

    private void SetInputCursorPosition(int absoluteIndex)
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.SetCursorIndex(absoluteIndex);
    }

    private void UpdateInputFieldHeight()
    {
        if (_inputField == null)
        {
            return;
        }

        var visibleLineCount = Math.Clamp(_inputField.WrappedLineCount, InputMinVisibleLines, InputMaxVisibleLines);

        if (_inputVisibleLineCount != visibleLineCount)
        {
            _inputField.Height = visibleLineCount;
            _inputVisibleLineCount = visibleLineCount;
            _inputFrame?.SetNeedsDisplay();
            _top?.SetNeedsDisplay();
        }
    }

    private void NormalizeInputWrapping()
    {
    }

    private void ResetInputHistoryNavigationUnsafe()
    {
        _inputHistoryIndex = -1;
        _inputHistoryDraft = string.Empty;
    }

    private void LoadPersistedInputHistory()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            
            var rows = db.Query(
                "SELECT Input FROM InputHistory ORDER BY CreatedAt DESC LIMIT @Limit",
                new Microsoft.Data.Sqlite.SqliteParameter("@Limit", MaxPersistedInputHistoryEntries));
            
            lock (_lock)
            {
                _inputHistory.Clear();
                _inputHistory.AddRange(rows
                    .Select(r => r["Input"] as string)
                    .OfType<string>()
                    .Where(input => !string.IsNullOrWhiteSpace(input))
                    .Reverse());
                ResetInputHistoryNavigationUnsafe();
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in LoadPersistedInputHistory(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }
    }

    private void SavePersistedInputHistoryUnsafe()
    {
        try
        {
            var db = ConfigDatabase.Instance;
            
            // Clear existing history
            db.Execute("DELETE FROM InputHistory");
            
            // Insert current history
            foreach (var input in _inputHistory.Where(h => !string.IsNullOrWhiteSpace(h)))
            {
                db.Execute(@"
                    INSERT INTO InputHistory (Id, Input, CreatedAt)
                    VALUES (@Id, @Input, @CreatedAt)",
                    new Microsoft.Data.Sqlite.SqliteParameter("@Id", Guid.NewGuid().ToString()),
                    new Microsoft.Data.Sqlite.SqliteParameter("@Input", input),
                    new Microsoft.Data.Sqlite.SqliteParameter("@CreatedAt", DateTime.UtcNow.ToString("O")));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError("Exception in SavePersistedInputHistoryUnsafe(): " + ex.Message + ex.InnerException + ex.StackTrace);
        }
    }

    private void TryRedirectTypingToInput(View.KeyEventEventArgs args)
    {
        if (args.Handled || _inputField == null || !_inputField.Enabled)
        {
            return;
        }

        if (!ShouldRedirectToInput(args.KeyEvent))
        {
            return;
        }

        if (_inputField.HasFocus)
        {
            return;
        }

        _inputField.SetFocus();
        TryHandleDirectInputTyping(args);
    }

    private bool TryHandleDirectInputTyping(View.KeyEventEventArgs args)
    {
        if (args.Handled || _inputField == null || !_inputField.Enabled)
        {
            return false;
        }

        if (!ShouldRedirectToInput(args.KeyEvent))
        {
            return false;
        }

        var keyChar = (char)args.KeyEvent.KeyValue;
        ReplaceSelectedInputText(keyChar.ToString());
        _inputField.SetFocus();
        _top?.SetNeedsDisplay();
        args.Handled = true;
        return true;
    }

    private static bool ShouldRedirectToInput(KeyEvent keyEvent)
    {
        if (keyEvent.IsAlt || keyEvent.IsCtrl)
        {
            return false;
        }

        var keyChar = (char)keyEvent.KeyValue;
        return !char.IsControl(keyChar);
    }

    private static bool ShouldResetInputHistoryNavigation(KeyEvent keyEvent)
    {
        if (keyEvent.IsAlt || keyEvent.IsCtrl)
        {
            return false;
        }

        return keyEvent.Key != Key.Enter &&
               keyEvent.Key != Key.Esc;
    }

    private static bool MatchesSpecialKey(
        KeyEvent keyEvent,
        Key expectedKey,
        bool requireCtrl = false,
        bool requireShift = false,
        bool requireAlt = false)
    {
        var keyValue = (uint)keyEvent.Key;
        var normalizedKey = (Key)(keyValue & ~((uint)Key.CtrlMask | (uint)Key.ShiftMask | (uint)Key.AltMask));
        if (normalizedKey != expectedKey)
        {
            return false;
        }

        var hasCtrl = keyEvent.IsCtrl || (keyValue & (uint)Key.CtrlMask) != 0;
        var hasShift = keyEvent.IsShift || (keyValue & (uint)Key.ShiftMask) != 0;
        var hasAlt = keyEvent.IsAlt || (keyValue & (uint)Key.AltMask) != 0;

        return hasCtrl == requireCtrl &&
               hasShift == requireShift &&
               hasAlt == requireAlt;
    }

    private bool IsAssistantBusy()
    {
        lock (_lock)
        {
            return _isAssistantBusy;
        }
    }

    private void FocusInput()
    {
        RunOnUiThread(() =>
        {
            var isCompactionInProgress = IsCompactionInProgressUnsafe();
            if (isCompactionInProgress)
            {
                _compactionDialog?.SetFocus();
            }
            else if (_inputRequestedEnabled)
            {
                _inputField?.SetFocus();
            }

            _top?.SetNeedsDisplay();
        });
    }

    private void UpdateCompactionDialogUnsafe(bool isCompactionInProgress, string compactionStatusText, bool inputRequestedEnabled)
    {
        if (_compactionOverlay == null || _compactionDialog == null || _compactionDialogLabel == null)
        {
            return;
        }

        var wasVisible = _compactionOverlay.Visible;
        _compactionDialogLabel.Text = compactionStatusText;
        _compactionOverlay.Visible = isCompactionInProgress;
        _compactionOverlay.Enabled = isCompactionInProgress;
        _compactionDialog.Visible = isCompactionInProgress;
        ApplyInputEnabledStateUnsafe(inputRequestedEnabled, isCompactionInProgress);

        if (isCompactionInProgress)
        {
            _top?.BringSubviewToFront(_compactionOverlay);
            _top?.BringSubviewToFront(_compactionDialog);

            if (!_compactionDialog.HasFocus)
            {
                _compactionDialog.SetFocus();
            }
        }
        else if (wasVisible && inputRequestedEnabled)
        {
            _inputField?.SetFocus();
        }
    }

    private void ApplyInputEnabledStateUnsafe(bool inputRequestedEnabled, bool isCompactionInProgress)
    {
        if (_inputField == null)
        {
            return;
        }

        var isEnabled = inputRequestedEnabled && !isCompactionInProgress;
        _inputField.Enabled = isEnabled;
        _inputField.DesiredCursorVisibility = isEnabled
            ? CursorVisibility.Default
            : CursorVisibility.Invisible;
    }

    private bool IsCompactionInProgress()
    {
        lock (_lock)
        {
            return _isCompactionInProgress;
        }
    }

    private bool IsCompactionInProgressUnsafe()
    {
        lock (_lock)
        {
            return _isCompactionInProgress;
        }
    }

    private async Task<T> InvokeOnUiThreadAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        if (_disposed || !_initialized)
        {
            throw new InvalidOperationException("The terminal UI is not running.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        RunOnUiThread(() =>
        {
            if (completion.Task.IsCompleted)
            {
                return;
            }

            try
            {
                completion.TrySetResult(action());
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });

        return await completion.Task;
    }

    private void StartBusyPulse()
    {
        RunOnUiThread(() =>
        {
            if (_busyIndicator == null || TuiApplication.MainLoop == null || _busyPulseToken != null)
            {
                return;
            }

            _busyPulseToken = TuiApplication.MainLoop.AddTimeout(TimeSpan.FromMilliseconds(120), _ =>
            {
                if (_disposed || !_isAssistantBusy || _busyIndicator == null)
                {
                    _busyPulseToken = null;
                    return false;
                }

                _busyIndicator.Pulse();
                _busyIndicator.SetNeedsDisplay();
                _top?.SetNeedsDisplay();
                return true;
            });
        });
    }

    private void StopBusyPulse()
    {
        RunOnUiThread(() =>
        {
            if (_busyPulseToken == null || TuiApplication.MainLoop == null)
            {
                return;
            }

            TuiApplication.MainLoop.RemoveTimeout(_busyPulseToken);
            _busyPulseToken = null;
        });
    }

    private void UpdateBusyIndicatorUnsafe()
    {
        if (_busyLabel == null || _busyIndicator == null)
        {
            return;
        }

        _busyLabel.Text = _busyIndicatorText;
        _busyLabel.Visible = _isAssistantBusy;
        _busyIndicator.Visible = _isAssistantBusy;
    }

    private void RunOnUiThread(Action action)
    {
        if (_disposed || !_initialized)
        {
            return;
        }

        TuiApplication.MainLoop?.Invoke(action);
    }

    /// <summary>
    /// A FrameView that can be dragged by the user by clicking and moving the mouse on its title bar.
    /// </summary>
    private sealed class DraggableFrameView : FrameView
    {
        private bool _isDragging;
        private int _dragStartX;
        private int _dragStartY;
        private int _originalX;
        private int _originalY;
        private int _originalWidth;
        private int _originalHeight;

        public DraggableFrameView(string title) : base(title)
        {
            CanFocus = false;
        }

        public DraggableFrameView(string title, int x, int y, int width, int height) : base(title)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            CanFocus = false;
        }

        public override bool MouseEvent(MouseEvent mouseEvent)
        {
            if (mouseEvent.Flags == MouseFlags.Button1Pressed)
            {
                // Check if clicking on the title bar (first row)
                if (mouseEvent.Y == 0 && mouseEvent.X >= 1 && mouseEvent.X < Bounds.Width - 1)
                {
                    // Start dragging
                    _isDragging = true;
                    _dragStartX = mouseEvent.X;
                    _dragStartY = mouseEvent.Y;

                    // Capture initial position
                    _originalX = Frame.X;
                    _originalY = Frame.Y;
                    _originalWidth = Frame.Width;
                    _originalHeight = Frame.Height;

                    // Switch to absolute positioning for dragging
                    if (LayoutStyle == LayoutStyle.Computed)
                    {
                        // We'll handle this in the first drag move event
                    }

                    // Bring to front when starting drag
                    SuperView?.BringSubviewToFront(this);

                    TuiApplication.GrabMouse(this);
                    return true;
                }
            }
            else if (_isDragging && (mouseEvent.Flags & MouseFlags.Button1Pressed) != 0)
            {
                // Dragging in progress - calculate delta
                int deltaX = mouseEvent.X - _dragStartX;
                int deltaY = mouseEvent.Y - _dragStartY;

                // Switch to absolute positioning if needed
                if (LayoutStyle == LayoutStyle.Computed)
                {
                    LayoutStyle = LayoutStyle.Absolute;
                    X = _originalX;
                    Y = _originalY;
                    Width = _originalWidth;
                    Height = _originalHeight;
                }

                // Update position
                int newX = _originalX + deltaX;
                int newY = _originalY + deltaY;

                // Ensure we stay within bounds
                var top = SuperView;
                if (top != null)
                {
                    newX = Math.Max(0, Math.Min(newX, top.Bounds.Width - 10));
                    newY = Math.Max(1, Math.Min(newY, top.Bounds.Height - 2));
                }

                X = newX;
                Y = newY;

                SetNeedsDisplay();
                return true;
            }
            else if (mouseEvent.Flags == MouseFlags.Button1Released && _isDragging)
            {
                // End dragging
                _isDragging = false;
                TuiApplication.UngrabMouse();
                return true;
            }

            return base.MouseEvent(mouseEvent);
        }
    }

    /// <summary>
    /// A FrameView that can be dragged and resized by the user, similar to a Dialog.
    /// </summary>
    private sealed class ResizableFrameView : FrameView
    {
        private enum DragMode { None, Move, ResizeLeft, ResizeRight, ResizeTop, ResizeBottom, ResizeTopLeft, ResizeTopRight, ResizeBottomLeft, ResizeBottomRight }
        
        private DragMode _dragMode = DragMode.None;
        private int _dragStartX;
        private int _dragStartY;
        private int _originalX;
        private int _originalY;
        private int _originalWidth;
        private int _originalHeight;
        
        private const int ResizeBorder = 2;

        public ResizableFrameView(string title) : base(title)
        {
            CanFocus = false;
        }

        public ResizableFrameView(string title, int x, int y, int width, int height) : base(title)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            CanFocus = false;
        }

        public override bool MouseEvent(MouseEvent mouseEvent)
        {
            // Determine which region was clicked
            var region = GetClickRegion(mouseEvent.X, mouseEvent.Y);
            
            if (mouseEvent.Flags == MouseFlags.Button1Pressed)
            {
                if (region == Region.Title)
                {
                    // Start moving
                    _dragMode = DragMode.Move;
                    _dragStartX = mouseEvent.X;
                    _dragStartY = mouseEvent.Y;
                    CaptureInitialPosition();
                    SuperView?.BringSubviewToFront(this);
                    TuiApplication.GrabMouse(this);
                    return true;
                }
                else if (region != Region.Content)
                {
                    // Start resizing
                    _dragMode = GetResizeDragMode(region);
                    _dragStartX = mouseEvent.X;
                    _dragStartY = mouseEvent.Y;
                    CaptureInitialPosition();
                    SuperView?.BringSubviewToFront(this);
                    TuiApplication.GrabMouse(this);
                    return true;
                }
            }
            else if (_dragMode != DragMode.None && (mouseEvent.Flags & MouseFlags.Button1Pressed) != 0)
            {
                // Dragging or resizing in progress
                PerformDrag(mouseEvent.X, mouseEvent.Y);
                return true;
            }
            else if (mouseEvent.Flags == MouseFlags.Button1Released && _dragMode != DragMode.None)
            {
                // End drag
                _dragMode = DragMode.None;
                TuiApplication.UngrabMouse();
                return true;
            }
            else if (mouseEvent.Flags == MouseFlags.Button1Clicked && region == Region.Content)
            {
                // Let base handle content clicks
                return base.MouseEvent(mouseEvent);
            }
            else if (region != Region.None)
            {
                // Update cursor based on region
                return true;
            }

            return base.MouseEvent(mouseEvent);
        }

        private void CaptureInitialPosition()
        {
            _originalX = Frame.X;
            _originalY = Frame.Y;
            _originalWidth = Frame.Width;
            _originalHeight = Frame.Height;
            
            // Convert to absolute positioning
            if (LayoutStyle == LayoutStyle.Computed)
            {
                LayoutStyle = LayoutStyle.Absolute;
            }
        }

        private Region GetClickRegion(int x, int y)
        {
            if (y == 0 && x >= 1 && x < Bounds.Width - 1)
            {
                return Region.Title;
            }
            
            if (y < 0 || y >= Bounds.Height || x < 0 || x >= Bounds.Width)
            {
                return Region.None;
            }
            
            bool leftBorder = x < ResizeBorder;
            bool rightBorder = x >= Bounds.Width - ResizeBorder;
            bool topBorder = y < ResizeBorder;
            bool bottomBorder = y >= Bounds.Height - ResizeBorder;
            
            if (leftBorder && topBorder) return Region.TopLeft;
            if (rightBorder && topBorder) return Region.TopRight;
            if (leftBorder && bottomBorder) return Region.BottomLeft;
            if (rightBorder && bottomBorder) return Region.BottomRight;
            if (leftBorder) return Region.Left;
            if (rightBorder) return Region.Right;
            if (topBorder) return Region.Top;
            if (bottomBorder) return Region.Bottom;
            
            return Region.Content;
        }

        private DragMode GetResizeDragMode(Region region)
        {
            return region switch
            {
                Region.Left => DragMode.ResizeLeft,
                Region.Right => DragMode.ResizeRight,
                Region.Top => DragMode.ResizeTop,
                Region.Bottom => DragMode.ResizeBottom,
                Region.TopLeft => DragMode.ResizeTopLeft,
                Region.TopRight => DragMode.ResizeTopRight,
                Region.BottomLeft => DragMode.ResizeBottomLeft,
                Region.BottomRight => DragMode.ResizeBottomRight,
                _ => DragMode.None
            };
        }

        private void PerformDrag(int x, int y)
        {
            var deltaX = x - _dragStartX;
            var deltaY = y - _dragStartY;
            var top = SuperView;
            var minWidth = 15;
            var minHeight = 3;
            var maxWidth = top?.Bounds.Width - 2 ?? 200;
            var maxHeight = top?.Bounds.Height - 2 ?? 100;

            switch (_dragMode)
            {
                case DragMode.Move:
                    {
                        var newX = Math.Clamp(_originalX + deltaX, 0, maxWidth - 10);
                        var newY = Math.Clamp(_originalY + deltaY, 1, maxHeight - 2);
                        X = newX;
                        Y = newY;
                        break;
                    }
                case DragMode.ResizeLeft:
                    {
                        var newWidth = Math.Clamp(_originalWidth - deltaX, minWidth, maxWidth);
                        var newX = _originalX + (_originalWidth - newWidth);
                        X = newX;
                        Width = newWidth;
                        break;
                    }
                case DragMode.ResizeRight:
                    {
                        var newWidth = Math.Clamp(_originalWidth + deltaX, minWidth, maxWidth);
                        Width = newWidth;
                        break;
                    }
                case DragMode.ResizeTop:
                    {
                        var newHeight = Math.Clamp(_originalHeight - deltaY, minHeight, maxHeight);
                        var newY = _originalY + (_originalHeight - newHeight);
                        Y = newY;
                        Height = newHeight;
                        break;
                    }
                case DragMode.ResizeBottom:
                    {
                        var newHeight = Math.Clamp(_originalHeight + deltaY, minHeight, maxHeight);
                        Height = newHeight;
                        break;
                    }
                case DragMode.ResizeTopLeft:
                    {
                        var newWidth = Math.Clamp(_originalWidth - deltaX, minWidth, maxWidth);
                        var newX = _originalX + (_originalWidth - newWidth);
                        var newHeight = Math.Clamp(_originalHeight - deltaY, minHeight, maxHeight);
                        var newY = _originalY + (_originalHeight - newHeight);
                        X = newX;
                        Y = newY;
                        Width = newWidth;
                        Height = newHeight;
                        break;
                    }
                case DragMode.ResizeTopRight:
                    {
                        var newWidth = Math.Clamp(_originalWidth + deltaX, minWidth, maxWidth);
                        var newHeight = Math.Clamp(_originalHeight - deltaY, minHeight, maxHeight);
                        var newY = _originalY + (_originalHeight - newHeight);
                        Y = newY;
                        Width = newWidth;
                        Height = newHeight;
                        break;
                    }
                case DragMode.ResizeBottomLeft:
                    {
                        var newWidth = Math.Clamp(_originalWidth - deltaX, minWidth, maxWidth);
                        var newX = _originalX + (_originalWidth - newWidth);
                        var newHeight = Math.Clamp(_originalHeight + deltaY, minHeight, maxHeight);
                        X = newX;
                        Width = newWidth;
                        Height = newHeight;
                        break;
                    }
                case DragMode.ResizeBottomRight:
                    {
                        var newWidth = Math.Clamp(_originalWidth + deltaX, minWidth, maxWidth);
                        var newHeight = Math.Clamp(_originalHeight + deltaY, minHeight, maxHeight);
                        Width = newWidth;
                        Height = newHeight;
                        break;
                    }
            }

            SetNeedsDisplay();
            top?.SetNeedsDisplay();
        }

        private enum Region { None, Title, Content, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }
    }
}
