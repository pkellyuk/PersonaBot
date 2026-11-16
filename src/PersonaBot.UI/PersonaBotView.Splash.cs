using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

/// <summary>
/// The start-up splash over the desktop area: while the machine starts (or when none is running) the black area
/// shows PersonaBot's logo, breathing gently, with what is happening underneath, instead of an empty screen.
/// It goes as soon as the machine is up.
/// </summary>
public sealed partial class PersonaBotView
{
    private Border? _splash;
    private readonly TextBlock _splashText = new()
    {
        FontSize = 14, Foreground = Brush("#A9B5CC"), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap, MaxWidth = 520
    };
    private DispatcherTimer? _splashPulse;
    private readonly Stopwatch _splashClock = Stopwatch.StartNew();

    /// <summary>Built once, over the desktop's screen row.</summary>
    private Control BuildSplash()
    {
        if (_splash != null) return _splash;
        Trace.WriteLine("PersonaBotView.BuildSplash enter: building the start-up splash");
        var stack = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var logo = BrandMarks.Logo(300);
        logo.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(logo);
        stack.Children.Add(_splashText);
        _splash = new Border { Background = Brush("#05080F"), Child = stack, IsHitTestVisible = false, IsVisible = false };
        _splashPulse = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
        {
            // A slow breath: 0.65 - 1.0 opacity over about three seconds.
            var phase = _splashClock.Elapsed.TotalSeconds * Math.PI * 2 / 3;
            logo.Opacity = 0.825 + 0.175 * Math.Sin(phase);
        });
        Trace.WriteLine("PersonaBotView.BuildSplash exit: splash built (hidden until needed)");
        return _splash;
    }

    /// <summary>Shows the splash while the machine starts or when none is running, with the latest status; hides it once it is up.</summary>
    private void UpdateSplash()
    {
        if (_splash == null) return;
        var show = _booting || _vm == null;
        if (show != _splash.IsVisible) Trace.WriteLine($"PersonaBotView.UpdateSplash: {(show ? "shown" : "hidden")}");
        _splash.IsVisible = show;
        _splashText.Text = _booting ? _status.Text ?? "Starting…" : _vm == null ? "The computer is off. Start it from the VM controls above." : "";
        if (show) _splashPulse?.Start(); else _splashPulse?.Stop();
    }
}
