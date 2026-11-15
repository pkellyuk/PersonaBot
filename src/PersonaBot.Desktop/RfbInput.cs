using System.Buffers.Binary;
using Automaton.Core.Services.ComputerUse;

namespace PersonaBot;

/// <summary>
/// A pointer and keyboard sent over RFB (VNC), for a bot's own display inside the guest (XMEETING.md §3).
/// The machine's main display keeps QMP input (<see cref="QemuInput"/>). Each instance has its own
/// connection, so its messages never interleave with a viewer's update requests. Keys are sent as X
/// keysyms, so text is not tied to a keyboard layout and may be any Unicode.
/// </summary>
internal sealed class RfbInput : IGuestInput, IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly IAsyncDisposable? _connection;
    private readonly object _gate = new();
    private int _buttons;
    private ScreenPoint _pointer;

    /// <summary>Writes to an already negotiated RFB connection.</summary>
    internal RfbInput(Stream stream, IAsyncDisposable? connection = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _connection = connection;
    }

    /// <summary>Opens a connection of its own to a loopback RFB server.</summary>
    public static async Task<RfbInput> ConnectAsync(int port, CancellationToken token)
    {
        var connection = new QemuFramebuffer();
        try
        {
            await connection.ConnectAsync(port, token);
            return new RfbInput(connection.Stream, connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public void MoveTo(ScreenPoint point)
    {
        lock (_gate)
        {
            _pointer = point;
            SendPointer();
        }
    }

    public void Button(MouseButton button, bool down)
    {
        var bit = button switch
        {
            MouseButton.Left => 1,
            MouseButton.Middle => 2,
            MouseButton.Right => 4,
            _ => throw new ArgumentException("Unsupported guest mouse button: " + button)
        };
        lock (_gate)
        {
            _buttons = down ? _buttons | bit : _buttons & ~bit;
            SendPointer();
        }
    }

    public void Wheel(bool positive, bool horizontal)
    {
        // RFB carries the wheel as buttons 4-7: up, down, left, right.
        var bit = horizontal ? (positive ? 32 : 64) : (positive ? 8 : 16);
        lock (_gate)
        {
            _buttons |= bit;
            SendPointer();
            _buttons &= ~bit;
            SendPointer();
        }
    }

    public void PressKeys(string keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var symbols = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(KeySymbol).ToArray();
        if (symbols.Length == 0 || symbols.Length > 6) throw new ArgumentException("Use a simple guest key combination.");
        lock (_gate)
        {
            foreach (var symbol in symbols) SendKey(symbol, true);
            Thread.Sleep(20);
            foreach (var symbol in symbols.Reverse()) SendKey(symbol, false);
        }
    }

    public void TypeText(string text, Func<bool>? shouldStop)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var rune in text.EnumerateRunes())
        {
            if (shouldStop?.Invoke() == true) break;
            var symbol = TextSymbol(rune.Value);
            lock (_gate)
            {
                SendKey(symbol, true);
                SendKey(symbol, false);
            }
            Thread.Sleep(12);
        }
    }

    private static readonly Dictionary<string, uint> KeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0xffe3, ["control"] = 0xffe3, ["alt"] = 0xffe9, ["shift"] = 0xffe1, ["super"] = 0xffeb,
        ["enter"] = 0xff0d, ["return"] = 0xff0d, ["escape"] = 0xff1b, ["esc"] = 0xff1b, ["backspace"] = 0xff08,
        ["delete"] = 0xffff, ["tab"] = 0xff09, ["space"] = 0x20, ["insert"] = 0xff63,
        ["home"] = 0xff50, ["left"] = 0xff51, ["up"] = 0xff52, ["right"] = 0xff53, ["down"] = 0xff54,
        ["pageup"] = 0xff55, ["pagedown"] = 0xff56, ["end"] = 0xff57,
        ["equal"] = '=', ["minus"] = '-', ["slash"] = '/', ["period"] = '.', ["comma"] = ',', ["backslash"] = '\\'
    };

    /// <summary>The X keysym for a key name in a combination ("ctrl", "enter", "f5", "l"); the names <see cref="QemuInput"/> takes.</summary>
    internal static uint KeySymbol(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (KeyNames.TryGetValue(key, out var symbol)) return symbol;
        key = key.ToLowerInvariant();
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key[0];
        if (key.StartsWith('f') && int.TryParse(key[1..], out var f) && f >= 1 && f <= 12) return (uint)(0xffbe + f - 1);
        throw new ArgumentException("Unsupported guest key: " + key);
    }

    /// <summary>The X keysym for one typed character: Latin-1 is itself, the rest of Unicode is 0x01000000 + the code point.</summary>
    internal static uint TextSymbol(int codePoint) => codePoint switch
    {
        '\n' => 0xff0d,
        '\t' => 0xff09,
        >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff => (uint)codePoint,
        >= 0x100 => 0x01000000u + (uint)codePoint,
        _ => throw new ArgumentException($"Control character U+{codePoint:X4} can't be typed; use a key combination.")
    };

    private void SendPointer()
    {
        Span<byte> message = stackalloc byte[6];
        message[0] = 5;
        message[1] = (byte)_buttons;
        BinaryPrimitives.WriteUInt16BigEndian(message[2..], (ushort)Math.Clamp(_pointer.X, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(message[4..], (ushort)Math.Clamp(_pointer.Y, 0, ushort.MaxValue));
        _stream.Write(message);
        _stream.Flush();
    }

    private void SendKey(uint symbol, bool down)
    {
        Span<byte> message = stackalloc byte[8];
        message[0] = 4;
        message[1] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(message[4..], symbol);
        _stream.Write(message);
        _stream.Flush();
    }

    public ValueTask DisposeAsync() => _connection?.DisposeAsync() ?? ValueTask.CompletedTask;
}
