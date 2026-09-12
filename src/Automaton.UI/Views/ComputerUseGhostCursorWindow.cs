using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Automaton.Core.Services;
using Automaton.Core.Services.ComputerUse;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Automaton.UI.Views;

/// <summary>
/// A second, drawn pointer that shows where the model is aiming, travelling between
/// targets the way a hand moves a mouse.
///
/// The real pointer cannot show this. SendInput teleports it straight to each click, and
/// a zoom does not move it at all, so to the operator the model's attention is invisible
/// until something suddenly gets clicked. The ghost glides to every zoom point and every
/// click target, and the session waits for it to arrive before injecting real input, so
/// the operator sees the aim, then the click.
///
/// Three properties make it safe to leave over someone's desktop:
/// <list type="bullet">
/// <item>Click-through (WS_EX_LAYERED | WS_EX_TRANSPARENT). Its tip sits exactly where
/// the real click lands, so a window that took hits would swallow every click it marks.</item>
/// <item>Never activated (WS_EX_NOACTIVATE), so keystrokes keep going to the app.</item>
/// <item>Excluded from screen capture (WDA_EXCLUDEFROMCAPTURE), so the model never sees
/// it in a grid view and mistakes it for part of the app.</item>
/// </list>
/// </summary>
public sealed class ComputerUseGhostCursorWindow : Window
{
    /// <summary>Window edge in device-independent pixels. Room for the ripple around the tip.</summary>
    private const double WindowSize = 96;

    /// <summary>The tip sits at the centre, so ripples and rings can spread in every direction.</summary>
    private const double TipOffset = WindowSize / 2;

    private static ComputerUseGhostCursorWindow? _instance;
    private static bool _attached;

    private readonly GhostCursorVisual _visual = new();
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private PointerPath? _path;
    private ComputerUsePointerEventArgs? _aim;
    private TimeSpan _moveStarted;
    private (double X, double Y) _tip;
    private bool _nativeStylesApplied;

    private ComputerUseGhostCursorWindow()
    {
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        Focusable = false;
        IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = WindowSize;
        Height = WindowSize;
        Title = "Automaton pointer";
        Content = _visual;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Render, (_, _) => Tick());

