using System.Text;
using System.Text.RegularExpressions;

namespace Automaton.Cli.Shell;

internal enum CliTerminalColorMode { Sixteen, Indexed, TrueColor }

/// <summary>
/// NetDriver 1.19 emits complete background/foreground SGR pairs but only
/// supports sixteen logical colours. Translate those pairs for the interactive
/// session; retain its input, Unicode, cursor, resize and dirty-cell machinery.
/// This never changes the terminal's own palette, profile or default colours.
/// </summary>
internal sealed partial class CliTerminalThemeOutput : TextWriter
{
    private readonly TextWriter _previous;
    private readonly TextWriter _installed;
    private string? _paletteName;
    private CliTerminalColorMode _paletteMode;
    private PaletteWriter? _paletteWriter;
    private bool _disposed;
    public override Encoding Encoding => _previous.Encoding;

    internal CliTerminalThemeOutput()
    {
        CliTheme.ColorMode = Detect(OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable("COLORTERM"), Environment.GetEnvironmentVariable("TERM"),
            Environment.GetEnvironmentVariable("NO_COLOR"), Environment.GetEnvironmentVariable("AUTOMATON_CLI_COLOR"));
        _previous = Console.Out;
        Console.SetOut(this);
        _installed = Console.Out;
    }

    internal static CliTerminalColorMode Detect(bool windows, string? colorTerm, string? term, string? noColor, string? preference)
    {
        if (noColor != null || term == "dumb" || preference == "16") return CliTerminalColorMode.Sixteen;
        if (preference == "256") return CliTerminalColorMode.Indexed;
        if (preference == "truecolor" || windows || colorTerm is "truecolor" or "24bit") return CliTerminalColorMode.TrueColor;
        return term?.Contains("256color", StringComparison.OrdinalIgnoreCase) == true
            ? CliTerminalColorMode.Indexed : CliTerminalColorMode.Sixteen;
    }

    public override void Write(string? value)
    {
        if (!CliTheme.UsesExtendedPalette) { _previous.Write(value); return; }
        if (_paletteName != CliTheme.Name || _paletteMode != CliTheme.ColorMode)
        {
            _paletteName = CliTheme.Name; _paletteMode = CliTheme.ColorMode;
            _paletteWriter = new(_previous, CliThemePalette.For(_paletteName), _paletteMode);
        }
        _paletteWriter!.Write(value);
    }
    public override void Write(char value) => _previous.Write(value);
    public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
    public override void Write(ReadOnlySpan<char> buffer) => Write(buffer.ToString());
    public override void Flush() => _previous.Flush();
    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(Console.Out, _installed)) Console.SetOut(_previous);
        CliTheme.ColorMode = CliTerminalColorMode.Sixteen;
        // The underlying process writer belongs to the caller, not this adapter.
    }

    internal sealed partial class PaletteWriter(TextWriter output, CliThemePalette palette, CliTerminalColorMode mode) : TextWriter
    {
        public override Encoding Encoding => output.Encoding;
        // Match only the exact complete colour-pair sequence emitted by the
        // pinned NetDriver. Cursor controls, resets and extended SGR pass through.
        [GeneratedRegex("\u001b\\[(4[0-7]|10[0-7]);(3[0-7]|9[0-7])m", RegexOptions.CultureInvariant)]
        private static partial Regex Pair();
        public override void Write(string? value)
        {
            if (value == null) return;
            output.Write(Pair().Replace(value, match => "\u001b[" +
                CliThemePalette.Sgr(palette.Background(int.Parse(match.Groups[1].Value)), false, mode) + ";" +
                CliThemePalette.Sgr(palette.Foreground(int.Parse(match.Groups[2].Value), int.Parse(match.Groups[1].Value)), true, mode) + "m"));
        }
        public override void Write(char value) => output.Write(value);
        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
        public override void Write(ReadOnlySpan<char> buffer) => Write(buffer.ToString());
        public override void Flush() => output.Flush();
    }
}
