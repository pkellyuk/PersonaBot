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

    /// <summary>Cancelled when the view switches to another screen, and when the app closes.</summary>
    private CancellationToken ViewToken() => (_viewCancel ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)).Token;

    /// <summary>
    /// Whether the open bot has a screen of its own on this machine: the machine can give it one, and the bot
    /// has its own Linux user. The Website Tester is the desktop's own user, so the main display is its screen.
    /// </summary>
    private bool OpenBotHasOwnScreen
    {
        get
        {
            if (_vm is not IBotDisplayHost || _machine == null) return false;
            try { return !GuestAccount.For(_persona, CurrentProfile).IsDesktopUser; }
            catch (ArgumentException) { return false; }
        }
    }

    private void UpdateBotScreenButton(bool iconsOnly)
    {
        var can = _vm is IBotDisplayHost;
        var own = OpenBotHasOwnScreen;
        _botScreenButton.IsVisible = _vm == null || can;
        _botScreenButton.IsEnabled = (own || _botScreen != null) && !_booting && !_closing && !_openingBotScreen && !_frozen;
        // Always labelled, even when the rest of the toolbar is icons only: an unlabelled monitor was missed
        // (15 Nov 2026). The label names the screen on show, not the one a click goes to (Operator, 15 Nov 2026);
        // the tooltip says what a click does.
        _ = iconsOnly;
        if (_botScreen != null)
            UiKit.Look(_botScreenButton, UiIcons.Screens, "Bot's screen", iconOnly: false, "#7DD3FC", tip: $"You are looking at {_persona.Name}'s own screen. Click to switch to the machine's main display");
        else
            UiKit.Look(_botScreenButton, UiIcons.Screens, "Main display", iconOnly: false,
                tip: _frozen ? "You are looking at the main display. Unfreeze the screen to switch"
                    : can && !own ? $"You are looking at the main display, which is where {_persona.Name} works on this machine"
                    : $"You are looking at the machine's main display. Click to switch to {_persona.Name}'s own screen: a separate desktop inside this machine that belongs to this bot");
    }

    /// <summary>
    /// Gives the tools each bot's own screen, when the setting is on and the machine has them, and draws a bot's
    /// pointer, clicks and marks over its screen while that screen is on show.
    /// </summary>
    private void ConnectBotScreens(GuestTools tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        if (_vm is not IBotDisplayHost host) return;
        if (_settings.BotsUseOwnScreens) tools.OwnScreens = (account, token) => host.OpenBotDisplayAsync(account, SetStatus, token);
        Trace.WriteLine($"PersonaBotView.ConnectBotScreens: bots {(tools.OwnScreens != null ? "work on their own screens" : "share the main display")}");
        tools.BotScreenInUse += (screen, account) => Dispatcher.UIThread.Post(() => FollowBotScreen(screen, account));
        tools.BotPointerMoved += (screen, point) => Dispatcher.UIThread.Post(() => { if (!_frozen && ReferenceEquals(_botScreen, screen)) _screen.SetAiPointer(point); });
        tools.BotPointerClicked += (screen, point) => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_botScreen, screen)) _screen.ShowClick(point, ai: true); });
        tools.BotMarksChanged += (screen, marks, replace) => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_botScreen, screen)) _screen.ShowAiMarks(marks, replace); });
    }

    /// <summary>The open bot has started work on its own screen: put that screen on show, so the person sees it.</summary>
    private void FollowBotScreen(IBotScreen screen, GuestAccount account)
    {
        if (_vm == null || _closing || ReferenceEquals(_botScreen, screen)) return;
        GuestAccount open;
        try { open = GuestAccount.For(_persona, CurrentProfile); }
        catch (ArgumentException) { return; }
        // Another bot's screen stays in the background; a frozen view is the person's to unfreeze.
        if (open.User != account.User || _frozen) return;
        Trace.WriteLine($"PersonaBotView.FollowBotScreen: {account.User} started work on display :{screen.DisplayNumber}");
        ShowScreen(screen);
        SetStatus($"Showing {_persona.Name}'s own screen, where it is working.");
    }

    private async Task ToggleBotScreenAsync()
    {
        if (_vm == null || _booting || _closing || _openingBotScreen || _frozen) return;
        if (_botScreen != null)
        {
            ShowScreen(null);
            SetStatus("Showing the main display.");
            return;
        }
        if (_vm is not IBotDisplayHost host) return;
        var vm = _vm;
        var persona = _persona;
        Trace.WriteLine($"PersonaBotView.ToggleBotScreenAsync enter: opening {persona.Id}'s screen");
        _openingBotScreen = true;
        UpdateToolbarLooks();
        try
        {
            var screen = await host.OpenBotDisplayAsync(GuestAccount.For(persona, CurrentProfile), SetStatus, _lifetime.Token);
            // The machine stopped, or another bot's chat was opened, while it started.
            if (!ReferenceEquals(_vm, vm) || persona.Id != _persona.Id || _closing) return;
            ShowScreen(screen);
            SetStatus($"Showing {persona.Name}'s own screen.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.WriteLine("PersonaBotView.ToggleBotScreenAsync: " + ex);
            SetStatus($"{persona.Name}'s own screen couldn't start: {ex.Message}");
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
        if (_vm == null || ReferenceEquals(bot, _botScreen)) return;
        Trace.WriteLine($"PersonaBotView.ShowScreen: {(bot == null ? "main display" : "a bot's screen")}");
        // A held drag belongs to the screen it started on.
        _pointerGesture?.Writer.TryComplete();
        _pendingHover = null;
        if (_botScreen == null) _mainHumanComputer = _humanComputer;
        _viewCancel?.Cancel();
        _viewCancel = null;
        _botScreen = bot;
        IGuestScreen source = bot ?? (IGuestScreen)_vm;
        _screen.GuestSize = new Avalonia.Size(source.ScreenBounds.Width, source.ScreenBounds.Height);
        if (bot == null) _humanComputer = _mainHumanComputer;
        else
        {
            if (!_botHumanComputers.TryGetValue(bot, out var computer))
            {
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
    }

    /// <summary>The machine is stopping: its bot screens go with it.</summary>
    private void ForgetBotScreen()
    {
        _viewCancel?.Cancel();
        _viewCancel = null;
        _botScreen = null;
        _mainHumanComputer = null;
        _botHumanComputers.Clear();
    }
}
