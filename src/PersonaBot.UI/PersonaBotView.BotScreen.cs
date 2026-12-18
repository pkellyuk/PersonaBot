using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// Bots' own screens (XMEETING.md §3). Each bot with a Linux user of its own works on a display of its own:
/// its computer-use tools, terminal and browser are there. A toolbar button, labelled with the screen on show, switches the desktop view
/// between the machine's main display and the open bot's screen, and the view follows the open bot when it
/// starts work. The person's mouse and keyboard follow the view.
/// </summary>
public sealed partial class PersonaBotView
{
    private readonly Button _botScreenButton = new() { IsEnabled = false };

    /// <summary>The bot's display on show; null while the main display is.</summary>
    private IGuestScreen? _botScreen;

    /// <summary>The person's pointer and keyboard on the main display, kept while a bot's screen is on show.</summary>
    private GuestComputer? _mainHumanComputer;

    /// <summary>The person's pointer and keyboard on each bot's screen opened so far.</summary>
    private readonly Dictionary<IGuestScreen, GuestComputer> _botHumanComputers = [];

    private CancellationTokenSource? _viewCancel;
    private bool _openingBotScreen;

    /// <summary>
    /// The open chat has a screen of its own that hasn't started yet (its bot starts it with its first guest tool). A
    /// holding screen shows instead of the main display, so the person can't take the main display for this chat's.
    /// </summary>
    private bool _holdingChatScreen;

    private Border? _chatScreenHolding;
    private readonly TextBlock _chatScreenHoldingTitle = new()
    {
        FontSize = 22, FontWeight = Avalonia.Media.FontWeight.SemiBold, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        TextAlignment = Avalonia.Media.TextAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap
    };

    /// <summary>The name a bot's chat screen goes by on screen: "Researcher Chat Screen".</summary>
    private string ChatScreenName() => Loc.Format("{0} Chat Screen", _persona.Name);

    /// <summary>The name the main display goes by on screen: its desktop user's, "alex Screen".</summary>
    private string MainScreenName() => Loc.Format("{0} Screen", CurrentProfile.DesktopUser);