        Opened += (_, _) => ApplyNativeStyles();
    }

    /// <summary>
    /// Subscribes the ghost to the computer-use feed for the life of the process. The
    /// window itself is created on the first aim, so an app that never uses computer
    /// use never creates it.
    /// </summary>
    public static void Attach()
    {
        AutomatonDebug.Log("ComputerUseGhostCursorWindow.Attach: Entry");

        if (_attached)
        {
            AutomatonDebug.Log("ComputerUseGhostCursorWindow.Attach: Exit - already attached");
            return;
        }

        // Click-through and capture exclusion are Win32 calls. Without them the ghost
        // would block the clicks it marks, so on any other platform it does not exist.
        if (!OperatingSystem.IsWindows())
        {
            AutomatonDebug.Log("ComputerUseGhostCursorWindow.Attach: Exit - not Windows, no ghost cursor");
            return;
        }

        _attached = true;

        ComputerUseViewFeed.PointerAimed += (_, args) => Dispatcher.UIThread.Post(() => Run("aim", () =>
        {
            _instance ??= new ComputerUseGhostCursorWindow();
            _instance.OnAim(args);
        }));

        ComputerUseViewFeed.SessionEnded += (_, _) => Dispatcher.UIThread.Post(() => Run("session end", () =>
        {
            _instance?.Retire();
        }));

        AutomatonDebug.Log("ComputerUseGhostCursorWindow.Attach: Exit - subscribed to pointer aims");
    }

    /// <summary>
    /// Closes the ghost's window if one was ever created. Wired to the main window
    /// closing: the ghost is only hidden between sessions, and a hidden window still
    /// counts as open, so without this Automaton kept running after its main window was
    /// closed. A later aim, should one come, creates a fresh window.
    /// </summary>
    public static void CloseIfOpen()
    {
        var instance = _instance;
        _instance = null;

        if (instance is not null)
        {
            instance._timer.Stop();
            instance.Close();
        }
    }

    /// <summary>Never let the ghost take the descent, or the UI thread, down with it.</summary>
    private static void Run(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ComputerUseGhostCursorWindow: {what} failed, ignoring: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnAim(ComputerUsePointerEventArgs args)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[ComputerUseGhostCursorWindow] OnAim: {args.Action} -> {args.Target} over {args.Travel.TotalMilliseconds:0}ms");

        if (!IsVisible)
        {
            _tip = (args.From.X, args.From.Y);
            MoveTipTo(_tip);
            Show();
        }

        // Every aim, not once. Avalonia rebuilds the window's extended styles when it is
        // shown again after a Hide(), which strips click-through and no-activate from a
        // window that is still excluded from screen capture — so the ghost silently ate
        // the clicks it was drawing, and neither the model nor the operator could see
        // the thing doing it. Measured across a session boundary: 0x082800A8 before the
        // hide, 0x00200008 after the next show.
        ApplyNativeStyles();

        if (args.Action == ComputerUsePointerAction.Appear || args.Travel <= TimeSpan.Zero)
        {
            _path = null;
            _aim = null;
            _tip = (args.Target.X, args.Target.Y);
            MoveTipTo(_tip);
            Arrive(args);
            return;
        }

        // Replay the session's own path when the ghost is where the session thinks it
        // is. A drag depends on this: the real button-down drag follows that exact path.
        // When a previous move was cut short, start from where the ghost actually is
        // instead, so it never jumps.
        var offX = _tip.X - args.From.X;
        var offY = _tip.Y - args.From.Y;
        _path = offX * offX + offY * offY <= 4
            ? args.PlanPath()
            : HumanPointerMotion.Plan(
                new ScreenPoint((int)Math.Round(_tip.X), (int)Math.Round(_tip.Y)),
                args.Target,
                args.Seed,
                overshoot: args.Action != ComputerUsePointerAction.Drag);

        _aim = args;
        _moveStarted = _clock.Elapsed;
        _timer.Start();
    }

    private void Tick()
    {
        var now = _clock.Elapsed;

        if (_path is not null && _aim is not null)
        {
            var t = (now - _moveStarted).TotalMilliseconds / Math.Max(1, _aim.Travel.TotalMilliseconds);
            _tip = _path.Sample(t);
            MoveTipTo(_tip);

            if (t >= 1)
            {
                var arrived = _aim;
                _path = null;
                _aim = null;
                Arrive(arrived);
            }
        }

        var effectsRunning = _visual.Advance(now);

        if (_path is null && !effectsRunning)
        {
            _timer.Stop();
        }
    }

    /// <summary>What the ghost does on arriving, so the operator can tell a look from a click.</summary>
    private void Arrive(ComputerUsePointerEventArgs args)
    {
        var now = _clock.Elapsed;

        switch (args.Action)
        {
            case ComputerUsePointerAction.Look:
                _visual.AddEffect(GhostEffectKind.Focus, now);
                break;

            case ComputerUsePointerAction.Click:
                _visual.AddEffect(GhostEffectKind.Ripple, now);
                for (var i = 1; i < args.ClickCount; i++)
                {
                    _visual.AddEffect(GhostEffectKind.Ripple, now + TimeSpan.FromMilliseconds(110 * i));
                }

                break;

            case ComputerUsePointerAction.Press:
                _visual.Pressed = true;
                break;

            case ComputerUsePointerAction.Drag:
                _visual.Pressed = false;
                _visual.AddEffect(GhostEffectKind.Ripple, now);
                break;

            case ComputerUsePointerAction.Scroll:
                _visual.AddEffect(args.ScrollNotches > 0 ? GhostEffectKind.ScrollBack : GhostEffectKind.ScrollForward, now, args.ScrollHorizontal);
                break;
        }

        _timer.Start();
    }

    private void Retire()
    {
        AutomatonDebug.Log("ComputerUseGhostCursorWindow.Retire: session ended, hiding the ghost cursor");

        _timer.Stop();
        _path = null;
        _aim = null;
        _visual.Reset();
        Hide();
    }

    /// <summary>Positions the window so its centre — the drawn tip — is on a physical screen point.</summary>
    private void MoveTipTo((double X, double Y) tip)
    {
        var scaling = RenderScaling > 0 ? RenderScaling : 1.0;
        Position = new PixelPoint(
            (int)Math.Round(tip.X - TipOffset * scaling),
            (int)Math.Round(tip.Y - TipOffset * scaling));
    }

    private void ApplyNativeStyles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            AutomatonDebug.LogError("ComputerUseGhostCursorWindow.ApplyNativeStyles: no native handle, the ghost is NOT click-through - hiding it");
            Hide();
            return;
        }

        var style = GetWindowLongPtr(handle, GWL_EXSTYLE).ToInt64();
        style |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLongPtr(handle, GWL_EXSTYLE, new IntPtr(style));

        // A layered window stays invisible until its attributes are set once.
        SetLayeredWindowAttributes(handle, 0, 255, LWA_ALPHA);

        // Read them back. A ghost that is not click-through swallows every click it
        // draws, and since it stays excluded from capture there is nothing in a
        // screenshot to explain why the clicks stopped working. No ghost at all is far
        // better than that, so if the bits did not take, it goes away.
        var applied = GetWindowLongPtr(handle, GWL_EXSTYLE).ToInt64();
        if ((applied & WS_EX_TRANSPARENT) == 0 || (applied & WS_EX_NOACTIVATE) == 0)
        {
            AutomatonDebug.LogError($"ComputerUseGhostCursorWindow.ApplyNativeStyles: the styles did not take (ex-style is 0x{applied:X}), the ghost would swallow clicks - hiding it");
            Hide();
            return;
        }

        if (!SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE))
        {
            // Pre-2004 Windows. The ghost would then appear in the model's own grid
            // views, which is worse than no ghost at all.
            AutomatonDebug.LogError($"ComputerUseGhostCursorWindow.ApplyNativeStyles: SetWindowDisplayAffinity failed (Win32 error {Marshal.GetLastWin32Error()}), the ghost would be captured - hiding it");
            Hide();
            return;
        }

        if (!_nativeStylesApplied)
        {
            _nativeStylesApplied = true;
            AutomatonDebug.Log("ComputerUseGhostCursorWindow.ApplyNativeStyles: click-through, no-activate and capture-excluded");
        }
    }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_LAYERED = 0x00080000;
    private const long WS_EX_TRANSPARENT = 0x00000020;
    private const long WS_EX_NOACTIVATE = 0x08000000;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}

