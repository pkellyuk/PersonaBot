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
/// <item><c>Default</c> (and anything unknown) keeps the original amber-green
/// identity the CLI shipped with.</item>
/// <item><c>Light</c> and the desktop's light-named themes (Sunshine, Rose,
/// Mint, Sakura) switch to a dark-on-light palette.</item>
/// <item><c>Dark</c> and the dark-named themes (Grape, Forest, Ocean, Ember,
/// Slate, Midnight) switch to a neutral dark palette.</item>
/// </list>
/// Mirrors the desktop's <c>ThemeColors.FromName</c> classification so the CLI
/// and the Avalonia UI agree on what each configured theme means.
/// </summary>
internal static class CliTheme
{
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

    /// <summary>
    /// Applies the palette for <paramref name="themeName"/> by mutating the
    /// shared <see cref="ColorScheme"/> instances in place. Idempotent; safe to
    /// call again after a settings save changed the theme.
    /// </summary>
    public static void Apply(string? themeName)
    {
        var kind = NormalizeKind(themeName);
        Name = kind switch
        {
            ThemeKind.Light => "Light",
            ThemeKind.Dark => "Dark",
            _ => "Default",
        };
        IsLight = kind == ThemeKind.Light;

        // Shell chrome.
        Mutate(Colors.TopLevel, Scheme(kind, SchemeRole.TopLevel));
        Mutate(Colors.Base, Scheme(kind, SchemeRole.Base));
        Mutate(Colors.Dialog, Scheme(kind, SchemeRole.Dialog));
        Mutate(Colors.Menu, Scheme(kind, SchemeRole.Menu));
        Mutate(Colors.Error, Scheme(kind, SchemeRole.Error));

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
            // Default — the original amber-green identity, preserved verbatim.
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
