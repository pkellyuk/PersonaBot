using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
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
    private Grid? _modalHost;
    private readonly StackPanel _chatItems = new() { Spacing = 2 };
    private readonly Dictionary<string, (Border Dot, Button Row, string Title, string Tip)> _chatRunIndicators = [];
    private readonly ContentControl _chatSidebarContent = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private Control? _personaSwitcher;

    /// <summary>The collapsed chat list's width.</summary>
    private const double ChatRailWidth = 58;
    private bool _switchingChat;
    private int _chatGeneration;
    private Border? _modal;
    private Border? _modalContentHost;

    /// <summary>
    /// The chat list: the bot switcher, a "CHATS" heading with new-chat and collapse buttons, and the chats as quiet
    /// rows (the open one lit in the bot's colour, with when it was last used). Collapsed, it is a narrow rail: the
    /// bot's face, new chat, expand, and one icon per chat.
    /// </summary>
    private Control BuildChatList()
    {
        Trace.WriteLine($"PersonaBotView.BuildChatList enter: switcher built={_personaSwitcher != null}");
        _personaSwitcher ??= BuildPersonaSwitcher();
        var host = new Border { Child = _chatSidebarContent };
        if (!_platform.PreferCompactLayout) _chatListDock = host;
        var card = Card(host);
        UiKit.QuietButtons(_chatSidebarContent);
        BuildChatSidebarContent();
        Trace.WriteLine("PersonaBotView.BuildChatList exit");
        return card;
    }

    private void BuildChatSidebarContent()
    {
        var collapsed = ChatListIsCollapsed;
        Trace.WriteLine($"PersonaBotView.BuildChatSidebarContent: {(collapsed ? "rail" : "list")}");
        // The switcher and the list move between layouts: take them out of the old one first.
        if (_personaSwitcher?.Parent is Panel holder) holder.Children.Remove(_personaSwitcher);
        if (_chatItems.Parent is ScrollViewer previous) previous.Content = null;
        var panel = new DockPanel { Margin = new Thickness(collapsed ? 6 : 10) };
        var heading = new StackPanel { Spacing = collapsed ? 6 : 10, Margin = new Thickness(0, 0, 0, 10) };
        var newChat = IconButton(UiIcons.Plus, Loc.Text("New chat"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.BuildChatSidebarContent: New chat clicked for {_persona.Id}");
            await SwitchChatAsync(null);
        });
        var toggle = IconButton(collapsed ? UiIcons.ChevronRight : UiIcons.ChevronLeft, collapsed ? Loc.Text("Show the chat list") : Loc.Text("Collapse the chat list"), ToggleChatList, UiKit.Muted);
        var canFloat = !_platform.PreferCompactLayout;
        if (collapsed)
        {
            var face = new Button { Content = AvatarImage(_persona.Avatar, 34), Padding = new Thickness(4), CornerRadius = new CornerRadius(10) };
            ToolTip.SetTip(face, Loc.Format("{0}: switch bot", _persona.Name));
            face.Click += (_, _) =>
            {
                Trace.WriteLine("PersonaBotView.BuildChatSidebarContent: bot face clicked on the rail");
                if (_settings.ChatListCollapsed) ToggleChatList();
                Avalonia.Threading.Dispatcher.UIThread.Post(ShowPersonaMenu, Avalonia.Threading.DispatcherPriority.Loaded);
            };
            foreach (var control in new Control[] { face, newChat, toggle }) { control.HorizontalAlignment = HorizontalAlignment.Center; heading.Children.Add(control); }
            if (canFloat)
            {
                var floatList = IconAction(UiIcons.Float, Loc.Text("Float the chat list"), ToggleChatListFloating);
                floatList.HorizontalAlignment = HorizontalAlignment.Center;
                heading.Children.Add(floatList);
            }
            heading.Children.Add(new Border { Height = 1, Background = Brush("#2A3853"), Margin = new Thickness(4, 2) });
        }
        else
        {
            heading.Children.Add(_personaSwitcher!);
            var title = new DockPanel { Margin = new Thickness(4, 2, 0, 0) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            actions.Children.Add(newChat);
            if (!ChatListIsFloating) actions.Children.Add(toggle);
            if (canFloat && !ChatListIsFloating) actions.Children.Add(IconAction(UiIcons.Float, Loc.Text("Float the chat list"), ToggleChatListFloating, small: true));
            DockPanel.SetDock(actions, Dock.Right); title.Children.Add(actions);
            if (!ChatListIsFloating)
                title.Children.Add(new TextBlock { Text = Loc.Text("Chats").ToUpper(Loc.Culture), FontSize = 11, FontWeight = FontWeight.Bold, LetterSpacing = 1.2, Foreground = Brush(UiKit.Muted), VerticalAlignment = VerticalAlignment.Center });
            heading.Children.Add(title);
        }
        DockPanel.SetDock(heading, Dock.Top); panel.Children.Add(heading);
        var scroll = new ScrollViewer { Content = _chatItems, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        EnableChatDragScroll(scroll);
        panel.Children.Add(scroll);
        _chatSidebarContent.Content = panel;
        ApplyChatListWidth();
        Trace.WriteLine($"PersonaBotView.BuildChatSidebarContent exit: width {_chatSidebarContent.Width}");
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
        ApplyChatListHost();
        SaveChatPreferences();
    }

    /// <summary>When a chat was last used: the time today, the weekday within a week, else the date.</summary>
    internal static string ChatWhen(DateTimeOffset updated, DateTimeOffset now)
    {
        var culture = Loc.Culture;
        var local = updated.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (local.Date == today) return local.ToString("HH:mm", culture);
        if (local.Date > today.AddDays(-7)) return local.ToString("ddd", culture);
        return local.ToString("d MMM", culture);
    }

    private void AddChatSidebar(Grid root, Control body)
    {
        Trace.WriteLine($"PersonaBotView.AddChatSidebar enter: root children={root.Children.Count}");
        root.ColumnDefinitions = new ColumnDefinitions("Auto,*"); root.ColumnSpacing = 10;
        Grid.SetColumnSpan(root.Children[0], 2);
        Grid.SetColumn(body, 1);
        var card = BuildChatList();
        _chatListResize = BuildChatListResize(root);
        var sidebar = new Grid { Children = { card, _chatListResize } };
        _workspaceSidebar = sidebar;
        Grid.SetRow(sidebar, 1);
        root.Children.Add(sidebar);
        root.SizeChanged += (_, _) => ApplyChatListWidth();
        Trace.WriteLine("PersonaBotView.AddChatSidebar exit");
    }
    private void InitializeChatList()
    {
        if (_preview)
        {
            Trace.WriteLine("PersonaBotView.InitializeChatList: preview, no chats");
            return;
        }
        Trace.WriteLine($"PersonaBotView.InitializeChatList enter: machineTabs={_machineTabs}, machine={_machine?.Id}");
        _personas ??= new PersonaStore(_machineTabs ? _machine?.Id : null);
        _persona = _personas.Active;
        _chatStore = OpenChatStore(_persona);
        UpdatePersonaButton();
        var state = _chatStore.Load(_chatStore.ActiveId);
        Trace.WriteLine($"PersonaBotView.InitializeChatList: {_persona.Id} chat {_chatStore.ActiveId} loaded, {state.Transcript.Count} entries, {_chatStore.Chats.Count()} chats");
        // Conversation files are newer than the VM checkpoint when switching chats.
        state.SnapshotTag = _savedSession?.SnapshotTag;
        state.FrozenFrame = null;
        _savedSession = state;
        RefreshChatList();
        // Now the active bot is known: its screenshots and recordings.
        RefreshTimeline();
        Trace.WriteLine("PersonaBotView.InitializeChatList exit");
    }
    private void RefreshChatList()
    {
        _chatItems.Children.Clear();
        _chatRunIndicators.Clear();
        if (_chatStore == null)
        {
            Trace.WriteLine("PersonaBotView.RefreshChatList: no chat store yet, list left empty");
            return;
        }
        var store = _chatStore;
        var collapsed = ChatListIsCollapsed;
        var now = DateTimeOffset.Now;
        var chats = store.Chats;
        var activeId = store.ActiveId;
        for (var i = 0; i < chats.Count; i++)
        {
            var chat = chats[i];
            var active = chat.Id == activeId;
            var previous = i > 0 && chats[i - 1].Pinned == chat.Pinned ? chats[i - 1].Id : null;
            var next = i + 1 < chats.Count && chats[i + 1].Pinned == chat.Pinned ? chats[i + 1].Id : null;
            var icon = UiIcons.Icon(chat.Pinned ? UiIcons.Pin : UiIcons.Chat, Brush(active ? _persona.Colour : UiKit.Muted), collapsed ? 18 : 15);
            var dot = new Border
            {
                Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false, IsHitTestVisible = false
            };
            Control content;
            if (collapsed) content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { icon, dot } };
            else
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
                row.Children.Add(icon);
                var title = new TextBlock
                {
                    Text = chat.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal, Foreground = Brush(UiKit.Text)
                };
                Grid.SetColumn(title, 1); row.Children.Add(title);
                var when = new TextBlock { Text = ChatWhen(chat.Updated, now), FontSize = 10.5, Foreground = Brush(UiKit.Muted), VerticalAlignment = VerticalAlignment.Center };
                var metadata = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, when } };
                Grid.SetColumn(metadata, 2); row.Children.Add(metadata);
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
            var tip = chat.Title + (chat.Pinned ? " (pinned)" : "") + " · " + ChatWhen(chat.Updated, now);
            _chatRunIndicators.Add(chat.Id, (dot, button, chat.Title, tip));
            button.ContextMenu = new ContextMenu
            {
                ItemsSource = new Control[]
                {
                    UiKit.MenuEntry(Loc.Text("Rename…"), UiIcons.Draw, () => RenameChat(chat)),
                    UiKit.MenuEntry(chat.Pinned ? Loc.Text("Unpin") : Loc.Text("Pin to top"), UiIcons.Pin, () => ChangeChat(() => { _chatStore.Pin(chat.Id, !chat.Pinned); RefreshChatList(); })),
                    UiKit.MenuEntry(Loc.Text("Move up"), UiIcons.ChevronUp, () => { if (previous != null) MoveChat(store, chat.Id, previous, after: false); }, enabled: previous != null),
                    UiKit.MenuEntry(Loc.Text("Move down"), UiIcons.ChevronDown, () => { if (next != null) MoveChat(store, chat.Id, next, after: true); }, enabled: next != null),
                    UiKit.MenuEntry(Loc.Text("Clear…"), UiIcons.ClearChat, () => ConfirmClearChat(chat)),
                    new Separator(),
                    UiKit.MenuEntry(Loc.Text("Delete…"), UiIcons.Delete, () => ConfirmDeleteChat(chat), danger: true)
                }
            };
            _chatItems.Children.Add(ChatDragRow(button, store, chat));
        }
        if (_chatAlert != null) UpdateChatAlert();
        else UpdateChatRunIndicators();
        Trace.WriteLine($"PersonaBotView.RefreshChatList: {_chatItems.Children.Count} chats listed, open {_chatStore.ActiveId}, {(collapsed ? "rail" : "list")}");
    }

    private void UpdateChatRunIndicators()
    {
        if (_chatStore is not { } store || _chatRunIndicators.Count == 0) return;
        var runs = LiveChatRuns().Where(run => run.Store?.ProjectId == store.ProjectId).ToLookup(run => run.ChatId);
        foreach (var (chatId, (dot, row, title, tip)) in _chatRunIndicators)
        {
            if (_chatAlert is { } alert && alert.Run.ChatId == chatId && alert.Run.Store.ProjectId == store.ProjectId)
            {
                dot.IsVisible = true;
                dot.Opacity = _chatAlertBright ? 1 : 0.35;
                dot.Background = Brush("#FBBF24");
                ToolTip.SetTip(row, alert.Reason);
                AutomationProperties.SetName(row, $"{title} · {alert.Reason}");
                continue;
            }
            var run = runs[chatId].FirstOrDefault();
            dot.Opacity = 1;
            dot.IsVisible = run != null;
            if (run == null)
            {
                ToolTip.SetTip(row, tip);
                AutomationProperties.SetName(row, title);
                continue;
            }
            var (status, colour) = RunStatus(run);
            dot.Background = Brush(colour);
            ToolTip.SetTip(row, $"{tip} · {Loc.Text(status)}");
            AutomationProperties.SetName(row, $"{title} · {Loc.Text(status)}");
        }
    }
    private SessionState CaptureChat()
    {
        var state = new SessionState { Draft = _prompt.Text ?? "", Attachment = _screen.HasAnnotations ? _screen.ExportAnnotatedPng() : _attachment, Transcript = _entries.ToList(), AiPaused = _pauseReady, Interrupted = _run != null };
        _chat?.Capture(state); CaptureQueue(state);
        Trace.WriteLine($"PersonaBotView.CaptureChat: {state.Transcript.Count} entries, attachment={state.Attachment != null}, paused={state.AiPaused}, interrupted={state.Interrupted}");
        return state;
    }
    private void ChangeChat(Action action)
    {
        try { action(); }
        catch (Exception ex) { Trace.TraceWarning($"PersonaBotView.ChangeChat: chat list could not be updated: {ex}"); SetStatus(Loc.Format("Chat list could not be updated: {0}", ex.Message)); }
    }
    private void SaveCurrentChat()
    {
        if (_chatStore == null || _chat == null)
        {
            Trace.WriteLine($"PersonaBotView.SaveCurrentChat: nothing to save (store={_chatStore != null}, chat={_chat != null})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SaveCurrentChat: saving chat {_chatStore.ActiveId}");
        _chatStore.Save(_chatStore.ActiveId, CaptureChat());
    }
    /// <summary>
    /// Opens another chat: <paramref name="id"/>, a new one when null, the next after <paramref name="deleting"/>,
    /// or, given a <paramref name="persona"/>, a chat for that persona (its own chats replace the list).
    /// With <paramref name="clear"/>, the open chat is emptied (ChatStore.Clear) and opened again, empty.
    /// </summary>
    private async Task SwitchChatAsync(string? id, string? deleting = null, Persona? persona = null, bool clear = false)
    {
        if (_chatStore == null || _tools == null || _booting || _closing || _switchingChat)
        {
            Trace.WriteLine($"PersonaBotView.SwitchChatAsync: skipped (store={_chatStore != null}, tools={_tools != null}, booting={_booting}, closing={_closing}, switching={_switchingChat})");
            return;
        }
        if (persona == null && id == _chatStore.ActiveId && deleting == null && !clear)
        {
            Trace.WriteLine($"PersonaBotView.SwitchChatAsync: chat {id} is already open");
            return;
        }
        Trace.WriteLine($"PersonaBotView.SwitchChatAsync enter: {id ?? "(new)"}{(deleting != null ? ", deleting " + deleting : "")}{(clear ? ", clearing " + _chatStore.ActiveId : "")}");
        // Leaving a guide session's chat ends the session; a task it's in the middle of carries on in the background.
        EndGuide("switched chats", keepWorking: _guiding && _current is { } guided && CanRunInBackground(guided, deleting, clear));
        // What the last chat's bot was saying stops, and anything half-heard for it is dropped: it isn't for the next one.
        StopSaying();
        PauseLiveListening();
        _pointerGesture?.Writer.TryComplete();
        HideMiniBrowser();
        _switchingChat = true; _send.IsEnabled = false;
        _refreshSafeMode?.Invoke();
        ClearSuggestion("switching chats");
        StopRecordingFor(Loc.Text("switched chats."));
        _recordingWindow?.Close();
        if (_refreshRecordingLibrary != null) CloseModal();
        try
        {
            // Running work and suspended goals can remain in the background when switching chats.
            if (_run != null && _current is { } running && CanRunInBackground(running, deleting, clear))
            {
                Trace.WriteLine($"PersonaBotView.SwitchChatAsync: {running.Persona.Id} carries on in the background");
                DetachRun(running);
                SetStatus(running.Chat.Control.IsPaused ? Loc.Format("{0}'s goal stays paused until you resume it.", running.Persona.Name)
                    : Loc.Format("{0} carries on in the background: see the bot timeline on the left.", running.Persona.Name));
            }
            else
            {
                if (_run != null) Trace.WriteLine("PersonaBotView.SwitchChatAsync: stopping the running instruction first");
                _run?.Cancel();
                if (_runFinished != null) await _runFinished.Task;
            }
            // Let the old run's queued transcript updates settle before saving it.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            SaveCurrentChat();
            var next = deleting != null ? null : id;
            if (persona != null)
            {
                var nextPersona = _personas!.Get(persona.Id);
                var nextStore = OpenChatStore(nextPersona);
                next = id != null && nextStore.Chats.Any(chat => chat.Id == id) ? id : nextStore.ActiveId;
                Trace.WriteLine($"PersonaBotView.SwitchChatAsync: switching bot {_persona.Id} -> {persona.Id}, bot screen on show={_botScreen != null}");
                // The screen on show was the last bot's own: back to the main display.
                if (_botScreen != null) ShowScreen(null);
                _personas.Activate(nextPersona.Id);
                _persona = nextPersona;
                _chatStore = nextStore;
                UpdatePersonaButton();
            }
            else if (deleting != null)
            {
                await ReleaseChatScreenAsync(deleting);
                DeleteChat(_chatStore, deleting);
                next = _chatStore.ActiveId;
                Trace.WriteLine($"PersonaBotView.SwitchChatAsync: deleted {deleting}, opening {next}");
            }
            else if (clear)
            {
                Trace.WriteLine($"PersonaBotView.SwitchChatAsync: clearing {_chatStore.ActiveId}");
                // Its run and recording have stopped. What's typed in the box stays.
                next = _chatStore.ActiveId;
                _chatStore.Clear(next);
                ForgetTaskList(next);
            }
            else if (next == null) { next = _chatStore.Create().Id; Trace.WriteLine($"PersonaBotView.SwitchChatAsync: new chat {next} created"); }
            var state = _chatStore.Load(next!);
            // A chat whose bot is still working in the background comes back live, rather than from its last save.
            var resumed = BackgroundRunFor(_chatStore, next!);
            Trace.WriteLine($"PersonaBotView.SwitchChatAsync: loaded {next}, {state.Transcript.Count} entries, draft {state.Draft?.Length ?? 0} chars, still working in the background={resumed != null}");
            _chatStore.Activate(next!);
            ResumeDesktop(); _screen.ClearAnnotations(); _screen.ClearAiMarks(); ClearAttachment();
            ShowCurrentChatScreen();
            RefreshTimeline();
            _chatGeneration++;
            foreach (var image in _messages.GetVisualDescendants().OfType<Image>()) (image.Source as Bitmap)?.Dispose();
            _messages.Children.Clear(); _entries.Clear();
            DismissTimelineResult(_persona.Id, next!);
            if (resumed != null)
            {
                _chat?.Dispose();
                AttachRun(resumed);
                TrackContextUsage(_chat!);
                TrackActivity(_chat!);
                RefreshTaskList();
                RefreshGoalBar();
                UpdateContextRing(_chat!.ContextUsage);
            }
            else
            {
                _chat?.Dispose(); _chat = NewTestingChat();
                TrackContextUsage(_chat);
                TrackActivity(_chat);
                RefreshTaskList();
                RefreshGoalBar();
                _chat.Restore(state, reopenNote: "The operator reopened this conversation. All PersonaBot bots and chats share the same live Linux desktop, and other bots, chats or the operator may have changed it. Call cu_begin and inspect a fresh cu_grid before acting. Wait for the operator's instruction.");
                foreach (var entry in state.Transcript) AppendMessage(entry.Role, entry.Text, entry.Image, entry.Time);
                UpdateContextRing(_chat.ContextUsage);
                _prompt.Text = state.Draft;
                if (state.Attachment != null) SetAttachment(state.Attachment);
                RestoreQueue(state);
            }
            _ = RefreshSkillsAsync("a chat opened", backup: false);
            RefreshChatList(); _prompt.Focus();
            SetStatus(resumed == null ? Loc.Format("Ready · {0} · {1} · Bots share this desktop", _persona.Name, _platform.MachineSummary(_vm!))
                : _pauseReady ? Loc.Format("{0}'s goal is paused.", _persona.Name) : Loc.Format("{0} is still working on this.", _persona.Name));
            if (resumed == null && (persona != null || clear) && state.Transcript.Count == 0) AddMessage("PersonaBot", Greeting());
            if (clear) SetStatus(Loc.Format("Chat cleared · {0} · {1}", _persona.Name, _platform.MachineSummary(_vm!)));
            Trace.WriteLine($"PersonaBotView.SwitchChatAsync exit: {next}");
        }
        catch (Exception ex) { Trace.TraceError($"PersonaBotView.SwitchChatAsync: {(clear ? "clear" : "switch")} failed: {ex}"); SetStatus((clear ? Loc.Text("Chat could not be cleared: ") : Loc.Text("Chat could not be switched: ")) + ex.Message); }
        finally { _switchingChat = false; UpdateSendEnabled(); }
    }
    /// <summary>Asks before emptying a chat; the open one is stopped and reopened empty, another is emptied in place.</summary>
    private void ConfirmClearChat(SavedChat? chat = null)
    {
        if (_chatStore == null)
        {
            Trace.WriteLine("PersonaBotView.ConfirmClearChat: no chat store, nothing to clear");
            return;
        }
        var id = chat?.Id ?? _chatStore.ActiveId;
        var title = chat?.Title ?? _chatStore.Chats.FirstOrDefault(c => c.Id == id)?.Title ?? Loc.TextFor("inside a sentence", "this chat");
        var running = id == _chatStore.ActiveId && _run != null;
        Trace.WriteLine($"PersonaBotView.ConfirmClearChat: asking about {id}, open={id == _chatStore.ActiveId}, running={running}");
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock
        {
            Text = Loc.Format("Clear the messages and working checklist in “{0}”?{1} The chat, its saved goals, and guest files remain.", title, (running ? Loc.Text(" The bot's current task stops.") : "")),
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(Button(Loc.Text("Clear chat"), async () =>
        {
            CloseModal();
            Trace.WriteLine($"PersonaBotView.ConfirmClearChat: clearing {id}");
            if (_chatStore.ActiveId == id) await SwitchChatAsync(null, clear: true);
            else ChangeChat(() => { _chatStore.Clear(id); ForgetTaskList(id); RefreshChatList(); });
        }, ButtonKind.Destroy));
        ShowModal(Loc.Text("Clear chat"), form, host: chat == null ? _detachedChatHost : null);
    }
    private void RenameChat(SavedChat chat)
    {
        Trace.WriteLine($"PersonaBotView.RenameChat: asking for a new name for {chat.Id}");
        var input = new TextBox { Text = chat.Title };
        var form = new StackPanel { Spacing = 12 }; form.Children.Add(Label(Loc.Text("Chat name"))); form.Children.Add(input);
        form.Children.Add(Button(Loc.Text("Save name"), () => ChangeChat(() => { if (string.IsNullOrWhiteSpace(input.Text)) { Trace.WriteLine("PersonaBotView.RenameChat: empty name, not saved"); return; } _chatStore!.Rename(chat.Id, input.Text); Trace.WriteLine($"PersonaBotView.RenameChat: {chat.Id} renamed ({input.Text.Length} chars)"); RefreshChatList(); CloseModal(); }), ButtonKind.Primary));
        ShowModal(Loc.Text("Rename chat"), form, requestClose: CloseModal);
        // The context menu restores focus to its owner when it closes.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_modalContentHost?.Child, form) && input.Focus()) input.SelectAll();
        }, DispatcherPriority.Background);
    }
    private void ConfirmDeleteChat(SavedChat chat)
    {
        Trace.WriteLine($"PersonaBotView.ConfirmDeleteChat: asking about {chat.Id}");
        var store = _chatStore;
        if (store == null) return;
        var form = new StackPanel { Spacing = 12 };
        form.Children.Add(new TextBlock { Text = Loc.Format("Delete “{0}” and its messages and goals? The shared desktop and guest files remain.", chat.Title), TextWrapping = TextWrapping.Wrap });
        form.Children.Add(Button(Loc.Text("Delete chat"), async () =>
        {
            CloseModal();
            if (!ReferenceEquals(store, _chatStore)) return;
            if (BackgroundRunFor(store, chat.Id) != null)
            {
                SetStatus(Loc.Text("Stop this chat's background run before deleting it."));
                return;
            }
            Trace.WriteLine($"PersonaBotView.ConfirmDeleteChat: deleting {chat.Id}, open={store.ActiveId == chat.Id}");
            if (store.ActiveId == chat.Id) await SwitchChatAsync(null, chat.Id);
            else
            {
                await ReleaseChatScreenAsync(chat.Id);
                ChangeChat(() => { DeleteChat(store, chat.Id); RefreshChatList(); });
            }
        }, ButtonKind.Destroy));
        ShowModal(Loc.Text("Delete chat"), form);
    }

    private void DeleteChat(ChatStore store, string chatId)
    {
        store.Delete(chatId);
        _settings.SetChatSafeMode(store.ProjectId, chatId, enabled: true);
        ForgetTaskList(chatId);
    }
    private void CloseModal()
    {
        if (_modal != null) Trace.WriteLine("PersonaBotView.CloseModal: closing the dialog");
        if (_modal != null) _modalHost?.Children.Remove(_modal);
        // A dialog such as the recordings library can return after a confirmation.
        if (_modalContentHost != null) _modalContentHost.Child = null;
        _modalContentHost = null;
        _modal = null;
        _modalHost = null;
    }
    /// <param name="maxWidth">The dialog's widest size; wide views such as the calendar pass more.</param>
    private void ShowModal(string title, Control content, double maxWidth = 640, Action? requestClose = null, Grid? host = null)
    {
        CloseModal();
        if ((host ?? _workspace as Grid) is not { } root)
        {
            Trace.TraceWarning($"PersonaBotView.ShowModal: no workspace to show '{title}' over");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowModal: '{title}'");
        var form = new StackPanel { Spacing = 12, Margin = new Thickness(22), MaxWidth = maxWidth - 50 };
        var heading = new DockPanel(); var close = IconAction(UiIcons.Close, Loc.Text("Close"), requestClose ?? CloseModal); DockPanel.SetDock(close, Dock.Right); heading.Children.Add(close);
        heading.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        _modalContentHost = new Border { Child = content };
        form.Children.Add(heading); form.Children.Add(_modalContentHost);
        _modal = new Border { Background = Brush("#CC080D18"), Padding = new Thickness(20), Child = new Border { Background = Brush("#121A2B"), BorderBrush = Brush("#415271"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), MaxWidth = maxWidth, VerticalAlignment = VerticalAlignment.Center, Child = new ScrollViewer { Content = form, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } } };
        _modalHost = root;
        if (host != null) _modal.ZIndex = 2;
        Grid.SetRowSpan(_modal, 2); Grid.SetColumnSpan(_modal, Math.Max(1, root.ColumnDefinitions.Count)); root.Children.Add(_modal);
        if (requestClose != null)
        {
            _modal.KeyDown += (_, e) =>
            {
                if (e.Key != Avalonia.Input.Key.Escape) return;
                e.Handled = true;
                requestClose();
            };
            close.Focus();
        }
    }
}
