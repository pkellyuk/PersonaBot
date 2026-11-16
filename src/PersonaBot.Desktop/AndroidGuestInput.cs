using Automaton.Core.Services.ComputerUse;
using System.Diagnostics;

namespace PersonaBot;

/// <summary>Android input events on the selected VM's own debug connection.</summary>
internal sealed class AndroidGuestInput(IGuestShell shell, Func<ScreenRect> bounds) : IGuestInput
{
    private ScreenPoint _position = new(0, 0);
    private bool _down;
    private ScreenPoint _origin;
    private long _pressedAt;
    private void Run(string command) => shell.ExecuteAsync(command).GetAwaiter().GetResult();
    public void MoveTo(ScreenPoint point)
    {
        var size = bounds();
        _position = new(Math.Clamp(point.X, 0, size.Width - 1), Math.Clamp(point.Y, 0, size.Height - 1));
    }
    public void Button(MouseButton button, bool down)
    {
        if (button == MouseButton.Right) { if (!down) Run("input keyevent 4"); return; }
        if (down)
        {
            _down = true; _origin = _position; _pressedAt = Stopwatch.GetTimestamp();
            return;
        }
        if (!_down) return;
        _down = false;
        // A shell launch per DOWN/UP makes an ordinary click a long press under TCG.
        // Submit the complete gesture in one guest command instead.
        var duration = Math.Clamp((int)Stopwatch.GetElapsedTime(_pressedAt).TotalMilliseconds, 20, 1500);
        if (_origin.X == _position.X && _origin.Y == _position.Y && duration < 500)
            Run($"input tap {_position.X} {_position.Y}");
        else Run($"input swipe {_origin.X} {_origin.Y} {_position.X} {_position.Y} {duration}");
    }
    public void Wheel(bool positive, bool horizontal)
    {
        var size = bounds();
        var x = Math.Clamp(_position.X + (horizontal ? (positive ? 180 : -180) : 0), 0, size.Width - 1);
        var y = Math.Clamp(_position.Y + (!horizontal ? (positive ? 180 : -180) : 0), 0, size.Height - 1);
        Run($"input swipe {_position.X} {_position.Y} {x} {y} 180");
    }
    public void PressKeys(string keys)
    {
        var codes = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(KeyCode).ToArray();
        if (codes.Length == 0) return;
        Run("input " + (codes.Length == 1 ? "keyevent " : "keycombination ") + string.Join(' ', codes));
    }
    internal static int KeyCode(string key) => key.ToLowerInvariant() switch
    {
        "ctrl" or "control" => 113, "shift" => 59, "alt" => 57, "meta" or "super" => 117,
        "enter" or "return" => 66, "tab" => 61, "escape" or "esc" => 111, "backspace" => 67,
        "delete" => 112, "home" => 3, "back" => 4, "end" => 123, "space" => 62,
        "left" => 21, "right" => 22, "up" => 19, "down" => 20,
        _ when key.Length == 1 && char.IsAsciiLetter(key[0]) => char.ToLowerInvariant(key[0]) - 'a' + 29,
        _ when key.Length == 1 && char.IsAsciiDigit(key[0]) => key[0] - '0' + 7,
        _ => throw Unsupported(key)
    };
    private static ArgumentException Unsupported(string key)
    {
        Trace.TraceWarning($"AndroidGuestInput.KeyCode: unsupported Android key '{key}'");
        return new ArgumentException("Unsupported Android key: " + key);
    }
    public void TypeText(string text, Func<bool>? shouldStop)
    {
        Trace.WriteLine($"AndroidGuestInput.TypeText enter: {text.Length} chars");
        var sent = 0;
        foreach (var chunk in text.Chunk(120))
        {
            if (shouldStop?.Invoke() == true)
            {
                Trace.WriteLine($"AndroidGuestInput.TypeText: stopped after {sent} of {text.Length} chars");
                break;
            }
            Run("input text " + GuestShellText.Quote(new string(chunk).Replace(" ", "%s", StringComparison.Ordinal)));
            sent += chunk.Length;
        }
        Trace.WriteLine($"AndroidGuestInput.TypeText exit: sent {sent} of {text.Length} chars");
    }
}
