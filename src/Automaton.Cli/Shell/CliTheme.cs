using Automaton.Cli.Pages;
using Automaton.Cli.Widgets;
using Terminal.Gui;
using TAttribute = Terminal.Gui.Attribute;

namespace Automaton.Cli.Shell;

/// <summary>
/// Terminal palette for the CLI. Maps the configured <c>AppConfig.Theme</c> name
/// onto the gui.cs <c>Colors.*</c> globals (mutated in place so every view that
/// captured a reference — tree pane, status bar, help overlay, text pages, the
/// settings form, dialogs — re-themes without a view-tree walk) plus the CLI's
/// own transcript/composer schemes.
///
/// <list type="bullet">
/// <item><c>Default</c> (and anything unknown) uses the desktop Dark palette in
/// RGB/256-colour terminals; limited terminals retain the amber-green fallback.</item>
/// <item><c>Light</c> and the desktop's light-named themes (Sunshine, Rose,
/// Mint, Sakura) switch to a dark-on-light palette.</item>
/// <item><c>Dark</c> and the dark-named themes (Grape, Forest, Ocean, Ember,
/// Slate, Midnight) use their desktop surfaces, accents and selection colors.</item>
/// </list>
/// Mirrors the desktop's <c>ThemeColors.FromName</c> classification so the CLI
/// and the Avalonia UI agree on what each configured theme means.
/// </summary>
internal static class CliTheme
{
    /// <summary>Reading surface: focus retains the dialog background rather than selecting the entire text area.</summary>
    internal static ColorScheme DialogTextScheme { get; } = CreateDialogTextScheme(ThemeKind.Default);
    internal static readonly string[] AvailableNames = ["Default", "Dark", "Grape", "Forest", "Ocean", "Ember", "Slate", "Midnight", "Light", "Sunshine", "Rose", "Mint", "Sakura"];
    private enum ThemeKind
    {
        Default,
        Light,
        Dark,
    }

    private enum SchemeRole
    {
        TopLevel,
        Base,
        Dialog,
        Menu,
        Error,
        Transcript,
        TextArea,
    }

    /// <summary>Normalized theme name currently applied (for display / debug).</summary>
    public static string Name { get; private set; } = "Default";

    /// <summary>True when a light (dark-on-light) palette is active.</summary>
    public static bool IsLight { get; private set; }
    internal static CliTerminalColorMode ColorMode { get; set; }
    internal static bool UsesExtendedPalette => ColorMode != CliTerminalColorMode.Sixteen;

