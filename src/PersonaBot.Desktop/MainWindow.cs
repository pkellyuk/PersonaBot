using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace PersonaBot;

/// <summary>The Windows window around the shared <see cref="PersonaBotView"/>. Closing saves the session first.</summary>
public sealed partial class MainWindow : Window
{
    private readonly VmWorkspace _view;
    private WindowState _beforeFullscreen;
    private WindowTitleBar? _titleBar;
    private Border? _frame;
    private readonly Mascot.MascotLayer _mascots = new();
    private readonly Mascot.GuideOverlay _guideOverlay = new();
    private Mascot.GuideSession? _guide;

    /// <summary>
    /// Guide Me pressed: the open persona's bot flies to the button and asks how it can help (Mascot.GuideSession). The
    /// helper bot steps aside for the session and comes back as Bot control says when it ends.
    /// </summary>
    private void StartGuide() => StartGuide(null);

    /// <param name="request">What the person wants, when already known (a reply to the helper bot's remark).</param>
    private void StartGuide(string? request)
    {
        var view = _view.ActiveView;
        Trace.WriteLine($"MainWindow.StartGuide enter: session open={_guide != null}, view={view != null}, can guide={view?.CanGuide == true}, bots taken away={_mascots.Broken}");
        // While guiding, the button is Stop.
        if (_guide != null)
        {
            Trace.WriteLine("MainWindow.StartGuide: Stop pressed; ending the session");
            _guide.End("stopped with the Guide Me button");
            return;
        }
        if (view is not { CanGuide: true } || _mascots.Broken) return;
        _observer?.Dismiss();
        _companionAfterTour = false;
        _companion?.Stop();
        _guide = new Mascot.GuideSession(_mascots, _guideOverlay, view, request);
        _guide.Ended += () =>
        {
            Trace.WriteLine("MainWindow: the guide session ended");
            _guide = null;
            ApplyHelperBot(Mascot.HelperBotMode.Current);
        };
        Trace.WriteLine("MainWindow.StartGuide exit: session started");
    }

    /// <summary>Keeps the Guide Me button on the desktop's bottom-right while a machine is ready: Guide Me, or Stop while guiding.</summary>
    private void PlaceGuideButton()
    {
        var view = _view.ActiveView;
        _guideOverlay.ShowGuiding(_guide != null);
        _guideOverlay.PlaceButton((_guide != null || view is { CanGuide: true }) && !_mascots.Broken ? view?.DesktopBounds(_guideOverlay) : null);
    }
    private Mascot.MascotCompanion? _companion;
    private Mascot.MascotObserver? _observer;
    private Style? _mutedTooltips;
    private int _tours;
    private bool _companionAfterTour;

    /// <summary>The open persona's bot following the pointer (Shift+F1).</summary>
    private Mascot.MascotCompanion Companion => _companion ??= new Mascot.MascotCompanion(_mascots, this, () => _view.ActiveView?.CurrentPersona, () => _view.ActiveView)
    {
        // Resting in its corner, it keeps clear of the Guide Me button (both span the window, so their coordinates agree).
        KeepClearOf = () => _guideOverlay.ButtonBounds
    };

    /// <summary>
    /// The helper bot as <paramref name="mode"/> says: Off stops it; Helpful and Quiet run it (Quiet keeps it in its corner,
    /// silent). During a tour it waits, and comes back as the mode says when the tour ends.
    /// </summary>
    private void ApplyHelperBot(string mode)
    {
        if (Application.Current is { } application)
        {
            _mutedTooltips ??= new Style(selector => selector.OfType<ToolTip>()) { Setters = { new Setter(IsVisibleProperty, false) } };
            if (mode == Mascot.HelperBotMode.Helpful)
            {
                if (!application.Styles.Contains(_mutedTooltips)) application.Styles.Add(_mutedTooltips);
            }
            else application.Styles.Remove(_mutedTooltips);
        }
        Trace.WriteLine($"MainWindow.ApplyHelperBot: {mode} (running={_companion?.Running == true}, tours={_tours})");
        var quiet = mode == Mascot.HelperBotMode.Quiet;
        Companion.Quiet = quiet;
        _mascots.Quiet = quiet;
        if (mode == Mascot.HelperBotMode.Off)
        {
            _companionAfterTour = false;
            Companion.Stop();
            return;
        }
        if (_guide != null) return;
        if (_tours > 0) { _companionAfterTour = true; return; }
        if (!Companion.Running) Companion.Start();
    }

