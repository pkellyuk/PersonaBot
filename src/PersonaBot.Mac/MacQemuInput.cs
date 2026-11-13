using Automaton.Core.Services.ComputerUse;
using System.Text;

namespace PersonaBot.Mac;

/// <summary>
/// QEMU's virtual USB tablet and keyboard, driven over QMP. Coordinates are absolute (0-32767),
/// keys go through the monitor's sendkey, and text uses xdotool inside the guest for Unicode support.
/// </summary>
public sealed class MacQemuInput : IGuestInput
{
    private readonly MacQemuRuntime _runtime;
    private bool _pointerInitialized;

    public MacQemuInput(MacQemuRuntime runtime)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    private void Events(params object[] events) => _runtime.Qmp.Execute("input-send-event", new { events });

    public void MoveTo(ScreenPoint point)
    {
        MacLog.Write("MacQemuInput.MoveTo enter");
        var width = _runtime.ScreenBounds.Width;
        var height = _runtime.ScreenBounds.Height;
        if (!_pointerInitialized)
        {
            // A fresh USB tablet starts at (0,0), while X starts its cursor in the
            // centre. A first (0,0) report can otherwise be suppressed as unchanged.
            Events(new { type = "abs", data = new { axis = "x", value = GuestComputer.AbsoluteCoordinate(point.X == 0 ? 1 : point.X - 1, width) } },
                new { type = "abs", data = new { axis = "y", value = GuestComputer.AbsoluteCoordinate(point.Y == 0 ? 1 : point.Y - 1, height) } });
            // Let the guest poll the initial USB report before publishing the target;
            // otherwise QEMU can coalesce the two reports back into the unchanged zero.
            Thread.Sleep(100);
            _pointerInitialized = true;
        }
        Events(new { type = "abs", data = new { axis = "x", value = GuestComputer.AbsoluteCoordinate(point.X, width) } },
            new { type = "abs", data = new { axis = "y", value = GuestComputer.AbsoluteCoordinate(point.Y, height) } });
        MacLog.Write("MacQemuInput.MoveTo exit");
    }

    public void Button(MouseButton button, bool down)
    {
        MacLog.Write("MacQemuInput.Button enter");
        Events(new { type = "btn", data = new { button = button.ToString().ToLowerInvariant(), down } });
        MacLog.Write("MacQemuInput.Button exit");
    }

    public void Wheel(bool positive, bool horizontal)
    {
        MacLog.Write("MacQemuInput.Wheel enter");
        var button = horizontal ? (positive ? "wheel-left" : "wheel-right") : (positive ? "wheel-up" : "wheel-down");
        Events(new { type = "btn", data = new { button, down = true } });
        Thread.Sleep(15);
        Events(new { type = "btn", data = new { button, down = false } });
        MacLog.Write("MacQemuInput.Wheel exit");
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
        ArgumentException.ThrowIfNullOrWhiteSpace(keys);
        MacLog.Write("MacQemuInput.PressKeys enter");
        var codes = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(KeyCode).ToArray();
        if (codes.Length == 0 || codes.Length > 6)
        {
            throw new ArgumentException("Use a simple guest key combination.");
        }
        _runtime.Qmp.Execute("human-monitor-command", new Dictionary<string, object> { ["command-line"] = "sendkey " + string.Join('-', codes) + " 20" });
        Thread.Sleep(200);
        MacLog.Write("MacQemuInput.PressKeys exit");
    }

    private static string KeyCode(string key)
    {
        key = key.ToLowerInvariant();
        if (KeyNames.TryGetValue(key, out var code)) return code;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key.ToLowerInvariant();
        if (key.StartsWith('f') && int.TryParse(key[1..], out var f) && f >= 1 && f <= 12) return key;
        throw new ArgumentException("Unsupported guest key: " + key);
    }

    public void TypeText(string text, Func<bool>? shouldStop)
    {
        ArgumentNullException.ThrowIfNull(text);
        MacLog.Write($"MacQemuInput.TypeText enter: {text.Length} characters, contents omitted");
        // Xdotool maps Unicode inside X11. Newlines/tabs need explicit key events.
        foreach (var part in System.Text.RegularExpressions.Regex.Split(text.Replace("\r\n", "\n"), "([\n\t])"))
        {
            if (shouldStop?.Invoke() == true)
            {
                break;
            }
            if (part == "\n" || part == "\t")
            {
                Thread.Sleep(200);
                PressKeys(part == "\n" ? "enter" : "tab");
                continue;
            }
            foreach (var chunk in part.EnumerateRunes().Select(rune => rune.ToString()).Chunk(128))
            {
                if (shouldStop?.Invoke() == true)
                {
                    break;
                }
                var result = _runtime.Shell.ExecuteAsync("xdotool type --clearmodifiers --delay 12 -- " + GuestShellText.Quote(string.Concat(chunk))).GetAwaiter().GetResult();
                if (!result.TrimEnd().EndsWith("Exit code: 0", StringComparison.Ordinal))
                {
                    throw new IOException("Guest text input failed.");
                }
            }
        }
        MacLog.Write("MacQemuInput.TypeText exit");
    }
}
