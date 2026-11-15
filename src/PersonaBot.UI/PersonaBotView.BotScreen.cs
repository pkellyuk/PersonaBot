using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The open bot's own screen (XMEETING.md §3): a toolbar button switches the desktop view between the
/// machine's main display and the display that belongs to the bot whose chat is open. The person's mouse
/// and keyboard follow the view. The bots' tools still work on the main display.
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

    private void UpdateBotScreenButton(bool iconsOnly)
    {
        var can = _vm is IBotDisplayHost;
        _botScreenButton.IsVisible = _vm == null || can;
        _botScreenButton.IsEnabled = can && !_booting && !_closing && !_openingBotScreen && !_frozen;
        if (_botScreen != null)
            UiKit.Look(_botScreenButton, UiIcons.Machine, "Main display", iconsOnly, "#7DD3FC", tip: $"You are looking at {_persona.Name}'s own screen. Go back to the machine's main display");
        else
            UiKit.Look(_botScreenButton, UiIcons.Machine, "Bot's screen", iconsOnly,
                tip: _frozen ? "Unfreeze the screen first" : $"Show {_persona.Name}'s own screen: a separate desktop inside this machine that belongs to this bot");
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
            SetStatus($"Showing {persona.Name}'s own screen. The bots still work on the main display.");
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
