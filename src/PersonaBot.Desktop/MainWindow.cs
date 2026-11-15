using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>The Windows window around the shared <see cref="PersonaBotView"/>. Closing saves the session first.</summary>
public sealed class MainWindow : Window
{
    private readonly VmWorkspace _view;
    private WindowState _beforeFullscreen;
    private bool _allowClose;

    public MainWindow(bool preview = false, bool restartVm = false)
    {
        Title = Brand.WindowTitle;
        Width = 1440; Height = 940; MinWidth = 1000; MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // 940 plus the title bar is taller than a 1080-line screen less its taskbar: the bottom (the
        // wizard's buttons, the chat box) went under the taskbar. Shrink to the screen's free space.
        Opened += (_, _) => FitToScreen();
        Background = new SolidColorBrush(Color.Parse("#0B1020"));
        Icon = AppIcon.Load();
        _view = new VmWorkspace(() => new WindowsPlatform(restartVm), preview);
        _view.FullscreenChanged += fullscreen =>
        {
            if (fullscreen) { _beforeFullscreen = WindowState; WindowState = WindowState.FullScreen; }
            else WindowState = _beforeFullscreen;
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.F11 && e.KeyModifiers == Avalonia.Input.KeyModifiers.None)
            { _view.ToggleFullscreen(); e.Handled = true; }
            else if (e.Key == Avalonia.Input.Key.Tab && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
            { _view.SelectNextTab(e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift)); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _view.ShutdownCompleted += () =>
        {
            _allowClose = true;
            Close();
        };
        Content = _view;
        Closing += (_, args) =>
        {
            if (_allowClose)
            {
                return;
            }
            args.Cancel = true;
            if (!_view.IsClosing)
            {
                _ = _view.ShutdownAsync();
            }
        };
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