internal enum GhostEffectKind
{
    /// <summary>A ring closing in on the point being zoomed towards.</summary>
    Focus,

    /// <summary>A ring spreading out from a click.</summary>
    Ripple,

    ScrollBack,

    ScrollForward
}

/// <summary>
/// Draws the ghost pointer and its arrival effects. The tip is always the centre of
/// the control.
/// </summary>
internal sealed class GhostCursorVisual : Control
{
    private static readonly Color Accent = Color.FromRgb(124, 77, 255);

    private static readonly TimeSpan EffectLength = TimeSpan.FromMilliseconds(420);

    /// <summary>A standard arrow pointer, tip at the origin, in device-independent pixels.</summary>
    private static readonly Point[] Arrow =
    {
        new(0, 0), new(0, 19), new(4.6, 14.8), new(7.8, 21.6),
        new(10.6, 20.4), new(7.5, 13.8), new(13.6, 13.8)
    };

    private readonly List<(GhostEffectKind Kind, TimeSpan Start, bool Horizontal)> _effects = new();
    private TimeSpan _now;

    public bool Pressed { get; set; }

    public void AddEffect(GhostEffectKind kind, TimeSpan start, bool horizontal = false)
    {
        _effects.Add((kind, start, horizontal));
    }

    /// <summary>Moves effects on and drops finished ones. True while any are still playing.</summary>
    public bool Advance(TimeSpan now)
    {
        _now = now;
        _effects.RemoveAll(e => now - e.Start > EffectLength);
        InvalidateVisual();
        return _effects.Count > 0;
    }

