using System;
using System.Collections;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts a collection or integer count to boolean (true if count > 0)
/// </summary>
public class CountToBooleanConverter : IValueConverter
{
    public static readonly CountToBooleanConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            int count => count > 0,
            ICollection collection => collection.Count > 0,
            _ => false
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
