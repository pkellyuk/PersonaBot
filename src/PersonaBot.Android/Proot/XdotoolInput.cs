using Automaton.Core.Services.ComputerUse;

namespace PersonaBot.Android.Proot;

/// <summary>
/// The guest's pointer and keyboard on Android: xdotool against the Xvfb display. Unlike QEMU's
/// sendkey, xdotool types any Unicode text the guest's fonts can show.
/// </summary>
public sealed class XdotoolInput : IGuestInput
{
    private readonly ProotControl _control;

    public XdotoolInput(ProotControl control)
    {
        _control = control ?? throw new ArgumentNullException(nameof(control));
    }

    public void MoveTo(ScreenPoint point) => _control.Run($"xdotool mousemove {point.X} {point.Y}");

    public void Button(MouseButton button, bool down) =>
        _control.Run($"xdotool {(down ? "mousedown" : "mouseup")} {ButtonNumber(button)}");

    public void Wheel(bool positive, bool horizontal)
    {
        // X11 wheel buttons: 4 up, 5 down, 6 left, 7 right.
        var number = horizontal ? (positive ? 6 : 7) : (positive ? 4 : 5);
        _control.Run($"xdotool click {number}");
    }

    public void PressKeys(string keys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keys);
        var parts = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(KeySym).ToArray();
        if (parts.Length == 0 || parts.Length > 6)
        {
            throw new ArgumentException("Use a simple guest key combination.");
        }
        _control.Run("xdotool key --clearmodifiers " + GuestShellText.Quote(string.Join('+', parts)));
        if (parts.Length > 1)
        {
            // Shortcuts such as ctrl+l move focus asynchronously; text typed straight after
            // lost its first characters on the Android 16 emulator ("ple.com").
            Thread.Sleep(300);
        }
    }

    public void TypeText(string text, Func<bool>? shouldStop)
    {
        ArgumentNullException.ThrowIfNull(text);
        // xdotool type does not press Return or Tab for "\n" and "\t", so those become key presses.
        // Text goes in short chunks, so a stop request lands between them rather than after the whole text.
        var segment = new System.Text.StringBuilder();
        foreach (var ch in text)
        {
            if (ch is '\n' or '\t')
            {
                if (!TypeSegment(segment.ToString(), shouldStop))
                {
                    return;
                }
                segment.Clear();
                // Firefox's address bar handles typed text asynchronously; an Enter sent at once
                // can be acted on before the text is in (it opened file:///example.com).
                Thread.Sleep(400);
                _control.Run("xdotool key --clearmodifiers " + (ch == '\n' ? "Return" : "Tab"));
                continue;
            }
            segment.Append(ch);
        }
        TypeSegment(segment.ToString(), shouldStop);
    }

    private bool TypeSegment(string segment, Func<bool>? shouldStop)
    {
        foreach (var chunk in segment.Chunk(24).Select(c => new string(c)))
        {
            if (shouldStop?.Invoke() == true)
            {
                return false;
            }
            _control.Run("xdotool type --clearmodifiers --delay 12 -- " + GuestShellText.Quote(chunk), TimeSpan.FromSeconds(30));
        }
        return shouldStop?.Invoke() != true;
    }

    private static int ButtonNumber(MouseButton button) => button switch
    {
        MouseButton.Right => 3,
        MouseButton.Middle => 2,
        _ => 1
    };

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = "ctrl", ["control"] = "ctrl", ["alt"] = "alt", ["shift"] = "shift", ["super"] = "super", ["win"] = "super",
        ["enter"] = "Return", ["return"] = "Return", ["escape"] = "Escape", ["esc"] = "Escape", ["backspace"] = "BackSpace",
        ["delete"] = "Delete", ["tab"] = "Tab", ["space"] = "space", ["left"] = "Left", ["right"] = "Right", ["up"] = "Up",
        ["down"] = "Down", ["home"] = "Home", ["end"] = "End", ["pageup"] = "Prior", ["pagedown"] = "Next", ["insert"] = "Insert",
        ["equal"] = "equal", ["minus"] = "minus", ["slash"] = "slash", ["period"] = "period", ["comma"] = "comma", ["backslash"] = "backslash"
    };

    private static string KeySym(string key)
    {
        if (Names.TryGetValue(key, out var name))
        {
            return name;
        }
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
        {
            return key.ToLowerInvariant();
        }
        if ((key[0] == 'f' || key[0] == 'F') && int.TryParse(key[1..], out var f) && f is >= 1 and <= 12)
        {
            return "F" + f;
        }
        throw new ArgumentException("Unsupported guest key: " + key);
    }
}
