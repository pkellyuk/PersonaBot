using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts a color name to the appropriate theme-aware color.
/// Input: color name (e.g., "BackgroundPrimary")
/// Output: Color based on current theme
/// </summary>
public class ThemeColorConverter : IValueConverter
{
    public static ThemeColorConverter Instance { get; } = new ThemeColorConverter();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string colorName)
        {
            return GetThemeColor(colorName);
        }

        if (parameter is string paramColorName)
        {
            return GetThemeColor(paramColorName);
        }

        // Fallback to a default color
        return Colors.Transparent;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }

    private Color GetThemeColor(string colorName)
    {
        return colorName switch
        {
            "BackgroundPrimary" => ThemeColors.BackgroundPrimary,
            "BackgroundSecondary" => ThemeColors.BackgroundSecondary,
            "BackgroundTertiary" => ThemeColors.BackgroundTertiary,
            "BackgroundBorder" => ThemeColors.BackgroundBorder,
            "BackgroundInput" => ThemeColors.BackgroundInput,
            "BackgroundMessage" => ThemeColors.BackgroundMessage,
            "BackgroundCard" => ThemeColors.BackgroundCard,
            "BackgroundDialog" => ThemeColors.BackgroundDialog,
            "BorderPrimary" => ThemeColors.BorderPrimary,
            "BorderSecondary" => ThemeColors.BorderSecondary,
            "BorderAccent" => ThemeColors.BorderAccent,
            "BorderDivider" => ThemeColors.BorderDivider,
            "TextPrimary" => ThemeColors.TextPrimary,
            "TextSecondary" => ThemeColors.TextSecondary,
            "TextTertiary" => ThemeColors.TextTertiary,
            "TextDim" => ThemeColors.TextDim,
            "TextAccent" => ThemeColors.TextAccent,
            "TextHighlight" => ThemeColors.TextHighlight,
            "AccentPrimary" => ThemeColors.AccentPrimary,
            "AccentSecondary" => ThemeColors.AccentSecondary,
            "Success" => ThemeColors.Success,
            "Error" => ThemeColors.Error,
            "Warning" => ThemeColors.Warning,
            "AssistantMessageBackground" => ThemeColors.AssistantMessageBackground,
            "UserMessageBackground" => ThemeColors.UserMessageBackground,
            "SystemMessageBackground" => ThemeColors.SystemMessageBackground,
            "UserMessageForeground" => ThemeColors.UserMessageForeground,
            "AssistantMessageForeground" => ThemeColors.AssistantMessageForeground,
            "SystemMessageForeground" => ThemeColors.SystemMessageForeground,
            "ErrorMessageBackground" => ThemeColors.ErrorMessageBackground,
            "ToolMessageBackground" => ThemeColors.ToolMessageBackground,
            "ErrorMessageForeground" => ThemeColors.ErrorMessageForeground,
            "ToolMessageForeground" => ThemeColors.ToolMessageForeground,

            _ => Colors.Transparent
        };
    }
}
