namespace Automaton.Core.Services.ComputerUse.VirtualBox;

/// <summary>
/// Characters and key names to PS/2 set-1 scancodes for a guest using the UK (gb) keyboard layout.
///
/// A scancode names a physical key, not a character, so what a key types depends on the guest's
/// layout: VBoxManage's keyboardputstring assumes US and gets @ " # \ | ~ £ wrong on a UK guest.
/// The VPS is set up with a UK layout so Operator's own keyboard works when he takes control (XVPS.md),
/// and this is the matching map for typing into it from the host.
/// </summary>
public static class GbKeyboardLayout
{
    public const int LeftShift = 0x2A;
    public const int LeftCtrl = 0x1D;
    public const int LeftAlt = 0x38;
    public const int Extended = 0xE0;
    public const int Break = 0x80;

    /// <summary>Character -> (scancode, needs shift). Letters are added in the static constructor.</summary>
    private static readonly Dictionary<char, (int Code, bool Shift)> Characters = new()
    {
        ['1'] = (0x02, false), ['!'] = (0x02, true),
        ['2'] = (0x03, false), ['"'] = (0x03, true),
        ['3'] = (0x04, false), ['£'] = (0x04, true),
        ['4'] = (0x05, false), ['$'] = (0x05, true),
        ['5'] = (0x06, false), ['%'] = (0x06, true),
        ['6'] = (0x07, false), ['^'] = (0x07, true),
        ['7'] = (0x08, false), ['&'] = (0x08, true),
        ['8'] = (0x09, false), ['*'] = (0x09, true),
        ['9'] = (0x0A, false), ['('] = (0x0A, true),
        ['0'] = (0x0B, false), [')'] = (0x0B, true),
        ['-'] = (0x0C, false), ['_'] = (0x0C, true),
        ['='] = (0x0D, false), ['+'] = (0x0D, true),
        ['['] = (0x1A, false), ['{'] = (0x1A, true),
        [']'] = (0x1B, false), ['}'] = (0x1B, true),
        [';'] = (0x27, false), [':'] = (0x27, true),
        ['\''] = (0x28, false), ['@'] = (0x28, true),
        ['`'] = (0x29, false), ['¬'] = (0x29, true),
        ['#'] = (0x2B, false), ['~'] = (0x2B, true),
        [','] = (0x33, false), ['<'] = (0x33, true),
        ['.'] = (0x34, false), ['>'] = (0x34, true),
        ['/'] = (0x35, false), ['?'] = (0x35, true),
        ['\\'] = (0x56, false), ['|'] = (0x56, true),
        [' '] = (0x39, false),
        ['\t'] = (0x0F, false),
        ['\n'] = (0x1C, false)
    };

    /// <summary>Key names for PressKeys -> (scancode, extended).</summary>
    private static readonly Dictionary<string, (int Code, bool Extended)> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = (LeftCtrl, false), ["control"] = (LeftCtrl, false),
        ["alt"] = (LeftAlt, false),
        ["shift"] = (LeftShift, false),
        ["win"] = (0x5B, true), ["super"] = (0x5B, true), ["meta"] = (0x5B, true), ["cmd"] = (0x5B, true),
        ["enter"] = (0x1C, false), ["return"] = (0x1C, false),
        ["tab"] = (0x0F, false),
        ["esc"] = (0x01, false), ["escape"] = (0x01, false),
        ["backspace"] = (0x0E, false),
        ["space"] = (0x39, false),
        ["delete"] = (0x53, true), ["del"] = (0x53, true),
        ["insert"] = (0x52, true), ["ins"] = (0x52, true),
        ["home"] = (0x47, true), ["end"] = (0x4F, true),
        ["pageup"] = (0x49, true), ["pgup"] = (0x49, true),
        ["pagedown"] = (0x51, true), ["pgdn"] = (0x51, true),
        ["up"] = (0x48, true), ["down"] = (0x50, true), ["left"] = (0x4B, true), ["right"] = (0x4D, true),
        ["f1"] = (0x3B, false), ["f2"] = (0x3C, false), ["f3"] = (0x3D, false), ["f4"] = (0x3E, false),
        ["f5"] = (0x3F, false), ["f6"] = (0x40, false), ["f7"] = (0x41, false), ["f8"] = (0x42, false),
        ["f9"] = (0x43, false), ["f10"] = (0x44, false), ["f11"] = (0x57, false), ["f12"] = (0x58, false),
        ["menu"] = (0x5D, true), ["apps"] = (0x5D, true),
        ["printscreen"] = (0x37, true), ["prtsc"] = (0x37, true)
    };

    static GbKeyboardLayout()
    {
        const string topRow = "qwertyuiop";
        const string homeRow = "asdfghjkl";
        const string bottomRow = "zxcvbnm";
        AddRow(topRow, 0x10);
        AddRow(homeRow, 0x1E);
        AddRow(bottomRow, 0x2C);
    }

    private static void AddRow(string letters, int firstCode)
    {
        for (var i = 0; i < letters.Length; i++)
        {
            Characters[letters[i]] = (firstCode + i, false);
            Characters[char.ToUpperInvariant(letters[i])] = (firstCode + i, true);
        }
    }

    /// <summary>Whether a character can be typed on the UK layout.</summary>
    public static bool CanType(char character) => character == '\r' || Characters.ContainsKey(character);

    /// <summary>The scancodes that type one character: shift down, key down, key up, shift up.</summary>
    public static IReadOnlyList<int> ForCharacter(char character)
    {
        if (!Characters.TryGetValue(character, out var key))
        {
            throw new ArgumentException($"'{character}' (U+{(int)character:X4}) cannot be typed on the UK keyboard layout.", nameof(character));
        }

        return key.Shift
            ? new[] { LeftShift, key.Code, key.Code | Break, LeftShift | Break }
            : new[] { key.Code, key.Code | Break };
    }

    /// <summary>
    /// The scancodes for a combination like "ctrl+shift+t" or "alt+f4": every key pressed in order,
    /// then released in reverse. A single character may stand for its key ("ctrl+l", "ctrl+/").
    /// </summary>
    public static IReadOnlyList<int> ForCombination(string combination)
    {
        if (string.IsNullOrWhiteSpace(combination))
        {
            throw new ArgumentException("A key combination is required.", nameof(combination));
        }

        // "ctrl++" means ctrl and the + key: split on '+' but keep a trailing '+' as a key.
        var parts = combination.Trim().EndsWith("++", StringComparison.Ordinal)
            ? combination.Trim()[..^2].Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Append("+").ToArray()
            : combination.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var keys = new List<(int Code, bool Extended)>();
        foreach (var part in parts)
        {
            if (Keys.TryGetValue(part, out var named))
            {
                keys.Add(named);
            }
            else if (part.Length == 1 && Characters.TryGetValue(char.ToLowerInvariant(part[0]), out var character))
            {
                // The key itself; a shifted character in a combination still means its key.
                keys.Add((character.Code, false));
            }
            else
            {
                throw new ArgumentException(
                    $"Unknown key '{part}' in '{combination}'. Use ctrl, alt, shift, win, enter, tab, esc, backspace, delete, " +
                    "up, down, left, right, home, end, pageup, pagedown, f1-f12, or a single character.", nameof(combination));
            }
        }

        var codes = new List<int>();
        foreach (var key in keys)
        {
            if (key.Extended)
            {
                codes.Add(Extended);
            }

            codes.Add(key.Code);
        }

        for (var i = keys.Count - 1; i >= 0; i--)
        {
            if (keys[i].Extended)
            {
                codes.Add(Extended);
            }

            codes.Add(keys[i].Code | Break);
        }

        return codes;
    }
}
