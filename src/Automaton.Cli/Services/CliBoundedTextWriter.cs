using System.Text;

namespace Automaton.Cli.Services;

internal sealed class CliBoundedTextWriter(int maximum = 65536) : TextWriter
{
    private readonly object _sync = new();
    private readonly StringBuilder _text = new();
    public override Encoding Encoding => Encoding.UTF8;
    internal long Characters { get; private set; }
    internal bool Truncated { get { lock (_sync) return Characters > maximum; } }
    public override void Write(char value) { Span<char> text = stackalloc char[1]; text[0] = value; Write(text); }
    public override void Write(string? value) { if (value != null) Write(value.AsSpan()); }
    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));
    public override void Write(ReadOnlySpan<char> value)
    {
        lock (_sync)
        {
            Characters += value.Length;
            // Never append an arbitrarily large single write before trimming it.
            if (value.Length >= maximum) { _text.Clear(); _text.Append(value[^maximum..]); }
            else { var excess = _text.Length + value.Length - maximum; if (excess > 0) _text.Remove(0, excess); _text.Append(value); }
        }
    }
    public override string ToString()
    {
        lock (_sync) { var result = _text.ToString(); return result.Length > 0 && char.IsLowSurrogate(result[0]) ? result[1..] : result; }
    }
}
