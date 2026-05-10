using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts multiple boolean values to a single boolean using AND logic.
/// </summary>
public class BoolAndConverter : IMultiValueConverter
{
    public static readonly BoolAndConverter Instance = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values == null || values.Count == 0)
            return false;

        foreach (var value in values)
        {
            if (value is bool boolValue && !boolValue)
                return false;
        }

        return true;
    }
}
