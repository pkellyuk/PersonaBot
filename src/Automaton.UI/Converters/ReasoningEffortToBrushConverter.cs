using System;
using System.Globalization;
using Automaton.Core.Models;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Automaton.UI.Converters;

/// <summary>
/// Colours the composer's thinking-effort button by how hard the model has been told to
/// think: green for a light touch, amber for medium, red for high, the accent blue for the
/// rung beyond it, and the muted text colour for off or unset. The point is that the
/// current level is readable at a glance from the far side of the room, without reading
/// the word.
/// </summary>
public class ReasoningEffortToBrushConverter : IValueConverter
{
    public static ReasoningEffortToBrushConverter Instance { get; } = new ReasoningEffortToBrushConverter();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var effort = ReasoningEffortSettings.Normalize(value as string);

        var color = effort switch
        {
            ReasoningEffortSettings.Low => ThemeColors.Success,
            ReasoningEffortSettings.Medium => ThemeColors.Warning,
            ReasoningEffortSettings.High => ThemeColors.Error,
            ReasoningEffortSettings.XHigh => ThemeColors.AccentPrimary,
            // The top rung on either ladder reads the same, so max shares xhigh's colour.
            ReasoningEffortSettings.Max => ThemeColors.AccentPrimary,
            _ => ThemeColors.TextSecondary
        };

        return new SolidColorBrush(color);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
