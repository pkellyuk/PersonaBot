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
    private readonly StackPanel _chatItems = new() { Spacing = 2 };
    private readonly ContentControl _chatSidebarContent = new();
    private Control? _personaSwitcher;

    /// <summary>The expanded chat list's width, and the collapsed rail's.</summary>
    private const double ChatListWidth = 220, ChatRailWidth = 58;
    private bool _switchingChat;
    private int _chatGeneration;
    private Border? _modal;

    /// <summary>
    /// The chat list: the bot switcher, a "CHATS" heading with new-chat and collapse buttons, and the chats as quiet
    /// rows (the open one lit in the bot's colour, with when it was last used). Collapsed, it is a narrow rail: the
    /// bot's face, new chat, expand, and one icon per chat.
    /// </summary>
    private Control BuildChatList()
    {
        _personaSwitcher ??= BuildPersonaSwitcher();
        var card = Card(_chatSidebarContent);
        UiKit.QuietButtons(card);
        BuildChatSidebarContent();
        return card;
    }

    private void BuildChatSidebarContent()
    {
        var collapsed = _settings.ChatListCollapsed;
        Trace.WriteLine($"PersonaBotView.BuildChatSidebarContent: {(collapsed ? "rail" : "list")}");
        // The switcher and the list move between layouts: take them out of the old one first.
        if (_personaSwitcher?.Parent is Panel holder) holder.Children.Remove(_personaSwitcher);
        if (_chatItems.Parent is ScrollViewer previous) previous.Content = null;
        var panel = new DockPanel { Margin = new Thickness(collapsed ? 6 : 10) };
        var heading = new StackPanel { Spacing = collapsed ? 6 : 10, Margin = new Thickness(0, 0, 0, 10) };
        var newChat = IconButton(UiIcons.Plus, "New chat", async () => await SwitchChatAsync(null));
        var toggle = IconButton(collapsed ? UiIcons.ChevronRight : UiIcons.ChevronLeft, collapsed ? "Show the chat list" : "Collapse the chat list", ToggleChatList, UiKit.Muted);
        if (collapsed)
        {
            var face = new Button { Content = AvatarImage(_persona.Avatar, 34), Padding = new Thickness(4), CornerRadius = new CornerRadius(10) };
            ToolTip.SetTip(face, $"{_persona.Name}: switch bot");
            face.Click += (_, _) => ShowPersonaMenu();
            foreach (var control in new Control[] { face, newChat, toggle }) { control.HorizontalAlignment = HorizontalAlignment.Center; heading.Children.Add(control); }
            heading.Children.Add(new Border { Height = 1, Background = Brush("#2A3853"), Margin = new Thickness(4, 2) });
        }
        else
        {
            heading.Children.Add(_personaSwitcher!);
            var title = new DockPanel { Margin = new Thickness(4, 2, 0, 0) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            actions.Children.Add(newChat); actions.Children.Add(toggle);
            DockPanel.SetDock(actions, Dock.Right); title.Children.Add(actions);
            title.Children.Add(new TextBlock { Text = "CHATS", FontSize = 11, FontWeight = FontWeight.Bold, LetterSpacing = 1.2, Foreground = Brush(UiKit.Muted), VerticalAlignment = VerticalAlignment.Center });
            heading.Children.Add(title);
        }
        DockPanel.SetDock(heading, Dock.Top); panel.Children.Add(heading);
        panel.Children.Add(new ScrollViewer { Content = _chatItems, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        _chatSidebarContent.Content = panel;
        _chatSidebarContent.Width = collapsed ? ChatRailWidth : ChatListWidth;
    }

    /// <summary>A small icon-only button.</summary>
    private static Button IconButton(string icon, string tip, Action action, string? colour = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var button = new Button();
        UiKit.Look(button, icon, tip, iconOnly: true, colour);
        button.Padding = new Thickness(7);
        button.MinHeight = 28;
        button.Click += (_, _) => action();
        return button;
    }

    private void ToggleChatList()
    {
        _settings.ChatListCollapsed = !_settings.ChatListCollapsed;
        Trace.WriteLine($"PersonaBotView.ToggleChatList: {(_settings.ChatListCollapsed ? "collapsed" : "expanded")}");
        BuildChatSidebarContent();
        RefreshChatList();
        SaveChatPreferences();
    }

    /// <summary>When a chat was last used: the time today, the weekday within a week, else the date.</summary>
    internal static string ChatWhen(DateTimeOffset updated, DateTimeOffset now)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var local = updated.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (local.Date == today) return local.ToString("HH:mm", culture);
        if (local.Date > today.AddDays(-7)) return local.ToString("ddd", culture);
        return local.ToString("d MMM", culture);
    }

    private void AddChatSidebar(Grid root, Control body)
    {
        root.ColumnDefinitions = new ColumnDefinitions("Auto,*"); root.ColumnSpacing = 10;
        Grid.SetColumnSpan(root.Children[0], 2);
        Grid.SetColumn(body, 1);
        var sidebar = BuildChatList(); _workspaceSidebar = sidebar; Grid.SetRow(sidebar, 1); root.Children.Add(sidebar);
    }
    private void InitializeChatList()
    {
        if (_preview) return;
        _personas ??= new PersonaStore(_machineTabs ? _machine?.Id : null);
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
        var collapsed = _settings.ChatListCollapsed;
        var now = DateTimeOffset.Now;
        foreach (var chat in _chatStore.Chats)
        {
            var active = chat.Id == _chatStore.ActiveId;
            var icon = UiIcons.Icon(chat.Pinned ? UiIcons.Pin : UiIcons.Chat, Brush(active ? _persona.Colour : UiKit.Muted), collapsed ? 18 : 15);
            Control content;
            if (collapsed) content = icon;
            else
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
                row.Children.Add(icon);
                var title = new TextBlock
                {
                    Text = chat.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal, Foreground = Brush(active ? "#FFFFFF" : UiKit.Text)
                };
                Grid.SetColumn(title, 1); row.Children.Add(title);
                var when = new TextBlock { Text = ChatWhen(chat.Updated, now), FontSize = 10.5, Foreground = Brush(UiKit.Muted), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(when, 2); row.Children.Add(when);
                content = row;
            }
            var button = new Button
            {
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
                Padding = collapsed ? new Thickness(6, 9) : new Thickness(9, 8), CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(active ? 3 : 0, 0, 0, 0)
            };
            // The open chat stands out in the bot's colour; the rest light up only on hover.
            if (active) { button.Background = Brush("#1F3358"); button.BorderBrush = Brush(_persona.Colour); }
            ToolTip.SetTip(button, chat.Title + (chat.Pinned ? " (pinned)" : "") + " · " + ChatWhen(chat.Updated, now));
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
                // The screen on show was the last bot's own: back to the main display.
                if (_botScreen != null) ShowScreen(null);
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
        }, ButtonKind.Destroy));
        ShowModal("Clear chat", form);
    }
    private void RenameChat(SavedChat chat)
    {
        var input = new TextBox { Text = chat.Title };
        var form = new StackPanel { Spacing = 12 }; form.Children.Add(Label("Chat name")); form.Children.Add(input);
        form.Children.Add(Button("Save name", () => ChangeChat(() => { if (string.IsNullOrWhiteSpace(input.Text)) return; _chatStore!.Rename(chat.Id, input.Text); RefreshChatList(); CloseModal(); }), ButtonKind.Primary));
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
        }, ButtonKind.Destroy));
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
        var heading = new DockPanel(); var close = IconAction(UiIcons.Close, "Close", CloseModal); DockPanel.SetDock(close, Dock.Right); heading.Children.Add(close);
        heading.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        form.Children.Add(heading); form.Children.Add(content);
        _modal = new Border { Background = Brush("#CC080D18"), Padding = new Thickness(20), Child = new Border { Background = Brush("#121A2B"), BorderBrush = Brush("#415271"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), MaxWidth = maxWidth, VerticalAlignment = VerticalAlignment.Center, Child = new ScrollViewer { Content = form, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } } };
        Grid.SetRowSpan(_modal, 2); Grid.SetColumnSpan(_modal, Math.Max(1, root.ColumnDefinitions.Count)); root.Children.Add(_modal);
    }
}
