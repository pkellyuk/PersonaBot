using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts a boolean to button text: true = "Done", false = "Cancel"
/// </summary>
public class BoolToCloseButtonTextConverter : IValueConverter
{
    public static readonly BoolToCloseButtonTextConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isComplete)
        {
            return isComplete ? "Done" : "Cancel";
        }
        return "Close";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
