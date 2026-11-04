using System.Globalization;
using System.Xml.Linq;

namespace Automaton.Cli.Shell;

/// <summary>Uses the desktop's actual colour resources without loading Avalonia.</summary>
internal sealed class CliThemePalette
{
    private static readonly IReadOnlyDictionary<string, CliThemePalette> Palettes = Load();
    private readonly IReadOnlyDictionary<string, string> _colors;
    private CliThemePalette(IReadOnlyDictionary<string, string> colors) => _colors = colors;
    internal string this[string token] => _colors[token];
    internal static CliThemePalette For(string name) => Palettes.TryGetValue(name, out var palette) ? palette : Palettes["Dark"];

    private static IReadOnlyDictionary<string, CliThemePalette> Load()
    {
        using var stream = typeof(CliThemePalette).Assembly.GetManifestResourceStream("Automaton.Cli.DesktopColorPalette.xml")
            ?? throw new InvalidOperationException("The CLI theme palette resource is missing.");
        var document = XDocument.Load(stream);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var result = new Dictionary<string, CliThemePalette>(StringComparer.OrdinalIgnoreCase);
        foreach (var dictionary in document.Descendants().Where(element => element.Name.LocalName == "ResourceDictionary"))
        {
            var key = (string?)dictionary.Attribute(x + "Key");
            if (key == null) continue;
            const string prefix = "{x:Static ui:ThemeColors.";
            var name = key.StartsWith(prefix, StringComparison.Ordinal)
                ? key[prefix.Length..].TrimEnd('}') : key;
            var colors = dictionary.Elements().Where(element => element.Name.LocalName == "Color")
                .ToDictionary(element => (string)element.Attribute(x + "Key")!, element => element.Value.Trim());
            if (colors.ContainsKey("BackgroundPrimary")) result[name] = new(colors);
        }
        return result;
    }

    internal string Foreground(int ansi) => this[ansi switch
    {
        30 => "BackgroundPrimary", 31 or 91 => "Error", 32 or 92 => "Success", 33 or 93 => "Warning",
        34 or 94 => "TextAccent", 35 or 95 => "AccentPrimary", 36 or 96 => "AccentSecondary",
        37 => "TextSecondary", 90 => "TextDim", _ => "TextPrimary"
    }];

    internal string Foreground(int ansi, int background) => ansi == 97 && background is >= 41 and <= 45
        ? this[background switch { 41 => "ErrorMessageForeground", 42 => "ToolMessageForeground",
            43 => "SystemMessageForeground", 44 => "AssistantMessageForeground", _ => "UserMessageForeground" }]
        : Foreground(ansi);

    internal string Background(int ansi) => this[ansi switch
    {
        40 => "BackgroundPrimary", 41 or 101 => "ErrorMessageBackground", 42 or 102 => "ToolMessageBackground",
        43 or 103 => "SystemMessageBackground", 44 or 104 => "AssistantMessageBackground",
        45 or 105 => "UserMessageBackground", 46 or 106 => "BackgroundSecondary",
        47 => "BackgroundInput", 100 => "BackgroundDialog", _ => "BackgroundSecondary"
    }];

    internal static string Sgr(string hex, bool foreground, CliTerminalColorMode mode)
    {
        var r = int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber);
        var g = int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber);
        var b = int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber);
        return mode == CliTerminalColorMode.TrueColor ? $"{(foreground ? 38 : 48)};2;{r};{g};{b}"
            : $"{(foreground ? 38 : 48)};5;{Nearest256(r, g, b)}";
    }

    private static int Nearest256(int r, int g, int b)
    {
        // The first sixteen colours belong to the user's terminal palette;
        // only the standardized cube and grayscale ramp are predictable.
        int[] levels = [0, 95, 135, 175, 215, 255];
        var best = 16; var distance = int.MaxValue;
        for (var index = 16; index < 256; index++)
        {
            var n = index - 16;
            var cr = index < 232 ? levels[n / 36] : 8 + (index - 232) * 10;
            var cg = index < 232 ? levels[n / 6 % 6] : cr;
            var cb = index < 232 ? levels[n % 6] : cr;
            var delta = (r - cr) * (r - cr) + (g - cg) * (g - cg) + (b - cb) * (b - cb);
            if (delta < distance) { distance = delta; best = index; }
        }
        return best;
    }
}
