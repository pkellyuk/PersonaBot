using System.Drawing;
using System.Runtime.Versioning;

namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// The VPS's screen, for computer use: one "monitor" the size of the guest display, captured from
/// the host through VirtualBox (XVPS.md §4.1).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualBoxScreen : IComputerScreen
{
    private readonly VirtualBoxMachine _machine;

    public VirtualBoxScreen(VirtualBoxMachine machine)
    {
        _machine = machine ?? throw new ArgumentNullException(nameof(machine));
    }

    public ScreenRect GetVirtualDesktopBounds()
    {
        var (width, height) = _machine.GetScreenSize();
        return new ScreenRect(0, 0, width, height);
    }

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var bounds = GetVirtualDesktopBounds();
        return new[]
        {
            new MonitorInfo
            {
                Index = 1,
                DeviceName = $"VPS ({_machine.MachineName})",
                Bounds = bounds,
                WorkArea = bounds,
                IsPrimary = true
            }
        };
    }

    public Bitmap CaptureVirtualDesktop()
    {
        var png = _machine.TakeScreenshotPng();
        using var stream = new MemoryStream(png);
        using var decoded = new Bitmap(stream);

        // A copy detached from the stream, so the caller can keep it after this returns.
        return new Bitmap(decoded);
    }

    public Bitmap CaptureRegion(ScreenRect region)
    {
        using var whole = CaptureVirtualDesktop();
        var bounds = new Rectangle(0, 0, whole.Width, whole.Height);
        var wanted = Rectangle.Intersect(bounds, new Rectangle(region.X, region.Y, region.Width, region.Height));
        if (wanted.Width <= 0 || wanted.Height <= 0)
        {
            throw new ArgumentException($"Region {region.X},{region.Y} {region.Width}x{region.Height} is outside the VPS screen {whole.Width}x{whole.Height}.", nameof(region));
        }

        return whole.Clone(wanted, whole.PixelFormat);
    }
}

