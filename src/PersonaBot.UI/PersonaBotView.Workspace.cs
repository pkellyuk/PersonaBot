using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Automaton.Core.Models;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private volatile bool _frozen;
    private bool _pauseReady;
    private bool _pausePending;
    private TaskCompletionSource? _pauseCompletion;
    private byte[]? _attachment;
    private readonly SemaphoreSlim _manualInput = new(1, 1);
    private ScreenPoint? _pendingHover;
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Button _pause = new() { Content = Loc.Text("Ⅱ Pause AI"), IsEnabled = false };
    private readonly Button _freeze = new() { Content = Loc.Text("Freeze & annotate"), IsEnabled = false };
    private readonly ToggleButton _draw = new() { Content = Loc.Text("✎ Draw") };
    private readonly Button _attach = new() { Content = Loc.Text("Attach screenshot"), IsEnabled = false };
    private readonly TextBlock _desktopState = new() { Text = Loc.TextFor("desktop state", "LIVE"), Foreground = Brush("#34D399"), FontSize = 11, FontWeight = FontWeight.Bold };
    private readonly TextBlock _hint = new() { Text = "", FontSize = 12, Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap };
    /// <summary>Typing into the guest on a touch screen, where the desktop view gets no keyboard.</summary>
    private readonly TextBox _guestKeys = new() { PlaceholderText = Loc.Text("Type into the desktop, then Enter"), FontSize = 13 };
    private readonly StackPanel _attachmentPreview = new() { IsVisible = false, Spacing = 8, Margin = new Thickness(12, 10, 12, 0) };
    private readonly Grid _busy = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly ToggleButton _multiline = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _composerHint = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Foreground = Brush("#76839D"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
    // The options are saved in English; the list shows them in the person's language.
    private readonly ComboBox _verbosity = UiKit.FieldLook(new ComboBox { ItemsSource = ReplyVerbosity.Options.Select(option => new UiKit.Choice(option, ReplyVerbosity.Label(option))).ToList(), MinWidth = 110 });

    private void SelectVerbosity(string? value)
    {
        var wanted = ReplyVerbosity.Display(value);
        _verbosity.SelectedItem = (_verbosity.ItemsSource as IEnumerable<UiKit.Choice>)?.FirstOrDefault(choice => choice.Id == wanted);
    }
    private readonly Button _thinking = UiKit.Kind(new Button { MinWidth = 104, MinHeight = 32, Padding = new Thickness(12, 5), FontSize = 12.5 }, ButtonKind.Secondary);

    private static Border Card(Control child, string background = "#121A2B") => new()
    {
        Background = Brush(background), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = UiAppearance.Decorate(child), ClipToBounds = true
    };
    private void ShowWorkspace()
    {
        _wizardForm?.Children.Clear();
        if (_workspace != null)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWorkspace: already built, showing it again");
            Content = _workspace;
            return;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace enter: compact={_platform.PreferCompactLayout}, preview={_preview}");
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(18) };
        _workspaceRoot = root;
        var compact = _platform.PreferCompactLayout;
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8, RowSpacing = 6, Margin = new Thickness(0, 0, 0, 16)
        };
        _workspaceHeader = header;
        // Keep the board, calendar, VM and settings together in the workspace header.
        var appBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (icon, label, tip, action) in new (string, string, string, Action)[]
        {
            (UiIcons.Calendar, Loc.Text("Calendar"), Loc.Text("The bots' calendar: what is planned and when"), ShowCalendarPanel),
            (UiIcons.Report, Loc.Text("Activity"), Loc.Text("Activity log"), ShowActivityLog),
            (UiIcons.Goals, Loc.Text("Goals"), Loc.Text("View AI goals for this chat"), ShowGoalsBoard),
            (UiIcons.Machine, Loc.Text("VM"), Loc.Text("Machines and snapshots: start, switch, add or restore a Linux computer"), ShowVmWindow),
            (UiIcons.Settings, Loc.Text("Settings"), Loc.Text("Provider, model, machine and app settings"), ShowSettingsPanel)
        })
        {
            var button = new Button();
            UiKit.Look(button, icon, label, iconOnly: compact, tip: tip);
            button.Click += (_, _) =>
            {
                System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: {label} clicked");
                action();
            };
            appBar.Children.Add(button);
        }
        var appBarFrame = UiKit.Bar(appBar);
        appBarFrame.VerticalAlignment = VerticalAlignment.Center;
        appBarFrame.HorizontalAlignment = HorizontalAlignment.Right;
        UiKit.QuietButtons(appBarFrame);
        Grid.SetColumn(appBarFrame, 1);
        header.Children.Add(appBarFrame);
        var brand = new StackPanel { Spacing = 4 };
        brand.Children.Add(BrandMarks.HeaderMark(compact));
        brand.Children.Add(_status); header.Children.Add(brand);
        // The header, then the machine tabs (VmWorkspace puts its tab bar in the open tab's slot), above the body.
        var top = new StackPanel();
        top.Children.Add(header); top.Children.Add(TabBarSlot);
        root.Children.Add(top);
        if (compact)
        {
            // A phone needs the height for the desktop: a smaller header and status line.
            header.Margin = new Thickness(0, 0, 0, 6);
            _status.FontSize = 11;
        }
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,Auto,2*"), ColumnSpacing = 10 }; Grid.SetRow(body, 1);
        // Give the controls their own row so the desktop and recordings yield space in a short pane.
        var desktop = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        _desktopGrid = desktop;
        var desktopHeader = new DockPanel { Margin = new Thickness(14, 12) };
        var vmControls = BuildVmControls();
        DockPanel.SetDock(vmControls, Dock.Right); desktopHeader.Children.Add(vmControls);
        // The bots' marks stay until cleared here, or until the person sends a message.
        var clearMarks = UiKit.TextButton(Loc.Text("Clear marks"), icon: UiIcons.Close, small: true);
        clearMarks.Margin = new Thickness(10, 0, 0, 0); clearMarks.IsVisible = false; clearMarks.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(clearMarks, Loc.Text("Remove what the bot drew over the desktop"));
        clearMarks.Click += (_, _) =>
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWorkspace: Clear marks clicked");
            _screen.ClearAiMarks();
        };
        _screen.AiMarksChanged += () => clearMarks.IsVisible = _screen.HasAiMarks;
        DockPanel.SetDock(clearMarks, Dock.Right); desktopHeader.Children.Add(clearMarks);
        DockPanel.SetDock(_desktopState, Dock.Right); desktopHeader.Children.Add(_desktopState);
        _desktopState.VerticalAlignment = VerticalAlignment.Center;
        // Only worth showing when the desktop isn't simply live: pausing, paused or frozen.
        var live = Loc.TextFor("desktop state", "LIVE");
        _desktopState.IsVisible = _desktopState.Text != live;
        _desktopState.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) _desktopState.IsVisible = (e.NewValue as string) != live; };
        desktopHeader.Children.Add(_activity); desktop.Children.Add(desktopHeader);
        // The bot timeline down the left of the desktop picture (it hides while empty).
        var stage = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        stage.Children.Add(BuildBotTimeline());
        Grid.SetColumn(_screen, 1); stage.Children.Add(_screen);
        var holding = BuildChatScreenHolding(); Grid.SetColumn(holding, 1); stage.Children.Add(holding);
        var splash = BuildSplash(); Grid.SetColumn(splash, 1); stage.Children.Add(splash);
        var recordings = BuildTimelineStrip();
        var stageAndRecordings = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), ClipToBounds = true };
        stageAndRecordings.Children.Add(stage);
        Grid.SetRow(recordings, 1); stageAndRecordings.Children.Add(recordings);
        Grid.SetRow(stageAndRecordings, 1); desktop.Children.Add(stageAndRecordings);
        _desktopStage = stageAndRecordings;
        var controls = new StackPanel { Spacing = 10, Margin = new Thickness(12) };
        var toolbar = BuildDesktopToolbar(compact);
        if (compact)
        {
            // Typing comes first on a phone: the desktop view gets no on-screen keyboard of its own.
            controls.Margin = new Thickness(8);
            controls.Spacing = 6;
            controls.Children.Add(_guestKeys);
            _hint.Text = Loc.Text("Tap to click · hold to right-click · drag to scroll");
            // The composer must leave the Send button on screen above the keyboard.
            _prompt.MinHeight = 48;
            _prompt.MaxHeight = 110;
        }
        controls.Children.Add(toolbar);
        controls.Children.Add(_hint);
        // The hint only speaks when there's something to say (paused, frozen, drawing, waiting).
        _hint.IsVisible = !string.IsNullOrEmpty(_hint.Text);
        _hint.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) _hint.IsVisible = !string.IsNullOrEmpty(e.NewValue as string); };
        Grid.SetRow(controls, 2); desktop.Children.Add(controls);
        _timelinePanel = recordings; _bottomControls = controls;
        ApplyBottomPanel();
        Control desktopCard = Card(desktop);
        if (compact)
        {
            // The guest screen keeps its 1280 × 800 shape at full width; the card scrolls if the
            // controls need more room than is left.
            desktop.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
            desktop.SizeChanged += (_, e) => _screen.Height = Math.Max(120, e.NewSize.Width * _screen.GuestSize.Height / _screen.GuestSize.Width);
            desktopHeader.Margin = new Thickness(10, 6);
            desktopCard = new ScrollViewer { Content = desktopCard, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }
        body.Children.Add(desktopCard);
        var splitter = new GridSplitter { Width = 4, ResizeDirection = GridResizeDirection.Columns, Background = Brush("#2A3853") }; Grid.SetColumn(splitter, 1); body.Children.Add(splitter);
        var chat = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var chatHeader = new DockPanel { Margin = new Thickness(14, 10, 10, 8) };
        var chatActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        // Empties this chat (after asking) and starts it again; the chat list keeps it.
        var clearChat = new Button();
        clearChat.Click += (_, _) =>
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: Clear chat clicked for chat {_chatStore?.ActiveId}");
            ConfirmClearChat();
        };
        AddChatHeaderLook(clearChat, UiIcons.ClearChat, Loc.Text("Clear"), Loc.Text("Clear this chat: its messages and what the bot remembers of it. The chat stays in the list."));
        // The issue report: this chat's request, screenshots, recordings and steps, as one page to share.
        var report = new Button();
        report.Click += async (_, _) =>
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: Export report clicked for chat {_chatStore?.ActiveId}");
            await ExportReportAsync();
        };
        AddChatHeaderLook(report, UiIcons.Report, Loc.Text("Export report"), Loc.Text("Make a report of this chat to share: what was asked, each screenshot and recording with why, and the steps taken"));
        chatActions.Children.Add(clearChat); chatActions.Children.Add(report);
        if (!compact && _platform.SupportsDetachedChat)
            chatActions.Children.Add(BuildPopChatButton());
        DockPanel.SetDock(chatActions, Dock.Right); chatHeader.Children.Add(chatActions);
        var title = new StackPanel { Spacing = 3 };
        _chatTitle = new TextBlock { Text = Loc.Text("Testing chat"), FontWeight = FontWeight.SemiBold };
        title.Children.Add(_chatTitle);
        _modelLabel.Text = _preview ? Loc.Text("Preview · AI disabled") : _settings.Model;
        title.Children.Add(_modelLabel);
        var dragChat = new Border { Background = Brushes.Transparent, Child = title };
        chatHeader.Children.Add(dragChat);
        var chatHeading = new StackPanel();
        var titleBar = BuildChatTitleBar();
        if (!compact) chatHeading.Children.Add(titleBar);
        chatHeading.Children.Add(chatHeader);
        var toggles = BuildChatVisibilityToggles();
        if (!compact)
        {
            // Layout on the left, what the chat shows on the right, in one rounded bar.
            var chatToolbar = new DockPanel();
            DockPanel.SetDock(toggles, Dock.Right); chatToolbar.Children.Add(toggles);
            chatToolbar.Children.Add(BuildChatLayoutToolbar(titleBar));
            var toolbarBar = UiKit.Bar(chatToolbar);
            toolbarBar.Margin = new Thickness(10, 0, 10, 10);
            chatHeading.Children.Add(toolbarBar);
        }
        else
        {
            toggles.Margin = new Thickness(12, 0, 12, 8);
            chatHeading.Children.Add(toggles);
        }
        if (!compact && _platform.SupportsDetachedChat)
        {
            _chatAlertReason = new TextBlock
            {
                Margin = new Thickness(14, 0, 14, 8), Foreground = Brush("#FBBF24"),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = false
            };
            chatHeading.Children.Add(_chatAlertReason);
        }
        // Every header button is quiet, lit when on; labels join the icons when the chat is wide enough.
        UiKit.QuietButtons(chatHeading);
        chatHeading.SizeChanged += (_, e) => FitChatHeader(e.NewSize.Width);
        chat.Children.Add(chatHeading);
        _scroll = new ScrollViewer { Content = _messages, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var transcript = BuildTranscriptWithNavigation(_scroll);
        // The active goal sits above the messages, in view however far the transcript scrolls.
        var goalBar = BuildGoalBar();
        DockPanel.SetDock(goalBar, Dock.Top);
        var transcriptArea = new DockPanel { Children = { goalBar, transcript } };
        Grid.SetRow(transcriptArea, 1); chat.Children.Add(transcriptArea);
        var composer = new StackPanel { Spacing = 8 };
        _miniChatActivity.Margin = new Thickness(12, 8, 12, 0);
        _miniChatActivity.IsVisible = false;
        composer.Children.Add(_miniChatActivity);
        var preferenceRow = new WrapPanel { Margin = new Thickness(12, 10, 12, 0), ItemSpacing = 6, LineSpacing = 4 };
        var safeMode = BuildSafeModeSwitch();
        var verbosityLabel = new TextBlock { Text = Loc.Text("Verbosity"), FontSize = 12, Foreground = Brush("#A9B5CC"), VerticalAlignment = VerticalAlignment.Center };
        preferenceRow.SizeChanged += (_, e) => verbosityLabel.IsVisible = e.NewSize.Width >= 400;
        SelectVerbosity(_settings.Verbosity);
        _verbosity.AttachedToVisualTree += (_, _) =>
        {
            _settings.VerbosityChanged += RefreshVerbosity;
            RefreshVerbosity();
        };
        _verbosity.DetachedFromVisualTree += (_, _) => _settings.VerbosityChanged -= RefreshVerbosity;
        _verbosity.Margin = new Thickness(0); _thinking.Margin = new Thickness(0);
        safeMode.Height = _verbosity.Height = _thinking.Height = 32;
        safeMode.MinWidth = _verbosity.MinWidth = compact ? 90 : 100;
        _thinking.MinWidth = compact ? 94 : 100;
        ToolTip.SetTip(_verbosity, Loc.Text("Human keeps the detailed reply in chat and speaks a short summary. Terse, normal and verbose set the written reply length."));
        UpdateThinkingButton();
        _verbosity.SelectionChanged += (_, _) =>
        {
            if (_verbosity.SelectedItem is not UiKit.Choice { Id: var level } ||
                level == ReplyVerbosity.Display(_settings.Verbosity)) return;
            _settings.Verbosity = level;
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: verbosity set to {_settings.Verbosity}");
            SaveChatPreferences();
        };
        void RefreshVerbosity() => SelectVerbosity(_settings.Verbosity);
        _thinking.Click += (_, _) =>
        {
            _settings.ReasoningEffort = ReasoningEffortSettings.Next(_settings.EffectiveThinkingEffort, _settings.ThinkingLevels);
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: effort button clicked, now {_settings.ReasoningEffort ?? "auto"}");
            UpdateThinkingButton(); SaveChatPreferences();
        };
        var verbosity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { verbosityLabel, _verbosity } };
        preferenceRow.Children.Add(verbosity);
        preferenceRow.Children.Add(_thinking);
        preferenceRow.Children.Add(safeMode);
        // Match Automaton dev's labelled indeterminate progress bar above the composer.
        _busy.Children.Add(new TextBlock { Text = Loc.Text("AI Busy"), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brush("#4F8CFF"), VerticalAlignment = VerticalAlignment.Center });
        var progress = new ProgressBar { IsIndeterminate = true, Height = 8, MinWidth = 20, MaxWidth = 90, Foreground = Brush("#4F8CFF"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(progress, 1); _busy.Children.Add(progress);
        _busy.Width = 132;
        preferenceRow.Children.Add(_busy);
        composer.Children.Add(preferenceRow);
        composer.Children.Add(_attachmentPreview);
        composer.Children.Add(_fileChips);
        composer.Children.Add(_taskStrip);
        composer.Children.Add(_queueStrip);
        composer.Children.Add(_suggestionChip);
        composer.Children.Add(_commandMenu);
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" }) _prompt.Resources[key] = Brush("#182235");
        composer.Children.Add(new Border { Background = Brush("#182235"), BorderBrush = Brush("#415271"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(12, 0), Child = _prompt });
        var actions = new DockPanel { Margin = new Thickness(12, 0, 12, 12) };
        var sendActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        sendActions.Children.Add(BuildContextRing());
        // Talk instead of typing: the words go into the box, to check before sending.
        if (Voice != null)
        {
            sendActions.Children.Add(MicButton(InsertSpoken, Loc.Text("Talk instead of typing: press, speak, and it stops when you pause")));
            // Live voice: a hands-free conversation with the chat.
            sendActions.Children.Add(LiveButton("chat", SendSpoken));
        }
        sendActions.Children.Add(_attachFiles); sendActions.Children.Add(_stop); sendActions.Children.Add(_send);
        _stop.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(sendActions, Dock.Right); actions.Children.Add(sendActions);
        var inputOptions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        inputOptions.SizeChanged += (_, _) => FitComposerHint();
        _multiline.IsChecked = _settings.MultilineInput; ApplyMultilineMode();
        UiKit.Look(_multiline, UiIcons.Multiline, Loc.Text("Multiline"), iconOnly: true, tip: Loc.Text("Multiline: Enter starts a new line; Send, Ctrl+Enter or Ctrl+S sends."));
        _multiline.IsCheckedChanged += (_, _) => { _settings.MultilineInput = _multiline.IsChecked == true; System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: multiline set to {_settings.MultilineInput}"); ApplyMultilineMode(); SaveChatPreferences(); };
        Grid.SetColumn(_composerHint, 1); inputOptions.Children.Add(_multiline); inputOptions.Children.Add(_composerHint); actions.Children.Add(inputOptions);
        // The row's own buttons (multiline, context, attach) are quiet; Stop and Send carry their own looks.
        UiKit.QuietButtons(actions);
        composer.Children.Add(actions);
        var composerBorder = new Border { Background = Brush("#0F172A"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(0, 1, 0, 0), Child = composer };
        Grid.SetRow(composerBorder, 2); chat.Children.Add(composerBorder);
        var chatLayer = new Grid(); chatLayer.Children.Add(chat);
        var resizeChat = new Thumb { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Cursor = new Cursor(StandardCursorType.BottomRightCorner), Background = Brush("#415271"), IsVisible = false };
        resizeChat.Template = new FuncControlTemplate<Thumb>((_, _) => new Border { Background = Brushes.Transparent, Child = new TextBlock { Text = "◢", Foreground = Brush("#A9B5CC"), FontSize = 16, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom } });
        ToolTip.SetTip(resizeChat, Loc.Text("Resize floating chat")); chatLayer.Children.Add(resizeChat);
        var chatCard = Card(chatLayer);
        EnableAttachmentDrop(chatCard);
        if (_platform.PreferCompactLayout)
        {
            // A phone shows one pane at a time: the desktop or the chat, a tab apart.
            body.Children.Clear();
            root.Margin = new Thickness(8);
            var tabs = new TabControl();
            tabs.Items.Add(new TabItem { Header = Loc.Text("Chats"), Content = BuildChatList() });
            tabs.Items.Add(new TabItem { Header = Loc.Text("Desktop"), Content = desktopCard });
            // Pinned to the tab's width and height; without this the tab measures the chat at its
            // widest message and clips both edges. The chat scrolls inside, so nothing is lost.
            tabs.Items.Add(new TabItem
            {
                Header = Loc.Text("Chat"),
                Content = new ScrollViewer { Content = chatCard, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }
            });
            chat.MinWidth = 0;
            Grid.SetRow(tabs, 1);
            root.Children.Add(tabs);
        }
        else
        {
            var chatFrame = BuildChatFrame(chatCard);
            Grid.SetColumn(chatFrame, 2); body.Children.Add(chatFrame); root.Children.Add(body);
            AddChatSidebar(root, body);
            InitializeChatLayout(body, desktopCard, chatFrame, splitter, resizeChat);
            // Floating windows (the calendar) sit over the whole workspace below the header, above the chat.
            Grid.SetRow(_floatLayer, 1); Grid.SetColumnSpan(_floatLayer, Math.Max(1, root.ColumnDefinitions.Count)); root.Children.Add(_floatLayer);
        }
        _workspace = root; Content = root; ApplyDesktopFullscreen();
        WorkspaceShown?.Invoke();

        _pause.Click += async (_, _) => { System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: Pause AI clicked, paused={_pauseReady}"); if (_pauseReady) ResumeDesktop(); else await PauseDesktopAsync(); };
        _freeze.Click += async (_, _) => { System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: Freeze clicked, frozen={_frozen}"); if (_frozen) SetScreenFrozen(false); else await PauseDesktopAsync(freeze: true); };
        ToolTip.SetTip(_freeze, Loc.Text("Pause AI and freeze a frame for annotation. Unfreeze keeps AI paused and restores the live view."));
        _draw.IsCheckedChanged += (_, _) => { System.Diagnostics.Trace.WriteLine($"PersonaBotView.ShowWorkspace: Draw set to {_draw.IsChecked == true}"); _pendingHover = null; _screen.Annotating = _draw.IsChecked == true; UpdateDesktopHint(); };
        _attach.Click += (_, _) => { System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWorkspace: Attach screenshot clicked"); StageScreenshot(); };
        // Movements go to the machine as they happen (the newest one, while the last is still being sent), so its
        // cursor follows smoothly; the timer below only catches a move that arrived while other input was busy.
        _screen.GuestHover += point => { if (_pointerGesture != null) _pointerGesture.Writer.TryWrite(point); else { _pendingHover = point; _ = PumpHoverAsync(); } };
        _screen.GuestPointerPressed += async (point, button) => await BeginPointerAsync(point, button);
        _screen.GuestPointerReleased += () => _pointerGesture?.Writer.TryComplete();
        _hoverTimer.Tick += async (_, _) =>
        {
            if (_pendingHover is not { } point || _manualInput.CurrentCount == 0 || _pausePending || _screen.Annotating || _closing) return;
            _pendingHover = null; await ManualAsync(c => c.MoveTo(point), hover: true);
        };
        _hoverTimer.Start();
        _screen.GuestClick += async (point, button, count) => { _pendingHover = null; await ManualAsync(c => c.Click(point, button, count)); };
        _screen.GuestScroll += async (point, notches) => await ManualAsync(c => c.Scroll(point, notches));
        _screen.GuestModifiedScroll += async (point, notches, horizontal, modifiers) => await ManualAsync(c => c.Scroll(point, notches, horizontal, modifiers));
        _screen.TextInput += async (_, e) => { if (e.Text is { } text && !_screen.Annotating) await ManualAsync(c => c.TypeText(text)); };
        _screen.KeyDown += async (_, e) =>
        {
            if (_screen.Annotating || e.Key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control && await PasteDesktopFilesAsync()) { e.Handled = true; return; }
            var special = e.Key is Key.Return or Key.Escape or Key.Back or Key.Delete or Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageDown or Key.PageUp;
            if (!special && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
            var key = e.Key switch { Key.Return => "enter", Key.Escape => "esc", Key.Back => "backspace", Key.PageDown => "pagedown", Key.PageUp => "pageup", _ => e.Key.ToString().ToLowerInvariant() };
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) key = "ctrl+" + key;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) key = "alt+" + key;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) key = "shift+" + key;
            e.Handled = true; await ManualAsync(c => c.PressKeys(key));
        };
        _guestKeys.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter)
            {
                return;
            }
            e.Handled = true;
            var text = _guestKeys.Text ?? "";
            _guestKeys.Text = "";
            await ManualAsync(c =>
            {
                if (text.Length > 0)
                {
                    c.TypeText(text);
                }
                c.PressKeys("enter");
            });
        };
        _prompt.KeyDown += async (_, e) => { if (ComposerInput.ShouldSend(_multiline.IsChecked == true, e.Key, e.KeyModifiers)) { e.Handled = true; await SendAsync(); } };
        System.Diagnostics.Trace.WriteLine("PersonaBotView.ShowWorkspace exit: workspace built and wired");
    }

    private void ApplyMultilineMode()
    {
        var multiline = _multiline.IsChecked == true;
        _prompt.AcceptsReturn = multiline;
        _prompt.MinHeight = multiline ? (_platform.PreferCompactLayout ? 64 : 86) : 48;
        ApplyComposerHint();
    }

    private async Task PauseDesktopAsync(bool freeze = false)
    {
        if (_chat == null || _pausePending)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.PauseDesktopAsync: skipped (chat={_chat != null}, pause pending={_pausePending})");
            return;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.PauseDesktopAsync enter: freeze={freeze}, already paused={_pauseReady}, run active={_run != null}");
        if (freeze) SetScreenFrozen(true);
        if (_pauseReady)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.PauseDesktopAsync exit: AI was already paused");
            return;
        }
        _pausePending = true; _pause.IsEnabled = false; _freeze.IsEnabled = false;
        var goalRun = _current;
        NotifyRunChanged(goalRun);
        _pendingHover = null;
        _pauseCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _desktopState.Text = Loc.Text("PAUSING AI"); _desktopState.Foreground = Brush("#FBBF24");
        _hint.Text = Loc.Text("Waiting for the current AI action to finish. Desktop input will remain available.");
        try
        {
            await _chat.Control.PauseAsync(_lifetime.Token);
            _pauseReady = true; _attach.IsEnabled = _frozen;
            UpdateBusyIndicator();
            RefreshGoalBar();
            _desktopState.Text = _frozen ? Loc.Text("FROZEN") : Loc.Text("AI PAUSED · LIVE"); UpdateToolbarLooks();
            UpdateDesktopHint();
            UpdateSendEnabled();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.PauseDesktopAsync: AI paused, frozen={_frozen}");
        }
        catch (OperationCanceledException) { System.Diagnostics.Trace.WriteLine("PersonaBotView.PauseDesktopAsync: cancelled"); }
        finally
        {
            _pausePending = false; _pause.IsEnabled = _freeze.IsEnabled = !_lifetime.IsCancellationRequested; _pauseCompletion.TrySetResult();
            NotifyRunChanged(goalRun);
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.PauseDesktopAsync exit: paused={_pauseReady}");
        }
    }

    private void SetScreenFrozen(bool frozen)
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.SetScreenFrozen enter: {_frozen} -> {frozen}, AI paused={_pauseReady}, annotations={_screen.HasAnnotations}");
        if (!frozen)
        {
            // A drawing made on the frozen frame goes with the next message; the pen stays as it was (it draws live too).
            if (_screen.HasAnnotations) SetAttachment(_screen.ExportAnnotatedPng());
            _screen.ClearAnnotations();
        }
        _frozen = frozen;
        if (!frozen) RestoreLiveDisplayFrame();
        // A frozen view doesn't follow the bot: its screen may have started meanwhile.
        if (!frozen && _holdingChatScreen) ShowCurrentChatScreen();
        UpdateToolbarLooks();
        _attach.IsEnabled = frozen && _pauseReady;
        _desktopState.Text = frozen ? Loc.Text("FROZEN") : _pauseReady ? Loc.Text("AI PAUSED · LIVE") : Loc.TextFor("desktop state", "LIVE");
        _desktopState.Foreground = Brush(_pauseReady || frozen ? "#FBBF24" : "#34D399");
        UpdateDesktopHint();
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.SetScreenFrozen exit: state {_desktopState.Text}");
    }

    private void UpdateDesktopHint() => _hint.Text = _screen.Annotating
        ? Loc.Text("Drawing: circle or point at something to show the bot. It goes with your next message.")
        : _frozen ? Loc.Text("Frozen frame · unfreeze to see your desktop interactions. AI stays paused.")
        : _pauseReady ? Loc.Text("AI paused · desktop is live. Hover, click, scroll or type; resume AI when ready.")
        : "";

    private void ResumeDesktop()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.ResumeDesktop enter: paused={_pauseReady}, frozen={_frozen}, annotations={_screen.HasAnnotations}, run active={_run != null}");
        // Leaving a pause or freeze: a drawing made there goes with the message. Drawing on the live desktop (the pen,
        // or Guide Me's) carries on untouched.
        if (_pauseReady || _frozen)
        {
            if (_screen.HasAnnotations) StageScreenshot();
            _draw.IsChecked = false; _screen.Annotating = false;
            _screen.ClearAnnotations();
        }
        _frozen = false; _pauseReady = false;
        RefreshGoalBar();
        RestoreLiveDisplayFrame();
        // A frozen view doesn't follow the bot: its screen may have started meanwhile.
        if (_holdingChatScreen) ShowCurrentChatScreen();
        _attach.IsEnabled = false; UpdateToolbarLooks();
        _desktopState.Text = Loc.TextFor("desktop state", "LIVE"); _desktopState.Foreground = Brush("#34D399");
        UpdateDesktopHint();
        if (_computer != null) _screen.SetAiPointer(_computer.GetCursorPosition());
        _chat?.Control.Resume(); UpdateSendEnabled();
        UpdateBusyIndicator();
        NotifyRunChanged(_current);
        System.Diagnostics.Trace.WriteLine("PersonaBotView.ResumeDesktop exit: live, AI resumed");
    }

    private void UpdateBusyIndicator() => _busy.IsVisible = _run != null && !_pauseReady;

    private void UpdateThinkingButton()
    {
        var effort = _settings.EffectiveThinkingEffort;
        var color = effort switch { "low" => "#34D399", "medium" => "#FBBF24", "high" => "#F87171", "xhigh" or "max" => "#4F8CFF", _ => UiKit.Muted };
        // The level's colour is a dot beside the label, so the button keeps the look of the ones around it.
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        content.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = Brush(color), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = Loc.Format("Effort {0}", (effort == "none" ? Loc.TextFor("thinking effort", "off") : effort ?? Loc.TextFor("thinking effort", "auto"))), VerticalAlignment = VerticalAlignment.Center });
        _thinking.Content = content;
        _thinking.IsEnabled = _settings.ThinkingLevels.Count > 0;
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.UpdateThinkingButton: effort {effort ?? "auto"}");
        ToolTip.SetTip(_thinking, _thinking.IsEnabled
            ? Loc.Format("Thinking effort: {0}. Click to cycle {1}. Applies to the next model request. Right-click to reset to auto.", (effort ?? Loc.TextFor("thinking effort", "provider default")), string.Join(", ", _settings.ThinkingLevels))
            : Loc.TextFor("thinking effort", "provider default"));
        if (_thinking.ContextMenu == null)
        {
            var reset = UiKit.MenuEntry(Loc.Text("Use the provider's default (auto)"), UiIcons.Restart, () => { System.Diagnostics.Trace.WriteLine("PersonaBotView.UpdateThinkingButton: effort reset to auto"); _settings.ReasoningEffort = null; UpdateThinkingButton(); SaveChatPreferences(); });
            _thinking.ContextMenu = new ContextMenu { ItemsSource = new[] { reset } };
        }
    }

    private void SaveChatPreferences()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.SaveChatPreferences: preview={_preview}");
        try { if (!_preview) _settings.Save(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.SaveChatPreferences: could not save: {ex.Message}"); SetStatus(Loc.Format("Chat preferences apply now but could not be saved: {0}", ex.Message)); }
    }

    private bool _hoverPumping;

    /// <summary>Sends the newest pointer movement, then any that arrived meanwhile, one at a time and never queued up.</summary>
    private async Task PumpHoverAsync()
    {
        if (_hoverPumping) return;
        _hoverPumping = true;
        try
        {
            while (_pendingHover is { } point && _manualInput.CurrentCount > 0 && !_pausePending && !_screen.Annotating && !_closing)
            {
                _pendingHover = null;
                await ManualAsync(c => c.MoveTo(point), hover: true);
            }
        }
        finally
        {
            _hoverPumping = false;
        }
    }

    private async Task ManualAsync(Action<GuestComputer> action, bool hover = false)
    {
        if (_humanComputer is not { } computer || _screen.Annotating || _closing) return;
        if (!PersonCanUseDesktop) { if (!hover) NudgeTakeControl(); return; }
        var chat = _chat;
        if (hover) { if (!await _manualInput.WaitAsync(0)) return; }
        else await _manualInput.WaitAsync();
        try
        {
            if (_pausePending && _pauseCompletion != null) await _pauseCompletion.Task;
            Task Execute()
            {
                if (_closing || !PersonCanUseDesktop || !ReferenceEquals(computer, _humanComputer) || !ReferenceEquals(chat, _chat))
                    return Task.CompletedTask;
                return Task.Run(() => action(computer), _lifetime.Token);
            }
            if (chat != null) await chat.Control.OperatorActAsync(Execute, _lifetime.Token);
            else await Execute();
            if (!hover) chat?.NotifyOperatorInteraction();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.ManualAsync: the person's input failed (hover={hover}): {ex.Message}"); SetStatus(Loc.Format("Guest input: {0}", ex.Message)); }
        finally
        {
            _manualInput.Release();
        }
    }

    private void StageScreenshot()
    {
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.StageScreenshot enter: annotations={_screen.HasAnnotations}");
        try
        {
            SetAttachment(_screen.ExportAnnotatedPng());
            _prompt.Focus();
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.StageScreenshot exit: attached {_attachment?.Length ?? 0} bytes");
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.StageScreenshot: failed: {ex}"); SetStatus(ex.Message); }
    }
    private void SetAttachment(byte[] image, string? label = null)
    {
            label ??= Loc.Text("Frozen screenshot attached");
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.SetAttachment: {image.Length} bytes, label '{label}'");
            ClearAttachment(); _attachment = image;
            _attachmentPreview.Children.Clear();
            _attachmentPreview.Children.Add(new Image { Source = new Bitmap(new MemoryStream(_attachment)), Height = _platform.PreferCompactLayout ? 48 : 100, HorizontalAlignment = HorizontalAlignment.Left });
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(Button(Loc.Text("Remove"), () => { System.Diagnostics.Trace.WriteLine("PersonaBotView.SetAttachment: Remove clicked"); ClearAttachment(); _screen.ClearAnnotations(); }, ButtonKind.Danger)); _attachmentPreview.Children.Add(line); _attachmentPreview.IsVisible = true;
    }
    private void ClearAttachment()
    {
        foreach (var image in _attachmentPreview.Children.OfType<Image>()) (image.Source as Bitmap)?.Dispose();
        _attachment = null; _attachmentPreview.Children.Clear(); _attachmentPreview.IsVisible = false;
    }
    private void AddMessage(string role, string text)
    {
        var generation = _chatGeneration;
        Dispatcher.UIThread.Post(() => { if (generation == _chatGeneration) AppendMessage(role, text); });
    }
    /// <summary>A chat role as the person reads it. The roles themselves are saved in the transcript, so they stay English.</summary>
    private string RoleLabel(string role) => role switch
    {
        "PersonaBot" => BotName,
        "You" => Loc.Text("You"),
        "Error" => Loc.Text("Error"),
        "Tool" => Loc.Text("Tool"),
        "Result" => Loc.Text("Result"),
        "Thinking" => Loc.Text("Thinking"),
        "Context" => Loc.Text("Context"),
        "Setup" => Loc.Text("Setup"),
        "Startup needs attention" => Loc.Text("Startup needs attention"),
        _ => role
    };

    private void AppendMessage(string role, string text, byte[]? image = null, DateTimeOffset? time = null, bool fromRun = false)
    {
        var timestamp = time ?? DateTimeOffset.Now;
        _entries.Add(new TranscriptEntry(role, text, image, timestamp));
        var wasAtEnd = _scroll == null || _scroll.Offset.Y >= _scroll.Extent.Height - _scroll.Viewport.Height - 60;
        var panel = new StackPanel { Spacing = 8 };
        var header = new TextBlock { Text = RoleLabel(role) + "   ·   " + timestamp.ToLocalTime().ToString("HH:mm"), FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brush("#D7E0F0"), VerticalAlignment = VerticalAlignment.Center };
        if (role == "PersonaBot" && Voice != null)
        {
            // The bot's replies can be read aloud.
            var heading = new DockPanel();
            var readAloud = ReadAloudButton(text);
            readAloud.Margin = new Thickness(0, -4, -6, -4);
            DockPanel.SetDock(readAloud, Dock.Right);
            heading.Children.Add(readAloud);
            heading.Children.Add(header);
            panel.Children.Add(heading);
        }
        else panel.Children.Add(header);
        if (role is "Tool" or "Result")
            panel.Children.Add(new Expander { Header = role == "Tool" ? text : Loc.Text("Tool result"), IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 } });
        else if (role == "Thinking")
            panel.Children.Add(new Expander { Header = ActivityText.FromReply(text) ?? Loc.Text("Thinking"), IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#D8CCFF") } });
        else panel.Children.Add(new MarkdownText { Text = text, FontSize = 14, Foreground = Brush("#F3F7FF") });
        if (image != null) panel.Children.Add(new Image { Source = new Bitmap(new MemoryStream(image)), MaxHeight = 200, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left });
        // Tagged with its role: the ↑/↓ arrows find your messages, and the Thinking / Tool calls boxes hide theirs.
        _messages.Children.Add(new Border { Tag = role, IsVisible = IsShown(role), Background = Brush(role switch { "You" => "#2C5EE8", "Tool" or "Result" => "#17382E", "Thinking" => "#221A3D", "Error" => "#4A1F28", _ => "#1B263B" }), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(1), Padding = new Thickness(14, 10), Child = panel });
        if (wasAtEnd || role == "You") Dispatcher.UIThread.Post(() => _scroll?.ScrollToEnd(), DispatcherPriority.Loaded);
        // Minimised to the bot: new replies (not a reopened chat's history) pop up beside it.
        if (time == null && role is "PersonaBot" or "Error") ShowSpeech(role, text);
        if (time == null) NoteGuideSaid(role, text);
        // New replies are read aloud when that's turned on (Guide Me speaks its own).
        // In Live voice they always are: it's a spoken conversation.
        if (time == null && role == "PersonaBot" && !_guiding && !(fromRun && UsesHumanSpeech))
            SpeakChatReply(text);
    }

    private void SpeakChatReply(string text)
    {
        if (VoicePreferences.ReadReplies) SayReply(text, interrupt: false, "a reply", InsertSpoken);
        else if (_live is { Where: "chat" } live)
            SayReply(text, interrupt: false, "a reply", InsertSpoken, pendingStop: live.Stop.Token);
    }
    /// <summary>
    /// The composer's Send: idle, it starts an instruction; while the AI runs it queues the message
    /// (PersonaBotView.Queue.cs); while the AI is paused it hands the message to the running
    /// instruction as guidance, with any annotated screenshot.
    /// </summary>
    private async Task SendAsync(bool fromLiveVoice = false)
    {
        if (ComposerCommands.Parse(_prompt.Text) is { } command)
        {
            if (!ComposerReady) return;
            _prompt.Text = "";
            await RunComposerCommandAsync(command.Command, command.Argument);
            return;
        }
        if (_chat == null || !ComposerReady || _pausePending)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.SendAsync: not sent (composer ready={ComposerReady}, pause pending={_pausePending})");
            return;
        }
        if (string.IsNullOrWhiteSpace(_prompt.Text) && _attachment == null && _files.Count == 0 && !_screen.HasAnnotations)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.SendAsync: nothing to send");
            return;
        }
        if (_chatStore is { } store && _chat is { Guide: false } && _attachment == null && _files.Count == 0 && !_screen.HasAnnotations &&
            ComposerCommands.TryParseGoalResumeRequest(_prompt.Text, out var bare) &&
            (_run == null || _current?.GoalId != null) &&
            await RunGoalCommandAsync(ComposerCommand.ResumeGoal, store, _prompt.Text!.Trim(), bare))
            return;
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.SendAsync enter: chat {_chatStore?.ActiveId}, {_prompt.Text?.Length ?? 0} chars, screenshot={_attachment != null}, files={_files.Count}, run active={_run != null}, paused={_pauseReady}");
        ClearSuggestion("a message was sent");
        // A drawing (live or on a frozen frame) goes with the message: as a screenshot with the ink, and in words with
        // exact positions, as the bot's own screenshots never show the person's ink.
        var drawing = _screen.HasAnnotations ? TakeNewDrawing() : null;
        if (_screen.HasAnnotations) StageScreenshot();
        if (drawing != null) _chat.QueueInstruction(drawing);
        _drawingSent = null;
        _screen.ClearAiMarks();
        var image = _attachment;
        var files = TakeFiles();
        var text = !string.IsNullOrWhiteSpace(_prompt.Text) ? ComposerCommands.MessageText(_prompt.Text)!
            : image != null ? Loc.Text("Please review the marked area in this screenshot.") : Loc.Text("Please look at the attached file(s).");
        _prompt.Text = ""; ClearAttachment();
        _screen.ClearAnnotations();
        if (_run != null && _pauseReady)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.SendAsync: AI paused, message and {files.Count} file(s) passed to the running instruction");
            AppendMessage("You", WithFileNames(text, files), image ?? FirstImage(files));
            try
            {
                var (aiText, images) = files.Count == 0 || _vm == null ? (text, []) : await GuestAttachments.MaterializeAsync(_vm.Shell, files, text, SetStatus, _lifetime.Token, _chat.Account);
                _chat.QueueInstruction(aiText, image, images);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.SendAsync: guidance could not be passed on: {ex.Message}"); AddMessage("Error", ex.Message); }
            ResumeDesktop();
            System.Diagnostics.Trace.WriteLine("PersonaBotView.SendAsync exit: guidance handed to the running instruction");
            return;
        }
        if (_run != null)
        {
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.SendAsync: AI busy, message queued with {files.Count} file(s)");
            _queue.Enqueue(text, image, files);
            return;
        }
        await StartRunAsync(text, image, files, fromVoice: fromLiveVoice);
        System.Diagnostics.Trace.WriteLine("PersonaBotView.SendAsync exit: instruction run finished");
    }

    /// <summary>Runs one instruction (typed or from the queue), then lets the queue continue.</summary>
    private async Task StartRunAsync(string text, byte[]? image, IReadOnlyList<Automaton.Core.Models.ChatAttachment>? files = null,
        string? goalId = null, Action<BookingOutcome, string?>? ended = null, bool fromVoice = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (_chat == null)
        {
            System.Diagnostics.Trace.WriteLine("PersonaBotView.StartRunAsync: no chat open, nothing run");
            ended?.Invoke(BookingOutcome.Failed, Loc.Text("No chat was open."));
            return;
        }
        System.Diagnostics.Trace.WriteLine($"PersonaBotView.StartRunAsync enter: {text.Length} chars, image={image != null}, files={files?.Count ?? 0}, queued={_queue.Count}");
        AppendMessage("You", WithFileNames(text, files), image ?? FirstImage(files));
        ResumeDesktop();
        _queueHeld = false;
        // The run is its own: it may carry on in the background if the person switches away (PersonaBotView.Background.cs).
        var chat = _chat;
        var chatId = _chatStore?.ActiveId ?? chat.ChatId ?? "";
        var run = new ChatRun(_persona, _chatStore!, chatId, _chatStore?.Chats.FirstOrDefault(c => c.Id == chatId)?.Title ?? text,
            chat, CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)) { GoalId = goalId };
        // The calendar already records scheduled runs, including failures before a chat opens.
        var activityId = ended == null ? StartActivityLog(run, text) : null;
        FollowActivity(run);
        var emit = RunEmitter(run);
        _current = run;
        _run = run.Cancel;
        _runFinished = run.Finished;
        NotifyRunChanged(run);
        _pendingHover = null;
        UpdateBusyIndicator();
        _stop.IsEnabled = true; UpdateSendEnabled();
        ClearSuggestion("the bot is working");
        var replied = false;
        var cancelled = false;
        string? failure = null;
        try
        {
            // Attached files land on the testing computer before the AI sees the message (GuestAttachments).
            var (aiText, images) = files is not { Count: > 0 } || _vm == null ? (text, new List<Automaton.Core.Models.ChatAttachment>())
                : await GuestAttachments.MaterializeAsync(_vm.Shell, files, text, SetStatus, run.Cancel.Token, chat.Account);
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.StartRunAsync: running chat {chatId} as {run.Persona.Id}, {images.Count} attachment(s) on the guest");
            var localTools = Environment.GetEnvironmentVariable("PERSONABOT_LOCAL_DEMO") == "1" &&
                !_guiding && !run.InBackground && !fromVoice && goalId == null && ended == null &&
                image == null && files is not { Count: > 0 } && _tools?.NumberedDecoder != null ? _tools : null;
            var (desktop, message) = localTools != null ? GuestTools.LocalDesktopMessage(text) : (false, aiText);
            if (localTools != null && desktop)
            {
                var result = await Task.Run(() => localTools.RunLocalDesktopAsync(message, run.Cancel.Token,
                    line => emit("PersonaBot", line)));
                var summary = $"Local desktop · {result.Status} in {result.ElapsedMs / 1000:F2} s";
                chat.RememberLocalTurn(message, result.Answer ?? summary);
                emit("PersonaBot", summary);
            }
            else if (localTools != null && message.Length == 0)
                emit("PersonaBot", "Enter a desktop task or a chat message.");
            else if (localTools != null && !text.TrimStart().StartsWith("chat:", StringComparison.OrdinalIgnoreCase))
                emit("PersonaBot", await chat.ReplyToLocalMessageAsync(message, run.Cancel.Token));
            else await Task.Run(() => chat.RunAsync(message, emit, run.Cancel.Token, image, images, goalId, fromVoice));
            replied = true;
            if (UsesHumanSpeech && !run.InBackground && !_guiding)
            {
                // The run's messages are posted to the dispatcher. Speak only the latest reply once they have arrived.
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!run.InBackground && !_guiding && run.Generation == _chatGeneration &&
                        !run.Cancel.IsCancellationRequested && run.LastReply is { } reply)
                        SpeakChatReply(reply);
                }, DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            // Stop is the person's decision; a run cut short by closing or by a new message is only interrupted.
            if (!_lifetime.IsCancellationRequested && !_immediatePending && !_closing)
                foreach (var stopped in chat.RunGoalIds) ChatGoals.EndRun(stopped, GoalRunState.Stopped, Loc.Text("You stopped this run."));
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.StartRunAsync: stopped (immediate message pending={_immediatePending}, in the background={run.InBackground})");
            if (run.InBackground) emit("PersonaBot", Loc.Text("Stopped."));
            else
            {
                if (!_immediatePending) emit("PersonaBot", Loc.Text("Stopped. Inspect the desktop or send another instruction when ready."));
                ShowActivity(Loc.Text("Stopped."));
            }
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            System.Diagnostics.Trace.TraceError($"PersonaBotView.StartRunAsync: run failed: {ex}");
            emit("Error", ex.Message);
            if (!run.InBackground) ShowActivity(Loc.Text("Something went wrong; see the chat."));
        }
        // Let the last posted reply land before classifying the result, on screen or in the background.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var needsAttention = replied && (chat.RunNeedsAttention || BotNewsFor(run.LastReply).Kind == BotNewsKind.NeedsYou);
        var outcome = failure != null ? BookingOutcome.Failed : cancelled ? BookingOutcome.Stopped
            : needsAttention ? BookingOutcome.NeedsAttention : BookingOutcome.Succeeded;
        if (activityId != null) FinishActivityLog(activityId, outcome, failure ?? run.LastReply);
        ended?.Invoke(outcome, failure ?? run.LastReply);
        // Carried on in the background: it finishes there (saved, and news), and the view on screen is left alone.
        if (run.InBackground)
        {
            run.Finished.TrySetResult();
            NotifyRunChanged(run);
            FinishBackground(run, replied, cancelled, failure);
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.StartRunAsync exit: {run.Persona.Id} finished in the background");
            return;
        }
        // Finished on screen.
        {
            if (run.Cancel.IsCancellationRequested == false) ShowActivity(Loc.Text("Done. Waiting for your next message."));
            run.Cancel.Dispose();
            if (ReferenceEquals(_run, run.Cancel)) _run = null;
            if (ReferenceEquals(_current, run)) _current = null;
            _stop.IsEnabled = false; UpdateSendEnabled();
            // A task may have added or changed skills: list them for the bot, and copy them to the PC.
            _ = RefreshSkillsAsync("a task ended", backup: true);
            UpdateBusyIndicator();
            run.Finished.TrySetResult();
            NotifyRunChanged(run);
            NoteGuideRunFinished();
            try { SaveCurrentChat(); RefreshChatList(); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"PersonaBotView.StartRunAsync: chat could not be saved: {ex.Message}"); SetStatus(Loc.Format("Chat could not be saved: {0}", ex.Message)); }
            System.Diagnostics.Trace.WriteLine($"PersonaBotView.StartRunAsync exit: replied={replied}, queued={_queue.Count}");
            ContinueQueueAfterRun();
            // Only after a finished reply with nothing queued next; SuggestReplyAsync checks again itself.
            if (replied) _ = SuggestReplyAsync();
        }
    }
}
