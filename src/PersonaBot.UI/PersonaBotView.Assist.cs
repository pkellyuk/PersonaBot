using System.Diagnostics;
using Automaton.Core.Services.TaskLists;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Automaton's two chat helpers, in PersonaBot:
/// <list type="bullet">
/// <item>The task list (Automaton's task_list tool and ChatTaskListStore): the bot writes its plan and ticks
/// steps off; the chat shows it pinned above the message box, one list per chat.</item>
/// <item>The suggested reply (Automaton's SUGGESTREPLY.md): after the bot finishes, its model predicts the
/// person's next message. It shows as the empty chat box's placeholder and Tab (or tapping it on a phone)
/// puts it in the box. Nothing is ever sent by itself.</item>
/// </list>
/// </summary>
public sealed partial class PersonaBotView
{
    private static string DefaultPromptPlaceholder => Loc.Text("Message PersonaBot…");

    private readonly Border _taskStrip = new()
    {
        IsVisible = false, Margin = new Thickness(12, 0), Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(8),
        Background = Brush("#111A2E"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1)
    };

    private readonly Button _suggestionChip = new()
    {
        IsVisible = false, Margin = new Thickness(12, 0), Padding = new Thickness(10, 6), HorizontalAlignment = HorizontalAlignment.Left,
        Background = Brush("#162136"), BorderBrush = Brush("#415271"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14)
    };

    private bool _taskListExpanded { get => !_settings.TaskListCollapsed; set => _settings.TaskListCollapsed = !value; }
    private IReadOnlyList<TaskListItem> _taskItems = [];
    private string? _suggestion;
    private CancellationTokenSource? _suggestionRequest;

    /// <summary>Where each chat's task list is kept: Automaton's store over PersonaBot's database. None in the preview.</summary>
    private ChatTaskListStore? CreateTaskListStore()
    {
        if (_preview)
        {
            Trace.WriteLine("PersonaBotView.CreateTaskListStore: preview, no task lists");
            return null;
        }
        Trace.WriteLine("PersonaBotView.CreateTaskListStore enter");
        try
        {
            var created = new ChatTaskListStore(PersonaBotDatabase.EnsureReady());
            Trace.WriteLine("PersonaBotView.CreateTaskListStore exit: store ready");
            return created;
        }
        catch (Exception ex)
        {
            // Bots work without the list; say why it is missing rather than failing the start.
            Trace.TraceWarning($"PersonaBotView.CreateTaskListStore: task lists are off, {ex.Message}");
            SetStatus(Loc.Format("Task lists are unavailable: {0}", ex.Message));
            return null;
        }
    }