    /// <summary>
    /// The mascot's tour (F1), guided by the open persona's bot, with the rest of its team at the end. The companion
    /// steps aside for it and comes back after.
    /// </summary>
    private async Task RunTourAsync()
    {
        var view = _view.ActiveView;
        Trace.WriteLine($"MainWindow.RunTourAsync enter: guide {view?.CurrentPersona.Name ?? "(none)"}, companion on={_companion?.Running == true}, tours running={_tours}");
        // F1 again mid-tour starts it over: the companion comes back only when the last tour ends.
        if (_companion?.Running == true) { _companion.Stop(); _companionAfterTour = true; }
        _tours++;
        try
        {
            await Mascot.MascotTour.RunAsync(_mascots, this, view?.CurrentPersona, view?.AllPersonas);
        }
        finally
        {
            if (--_tours == 0 && _companionAfterTour)
            {
                _companionAfterTour = false;
                _companion!.Start();
            }
            Trace.WriteLine($"MainWindow.RunTourAsync exit: tours running={_tours}");
        }
    }
    private bool _allowClose;
    private bool _shuttingDown;
    private TrayIcon? _trayIcon;

    public MainWindow(bool preview = false, bool restartVm = false)
    {
        Trace.WriteLine($"MainWindow enter: preview={preview}, restartVm={restartVm}");
        Title = Brand.WindowTitle;
        Width = 1440; Height = 940; MinWidth = 1000; MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // 940 plus the title bar is taller than a 1080-line screen less its taskbar: the bottom (the
        // wizard's buttons, the chat box) went under the taskbar. Shrink to the screen's free space.
        Opened += (_, _) => FitToScreen();
        // PERSONABOT_MASCOT_TOUR=1 starts the mascot's tour once the window has laid out (for trying it out).
        if (Environment.GetEnvironmentVariable("PERSONABOT_MASCOT_TOUR") == "1")
            Opened += (_, _) => Avalonia.Threading.DispatcherTimer.RunOnce(() => _ = RunTourAsync(), TimeSpan.FromSeconds(2));
        // The helper bot as the setting says from the start (Bot control: Helpful, Quiet, Off), and as it changes.
        Opened += (_, _) => Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            ApplyHelperBot(Mascot.HelperBotMode.Current);
        }, TimeSpan.FromSeconds(2));
        Mascot.HelperBotMode.Changed += mode => Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyHelperBot(mode));
        Background = UiAppearance.Brush("#0B1020");
        Icon = AppIcon.Load();
        _view = new VmWorkspace(() => new WindowsPlatform(restartVm), preview);
        if (!preview)
        {
            _view.ShowAndroidCompanion = ShowAndroidCompanion;
            Opened += (_, _) => RestoreAndroidCompanion();
        }
        if (PersonaBotApp.AndroidPreviewAddress is { } previewAddress)
            Opened += (_, _) => AndroidScreenPreview.Show(this, previewAddress, () => _view.ActiveView?.AndroidPreviewDisplay);
        _view.HelperLookRequested += async (view, point) => { if (_observer != null && _guide == null) await _observer.RequestLookAsync(view, point); };
        // The helper bot's saved mode, before any tab builds its Bot control switch.
        Mascot.HelperBotMode.Load(_view.SharedSettings);
        _view.FullscreenChanged += fullscreen =>
        {
            Trace.WriteLine($"MainWindow: fullscreen={fullscreen}, state before {WindowState}");
            if (fullscreen) { _beforeFullscreen = WindowState; WindowState = WindowState.FullScreen; }
            else WindowState = _beforeFullscreen;
            // Fullscreen is the machine's screen only: no title bar or window edge.
            _titleBar!.IsVisible = !fullscreen;
            _frame!.BorderThickness = new Thickness(fullscreen || WindowState == WindowState.Maximized ? 0 : 1);
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.F11 && e.KeyModifiers == Avalonia.Input.KeyModifiers.None)
            { _view.ToggleFullscreen(); e.Handled = true; }
            else if (e.Key == Avalonia.Input.Key.Tab && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
            { _view.SelectNextTab(e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift)); e.Handled = true; }
            else if (e.Key == Avalonia.Input.Key.F1 && e.KeyModifiers == Avalonia.Input.KeyModifiers.None)
            {
                Trace.WriteLine("MainWindow: F1, the mascot's tour");
                _ = RunTourAsync();
                e.Handled = true;
            }
            else if (e.Key == Avalonia.Input.Key.F1 && e.KeyModifiers == Avalonia.Input.KeyModifiers.Shift)
            {
                // Helpful, Quiet, Off and round again; remembered, as the Bot control switch is.
                var next = Mascot.HelperBotMode.Next(Mascot.HelperBotMode.Current);
                Trace.WriteLine($"MainWindow: Shift+F1, the helper bot {Mascot.HelperBotMode.Current} -> {next}");
                Mascot.HelperBotMode.Set(next, _view.SharedSettings);
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // VRX's look: the window draws its own title bar (WindowTitleBar) inside a one-pixel edge; Windows keeps
        // the resize borders, shadow and rounded corners, and snapping through the title bar's role.
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 32;
        WindowDecorations = WindowDecorations.BorderOnly;
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        _titleBar = new WindowTitleBar(this);
        layout.Children.Add(_titleBar);
        Grid.SetRow(_view, 1); layout.Children.Add(_view);
        // The mascots fly over everything (title bar included); the layer passes clicks through except on a bot.
        var stage = new Panel();
        stage.Children.Add(layout);
        stage.Children.Add(_mascots);
        // Guide Me's button and the guide's bubble, above the bots.
        stage.Children.Add(_guideOverlay);
        _guideOverlay.GuideMePressed += StartGuide;
        // Background bots' news: they fly in beside the bot on screen (the guide's, else the helper bot).
        stage.Children.Add(new Mascot.BotNewsFlyIn(_mascots, () => _view.ActiveView?.GuideBot ?? _companion?.Bot));
        // When the app speaks (a reply read aloud) and no guide is out, the helper bot's mouth moves.
        PersonaBotView.HelperBotActor = () => _companion?.Bot;
        // Helpful mode's observer: the helper bot glances around the pointer and offers help (Mascot.MascotObserver).
        _observer = new Mascot.MascotObserver(Companion, _guideOverlay, _mascots, () => _view.ActiveView,
            () => Mascot.HelperBotMode.Current != Mascot.HelperBotMode.Helpful ? $"Bot control is {Mascot.HelperBotMode.Current}, not Helpful"
                : _view.ActiveView?.ObserverEnabled != true ? "watching is turned off in Settings"
                : _guide != null ? "Guide Me is on"
                : _tours > 0 ? "a tour is running"
                : !IsActive ? "the PersonaBot window isn't in front"
                : _companion?.Running != true ? "the helper bot isn't out"
                : null,
            request => StartGuide(request));
        var guideButtonTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        guideButtonTimer.Tick += (_, _) => PlaceGuideButton();
        guideButtonTimer.Start();
        var frame = new Border { Child = stage, BorderThickness = new Thickness(1), BorderBrush = UiAppearance.Brush("#2A3B57") };
        _frame = frame;
        Content = frame;
        // Maximised, Windows pushes the frame past the screen's edges: keep the content on screen and drop the edge.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty && e.Property != OffScreenMarginProperty) return;
            var maximised = WindowState == WindowState.Maximized;
            frame.Padding = maximised ? OffScreenMargin : default;
            frame.BorderThickness = new Thickness(maximised || WindowState == WindowState.FullScreen ? 0 : 1);
        };
        Closing += async (_, args) =>
        {
            if (_allowClose) return;
            args.Cancel = true;
            if (!_shuttingDown && args.CloseReason == WindowCloseReason.WindowClosing && TryHideInTray()) return;
            await ShutdownAsync();
        };
        if (_view.SharedSettings is { } settings)
        {
            Opened += (_, _) => UpdateTrayIcon();
            settings.KeepRunningInTrayChanged += UpdateTrayIcon;
            Closed += (_, _) => settings.KeepRunningInTrayChanged -= UpdateTrayIcon;
        }
        Closed += (_, _) => _trayIcon?.Dispose();
        Trace.WriteLine("MainWindow exit");
    }

    private bool TryHideInTray()
    {
        UpdateTrayIcon();
        if (_trayIcon?.IsVisible != true) return false;
        Hide();
        return true;
    }

    private void UpdateTrayIcon()
    {
        if (_view.SharedSettings is not { KeepRunningInTray: true } settings || Icon is not { } icon)
        {
            if (_trayIcon != null) _trayIcon.IsVisible = false;
            return;
        }
        if (_trayIcon == null)
        {
            var open = new NativeMenuItem(Loc.Text("Open PersonaBot"));
            open.Click += (_, _) => ShowFromTray();
            var openMiniChat = new NativeMenuItem(Loc.Text("Open mini chat"));
            openMiniChat.Click += (_, _) => _view.ActiveView?.OpenMiniChat();
            var doNotDisturb = new NativeMenuItem(Loc.Text("Do not disturb"))
            {
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = settings.DoNotDisturb
            };
            doNotDisturb.Click += (_, _) =>
            {
                settings.DoNotDisturb = !settings.DoNotDisturb;
                doNotDisturb.IsChecked = settings.DoNotDisturb;
                try { settings.Save(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning($"MainWindow: could not save Do not disturb: {ex.Message}");
                }
            };
            var quit = new NativeMenuItem(Loc.Text("Quit PersonaBot"));
            quit.Click += async (_, _) =>
            {
                ShowFromTray();
                await ShutdownAsync();
            };
            var menu = new NativeMenu();
            menu.Items.Add(open);
            menu.Items.Add(openMiniChat);
            menu.Items.Add(doNotDisturb);
            menu.Items.Add(quit);
            menu.NeedsUpdate += (_, _) =>
            {
                openMiniChat.IsEnabled = _view.ActiveView is { HasWorkspace: true, IsClosing: false };
                doNotDisturb.IsChecked = settings.DoNotDisturb;
            };
            _trayIcon = new TrayIcon { Icon = icon, ToolTipText = Title, Menu = menu };
            _trayIcon.Clicked += (_, _) => ShowFromTray();
        }
        _trayIcon.IsVisible = true;
    }

    internal void ShowFromTray()
    {
        if (_shuttingDown) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    private async Task ShutdownAsync()
    {
        if (_shuttingDown) return;
        Trace.WriteLine($"MainWindow: close requested; saving the session first (already closing={_view.IsClosing})");
        _shuttingDown = true;
        try
        {
            if (!await _view.ShutdownAsync()) return;
            try { await StopAndroidCompanionAsync(save: false); }
            catch (Exception ex) when (CompanionSetupError(ex))
            {
                Trace.TraceWarning($"Android companion cleanup during shutdown failed ({ex.GetType().Name}).");
            }
            Trace.WriteLine("MainWindow: shutdown completed; closing the window");
            _allowClose = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(Close);
        }
        finally { _shuttingDown = false; }
    }

    /// <summary>Shrinks the window, and its minimum size, to fit the working area of its screen, and centres it there.</summary>
    private void FitToScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null)
        {
            Trace.WriteLine("MainWindow.FitToScreen: no screen information");
            return;
        }
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        // The window's Width and Height are its client area; the frame and title bar need room too.
        var frame = FrameSize is { } outer ? outer - ClientSize : new Size(16, 40);
        var maxWidth = area.Width / scale - frame.Width;
        var maxHeight = area.Height / scale - frame.Height;
        Trace.WriteLine($"MainWindow.FitToScreen enter: {Width}x{Height}, room {maxWidth:F0}x{maxHeight:F0} at scale {scale}");
        if (Width <= maxWidth && Height <= maxHeight)
        {
            Trace.WriteLine("MainWindow.FitToScreen exit: fits");
            return;
        }
        MinWidth = Math.Min(MinWidth, maxWidth);
        MinHeight = Math.Min(MinHeight, maxHeight);
        Width = Math.Min(Width, maxWidth);
        Height = Math.Min(Height, maxHeight);
        var outerWidth = (Width + frame.Width) * scale;
        var outerHeight = (Height + frame.Height) * scale;
        Position = new PixelPoint(area.X + (int)Math.Max(0, (area.Width - outerWidth) / 2), area.Y + (int)Math.Max(0, (area.Height - outerHeight) / 2));
        Trace.WriteLine($"MainWindow.FitToScreen exit: now {Width:F0}x{Height:F0} at {Position}");
    }
}
