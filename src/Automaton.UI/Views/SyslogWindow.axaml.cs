using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Automaton.UI.Views;

/// <summary>
/// A single log entry with pre-computed display properties.
/// </summary>
public sealed class LogEntry
{
    public required string Text { get; init; }
    public required LogLevel Level { get; init; }
}

/// <summary>
/// Log severity level parsed from the message prefix.
/// </summary>
public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public partial class SyslogWindow : Window
{
    
    private LogEntry[] _allEntries = [];
    private LogEntry[] _filteredEntries = [];
    private string _currentFilter = string.Empty;
    private readonly ConcurrentQueue<string> _logBuffer = new();
    private readonly DispatcherTimer _flushTimer;
    private ListBox? _listBox;
    private Avalonia.Controls.ScrollViewer? _scrollViewer;
    private AvaloniaList<object> _items = [];
    
    /// <summary>
    /// Maximum number of log entries to retain in memory.
    /// Older entries are dropped when this limit is exceeded.
    /// </summary>
    private const int MaxEntries = 100_000;
    
    private const double AutoScrollBottomTolerance = 24;

    public SyslogWindow()
    {
        InitializeComponent();

        // Cache control references
        _listBox = this.FindControl<ListBox>("LogListBox");
        
        if (_listBox != null)
        {
            _items = [];
            _listBox.ItemsSource = _items;
            
            // Get the ScrollViewer from the ListBox's template
            _scrollViewer = _listBox.GetVisualDescendants().OfType<Avalonia.Controls.ScrollViewer>().FirstOrDefault();
        }
        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _flushTimer.Tick += (s, e) => FlushLogBuffer();
        _flushTimer.Start();
    }

    public void AppendLog(string message)
    {
        _logBuffer.Enqueue(message);
    }

    private void FlushLogBuffer()
    {
        var shouldAutoScroll = IsScrolledNearBottom();
        var batch = new List<string>();
        while (_logBuffer.TryDequeue(out var msg))
            batch.Add(msg);

        if (batch.Count == 0)
            return;

        // Append new entries
        var newEntries = new LogEntry[batch.Count];
        for (int i = 0; i < batch.Count; i++)
        {
            newEntries[i] = new LogEntry
            {
                Text = batch[i],
                Level = ParseLogLevel(batch[i])
            };
        }

        var totalCount = _allEntries.Length + newEntries.Length;
        
        if (totalCount > MaxEntries)
        {
            // Discard oldest entries to stay under limit
            var keepCount = MaxEntries - newEntries.Length;
            var keptEntries = new LogEntry[keepCount];
            Array.Copy(_allEntries, _allEntries.Length - keepCount, keptEntries, 0, keepCount);
            _allEntries = new LogEntry[keepCount + newEntries.Length];
            keptEntries.CopyTo(_allEntries, 0);
            newEntries.CopyTo(_allEntries, keepCount);
        }
        else
        {
            var combined = new LogEntry[totalCount];
            _allEntries.CopyTo(combined, 0);
            newEntries.CopyTo(combined, _allEntries.Length);
            _allEntries = combined;
        }

        ApplyFilter();

        if (shouldAutoScroll)
        {
            ScrollToBottomPreservingHorizontalOffset();
        }
    }

    private static LogLevel ParseLogLevel(ReadOnlySpan<char> line)
    {
        // Fast prefix check - avoid allocations
        if (line.Length >= 4)
        {
            var firstChar = line[0];
            if (firstChar == 'E' && line.StartsWith("ERROR".AsSpan(), StringComparison.Ordinal))
                return LogLevel.Error;
            if (firstChar == 'W' && line.StartsWith("WARN".AsSpan(), StringComparison.Ordinal))
                return LogLevel.Warning;
            if (firstChar == 'I' && line.StartsWith("INFO".AsSpan(), StringComparison.Ordinal))
                return LogLevel.Info;
        }
        return LogLevel.Debug;
    }

    private static LogLevel ParseLogLevel(string line)
    {
        return ParseLogLevel(line.AsSpan());
    }

    private bool IsScrolledNearBottom()
    {
        if (_scrollViewer == null)
            return true;

        var scrollableHeight = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        return scrollableHeight - _scrollViewer.Offset.Y <= AutoScrollBottomTolerance;
    }

    private void ApplyFilter()
    {
        if (string.IsNullOrEmpty(_currentFilter))
        {
            _filteredEntries = _allEntries;
        }
        else
        {
            // Use case-insensitive contains
            var matches = new System.Collections.Generic.List<LogEntry>(_allEntries.Length / 10);
            var filterLower = _currentFilter.ToLowerInvariant();
            
            foreach (var entry in _allEntries)
            {
                if (entry.Text.Contains(filterLower, StringComparison.OrdinalIgnoreCase))
                    matches.Add(entry);
            }
            
            _filteredEntries = matches.Count == _allEntries.Length 
                ? _allEntries 
                : matches.ToArray();
        }

        UpdateListBox();
        UpdateLineCount();
    }

    private void UpdateListBox()
    {
        _items.Clear();
        for (int i = 0; i < _filteredEntries.Length; i++)
            _items.Add(_filteredEntries[i]);
    }

    private void UpdateLineCount()
    {
        LineCountText.Text = $"{_filteredEntries.Length:N0} / {_allEntries.Length:N0}";
    }

    private void OnFilterTextChanged(object? sender, TextChangedEventArgs e)
    {
        _currentFilter = FilterTextBox?.Text ?? string.Empty;
        ApplyFilter();
    }

    public void ClearLog()
    {
        while (_logBuffer.TryDequeue(out _)) { }
        _allEntries = [];
        _filteredEntries = [];
        
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            UpdateListBox();
            FilterTextBox?.Text = string.Empty;
            UpdateLineCount();
        });
    }

    public void SetLogText(string text)
    {
        var lines = text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        _allEntries = new LogEntry[lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            _allEntries[i] = new LogEntry
            {
                Text = line,
                Level = ParseLogLevel(line.AsSpan())
            };
        }
        _filteredEntries = _allEntries;
        UpdateListBox();
        UpdateLineCount();
        ScrollToBottomPreservingHorizontalOffset();
    }

    public string GetLogText()
    {
        return string.Join(Environment.NewLine, _allEntries.Select(e => e.Text));
    }

    public string GetFilteredLogText(string? filter)
    {
        if (string.IsNullOrEmpty(filter))
            return GetLogText();

        var filterLower = filter.ToLowerInvariant();
        return string.Join(Environment.NewLine, 
            _allEntries.Where(e => e.Text.Contains(filterLower, StringComparison.OrdinalIgnoreCase))
                      .Select(e => e.Text));
    }

    public void SetFilter(string filter)
    {
        _currentFilter = filter;
        ApplyFilter();
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        ClearLog();
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        FlushLogBuffer();

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        var text = string.Join(Environment.NewLine, _filteredEntries.Select(entry => entry.Text));
        await ClipboardExtensions.SetTextAsync(clipboard, text);
    }

    private void OnLogDoubleClick(object? sender, TappedEventArgs e)
    {
        if (_listBox?.SelectedItem is LogEntry entry)
        {
            var detailWindow = new LogDetailWindow(entry.Text);
            detailWindow.Show();
        }
    }

    private void ScrollToBottomPreservingHorizontalOffset()
    {
        if (_scrollViewer == null) return;
        
        var currentX = _scrollViewer.Offset.X;
        var maxY = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        _scrollViewer.Offset = new Vector(currentX, maxY);
    }

    protected override void OnClosed(EventArgs e)
    {
        _flushTimer.Stop();
        base.OnClosed(e);
    }
}
