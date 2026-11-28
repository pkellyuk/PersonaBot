using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// PersonaBot's own title bar, styled as VRX's (VRX/desktop/VRX.Desktop: MainWindow.xaml's TitleBar and
/// Skins/Vrx.xaml): 32 pixels in the chrome colour with a hairline below; the logo (opening the window menu, like
/// a window's icon), the name and the build in the accent; and flat 46 × 32 caption buttons with one-pixel
/// 10 × 10 glyphs, Close turning red. The bar itself is marked as the window's title bar for Windows' own
/// hit-testing (Avalonia's WindowDecorationProperties), so dragging, Aero snap and double-click-to-maximise are native.
/// </summary>
public sealed class WindowTitleBar : Grid
{
    // VRX's chrome colours (Skins/Vrx.xaml).
    private const string ChromeBar = "#0B1320", ChromeEdge = "#1E2B42", ChromeText = "#C9D5E8", Ink = "#E8EEF8";
    private const string CaptionHover = "#22324C", CaptionPressed = "#2E4262", CloseHover = "#C42B1C", ClosePressed = "#B0281B";
    private const string Accent = "#2DD4BF";

    private readonly Window _window;
    private readonly TextBlock _title = new() { FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brush(Ink), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _subtitle = new() { FontSize = 12, Foreground = Brush(ChromeText), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly Avalonia.Controls.Shapes.Path _maxGlyph;

    public WindowTitleBar(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        Trace.WriteLine("WindowTitleBar enter");
        Height = 32;
        Background = Brush(ChromeBar);
        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
        Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Background = Brush(ChromeEdge), [Grid.ColumnSpanProperty] = 3 });

        var logo = Caption(new Image { Source = BrandMarks.Head(), Width = 16, Height = 16 }, Loc.Text("Window menu"), close: false);
        logo.Width = 40;
        logo.Click += (_, _) => ShowWindowMenu(logo);
        Children.Add(logo);

        // The drag area: everything between the logo and the caption buttons.
        var words = new StackPanel { Orientation = Orientation.Horizontal, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(_title);
        words.Children.Add(_subtitle);
        var build = new TextBlock { Text = Automaton.Core.BuildInfo.Id, FontSize = 12, Foreground = Brush(Accent), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        words.Children.Add(build);
        var drag = new Border { Background = Brushes.Transparent, Child = words, [Grid.ColumnProperty] = 1 };
        WindowDecorationProperties.SetElementRole(drag, WindowDecorationsElementRole.TitleBar);
        Children.Add(drag);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, [Grid.ColumnProperty] = 2 };
        var minimise = Caption(Glyph("M 0,5.5 L 10,5.5"), Loc.Text("Minimise"), close: false);
        minimise.Click += (_, _) => _window.WindowState = WindowState.Minimized;
        _maxGlyph = Glyph("M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
        var maximise = Caption(_maxGlyph, Loc.Text("Maximise"), close: false);
        maximise.Click += (_, _) => _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        var close = Caption(Glyph("M 0,0 L 10,10 M 10,0 L 0,10"), Loc.Text("Close"), close: true);
        close.Click += (_, _) => _window.Close();
        buttons.Children.Add(minimise); buttons.Children.Add(maximise); buttons.Children.Add(close);
        Children.Add(buttons);

        UpdateTitle();
        _window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.TitleProperty) UpdateTitle();
            else if (e.Property == Window.WindowStateProperty) UpdateState(maximise);
        };
        UpdateState(maximise);
        Trace.WriteLine("WindowTitleBar exit");
    }

    private static IBrush Brush(string colour) => UiAppearance.Brush(colour);

    /// <summary>The title's name in bold; anything after a " · " (none today) quieter.</summary>
    private void UpdateTitle()
    {
        var title = _window.Title ?? Brand.Name;
        var dot = title.IndexOf(" · ", StringComparison.Ordinal);
        _title.Text = dot > 0 ? title[..dot] : title;
        _subtitle.Text = dot > 0 ? title[dot..] : "";
    }

    private void UpdateState(Button maximise)
    {
        var maximised = _window.WindowState == WindowState.Maximized;
        Trace.WriteLine($"WindowTitleBar.UpdateState: {_window.WindowState}");
        // Restore: two overlapping squares, as Windows draws it.
        _maxGlyph.Data = Geometry.Parse(maximised ? "M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z" : "M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
        ToolTip.SetTip(maximise, maximised ? Loc.Text("Restore") : Loc.Text("Maximise"));
    }

    /// <summary>A one-pixel 10 × 10 glyph in the button's own colour.</summary>
    private static Avalonia.Controls.Shapes.Path Glyph(string data) => new()
    {
        Data = Geometry.Parse(data), Width = 10, Height = 10, Stretch = Stretch.None, StrokeThickness = 1,
        [!Shape.StrokeProperty] = new Avalonia.Data.Binding("Foreground") { RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) } }
    };

    /// <summary>A caption button: flat, 46 × 32, hover tint (red for Close).</summary>
    private static Button Caption(Control content, string tip, bool close)
    {
        var button = new Button
        {
            Content = content, Width = 46, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Focusable = false
        };
        var r = button.Resources;
        r["ButtonBackground"] = Brushes.Transparent; r["ButtonBackgroundPointerOver"] = Brush(close ? CloseHover : CaptionHover); r["ButtonBackgroundPressed"] = Brush(close ? ClosePressed : CaptionPressed);
        r["ButtonForeground"] = Brush(ChromeText); r["ButtonForegroundPointerOver"] = close ? Brushes.White : Brush(Ink); r["ButtonForegroundPressed"] = close ? Brushes.White : Brush(Ink);
        r["ButtonBorderBrush"] = Brushes.Transparent; r["ButtonBorderBrushPointerOver"] = Brushes.Transparent; r["ButtonBorderBrushPressed"] = Brushes.Transparent;
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>The window menu (Restore, Move, Size, Minimise, Maximise, Close) under the logo, as clicking a window's icon shows.</summary>
    private void ShowWindowMenu(Control under)
    {
        if (!OperatingSystem.IsWindows() || _window.TryGetPlatformHandle()?.Handle is not { } handle || handle == IntPtr.Zero)
        {
            Trace.WriteLine("WindowTitleBar.ShowWindowMenu: no window handle");
            return;
        }
        var menu = GetSystemMenu(handle, false);
        if (menu == IntPtr.Zero)
        {
            Trace.TraceWarning("WindowTitleBar.ShowWindowMenu: GetSystemMenu returned no menu");
            return;
        }
        var corner = under.PointToScreen(new Point(0, under.Bounds.Height));
        var command = TrackPopupMenuEx(menu, TpmReturnCommand | TpmLeftAlign | TpmTopAlign, corner.X, corner.Y, handle, IntPtr.Zero);
        Trace.WriteLine($"WindowTitleBar.ShowWindowMenu: command {command}");
        if (command != 0) PostMessage(handle, WmSysCommand, (IntPtr)command, IntPtr.Zero);
    }

    private const uint TpmLeftAlign = 0x0000, TpmTopAlign = 0x0000, TpmReturnCommand = 0x0100, WmSysCommand = 0x0112;

    [DllImport("user32.dll")] private static extern IntPtr GetSystemMenu(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool revert);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