    /// <summary>Cancelled when the view switches to another screen, and when the app closes.</summary>
    private CancellationToken ViewToken() => (_viewCancel ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)).Token;

    private GuestAccount CurrentScreenAccount() => GuestAccount.For(_persona, CurrentProfile).ForChat(_chatStore?.ActiveId);

    /// <summary>
    /// Shows the open chat's screen: its own screen when it is running, the holding screen when it has one that hasn't
    /// started yet, otherwise the main display (where this chat's bot works).
    /// </summary>
    private void ShowCurrentChatScreen()
    {
        Trace.WriteLine($"PersonaBotView.ShowCurrentChatScreen enter: chat {_chatStore?.ActiveId ?? "none"}, bot screen on show={_botScreen != null}, holding={_holdingChatScreen}");
        if (_vm is not IBotDisplayHost host || _tools == null)
        {
            Trace.WriteLine($"PersonaBotView.ShowCurrentChatScreen exit: no bot screens here (bot display host={_vm is IBotDisplayHost}, tools={_tools != null})");
            return;
        }
        try
        {
            var account = CurrentScreenAccount();
            if (!_tools.UsesOwnScreen(account))
            {
                ShowScreen(null);
                Trace.WriteLine($"PersonaBotView.ShowCurrentChatScreen exit: {account.User} works on the main display");
                return;
            }
            if (host.FindBotDisplay(account) is { } running)
            {
                ShowScreen(running);
                Trace.WriteLine($"PersonaBotView.ShowCurrentChatScreen exit: {account.User}'s chat screen :{running.DisplayNumber} is running");
                return;
            }
            ShowHoldingChatScreen();
            Trace.WriteLine($"PersonaBotView.ShowCurrentChatScreen exit: {account.User}'s chat screen hasn't started, holding screen shown");
        }
        catch (ArgumentException ex)
        {
            Trace.TraceWarning($"PersonaBotView.ShowCurrentChatScreen: the open bot {_persona.Id} has no account here, showing the main display: {ex.Message}");
            ShowScreen(null);
        }
    }

    /// <summary>The holding screen, which covers the desktop picture while the open chat's own screen hasn't started.</summary>
    private Control BuildChatScreenHolding()
    {
        if (_chatScreenHolding != null) return _chatScreenHolding;
        Trace.WriteLine("PersonaBotView.BuildChatScreenHolding: building the holding screen (hidden until needed)");
        var hint = new TextBlock
        {
            // A chat reply alone doesn't start it: the bot's first guest tool does (GuestTools.OwnScreens).
            Text = Loc.Text("Ask the bot to open an app to start the screen"), FontSize = 14, Foreground = Brush(UiKit.Muted),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, TextAlignment = Avalonia.Media.TextAlignment.Center,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        var stack = new StackPanel
        {
            Spacing = 10, Margin = new Avalonia.Thickness(24),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children = { _chatScreenHoldingTitle, hint }
        };
        // It takes the pointer too, so nothing reaches the desktop picture underneath.
        _chatScreenHolding = new Border { Background = Brush("#0B1020"), Child = stack, IsVisible = false };
        return _chatScreenHolding;
    }

    /// <summary>Shows or hides the holding screen, named for the open bot.</summary>
    private void SetChatScreenHolding(bool holding)
    {
        if (holding)
        {
            _chatScreenHoldingTitle.Text = ChatScreenName();
            _chatScreenHoldingTitle.Foreground = Brush(_persona.Colour);
        }
        if (_holdingChatScreen != holding) Trace.WriteLine($"PersonaBotView.SetChatScreenHolding: {(holding ? $"holding screen for {_persona.Id}" : "holding screen hidden")}");
        _holdingChatScreen = holding;
        if (_chatScreenHolding != null) _chatScreenHolding.IsVisible = holding;
    }

    /// <summary>
    /// Puts the holding screen on show: the open chat has a screen of its own that hasn't started. Nothing from the main
    /// display is streamed or drawn, and the person's mouse and keyboard have nowhere to go until the screen starts.
    /// </summary>
    private void ShowHoldingChatScreen()
    {
        Trace.WriteLine($"PersonaBotView.ShowHoldingChatScreen enter: running={_vm != null}, already holding={_holdingChatScreen}, bot screen on show={_botScreen != null}");
        if (_vm == null)
        {
            Trace.WriteLine("PersonaBotView.ShowHoldingChatScreen exit: no machine");
            return;
        }
        if (_holdingChatScreen)
        {
            // Another chat (perhaps another bot's) without a running screen: only the name changes.
            SetChatScreenHolding(true);
            Trace.WriteLine("PersonaBotView.ShowHoldingChatScreen exit: already holding, name refreshed");
            return;
        }
        // A held drag belongs to the screen it started on.
        _pointerGesture?.Writer.TryComplete();
        _pendingHover = null;
        if (_botScreen == null) _mainHumanComputer = _humanComputer;
        _viewCancel?.Cancel();
        _viewCancel = null;
        _botScreen = null;
        _humanComputer = null;
        SetChatScreenHolding(true);
        UpdateGuideScreen(announce: false);
        _screen.AnnounceScreen(null);
        _screen.ClearAiMarks();
        _screen.ClearTags();
        UpdateDesktopCursor();
        UpdateToolbarLooks();
        Trace.WriteLine("PersonaBotView.ShowHoldingChatScreen exit: holding screen on show");
    }

    private async Task ReleaseChatScreenAsync(string chatId)
    {
        if (_vm is not IBotDisplayHost host) return;
        try
        {
            var account = GuestAccount.For(_persona, CurrentProfile).ForChat(chatId);
            if (host.FindBotDisplay(account) is { } screen)
            {
                if (ReferenceEquals(_botScreen, screen)) ShowScreen(null);
                _botHumanComputers.Remove(screen);
                _tools?.ForgetScreen(screen);
                await host.CloseBotDisplayAsync(account, _lifetime.Token);
            }
            _tools?.SetOnMainDisplay(account, false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            Trace.TraceWarning($"Could not close chat {chatId}'s desktop: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether the open bot has a screen of its own on this machine: the machine can give it one, and the bot
    /// has its own Linux user. The Website Tester is the desktop's own user, so the main display is its screen.
    /// </summary>
    private bool OpenBotHasOwnScreen
    {
        get
        {
            if (_vm is not IBotDisplayHost || _machine == null) return false;
            try { return CurrentScreenAccount() is { Style: GuestAccountStyle.Debian, ChatId: not null }; }
            catch (ArgumentException) { return false; }
        }
    }

    private void UpdateBotScreenButton(bool iconsOnly)
    {
        var can = _vm is IBotDisplayHost;
        var own = OpenBotHasOwnScreen;
        _botScreenButton.IsVisible = _vm == null || can;
        _botScreenButton.IsEnabled = (own || _botScreen != null || _holdingChatScreen) && !_booting && !_closing && !_openingBotScreen && !_frozen;
        // Always labelled, even when the rest of the toolbar is icons only: an unlabelled monitor was missed
        // (15 Nov 2026). The label names the screen on show, not the one a click goes to (Operator, 15 Nov 2026);
        // the tooltip says what a click does. The holding screen stands for this chat's screen until it starts.
        _ = iconsOnly;
        if (_botScreen != null || _holdingChatScreen)
            UiKit.Look(_botScreenButton, UiIcons.Screens, Loc.Text("Chat's screen"), iconOnly: false, "#7DD3FC", tip: Loc.Text("You are looking at this chat's screen. Click to switch to the machine's main display."));
        else
            UiKit.Look(_botScreenButton, UiIcons.Screens, Loc.Text("Main display"), iconOnly: false,
                tip: _frozen ? Loc.Text("You are looking at the main display. Unfreeze the screen to switch")
                    : can && !own ? Loc.Format("You are looking at the main display, which is where {0} works on this machine", _persona.Name)
                    : Loc.Text("You are looking at the machine's main display. Click to switch to this chat's own desktop."));
    }

    /// <summary>
    /// Gives the tools each bot's own screen, when the setting is on and the machine has them, and draws a bot's
    /// pointer, clicks and marks over its screen while that screen is on show.
    /// </summary>
    private void ConnectBotScreens(GuestTools tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        if (_vm is not IBotDisplayHost host)
        {
            Trace.WriteLine("PersonaBotView.ConnectBotScreens: this machine cannot give bots their own screens");
            return;
        }
        if (_settings.BotsUseOwnScreens) tools.OwnScreens = (account, token) => host.OpenBotDisplayAsync(account, SetStatus, token);
        tools.ForegroundChatId = () => _chat?.ChatId;
        // cu_switch_screen: the bot moves between its own screen and the main display, and the view goes with it.
        tools.ScreenSwitcher = (account, own, reason, token) => Dispatcher.UIThread.InvokeAsync(() => SwitchForBotAsync(account, own, reason, token));
        Trace.WriteLine($"PersonaBotView.ConnectBotScreens: bots {(tools.OwnScreens != null ? "work on their own screens" : "share the main display")}");
        tools.BotScreenInUse += (screen, account) => Dispatcher.UIThread.Post(() => FollowBotScreen(screen, account));
        tools.BotPointerMoved += (screen, point) => TrackCompanionPointer(screen, point, click: false);
        tools.BotPointerClicked += (screen, point) => TrackCompanionPointer(screen, point, click: true);
        tools.BotPointerMoved += (screen, point) => Dispatcher.UIThread.Post(() =>
        {
            if (_frozen || !ReferenceEquals(_botScreen, screen)) return;
            _screen.SetAiPointer(point);
            NoteAiAction("move", point);
        });
        tools.BotPointerClicked += (screen, point) => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_botScreen, screen)) return;
            _screen.ShowClick(point, ai: true);
            NoteAiAction("click", point);
        });
        tools.BotMarksChanged += (screen, marks, replace) => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_botScreen, screen)) _screen.ShowAiMarks(marks, replace); });
    }

    /// <summary>The open bot has started work on its own screen: put that screen on show, so the person sees it.</summary>
    private void FollowBotScreen(IBotScreen screen, GuestAccount account)
    {
        if (_vm == null || _closing || ReferenceEquals(_botScreen, screen)) return;
        GuestAccount open;
        try { open = CurrentScreenAccount(); }
        catch (ArgumentException ex)
        {
            Trace.TraceWarning($"PersonaBotView.FollowBotScreen: the open bot {_persona.Id} has no account here, not following: {ex.Message}");
            return;
        }
        // Another bot's screen stays in the background; a frozen view is the person's to unfreeze.
        if (open.User != account.User || open.ChatId != account.ChatId || _frozen || _switchingChat) return;
        Trace.WriteLine($"PersonaBotView.FollowBotScreen: {account.User} started work on display :{screen.DisplayNumber}");
        ShowScreen(screen);
        SetStatus(Loc.Format("Showing {0}'s own screen, where it is working.", _persona.Name));
    }

    private async Task ToggleBotScreenAsync()
    {
        if (_vm == null || _booting || _closing || _openingBotScreen || _frozen)
        {
            Trace.WriteLine($"PersonaBotView.ToggleBotScreenAsync: skipped (running={_vm != null}, booting={_booting}, closing={_closing}, opening={_openingBotScreen}, frozen={_frozen})");
            return;
        }
        if (_botScreen != null || _holdingChatScreen)
        {
            Trace.WriteLine($"PersonaBotView.ToggleBotScreenAsync: back to the main display (from the holding screen={_holdingChatScreen})");
            ShowScreen(null);
            SetStatus(Loc.Text("Showing the main display."));
            return;
        }
        if (_vm is not IBotDisplayHost host)
        {
            Trace.WriteLine("PersonaBotView.ToggleBotScreenAsync: this machine has no bot screens");
            return;
        }
        var vm = _vm;
        var persona = _persona;
        var account = CurrentScreenAccount();
        Trace.WriteLine($"PersonaBotView.ToggleBotScreenAsync enter: opening {persona.Id}'s screen");
        _openingBotScreen = true;
        UpdateToolbarLooks();
        try
        {
            var screen = await host.OpenBotDisplayAsync(account, SetStatus, _lifetime.Token);
            // The machine stopped, or another bot's chat was opened, while it started.
            if (!ReferenceEquals(_vm, vm) || persona.Id != _persona.Id || account.ChatId != _chatStore?.ActiveId || _closing)
            {
                Trace.WriteLine($"PersonaBotView.ToggleBotScreenAsync: not shown, things changed while it opened (machine changed={!ReferenceEquals(_vm, vm)}, now {_persona.Id}, closing={_closing})");
                return;
            }
            ShowScreen(screen);
            SetStatus(Loc.Format("Showing {0}'s own screen.", persona.Name));
        }
        catch (OperationCanceledException) { Trace.WriteLine("PersonaBotView.ToggleBotScreenAsync: cancelled"); }
        catch (Exception ex)
        {
            Trace.TraceWarning("PersonaBotView.ToggleBotScreenAsync: " + ex);
            SetStatus(Loc.Format("{0}'s own screen couldn't start: {1}", persona.Name, ex.Message));
        }
        finally
        {
            _openingBotScreen = false;
            UpdateToolbarLooks();
            Trace.WriteLine($"PersonaBotView.ToggleBotScreenAsync exit: showing {(_botScreen == null ? "the main display" : "the bot's screen")}");
        }
    }

    /// <summary>Puts a bot's screen, or the main display (null), on show: the picture, the person's input and the overlays.</summary>
    private void ShowScreen(IGuestScreen? bot)
    {
        // From the holding screen even the main display (null, like the holding screen's own _botScreen) is a change.
        if (_vm == null || (ReferenceEquals(bot, _botScreen) && !_holdingChatScreen))
        {
            Trace.WriteLine($"PersonaBotView.ShowScreen: nothing to do (running={_vm != null}, already on show={ReferenceEquals(bot, _botScreen)})");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowScreen enter: {(bot == null ? "main display" : "a bot's screen")}, from the holding screen={_holdingChatScreen}");
        // A held drag belongs to the screen it started on.
        _pointerGesture?.Writer.TryComplete();
        _pendingHover = null;
        // The holding screen has no input of its own: the main display's was kept when it took over.
        if (_botScreen == null && !_holdingChatScreen) _mainHumanComputer = _humanComputer;
        _viewCancel?.Cancel();
        _viewCancel = null;
        _botScreen = bot;
        SetChatScreenHolding(false);
        // Whichever screen comes on show says whose it is, for a couple of seconds.
        _screen.AnnounceScreen(bot == null ? MainScreenName() : ChatScreenName());
        // A guide looks where the person looks.
        UpdateGuideScreen(announce: false);
        IGuestScreen source = bot ?? (IGuestScreen)_vm;
        _screen.GuestSize = new Avalonia.Size(source.ScreenBounds.Width, source.ScreenBounds.Height);
        if (bot == null) _humanComputer = _mainHumanComputer;
        else
        {
            if (!_botHumanComputers.TryGetValue(bot, out var computer))
            {
                Trace.WriteLine($"PersonaBotView.ShowScreen: first time on this bot screen, making the person's input for it ({_botHumanComputers.Count} known)");
                computer = new GuestComputer(bot);
                computer.PointerClicked += point => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_botScreen, bot)) _screen.ShowClick(point, ai: false); });
                _botHumanComputers[bot] = computer;
            }
            _humanComputer = computer;
        }
        // Marks and tags were drawn for the other screen.
        _screen.ClearAiMarks();
        _screen.ClearTags();
        UpdateDesktopCursor();
        UpdateToolbarLooks();
        _ = RefreshScreenAsync();
        Trace.WriteLine($"PersonaBotView.ShowScreen exit: guest size {source.ScreenBounds.Width}x{source.ScreenBounds.Height}");
    }

    /// <summary>Lit while the open bot works on the main display (the person's desktop) instead of its own screen.</summary>
    private readonly Avalonia.Controls.Primitives.ToggleButton _mainDisplayButton = new() { IsEnabled = false };
    private bool _movingBot;

    /// <summary>Whether the open bot has been asked onto the main display.</summary>
    private bool OpenBotOnMainDisplay
    {
        get
        {
            if (_tools == null || !OpenBotHasOwnScreen) return false;
            try { return _tools.IsOnMainDisplay(CurrentScreenAccount()); }
            catch (ArgumentException) { return false; }
        }
    }

    private void UpdateMainDisplayButton(bool iconsOnly)
    {
        var own = OpenBotHasOwnScreen;
        var onMain = OpenBotOnMainDisplay;
        // Only where bots have screens of their own: elsewhere every bot already works on the main display.
        _mainDisplayButton.IsVisible = own;
        _mainDisplayButton.IsEnabled = own && !_booting && !_closing && !_movingBot && _settings.BotsUseOwnScreens;
        _mainDisplayButton.IsChecked = onMain;
        UiKit.Look(_mainDisplayButton, UiIcons.Machine, onMain ? Loc.Text("Working on your display") : Loc.Text("Work on your display"), iconsOnly,
            onMain ? "#7DD3FC" : null,
            tip: onMain
                ? Loc.Format("{0} works on the main display, your own desktop. Click to send it back to its own screen", _persona.Name)
                : Loc.Format("Ask {0} to work on the main display, your own desktop, instead of its own screen: you see it work beside your windows", _persona.Name));
    }

    /// <summary>
    /// Moves the open bot onto the main display or back to its own screen: its tools follow from its next call, it
    /// is let onto display :0 (or taken off it), its instructions say which screen is its, and a bot in the middle
    /// of a task is told at once.
    /// </summary>
    private async Task ToggleBotOnMainDisplayAsync()
    {
        if (_tools == null || _vm == null || _movingBot || !OpenBotHasOwnScreen)
        {
            Trace.WriteLine($"PersonaBotView.ToggleBotOnMainDisplayAsync: skipped (tools={_tools != null}, running={_vm != null}, moving={_movingBot})");
            return;
        }
        var persona = _persona;
        GuestAccount account;
        try { account = CurrentScreenAccount(); }
        catch (ArgumentException ex) { Trace.TraceWarning($"PersonaBotView.ToggleBotOnMainDisplayAsync: {persona.Id} has no account: {ex.Message}"); SetStatus(ex.Message); return; }
        var onMain = !_tools.IsOnMainDisplay(account);
        Trace.WriteLine($"PersonaBotView.ToggleBotOnMainDisplayAsync enter: {persona.Id} -> {(onMain ? "main display" : "own screen")}");
        _movingBot = true;
        UpdateToolbarLooks();
        try
        {
            if (onMain || !_tools.HasOtherChatsOnMainDisplay(account))
                await _vm.Shell.ExecuteAsync(account.MainDisplayAccessScript(onMain), _lifetime.Token);
            if (!_tools.SetOnMainDisplay(account, onMain) || persona.Id != _persona.Id || account.ChatId != _chatStore?.ActiveId)
            {
                Trace.WriteLine($"PersonaBotView.ToggleBotOnMainDisplayAsync: no change made, or the open bot changed to {_persona.Id}");
                return;
            }
            // Its instructions name its screen; a bot at work is told now rather than at its next message.
            _chat?.RefreshPersona(_persona, Household);
            if (_run != null) _chat?.QueueInstruction(GuestTools.MainDisplayMessage(onMain));
            ShowCurrentChatScreen();
            SetStatus(onMain
                ? Loc.Format(_run != null ? "{0} will work on your main display from its next step." : "{0} will work on your main display.", persona.Name)
                : Loc.Format(_run != null ? "{0} is back on its own screen from its next step." : "{0} is back on its own screen.", persona.Name));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException || ex is OperationCanceledException && !_lifetime.IsCancellationRequested)
        {
            Trace.TraceWarning("PersonaBotView.ToggleBotOnMainDisplayAsync: " + ex);
            SetStatus(Loc.Format("{0} couldn't be moved: {1}", persona.Name, ex.Message));
        }
        finally
        {
            _movingBot = false;
            UpdateToolbarLooks();
            Trace.WriteLine("PersonaBotView.ToggleBotOnMainDisplayAsync exit");
        }
    }

    /// <summary>
    /// A bot asked to move (cu_switch_screen): to its own screen (<paramref name="own"/>) or the main display. Its
    /// tools move there (with the main display opened to its Linux user, or closed again), and when it's the open
    /// bot the person's view goes with it, so they watch where it works. Returns what the bot is told.
    /// </summary>
    private async Task<string> SwitchForBotAsync(GuestAccount account, bool own, string? reason, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(account);
        Trace.WriteLine($"PersonaBotView.SwitchForBotAsync enter: {account.User} to {(own ? "its own screen" : "the main display")}, reason {reason ?? "none"}");
        if (_vm is not IBotDisplayHost host || _tools == null || _closing || _booting)
        {
            Trace.WriteLine("PersonaBotView.SwitchForBotAsync exit: the machine isn't ready");
            return "Screens can't be switched just now: the computer isn't running (or is starting or stopping).";
        }
        var vm = _vm;
        bool isOpenBot;
        try { isOpenBot = CurrentScreenAccount() is { } open && open.User == account.User && open.ChatId == account.ChatId; }
        catch (ArgumentException) { isOpenBot = false; }
        var name = isOpenBot ? _persona.Name : account.DisplayName;
        var onMainNow = _tools.IsOnMainDisplay(account);
        try
        {
            if (onMainNow == own)
            {
                // Its tools move: the main display is opened to its Linux user, or closed to it again.
                if (!own || !_tools.HasOtherChatsOnMainDisplay(account))
                    await vm.Shell.ExecuteAsync(account.MainDisplayAccessScript(!own), token);
                _tools.SetOnMainDisplay(account, !own);
            }
            IGuestScreen? show = null;
            if (own) show = await host.OpenBotDisplayAsync(account, SetStatus, token);
            if (!ReferenceEquals(_vm, vm))
            {
                Trace.WriteLine("PersonaBotView.SwitchForBotAsync exit: the machine changed meanwhile");
                return "The computer restarted while switching: call cu_begin and inspect its thumbnail to see where you are.";
            }
            var viewMoved = false;
            isOpenBot = isOpenBot && account.ChatId == _chatStore?.ActiveId;
            if (isOpenBot && !_frozen)
            {
                ShowScreen(show);
                viewMoved = true;
            }
            if (isOpenBot) _chat?.RefreshPersona(_persona, Household);
            UpdateToolbarLooks();
            SetStatus(Loc.Format("{0} switched to {1}{2}", name, (own ? Loc.Text("its own screen") : Loc.Text("the main display")), (reason == null ? "." : ": " + reason)));
            var view = viewMoved ? " The person is shown it now."
                : _frozen ? " The person's view is frozen, so they still see the frozen picture; they'll see it when they unfreeze."
                : " The person is looking at another bot's chat; they'll see it if they open yours.";
            var told = own
                ? $"You're on your own screen now: your computer-use tools, terminal and browser are there.{view} Call cu_begin and inspect its fresh thumbnail."
                : $"You're on the main display now (the person's own desktop): your computer-use tools, terminal and browser are there.{view} " +
                  "Call cu_begin and inspect its fresh thumbnail. Leave their windows as they are unless the task needs them.";
            Trace.WriteLine($"PersonaBotView.SwitchForBotAsync exit: {account.User} on {(own ? "its own screen" : "the main display")}, view moved={viewMoved}");
            return told;
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine("PersonaBotView.SwitchForBotAsync exit: cancelled");
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Trace.TraceWarning($"PersonaBotView.SwitchForBotAsync: {ex}");
            return $"Couldn't switch: {ex.Message}. You're still where you were; carry on there.";
        }
    }

    /// <summary>The machine is stopping: its bot screens go with it.</summary>
    private void ForgetBotScreen()
    {
        Trace.WriteLine($"PersonaBotView.ForgetBotScreen: bot screen on show={_botScreen != null}, holding={_holdingChatScreen}, bot screens opened={_botHumanComputers.Count}");
        _viewCancel?.Cancel();
        _viewCancel = null;
        _botScreen = null;
        SetChatScreenHolding(false);
        _screen.AnnounceScreen(null);
        _mainHumanComputer = null;
        _botHumanComputers.Clear();
    }
}
