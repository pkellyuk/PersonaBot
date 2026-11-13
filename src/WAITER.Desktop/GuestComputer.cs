using System.Drawing;
using System.Text.Json;
using Automaton.Core.Services.ComputerUse;

namespace Waiter;

public sealed class GuestComputer(QemuRuntime runtime) : IComputerScreen, IComputerInput
{
    private ScreenPoint _pointer = new(640, 400);
    private bool _pointerInitialized;
    public event Action<ScreenPoint>? PointerMoved;
    public event Action<ScreenPoint>? PointerClicked;
    public static ScreenPoint ClampPoint(ScreenPoint point) => new(Math.Clamp(point.X, 0, 1279), Math.Clamp(point.Y, 0, 799));
    public static int AbsoluteCoordinate(int coordinate, int pixels) => (int)Math.Round(Math.Clamp(coordinate, 0, pixels - 1) * 32767d / (pixels - 1));
    public ScreenRect GetVirtualDesktopBounds() => new(0, 0, 1280, 800);
    public IReadOnlyList<MonitorInfo> GetMonitors() => [new() { Index = 1, DeviceName = "WAITER Linux guest", Bounds = GetVirtualDesktopBounds(), WorkArea = GetVirtualDesktopBounds(), IsPrimary = true }];
    public Bitmap CaptureVirtualDesktop()
    {
        var bytes = runtime.CaptureAsync(CancellationToken.None).GetAwaiter().GetResult();
        using var source = new Bitmap(new MemoryStream(bytes));
        return new Bitmap(source);
    }
    public Bitmap CaptureRegion(ScreenRect region)
    {
        using var source = CaptureVirtualDesktop();
        var clipped = region.ClampInside(new ScreenRect(0, 0, source.Width, source.Height));
        return source.Clone(new Rectangle(clipped.X, clipped.Y, clipped.Width, clipped.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    }
    private void Events(params object[] events) => runtime.Qmp.Execute("input-send-event", new { events });
    public void MoveTo(ScreenPoint point)
    {
        _pointer = ClampPoint(point);
        if (!_pointerInitialized)
        {
            // A fresh USB tablet starts at (0,0), while X starts its cursor in the
            // centre. A first (0,0) report can otherwise be suppressed as unchanged.
            Events(new { type = "abs", data = new { axis = "x", value = AbsoluteCoordinate(_pointer.X == 0 ? 1 : _pointer.X - 1, 1280) } },
                new { type = "abs", data = new { axis = "y", value = AbsoluteCoordinate(_pointer.Y == 0 ? 1 : _pointer.Y - 1, 800) } });
            // Let the guest poll the initial USB report before publishing the target;
            // otherwise QEMU can coalesce the two reports back into the unchanged zero.
            Thread.Sleep(100);
            _pointerInitialized = true;
        }
        Events(new { type = "abs", data = new { axis = "x", value = AbsoluteCoordinate(_pointer.X, 1280) } }, new { type = "abs", data = new { axis = "y", value = AbsoluteCoordinate(_pointer.Y, 800) } });
        PointerMoved?.Invoke(_pointer);
    }
    public void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int count = 1)
    {
        MoveTo(point);
        var name = button.ToString().ToLowerInvariant();
        for (var i = 0; i < Math.Clamp(count, 1, 3); i++)
        {
            Events(new { type = "btn", data = new { button = name, down = true } });
            PointerClicked?.Invoke(_pointer);
            Thread.Sleep(40);
            Events(new { type = "btn", data = new { button = name, down = false } });
            Thread.Sleep(70);
        }
    }
    public void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left, PointerPath? path = null, TimeSpan? duration = null)
    {
        MoveTo(from);
        var name = button.ToString().ToLowerInvariant();
        Events(new { type = "btn", data = new { button = name, down = true } });
        try
        {
            for (var i = 1; i <= 20; i++)
            {
                MoveTo(new ScreenPoint(from.X + (to.X - from.X) * i / 20, from.Y + (to.Y - from.Y) * i / 20));
                Thread.Sleep(15);
            }
        }
        finally { Events(new { type = "btn", data = new { button = name, down = false } }); }
    }
    public void Scroll(ScreenPoint point, int notches, bool horizontal = false)
    {
        MoveTo(point);
        var button = horizontal ? (notches > 0 ? "wheel-left" : "wheel-right") : (notches > 0 ? "wheel-up" : "wheel-down");
        for (var i = 0; i < Math.Min(50, Math.Abs(notches)); i++)
        {
            Events(new { type = "btn", data = new { button, down = true } });
            Thread.Sleep(15);
            Events(new { type = "btn", data = new { button, down = false } });
        }
    }
    private static readonly Dictionary<string, string> KeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = "ctrl", ["control"] = "ctrl", ["alt"] = "alt", ["shift"] = "shift", ["enter"] = "ret", ["return"] = "ret", ["escape"] = "esc", ["esc"] = "esc",
        ["backspace"] = "backspace", ["delete"] = "delete", ["tab"] = "tab", ["space"] = "spc", ["left"] = "left", ["right"] = "right", ["up"] = "up", ["down"] = "down",
        ["home"] = "home", ["end"] = "end", ["pageup"] = "pgup", ["pagedown"] = "pgdn", ["insert"] = "insert", ["super"] = "meta_l",
        ["equal"] = "equal", ["minus"] = "minus", ["slash"] = "slash", ["period"] = "dot", ["comma"] = "comma", ["backslash"] = "backslash"
    };
    public void PressKeys(string keys)
    {
        var codes = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(KeyCode).ToArray();
        if (codes.Length == 0 || codes.Length > 6) throw new ArgumentException("Use a simple guest key combination.");
        runtime.Qmp.Execute("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "sendkey " + string.Join('-', codes) + " 20" });
        Thread.Sleep(30);
    }
    private static string KeyCode(string key)
    {
        key = key.ToLowerInvariant();
        if (KeyNames.TryGetValue(key, out var code)) return code;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key.ToLowerInvariant();
        if (key.StartsWith('f') && int.TryParse(key[1..], out var f) && f >= 1 && f <= 12) return key;
        throw new ArgumentException("Unsupported guest key: " + key);
    }
    public void TypeText(string text, Func<bool>? shouldStop = null)
    {
        const string plain = "`1234567890-=qwertyuiop[]\\asdfghjkl;'zxcvbnm,./ ";
        const string shifted = "~!@#$%^&*()_+QWERTYUIOP{}|ASDFGHJKL:\"ZXCVBNM<>? ";
        string[] codes = ["grave_accent", "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "minus", "equal", "q", "w", "e", "r", "t", "y", "u", "i", "o", "p", "bracket_left", "bracket_right", "backslash", "a", "s", "d", "f", "g", "h", "j", "k", "l", "semicolon", "apostrophe", "z", "x", "c", "v", "b", "n", "m", "comma", "dot", "slash", "spc"];
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (shouldStop?.Invoke() == true) break;
            var index = plain.IndexOf(ch);
            var shift = index < 0;
            if (shift) index = shifted.IndexOf(ch);
            var code = ch == '\n' ? "ret" : ch == '\t' ? "tab" : index >= 0 ? (shift ? "shift-" : "") + codes[index] : throw new ArgumentException("Non-ASCII input requires a guest keyboard input method.");
            runtime.Qmp.Execute("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "sendkey " + code + " 1" });
            Thread.Sleep(12);
        }
    }
    public ScreenPoint GetCursorPosition() => _pointer;
}