    /// <summary>Wires the task list and the suggested reply into the composer. Called once, from the constructor.</summary>
    private void InitializeAssist()
    {
        Trace.WriteLine("PersonaBotView.InitializeAssist enter");
        ToolTip.SetTip(_suggestionChip, Loc.Text("Put this suggested reply in the message box. You can edit it before sending."));
        _suggestionChip.Click += (_, _) => AcceptSuggestion("chip");
        // Tunnel: the TextBox would otherwise move focus on Tab before a bubbling handler saw the key.
        _prompt.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Tab || e.KeyModifiers != KeyModifiers.None) return;
            if (AcceptSuggestion("Tab")) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // Typing (or any text arriving in the box) dismisses the suggestion for good.
        _prompt.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !string.IsNullOrEmpty(e.NewValue as string)) ClearSuggestion("the box has text");
        };
        AttachedToVisualTree += (_, _) => ChatTaskListStore.Changed += OnTaskListChanged;
        DetachedFromVisualTree += (_, _) => ChatTaskListStore.Changed -= OnTaskListChanged;
        Trace.WriteLine("PersonaBotView.InitializeAssist exit");
    }

    // ---------------------------------------------------------------- task list

    /// <summary>Raised by the store on the tool's thread; only the open chat's list is shown.</summary>
    private void OnTaskListChanged(string chatId, IReadOnlyList<TaskListItem> items)
    {
        if (chatId == null || items == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (chatId != _chatStore?.ActiveId) return;
            Trace.WriteLine($"PersonaBotView.OnTaskListChanged: {chatId}, {ChatTaskListStore.Describe(items)}");
            ShowTaskList(items);
        });
    }

    /// <summary>Shows the open chat's saved list, after starting or switching chats.</summary>
    private void RefreshTaskList()
    {
        var id = _chatStore?.ActiveId;
        var store = _tools?.TaskLists;
        if (store == null || string.IsNullOrEmpty(id))
        {
            Trace.WriteLine($"PersonaBotView.RefreshTaskList: no list to show (store={store != null}, chat={id ?? "none"})");
            ShowTaskList([]);
            return;
        }
        Trace.WriteLine($"PersonaBotView.RefreshTaskList enter: chat {id}");
        try
        {
            var items = store.Get(id);
            Trace.WriteLine($"PersonaBotView.RefreshTaskList exit: chat {id}, {items.Count} items");
            ShowTaskList(items);
        }
        catch (Exception ex)
        {
            // An unreadable list must not stop the chat opening.
            Trace.TraceWarning($"PersonaBotView.RefreshTaskList: {id} - {ex.Message}");
            ShowTaskList([]);
        }
    }

    private void ShowTaskList(IReadOnlyList<TaskListItem> items)
    {
        _taskItems = items ?? [];
        _taskStrip.IsVisible = _taskItems.Count > 0;
        if (_taskItems.Count == 0)
        {
            _taskStrip.Child = null;
            return;
        }
        var done = _taskItems.Count(item => item.Status == TaskListItem.Completed);
        var current = _taskItems.FirstOrDefault(item => item.Status == TaskListItem.InProgress);
        var panel = new StackPanel { Spacing = 6 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var toggle = new Button { Background = Brushes.Transparent, Padding = new Thickness(2, 5), MinHeight = 30, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var title = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        title.Inlines =
        [
            new Avalonia.Controls.Documents.Run(Loc.Format("Tasks {0}/{1}", done, _taskItems.Count)) { FontWeight = FontWeight.SemiBold, Foreground = Brush("#34D399") },
            new Avalonia.Controls.Documents.Run(current != null ? "  ·  " + current.Text : done == _taskItems.Count ? Loc.Text("  ·  all done") : "") { Foreground = Brush("#A9B5CC") }
        ];
        var toggleBody = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        toggleBody.Children.Add(title);
        var arrow = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(_taskListExpanded ? UiIcons.ChevronDown : UiIcons.ChevronUp), Stroke = Brush("#A9B5CC"), StrokeThickness = 2, Width = 18, Height = 18, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1); toggleBody.Children.Add(arrow);
        toggle.Content = toggleBody;
        ToolTip.SetTip(toggle, _taskListExpanded ? Loc.Text("Collapse tasks down to the header") : Loc.Text("Expand the task list"));
        toggle.Click += (_, _) =>
        {
            _taskListExpanded = !_taskListExpanded;
            SaveChatPreferences();
            Trace.WriteLine($"PersonaBotView.ShowTaskList: toggle clicked, expanded={_taskListExpanded}");
            ShowTaskList(_taskItems);
        };
        header.Children.Add(toggle);
        var clear = UiKit.IconButton(UiIcons.Close, Loc.Text("Clear this chat's task list. The bot can write a new one."), small: true, colour: UiKit.Muted);
        clear.Click += (_, _) => ClearTaskList();
        Grid.SetColumn(clear, 1); header.Children.Add(clear);
        panel.Children.Add(header);
        if (_taskListExpanded)
        {
            var list = new StackPanel { Spacing = 3 };
            foreach (var item in _taskItems) list.Children.Add(TaskRow(item));
            panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 170, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        }
        _taskStrip.Child = panel;
    }

    private static Control TaskRow(TaskListItem item)
    {
        var (mark, colour, text) = item.Status switch
        {
            TaskListItem.Completed => ("✓", "#34D399", "#76839D"),
            TaskListItem.InProgress => ("▶", "#4F8CFF", "#F3F7FF"),
            _ => ("○", "#76839D", "#D7E0F0")
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*") };
        row.Children.Add(new TextBlock { Text = mark, FontSize = 12, Foreground = Brush(colour) });
        var label = new TextBlock
        {
            Text = item.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush(text),
            FontWeight = item.Status == TaskListItem.InProgress ? FontWeight.SemiBold : FontWeight.Normal,
            TextDecorations = item.Status == TaskListItem.Completed ? TextDecorations.Strikethrough : null
        };
        Grid.SetColumn(label, 1); row.Children.Add(label);
        return row;
    }

    private void ClearTaskList()
    {
        var id = _chatStore?.ActiveId;
        Trace.WriteLine($"PersonaBotView.ClearTaskList enter: {id}");
        if (_tools?.TaskLists is not { } store || string.IsNullOrEmpty(id))
        {
            Trace.WriteLine("PersonaBotView.ClearTaskList exit: no store or no open chat");
            return;
        }
        try
        {
            store.Clear(id);
            Trace.WriteLine($"PersonaBotView.ClearTaskList exit: cleared {id}");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"PersonaBotView.ClearTaskList: {id} - {ex.Message}");
            SetStatus(Loc.Format("The task list could not be cleared: {0}", ex.Message));
        }
    }

    /// <summary>A deleted chat's list goes with it.</summary>
    private void ForgetTaskList(string chatId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chatId);
        if (_tools?.TaskLists is not { } store)
        {
            Trace.WriteLine($"PersonaBotView.ForgetTaskList: no task list store, nothing to forget for {chatId}");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ForgetTaskList enter: {chatId}");
        try
        {
            store.Clear(chatId);
            Trace.WriteLine($"PersonaBotView.ForgetTaskList exit: {chatId} cleared");
        }
        catch (Exception ex) { Trace.TraceWarning($"PersonaBotView.ForgetTaskList: {chatId} - {ex.Message}"); }
    }

    // ---------------------------------------------------------------- suggested reply

    /// <summary>
    /// Asks the chat's model for the person's likely next message, once a run has finished with a reply and
    /// nothing else is waiting. Shown only if the chat, the box and the run are still as they were.
    /// </summary>
    private async Task SuggestReplyAsync()
    {
        var chat = _chat;
        if (chat == null || _preview || _closing || !_settings.SuggestReplies)
        {
            Trace.WriteLine($"PersonaBotView.SuggestReplyAsync: skipped (chat={chat != null}, preview={_preview}, closing={_closing}, enabled={_settings.SuggestReplies})");
            return;
        }
        if (_run != null || _queue.Count > 0 || !string.IsNullOrEmpty(_prompt.Text))
        {
            Trace.WriteLine($"PersonaBotView.SuggestReplyAsync: skipped (run active={_run != null}, queued={_queue.Count}, box has text={!string.IsNullOrEmpty(_prompt.Text)})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SuggestReplyAsync enter: chat {chat.ChatId}");
        ClearSuggestion("a newer request replaces it");
        var generation = _chatGeneration;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        request.CancelAfter(TimeSpan.FromMinutes(2));
        _suggestionRequest = request;
        string? suggestion = null;
        try
        {
            suggestion = await Task.Run(() => chat.SuggestReplyAsync(request.Token));
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine("PersonaBotView.SuggestReplyAsync exit: cancelled");
            return;
        }
        catch (Exception ex)
        {
            // A suggestion is a convenience: a failed one is logged, never shown as an error.
            Trace.WriteLine($"PersonaBotView.SuggestReplyAsync exit: failed, {ex.GetType().Name}: {ex.Message}");
            return;
        }
        finally
        {
            if (ReferenceEquals(_suggestionRequest, request)) _suggestionRequest = null;
            request.Dispose();
        }
        var stale = generation != _chatGeneration || !ReferenceEquals(chat, _chat) ? "the chat changed"
            : _run != null ? "the bot is working again"
            : !string.IsNullOrEmpty(_prompt.Text) ? "the box has text"
            : null;
        if (suggestion == null || stale != null)
        {
            Trace.WriteLine($"PersonaBotView.SuggestReplyAsync exit: not shown, {stale ?? "no suggestion"}");
            return;
        }
        ShowSuggestion(suggestion);
        Trace.WriteLine($"PersonaBotView.SuggestReplyAsync exit: shown, {suggestion.Length} chars");
    }

    private void ShowSuggestion(string suggestion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suggestion);
        Trace.WriteLine($"PersonaBotView.ShowSuggestion: {suggestion.Length} chars, chip={_platform.PreferCompactLayout}");
        _suggestion = suggestion;
        _prompt.PlaceholderText = suggestion + "    [Tab]";
        // A phone has no Tab key: the chip is the way to take it there.
        if (_platform.PreferCompactLayout)
        {
            _suggestionChip.Content = new TextBlock { Text = "↳ " + suggestion, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#D7E0F0") };
            _suggestionChip.IsVisible = true;
        }
        ApplyComposerHint();
    }

    /// <summary>Puts the suggestion into the empty box. False, leaving the key alone, when there is none to take.</summary>
    private bool AcceptSuggestion(string how)
    {
        var suggestion = _suggestion;
        if (string.IsNullOrEmpty(suggestion) || !string.IsNullOrEmpty(_prompt.Text)) return false;
        Trace.WriteLine($"PersonaBotView.AcceptSuggestion: by {how}, {suggestion.Length} chars");
        ClearSuggestion("accepted");
        _prompt.Text = suggestion;
        _prompt.CaretIndex = suggestion.Length;
        _prompt.Focus();
        return true;
    }

    /// <summary>Removes the suggestion and stops any request for one still running.</summary>
    private void ClearSuggestion(string reason)
    {
        var request = _suggestionRequest;
        if (_suggestion == null && request == null) return;
        Trace.WriteLine($"PersonaBotView.ClearSuggestion: {reason}, shown={_suggestion != null}, cancelledRequest={request != null}");
        _suggestionRequest = null;
        try { request?.Cancel(); }
        catch (ObjectDisposedException) { /* it finished between the read and here */ }
        _suggestion = null;
        _prompt.PlaceholderText = DefaultPromptPlaceholder;
        _suggestionChip.IsVisible = false;
        _suggestionChip.Content = null;
        ApplyComposerHint();
    }
}
