using System.Text;
using Terminal.Gui;

namespace Automaton.Cli.Shell;

/// <summary>Collects a bounded paste as data; preserves unrelated key events.</summary>
internal sealed class CliTerminalPasteDecoder : ITerminalPasteDecoder
{
    internal const int MaximumCharacters = 1024 * 1024;
    private const string Start = "\u001b[200~", End = "\u001b[201~";
    private readonly int _limit;
    private readonly Func<long> _clock;
    private readonly List<ConsoleKeyInfo> _prefix = [];
    private readonly StringBuilder _text;
    private long _lastPrefix;
    private int _endPrefix;
    private bool _capturing, _rejected;

    internal CliTerminalPasteDecoder(int limit = MaximumCharacters, Func<long>? clock = null)
    {
        if (limit is < 1 or > MaximumCharacters) throw new ArgumentOutOfRangeException(nameof(limit));
        _limit = limit; _clock = clock ?? (() => Environment.TickCount64);
        _text = new(Math.Min(256, limit), limit);
    }

    internal int RetainedCharacters => _text.Length + _prefix.Count + _endPrefix;

    public void Process(ConsoleKeyInfo key, Action<ConsoleKeyInfo> forward, Action<TerminalPasteEvent> paste)
    {
        if (_capturing)
        {
            var ch = key.KeyChar;
            if (ch == End[_endPrefix])
            {
                if (++_endPrefix == End.Length)
                {
                    paste(new(_rejected ? TerminalPasteKind.Rejected : TerminalPasteKind.Completed,
                        _rejected ? null : _text.ToString()));
                    _capturing = _rejected = false; _endPrefix = 0; _text.Clear();
                }
                return;
            }
            for (var i = 0; i < _endPrefix; i++) Append(End[i]);
            _endPrefix = 0;
            if (ch == End[0]) _endPrefix = 1;
            else Append(ch);
            return;
        }

        if (_prefix.Count == 0 && key.KeyChar != Start[0]) { forward(key); return; }
        _prefix.Add(key); _lastPrefix = _clock();
        if (key.KeyChar == Start[_prefix.Count - 1])
        {
            if (_prefix.Count == Start.Length)
            {
                _prefix.Clear(); _text.Clear(); _capturing = true; _rejected = false; _endPrefix = 0;
                paste(new(TerminalPasteKind.Started));
            }
            return;
        }
        // A second Escape may begin the actual marker. Replay earlier keys
        // with their original ConsoleKeyInfo/modifiers, not synthesized text.
        var keepLast = key.KeyChar == Start[0] && _prefix.Count > 1;
        for (var i = 0; i < _prefix.Count - (keepLast ? 1 : 0); i++) forward(_prefix[i]);
        _prefix.Clear();
        if (keepLast) _prefix.Add(key);
    }

    public void FlushPending(Action<ConsoleKeyInfo> forward)
    {
        // Preserve a standalone Escape after the same polling interval used
        // by the driver. Active paste data is never replayed as key commands.
        if (_capturing || _prefix.Count == 0 || _clock() - _lastPrefix < 100) return;
        foreach (var key in _prefix) forward(key);
        _prefix.Clear();
    }

    private void Append(char value)
    {
        if (_rejected) return;
        if (_text.Length == _limit) { _rejected = true; _text.Clear(); return; }
        _text.Append(value);
    }
}