    /// <summary>
    /// Applies the palette for <paramref name="themeName"/> by mutating the
    /// shared <see cref="ColorScheme"/> instances in place. Idempotent; safe to
    /// call again after a settings save changed the theme.
    /// </summary>
    public static void Apply(string? themeName)
    {
        var kind = NormalizeKind(themeName);
        Name = AvailableNames.FirstOrDefault(name => string.Equals(name, themeName?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Default";
        IsLight = kind == ThemeKind.Light;

        // Shell chrome.
        Mutate(Colors.TopLevel, Scheme(kind, SchemeRole.TopLevel));
        Mutate(Colors.Base, Scheme(kind, SchemeRole.Base));
        Mutate(Colors.Dialog, Scheme(kind, SchemeRole.Dialog));
        Mutate(Colors.Menu, Scheme(kind, SchemeRole.Menu));
        Mutate(Colors.Error, Scheme(kind, SchemeRole.Error));
        Mutate(DialogTextScheme, CreateDialogTextScheme(kind));

        // Chat content (composer + transcript), same in-place approach.
        Mutate(ChatPage.TextAreaScheme, Scheme(kind, SchemeRole.TextArea));
        Mutate(ChatPage.TranscriptScheme, Scheme(kind, SchemeRole.Transcript));

        // The transcript background is a struct read per frame; flip it too.
        TranscriptView.ApplyTheme(IsLight);
    }

    /// <summary>
    /// Classifies a config theme name the same way the desktop does
    /// (<c>ThemeColors.FromName</c>): light/dark named themes join the matching
    /// base kind; anything else is the CLI's Default amber-green identity.
    /// </summary>
    private static ColorScheme CreateDialogTextScheme(ThemeKind kind)
    {
        var scheme = Scheme(kind, SchemeRole.Dialog);
        scheme.Focus = scheme.Normal;
        scheme.HotFocus = scheme.HotNormal;
        return scheme;
    }

    private static ThemeKind NormalizeKind(string? themeName) =>
        themeName?.Trim().ToLowerInvariant() switch
        {
            "light" or "sunshine" or "rose" or "mint" or "sakura" => ThemeKind.Light,
            "dark" or "grape" or "forest" or "ocean" or "ember" or "slate" or "midnight" => ThemeKind.Dark,
            _ => ThemeKind.Default,
        };

    private static void Mutate(ColorScheme target, ColorScheme source)
    {
        target.Normal = source.Normal;
        target.Focus = source.Focus;
        target.HotNormal = source.HotNormal;
        target.HotFocus = source.HotFocus;
        target.Disabled = source.Disabled;
    }

    private static ColorScheme Scheme(ThemeKind kind, SchemeRole role)
    {
        var (normalFg, normalBg, focusFg, focusBg, hotFg, disabledFg) = kind switch
        {
            ThemeKind.Light => role switch
            {
                // "Red" and "Blue" are the dark variants in gui.cs 1.19.
                SchemeRole.Error => (Color.Red, Color.White, Color.White, Color.Red, Color.Red, Color.Gray),
                SchemeRole.Transcript or SchemeRole.TextArea => (Color.Black, Color.White, Color.White, Color.Blue, Color.Blue, Color.Gray),
                _ => (Color.Black, Color.White, Color.White, Color.Blue, Color.Blue, Color.Gray),
            },
            ThemeKind.Dark => role switch
            {
                SchemeRole.Error => (Color.BrightRed, Color.Black, Color.White, Color.Red, Color.BrightRed, Color.Gray),
                SchemeRole.Transcript or SchemeRole.TextArea => (Color.White, Color.Black, Color.White, Color.Blue, Color.BrightCyan, Color.Gray),
                _ => (Color.White, Color.Black, Color.White, Color.Blue, Color.BrightCyan, Color.Gray),
            },
            // Default retains the original amber-green accents.
            _ => role switch
            {
                SchemeRole.Base => (Color.BrightGreen, Color.Black, Color.Black, Color.Brown, Color.BrightCyan, Color.Gray),
                SchemeRole.Error => (Color.BrightRed, Color.Black, Color.Black, Color.Brown, Color.BrightRed, Color.Gray),
                SchemeRole.Transcript or SchemeRole.TextArea => (Color.White, Color.Black, Color.White, Color.Black, Color.White, Color.Gray),
                // TopLevel / Dialog / Menu: bright yellow on black, focus inverted.
                _ => (Color.BrightYellow, Color.Black, Color.Black,
                    role is SchemeRole.Dialog or SchemeRole.Menu ? Color.Green : Color.Brown,
                    Color.BrightYellow, Color.Gray),
            },
        };

        if (kind == ThemeKind.Dark)
        {
            var (accent, selection) = Name switch
            {
                "Grape" => (Color.BrightMagenta, Color.Magenta),
                "Forest" => (Color.BrightGreen, Color.Green),
                "Ocean" => (Color.BrightCyan, Color.Cyan),
                "Ember" => (Color.BrightRed, Color.Red),
                "Slate" => (Color.Gray, Color.DarkGray),
                "Midnight" => (Color.BrightBlue, Color.Blue),
                _ => (Color.BrightCyan, Color.Blue)
            };
            hotFg = accent;
            focusBg = selection;
            if (role is SchemeRole.Dialog or SchemeRole.Menu) normalBg = Color.DarkGray;
        }
        else if (kind == ThemeKind.Light)
        {
            var accent = Name switch
            {
                "Sunshine" => Color.Brown,
                "Rose" => Color.Red,
                "Mint" => Color.Green,
                "Sakura" => Color.Magenta,
                _ => Color.Blue
            };
            hotFg = accent;
            focusBg = accent;
            if (role is SchemeRole.Dialog or SchemeRole.Menu) normalBg = Color.Gray;
        }

        if (kind == ThemeKind.Default && role is SchemeRole.Dialog or SchemeRole.Menu) normalBg = Color.DarkGray;

        if (UsesExtendedPalette)
        {
            // Logical slots are translated to desktop RGB surfaces by the CLI
            // driver. Limited-colour terminals retain the established schemes.
            normalFg = Color.White;
            normalBg = role switch
            {
                SchemeRole.Base => Color.Cyan,
                SchemeRole.Dialog or SchemeRole.Menu => Color.DarkGray,
                SchemeRole.TextArea => Color.Gray,
                _ => Color.Black
            };
            focusFg = Color.White;
            focusBg = role is SchemeRole.TextArea or SchemeRole.Transcript ? normalBg : Color.Magenta;
            hotFg = Color.BrightMagenta;
        }

        return new ColorScheme
        {
            Normal = TAttribute.Make(normalFg, normalBg),
            Focus = TAttribute.Make(focusFg, focusBg),
            HotNormal = TAttribute.Make(hotFg, normalBg),
            HotFocus = TAttribute.Make(focusFg, focusBg),
            Disabled = TAttribute.Make(disabledFg, normalBg),
        };
    }
}
