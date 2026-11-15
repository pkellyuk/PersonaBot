using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private ChatStore? _chatStore;
    private readonly StackPanel _chatItems = new() { Spacing = 5 };
    private bool _switchingChat;
    private int _chatGeneration;
    private Border? _modal;

    private Control BuildChatList()
    {
        var panel = new DockPanel { Margin = new Thickness(10) };
        var heading = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(BuildPersonaSwitcher());
        heading.Children.Add(new TextBlock { Text = "Chats", FontWeight = FontWeight.SemiBold, Margin = new Thickness(6) });
        heading.Children.Add(Button("＋ New Chat", async () => await SwitchChatAsync(null)));
        DockPanel.SetDock(heading, Dock.Top); panel.Children.Add(heading);
        panel.Children.Add(new ScrollViewer { Content = _chatItems, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        return Card(panel);
    }
    private void AddChatSidebar(Grid root, Control body)
    {
        root.ColumnDefinitions = new ColumnDefinitions("190,*"); root.ColumnSpacing = 10;
        Grid.SetColumnSpan(root.Children[0], 2);
        Grid.SetColumn(body, 1);
        var sidebar = BuildChatList(); Grid.SetRow(sidebar, 1); root.Children.Add(sidebar);
    }
    private void InitializeChatList()
    {
        if (_preview) return;
        _personas = new PersonaStore();
        _persona = _personas.Active;
        _chatStore = OpenChatStore(_persona);
        UpdatePersonaButton();
        var state = _chatStore.Load(_chatStore.ActiveId);
        // Conversation files are newer than the VM checkpoint when switching chats.
        state.SnapshotTag = _savedSession?.SnapshotTag;
        state.FrozenFrame = null;
        _savedSession = state;
        RefreshChatList();
        // Now the active bot is known: its screenshots and recordings.
        RefreshTimeline();
    }
    private void RefreshChatList()
    {
        _chatItems.Children.Clear();
        if (_chatStore == null) return;
        foreach (var chat in _chatStore.Chats)
        {
            var button = new Button { Content = new TextBlock { Text = (chat.Pinned ? "★ " : "") + chat.Title, TextTrimming = TextTrimming.CharacterEllipsis }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10), Background = Brush(chat.Id == _chatStore.ActiveId ? "#253D65" : "#162136") };
            ToolTip.SetTip(button, chat.Title);
            button.Click += async (_, _) => await SwitchChatAsync(chat.Id);
            var rename = new MenuItem { Header = "Rename…" };
            rename.Click += (_, _) => RenameChat(chat);
            var pin = new MenuItem { Header = chat.Pinned ? "Unpin" : "Pin to top" };
            pin.Click += (_, _) => ChangeChat(() => { _chatStore.Pin(chat.Id, !chat.Pinned); RefreshChatList(); });
            var clear = new MenuItem { Header = "Clear…" };
            clear.Click += (_, _) => ConfirmClearChat(chat);
            var delete = new MenuItem { Header = "Delete…" };
            delete.Click += (_, _) => ConfirmDeleteChat(chat);
            button.ContextMenu = new ContextMenu { ItemsSource = new[] { rename, pin, clear, delete } };
            _chatItems.Children.Add(button);
        }
    }
    private SessionState CaptureChat()
    {
        var state = new SessionState { Draft = _prompt.Text ?? "", Attachment = _screen.HasAnnotations ? _screen.ExportAnnotatedPng() : _attachment, Transcript = _entries.ToList(), AiPaused = _pauseReady, Interrupted = _run != null };
        _chat?.Capture(state); CaptureQueue(state); return state;
    }
    private void ChangeChat(Action action)
    {
        try { action(); }
        catch (Exception ex) { SetStatus("Chat list could not be updated: " + ex.Message); }
    }
    private void SaveCurrentChat()
    {
        if (_chatStore != null && _chat != null) _chatStore.Save(_chatStore.ActiveId, CaptureChat());
    }
    /// <summary>
    /// Opens another chat: <paramref name="id"/>, a new one when null, the next after <paramref name="deleting"/>,
    /// or, given a <paramref name="persona"/>, that persona's open chat (its own chats replace the list).
    /// With <paramref name="clear"/>, the open chat is emptied (ChatStore.Clear) and opened again, empty.
    /// </summary>
    private async Task SwitchChatAsync(string? id, string? deleting = null, Persona? persona = null, bool clear = false)
    {
        if (_chatStore == null || _tools == null || _booting || _closing || _switchingChat) return;
        if (persona == null && id == _chatStore.ActiveId && deleting == null && !clear) return;
        Trace.WriteLine($"PersonaBotView.SwitchChatAsync enter: {id ?? "(new)"}{(deleting != null ? ", deleting " + deleting : "")}{(clear ? ", clearing " + _chatStore.ActiveId : "")}");
        _pointerGesture?.Writer.TryComplete();
        _switchingChat = true; _send.IsEnabled = false;
        ClearSuggestion("switching chats");
        try
        {
            _run?.Cancel();
            if (_runFinished != null) await _runFinished.Task;
            // Let the old run's queued transcript updates settle before saving it.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            SaveCurrentChat();
            var next = deleting != null ? null : id;
            if (persona != null)
            {
                // Another bot: its own project's chats, reopened where it left off.
                StopRecordingFor($"switched to {persona.Name}.");
                _personas!.Activate(persona.Id);
                _persona = _personas.Get(persona.Id);
                _chatStore = OpenChatStore(_persona);
                next = _chatStore.ActiveId;
                UpdatePersonaButton();
            }
            else if (deleting != null) { _chatStore.Delete(deleting); ForgetTaskList(deleting); next = _chatStore.ActiveId; }
            else if (clear)
            {
                // Its run has stopped and its screen marks go below; what's typed in the box stays. A recording
                // in progress belongs to the bot, not the chat, so it carries on.
                next = _chatStore.ActiveId;
                _chatStore.Clear(next);
                ForgetTaskList(next);
            }
            else if (next == null) next = _chatStore.Create().Id;
            var state = _chatStore.Load(next!);
            _chatStore.Activate(next!);
            ResumeDesktop(); _screen.ClearAnnotations(); _screen.ClearAiMarks(); ClearAttachment();
            RefreshTimeline();
            _chatGeneration++;
            foreach (var image in _messages.GetVisualDescendants().OfType<Image>()) (image.Source as Bitmap)?.Dispose();
            _messages.Children.Clear(); _entries.Clear();
            _chat?.Dispose(); _chat = NewTestingChat();
            TrackContextUsage(_chat);
            TrackActivity(_chat);
            RefreshTaskList();
            _chat.Restore(state, reopenNote: "The operator reopened this conversation. All PersonaBot bots and chats share the same live Linux desktop, and other bots, chats or the operator may have changed it. Call cu_begin and inspect a fresh cu_grid before acting. Wait for the operator's instruction.");
            foreach (var entry in state.Transcript) AppendMessage(entry.Role, entry.Text, entry.Image, entry.Time);
            UpdateContextRing(_chat.ContextUsage);
            _prompt.Text = state.Draft;
            if (state.Attachment != null) SetAttachment(state.Attachment);
            RestoreQueue(state);
            RefreshChatList(); _prompt.Focus();
            SetStatus("Ready · " + _persona.Name + " · " + _platform.MachineSummary(_vm!) + " · Bots share this desktop");
            if ((persona != null || clear) && state.Transcript.Count == 0) AddMessage("PersonaBot", Greeting());
            if (clear) SetStatus("Chat cleared · " + _persona.Name + " · " + _platform.MachineSummary(_vm!));
            Trace.WriteLine($"PersonaBotView.SwitchChatAsync exit: {next}");
        }
        catch (Exception ex) { SetStatus((clear ? "Chat could not be cleared: " : "Chat could not be switched: ") + ex.Message); }
        finally { _switchingChat = false; UpdateSendEnabled(); }
    }
    /// <summary>Asks before emptying a chat; the open one is stopped and reopened empty, another is emptied in place.</summary>
    private void ConfirmClearChat(SavedChat? chat = null)
    {
        if (_chatStore == null) return;
        var id = chat?.Id ?? _chatStore.ActiveId;
        var title = chat?.Title ?? _chatStore.Chats.FirstOrDefault(c => c.Id == id)?.Title ?? "this chat";
        var running = id == _chatStore.ActiveId && _run != null;
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = $"Clear every message in “{title}”, and what the bot remembers of it?{(running ? " The bot's current task stops." : "")} The chat stays in the list, ready to start again. The shared desktop and guest files remain.",
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(Button("Clear chat", async () =>
        {
            CloseModal();
            Trace.WriteLine($"PersonaBotView.ConfirmClearChat: clearing {id}");
            if (_chatStore.ActiveId == id) await SwitchChatAsync(null, clear: true);
            else ChangeChat(() => { _chatStore.Clear(id); ForgetTaskList(id); RefreshChatList(); });
        }));
        ShowModal("Clear chat", form);
    }
    private void RenameChat(SavedChat chat)
    {
        var input = new TextBox { Text = chat.Title };
        var form = new StackPanel { Spacing = 12 }; form.Children.Add(Label("Chat name")); form.Children.Add(input);
        form.Children.Add(Button("Save name", () => ChangeChat(() => { if (string.IsNullOrWhiteSpace(input.Text)) return; _chatStore!.Rename(chat.Id, input.Text); RefreshChatList(); CloseModal(); })));
        ShowModal("Rename chat", form); input.Focus(); input.SelectAll();
    }
    private void ConfirmDeleteChat(SavedChat chat)
    {
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = $"Delete “{chat.Title}” and its messages? The shared desktop and guest files remain.", TextWrapping = TextWrapping.Wrap });
        form.Children.Add(Button("Delete chat", async () =>
        {
            CloseModal();
            if (_chatStore!.ActiveId == chat.Id) await SwitchChatAsync(null, chat.Id);
            else ChangeChat(() => { _chatStore.Delete(chat.Id); ForgetTaskList(chat.Id); RefreshChatList(); });
        }));
        ShowModal("Delete chat", form);
    }
    private void CloseModal()
    {
        if (_modal != null && _workspace is Grid root) root.Children.Remove(_modal);
        _modal = null;
    }
    /// <param name="maxWidth">The dialog's widest size; wide views such as the calendar pass more.</param>
    private void ShowModal(string title, Control content, double maxWidth = 640)
    {
        CloseModal(); if (_workspace is not Grid root) return;
        var form = new StackPanel { Spacing = 12, Margin = new Thickness(22), MaxWidth = maxWidth - 50 };
        var heading = new DockPanel(); var close = Button("Close", CloseModal); DockPanel.SetDock(close, Dock.Right); heading.Children.Add(close);
        heading.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        form.Children.Add(heading); form.Children.Add(content);
        _modal = new Border { Background = Brush("#CC080D18"), Padding = new Thickness(20), Child = new Border { Background = Brush("#121A2B"), BorderBrush = Brush("#415271"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), MaxWidth = maxWidth, VerticalAlignment = VerticalAlignment.Center, Child = new ScrollViewer { Content = form, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } } };
        Grid.SetRowSpan(_modal, 2); Grid.SetColumnSpan(_modal, Math.Max(1, root.ColumnDefinitions.Count)); root.Children.Add(_modal);
    }
}