    public void Reset()
    {
        _effects.Clear();
        Pressed = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var tip = new Point(Bounds.Width / 2, Bounds.Height / 2);

        foreach (var effect in _effects)
        {
            var progress = (_now - effect.Start).TotalMilliseconds / EffectLength.TotalMilliseconds;
            if (progress < 0)
            {
                continue;
            }

            DrawEffect(context, tip, effect.Kind, Math.Clamp(progress, 0, 1), effect.Horizontal);
        }

        if (Pressed)
        {
            context.DrawEllipse(new SolidColorBrush(Accent, 0.55), null, tip, 9, 9);
        }

        DrawArrow(context, tip);
        DrawBadge(context, tip);
    }

    private static void DrawArrow(DrawingContext context, Point tip)
    {
        var shadow = BuildArrow(tip + new Point(1.4, 2));
        context.DrawGeometry(new SolidColorBrush(Colors.Black, 0.35), null, shadow);

        var arrow = BuildArrow(tip);
        context.DrawGeometry(new SolidColorBrush(Accent), new Pen(Brushes.White, 1.6, lineJoin: PenLineJoin.Round), arrow);
    }

    /// <summary>A small tag, so nobody mistakes the ghost for their own pointer.</summary>
    private static void DrawBadge(DrawingContext context, Point tip)
    {
        var text = new FormattedText(
            "AI",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
            9,
            Brushes.White);

        var box = new Rect(tip.X + 13, tip.Y + 19, text.Width + 8, text.Height + 2);
        context.DrawRectangle(new SolidColorBrush(Accent), new Pen(Brushes.White, 1), box, 4, 4);
        context.DrawText(text, new Point(box.X + 4, box.Y + 1));
    }

    private static void DrawEffect(DrawingContext context, Point tip, GhostEffectKind kind, double progress, bool horizontal)
    {
        var fade = 1 - progress;

        switch (kind)
        {
            case GhostEffectKind.Ripple:
            {
                var radius = 5 + 25 * EaseOut(progress);
                context.DrawEllipse(null, new Pen(new SolidColorBrush(Accent, 0.9 * fade), 2.5), tip, radius, radius);
                break;
            }

            case GhostEffectKind.Focus:
            {
                var radius = 30 - 20 * EaseOut(progress);
                var pen = new Pen(new SolidColorBrush(Accent, 0.85 * fade), 2, dashStyle: new DashStyle(new double[] { 3, 2 }, 0));
                context.DrawEllipse(null, pen, tip, radius, radius);
                break;
            }

            case GhostEffectKind.ScrollBack:
            case GhostEffectKind.ScrollForward:
            {
                // Chevrons drifting the way the content moves: up/left for back, down/right for forward.
                var sign = kind == GhostEffectKind.ScrollForward ? 1 : -1;
                var travel = 10 + 14 * EaseOut(progress);
                var pen = new Pen(new SolidColorBrush(Accent, 0.9 * fade), 2.5, lineCap: PenLineCap.Round);

                for (var i = 0; i < 2; i++)
                {
                    var offset = sign * (travel + i * 6);
                    DrawChevron(context, pen, tip, offset, sign, horizontal);
                }

                break;
            }
        }
    }

    private static void DrawChevron(DrawingContext context, Pen pen, Point tip, double offset, int sign, bool horizontal)
    {
        const double arm = 5;

        if (horizontal)
        {
            var x = tip.X + offset;
            context.DrawLine(pen, new Point(x - sign * arm, tip.Y - arm), new Point(x, tip.Y));
            context.DrawLine(pen, new Point(x - sign * arm, tip.Y + arm), new Point(x, tip.Y));
        }
        else
        {
            var y = tip.Y + offset;
            context.DrawLine(pen, new Point(tip.X - arm, y - sign * arm), new Point(tip.X, y));
            context.DrawLine(pen, new Point(tip.X + arm, y - sign * arm), new Point(tip.X, y));
        }
    }

    private static StreamGeometry BuildArrow(Point tip)
    {
        var geometry = new StreamGeometry();

        using (var stream = geometry.Open())
        {
            stream.BeginFigure(tip + Arrow[0], isFilled: true);
            for (var i = 1; i < Arrow.Length; i++)
            {
                stream.LineTo(tip + Arrow[i]);
            }

            stream.EndFigure(isClosed: true);
        }

        return geometry;
    }

    private static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
}
