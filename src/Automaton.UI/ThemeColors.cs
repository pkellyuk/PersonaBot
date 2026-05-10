using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace Automaton.UI;

public static class ThemeColors
{
    public static readonly ThemeVariant Sunshine = new("Sunshine", ThemeVariant.Light);
    public static readonly ThemeVariant Grape = new("Grape", ThemeVariant.Dark);
    public static readonly ThemeVariant Rose = new("Rose", ThemeVariant.Light);
    public static readonly ThemeVariant Forest = new("Forest", ThemeVariant.Dark);
    public static readonly ThemeVariant Ocean = new("Ocean", ThemeVariant.Dark);
    public static readonly ThemeVariant Ember = new("Ember", ThemeVariant.Dark);
    public static readonly ThemeVariant Mint = new("Mint", ThemeVariant.Light);
    public static readonly ThemeVariant Slate = new("Slate", ThemeVariant.Dark);
    public static readonly ThemeVariant Sakura = new("Sakura", ThemeVariant.Light);
    public static readonly ThemeVariant Midnight = new("Midnight", ThemeVariant.Dark);

    public static ThemeVariant CurrentTheme =>
        Application.Current?.RequestedThemeVariant ?? ThemeVariant.Dark;

    public static bool IsDarkTheme => !IsLightTheme;
    public static bool IsLightTheme =>
        CurrentTheme == ThemeVariant.Light ||
        CurrentTheme == Sunshine ||
        CurrentTheme == Rose ||
        CurrentTheme == Mint ||
        CurrentTheme == Sakura;

    public static Color BackgroundPrimaryDark => Color.Parse("#0B1020");
    public static Color BackgroundSecondaryDark => Color.Parse("#121A2B");
    public static Color BackgroundTertiaryDark => Color.Parse("#182235");
    public static Color BackgroundBorderDark => Color.Parse("#2A3853");
    public static Color BackgroundInputDark => Color.Parse("#0F172A");
    public static Color BackgroundMessageDark => Color.Parse("#11192A");
    public static Color BackgroundCardDark => Color.Parse("#121A2B");
    public static Color BackgroundDialogDark => Color.Parse("#162033");
    public static Color BorderPrimaryDark => Color.Parse("#2A3853");
    public static Color BorderSecondaryDark => Color.Parse("#415271");
    public static Color BorderAccentDark => Color.Parse("#74A7FF");
    public static Color BorderDividerDark => Color.Parse("#202C43");
    public static Color TextPrimaryDark => Color.Parse("#F3F7FF");
    public static Color TextSecondaryDark => Color.Parse("#D7E0F0");
    public static Color TextTertiaryDark => Color.Parse("#A9B5CC");
    public static Color TextDimDark => Color.Parse("#76839D");
    public static Color TextAccentDark => Color.Parse("#B7D4FF");
    public static Color TextHighlightDark => Color.Parse("#FFFFFF");
    public static Color AccentPrimaryDark => Color.Parse("#4F8CFF");
    public static Color AccentSecondaryDark => Color.Parse("#2DBE9D");
    public static Color SuccessDark => Color.Parse("#34D399");
    public static Color ErrorDark => Color.Parse("#F87171");
    public static Color WarningDark => Color.Parse("#FBBF24");
    public static Color AssistantMessageBackgroundDark => Color.Parse("#1B263B");
    public static Color UserMessageBackgroundDark => Color.Parse("#2C5EE8");
    public static Color SystemMessageBackgroundDark => Color.Parse("#2A2337");
    public static Color UserMessageForegroundDark => Color.Parse("#F8FBFF");
    public static Color AssistantMessageForegroundDark => Color.Parse("#E8EEF8");
    public static Color SystemMessageForegroundDark => Color.Parse("#E4D8FF");
    public static Color ErrorMessageBackgroundDark => Color.Parse("#4A1F28");
    public static Color ToolMessageBackgroundDark => Color.Parse("#17382E");
    public static Color ErrorMessageForegroundDark => Color.Parse("#FFD9DE");
    public static Color ToolMessageForegroundDark => Color.Parse("#D5F7E5");
    public static Color ThinkBlockBackgroundDark => Color.Parse("#1A2235");
    public static Color ThinkBlockForegroundDark => Color.Parse("#A8B4C8");