/// <summary>
/// The VPS's mouse and keyboard, driven from the host through VirtualBox (XVPS.md §4.1).
///
/// The pointer goes to exact pixels when the guest takes absolute positions (Ubuntu with Guest
/// Additions does). A guest that does not gets the TinyCore workaround: push the pointer into the
/// top-left corner, then move by the exact offset - which needs pointer acceleration off in the
/// guest. Text is typed with the UK layout the VPS uses (<see cref="GbKeyboardLayout"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualBoxInput : IComputerInput
{
    private const int MultiClickGapMs = 80;
    private const int KeystrokeGapMs = 12;
    private const int HomingSteps = 40;

    private readonly VirtualBoxMachine _machine;
    private ScreenPoint _pointer;
    private bool? _absolute;

    public VirtualBoxInput(VirtualBoxMachine machine)
    {
        _machine = machine ?? throw new ArgumentNullException(nameof(machine));
    }

    /// <summary>Whether moves go by absolute position (true) or by homing and relative moves (false).</summary>
    public bool UsesAbsolutePositions => _absolute ??= DetectAbsolute();

    public void MoveTo(ScreenPoint point)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.MoveTo: {point}");
        Place(point, 0);
    }

    public void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int count = 1)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.Click: Entry - {point}, {button} x{count}");
        if (count < 1 || count > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Click count must be between 1 and 3.");
        }

        var mask = ButtonMask(button);
        Place(point, 0);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                Thread.Sleep(MultiClickGapMs);
            }

            Press(point, mask);
            Thread.Sleep(40);
            Press(point, 0);
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.Click: Exit - {button} x{count} at {point}");
    }

    public void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left, PointerPath? path = null, TimeSpan? duration = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.Drag: Entry - {from} -> {to}, {button}");
        var mask = ButtonMask(button);
        Place(from, 0);
        Press(from, mask);

        const int stepMs = 12;
        var steps = Math.Max(8, (int)((duration?.TotalMilliseconds ?? 0) / stepMs));
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            ScreenPoint point;
            if (i == steps)
            {
                point = to;
            }
            else if (path is null)
            {
                point = new ScreenPoint(from.X + (int)Math.Round((to.X - from.X) * t), from.Y + (int)Math.Round((to.Y - from.Y) * t));
            }
            else
            {
                var (x, y) = path.Sample(t);
                point = new ScreenPoint((int)Math.Round(x), (int)Math.Round(y));
            }

            Place(point, mask);
            Thread.Sleep(stepMs);
        }

        Press(to, 0);
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.Drag: Exit - {from} -> {to}");
    }

    public void Scroll(ScreenPoint point, int notches, bool horizontal = false)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.Scroll: {notches} notch(es) at {point}, horizontal={horizontal}");
        if (notches == 0)
        {
            return;
        }

        Place(point, 0);

        // Positive notches scroll up or left, as on the desktop. VirtualBox's wheel counts the other
        // way (positive scrolls down), so the sign is flipped; one event per notch, like a real wheel.
        var step = notches > 0 ? -1 : 1;
        for (var i = 0; i < Math.Abs(notches); i++)
        {
            if (UsesAbsolutePositions)
            {
                _machine.MouseAbsolute(point.X, point.Y, 0, horizontal ? 0 : step, horizontal ? step : 0);
            }
            else
            {
                _machine.MouseRelative(0, 0, 0, horizontal ? 0 : step, horizontal ? step : 0);
            }

            Thread.Sleep(30);
        }
    }

    public void TypeText(string text, Func<bool>? shouldStop = null)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.TypeText: Entry - {text?.Length ?? 0} character(s)");
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var unsupported = text.Where(character => !GbKeyboardLayout.CanType(character)).Distinct().ToList();
        if (unsupported.Count > 0)
        {
            throw new ArgumentException(
                $"These characters cannot be typed on the VPS's UK keyboard: {string.Join(" ", unsupported.Select(c => $"'{c}'"))}. " +
                "Type the rest, or put the text in a file with the vps tool instead.", nameof(text));
        }

        var typed = 0;
        foreach (var character in text)
        {
            if (character == '\r')
            {
                continue;
            }

            if (shouldStop?.Invoke() == true)
            {
                AutomatonDebug.LogWarning($"[VBOX] VirtualBoxInput.TypeText: stopped after {typed} of {text.Length}");
                return;
            }

            _machine.PutScancodes(GbKeyboardLayout.ForCharacter(character));
            Thread.Sleep(KeystrokeGapMs);
            typed++;
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.TypeText: Exit - typed {typed}");
    }

    public void PressKeys(string keys)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[VBOX] VirtualBoxInput.PressKeys: '{keys}'");
        _machine.PutScancodes(GbKeyboardLayout.ForCombination(keys));
    }

    /// <summary>The guest cannot be asked where its pointer is, so this is where it was last put.</summary>
    public ScreenPoint GetCursorPosition() => _pointer;

    private bool DetectAbsolute()
    {
        var absolute = _machine.MouseTakesAbsolute;
        AutomatonDebug.Log($"[VBOX] VirtualBoxInput: guest {( absolute ? "takes absolute positions" : "does not take absolute positions - using homing and relative moves")}");
        return absolute;
    }

    /// <summary>Puts the pointer at a point with the given buttons held.</summary>
    private void Place(ScreenPoint point, int buttons)
    {
        if (UsesAbsolutePositions)
        {
            _machine.MouseAbsolute(point.X, point.Y, buttons);
        }
        else
        {
            // Home to the top-left corner, then move by the exact offset in steps.
            for (var i = 0; i < HomingSteps; i++)
            {
                _machine.MouseRelative(-100, -100, buttons);
            }

            int dx = point.X, dy = point.Y;
            while (dx > 0 || dy > 0)
            {
                var sx = Math.Min(100, dx);
                var sy = Math.Min(100, dy);
                _machine.MouseRelative(sx, sy, buttons);
                dx -= sx;
                dy -= sy;
            }
        }

        _pointer = point;
    }

    /// <summary>Changes the buttons held without moving.</summary>
    private void Press(ScreenPoint point, int buttons)
    {
        if (UsesAbsolutePositions)
        {
            _machine.MouseAbsolute(point.X, point.Y, buttons);
        }
        else
        {
            _machine.MouseRelative(0, 0, buttons);
        }
    }

    private static int ButtonMask(MouseButton button) => button switch
    {
        MouseButton.Right => 2,
        MouseButton.Middle => 4,
        _ => 1
    };
}
