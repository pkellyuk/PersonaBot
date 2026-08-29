using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Automaton.UI.Converters;

/// <summary>
/// Colours the composer's Director toggle: the accent colour while this chat's Director
/// owns the composer, the muted text colour while the main chat model does. Mirrors the
/// thinking-effort button so both composer switches read the same way at a glance.
/// </summary>
public class DirectorModeToBrushConverter : IValueConverter
{
    public static DirectorModeToBrushConverter Instance { get; } = new DirectorModeToBrushConverter();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isDirector = value is true;

        return new SolidColorBrush(isDirector ? ThemeColors.AccentPrimary : ThemeColors.TextSecondary);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