    public static Color BackgroundPrimaryLight => Color.Parse("#F6F8FC");
    public static Color BackgroundSecondaryLight => Color.Parse("#EEF2F8");
    public static Color BackgroundTertiaryLight => Color.Parse("#E1E8F2");
    public static Color BackgroundBorderLight => Color.Parse("#CAD4E2");
    public static Color BackgroundInputLight => Color.Parse("#FFFFFF");
    public static Color BackgroundMessageLight => Color.Parse("#F8FAFD");
    public static Color BackgroundCardLight => Color.Parse("#FFFFFF");
    public static Color BackgroundDialogLight => Color.Parse("#F3F6FB");
    public static Color BorderPrimaryLight => Color.Parse("#CAD4E2");
    public static Color BorderSecondaryLight => Color.Parse("#A5B3C7");
    public static Color BorderAccentLight => Color.Parse("#8EB2FF");
    public static Color BorderDividerLight => Color.Parse("#D9E1EC");
    public static Color TextPrimaryLight => Color.Parse("#162033");
    public static Color TextSecondaryLight => Color.Parse("#334155");
    public static Color TextTertiaryLight => Color.Parse("#5B6B84");
    public static Color TextDimLight => Color.Parse("#7B8AA3");
    public static Color TextAccentLight => Color.Parse("#2455D6");
    public static Color TextHighlightLight => Color.Parse("#0B1220");
    public static Color AccentPrimaryLight => Color.Parse("#2563EB");
    public static Color AccentSecondaryLight => Color.Parse("#0F9F7A");
    public static Color SuccessLight => Color.Parse("#169B62");
    public static Color ErrorLight => Color.Parse("#D14343");
    public static Color WarningLight => Color.Parse("#C58A11");
    public static Color AssistantMessageBackgroundLight => Color.Parse("#FFFFFF");
    public static Color UserMessageBackgroundLight => Color.Parse("#DCE8FF");
    public static Color SystemMessageBackgroundLight => Color.Parse("#F2ECFF");
    public static Color UserMessageForegroundLight => Color.Parse("#13233F");
    public static Color AssistantMessageForegroundLight => Color.Parse("#18263F");
    public static Color SystemMessageForegroundLight => Color.Parse("#5F4C92");
    public static Color ErrorMessageBackgroundLight => Color.Parse("#FDEBEC");
    public static Color ToolMessageBackgroundLight => Color.Parse("#E8F8EF");
    public static Color ErrorMessageForegroundLight => Color.Parse("#922738");
    public static Color ToolMessageForegroundLight => Color.Parse("#1E6A4C");
    public static Color ThinkBlockBackgroundLight => Color.Parse("#E8EDF5");
    public static Color ThinkBlockForegroundLight => Color.Parse("#5A6B82");

    public static Color Transparent => Color.Parse("#00000000");

    public static Color BackgroundPrimary => GetThemeColor("BackgroundPrimary", BackgroundPrimaryDark, BackgroundPrimaryLight);
    public static Color BackgroundSecondary => GetThemeColor("BackgroundSecondary", BackgroundSecondaryDark, BackgroundSecondaryLight);
    public static Color BackgroundTertiary => GetThemeColor("BackgroundTertiary", BackgroundTertiaryDark, BackgroundTertiaryLight);
    public static Color BackgroundBorder => GetThemeColor("BackgroundBorder", BackgroundBorderDark, BackgroundBorderLight);
    public static Color BackgroundInput => GetThemeColor("BackgroundInput", BackgroundInputDark, BackgroundInputLight);
    public static Color BackgroundMessage => GetThemeColor("BackgroundMessage", BackgroundMessageDark, BackgroundMessageLight);
    public static Color BackgroundCard => GetThemeColor("BackgroundCard", BackgroundCardDark, BackgroundCardLight);
    public static Color BackgroundDialog => GetThemeColor("BackgroundDialog", BackgroundDialogDark, BackgroundDialogLight);
    public static Color BorderPrimary => GetThemeColor("BorderPrimary", BorderPrimaryDark, BorderPrimaryLight);
    public static Color BorderSecondary => GetThemeColor("BorderSecondary", BorderSecondaryDark, BorderSecondaryLight);
    public static Color BorderAccent => GetThemeColor("BorderAccent", BorderAccentDark, BorderAccentLight);
    public static Color BorderDivider => GetThemeColor("BorderDivider", BorderDividerDark, BorderDividerLight);
    public static Color TextPrimary => GetThemeColor("TextPrimary", TextPrimaryDark, TextPrimaryLight);
    public static Color TextSecondary => GetThemeColor("TextSecondary", TextSecondaryDark, TextSecondaryLight);
    public static Color TextTertiary => GetThemeColor("TextTertiary", TextTertiaryDark, TextTertiaryLight);
    public static Color TextDim => GetThemeColor("TextDim", TextDimDark, TextDimLight);
    public static Color TextAccent => GetThemeColor("TextAccent", TextAccentDark, TextAccentLight);
    public static Color TextHighlight => GetThemeColor("TextHighlight", TextHighlightDark, TextHighlightLight);
    public static Color AccentPrimary => GetThemeColor("AccentPrimary", AccentPrimaryDark, AccentPrimaryLight);
    public static Color AccentSecondary => GetThemeColor("AccentSecondary", AccentSecondaryDark, AccentSecondaryLight);
    public static Color Success => GetThemeColor("Success", SuccessDark, SuccessLight);
    public static Color Error => GetThemeColor("Error", ErrorDark, ErrorLight);
    public static Color Warning => GetThemeColor("Warning", WarningDark, WarningLight);
    public static Color Processing => AccentPrimary;
    public static Color AssistantMessageBackground => GetThemeColor("AssistantMessageBackground", AssistantMessageBackgroundDark, AssistantMessageBackgroundLight);
    public static Color UserMessageBackground => GetThemeColor("UserMessageBackground", UserMessageBackgroundDark, UserMessageBackgroundLight);
    public static Color SystemMessageBackground => GetThemeColor("SystemMessageBackground", SystemMessageBackgroundDark, SystemMessageBackgroundLight);
    public static Color UserMessageForeground => GetThemeColor("UserMessageForeground", UserMessageForegroundDark, UserMessageForegroundLight);
    public static Color AssistantMessageForeground => GetThemeColor("AssistantMessageForeground", AssistantMessageForegroundDark, AssistantMessageForegroundLight);
    public static Color SystemMessageForeground => GetThemeColor("SystemMessageForeground", SystemMessageForegroundDark, SystemMessageForegroundLight);
    public static Color ErrorMessageBackground => GetThemeColor("ErrorMessageBackground", ErrorMessageBackgroundDark, ErrorMessageBackgroundLight);
    public static Color ToolMessageBackground => GetThemeColor("ToolMessageBackground", ToolMessageBackgroundDark, ToolMessageBackgroundLight);
    public static Color ErrorMessageForeground => GetThemeColor("ErrorMessageForeground", ErrorMessageForegroundDark, ErrorMessageForegroundLight);
    public static Color ToolMessageForeground => GetThemeColor("ToolMessageForeground", ToolMessageForegroundDark, ToolMessageForegroundLight);
    public static Color ThinkBlockBackground => GetThemeColor("ThinkBlockBackground", ThinkBlockBackgroundDark, ThinkBlockBackgroundLight);
    public static Color ThinkBlockForeground => GetThemeColor("ThinkBlockForeground", ThinkBlockForegroundDark, ThinkBlockForegroundLight);

    public static SolidColorBrush CreateBrush(Color color) => new(color);
    public static string ToHexString(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    public static SolidColorBrush BackgroundPrimaryBrush => CreateBrush(BackgroundPrimary);
    public static SolidColorBrush BackgroundSecondaryBrush => CreateBrush(BackgroundSecondary);
    public static SolidColorBrush TextPrimaryBrush => CreateBrush(TextPrimary);
    public static SolidColorBrush AccentPrimaryBrush => CreateBrush(AccentPrimary);
    public static SolidColorBrush ProcessingBrush => CreateBrush(Processing);

    public static ThemeVariant FromName(string? themeName) =>
        themeName?.Trim().ToLowerInvariant() switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            "sunshine" => Sunshine,
            "grape" => Grape,
            "rose" => Rose,
            "forest" => Forest,
            "ocean" => Ocean,
            "ember" => Ember,
            "mint" => Mint,
            "slate" => Slate,
            "sakura" => Sakura,
            "midnight" => Midnight,
            _ => ThemeVariant.Default
        };

    private static Color GetThemeColor(string resourceKey, Color darkFallback, Color lightFallback)
    {
        var app = Application.Current;
        if (app?.Resources.TryGetResource(resourceKey, CurrentTheme, out var resource) == true && resource is Color color)
        {
            return color;
        }

        return IsDarkTheme ? darkFallback : lightFallback;
    }
}
