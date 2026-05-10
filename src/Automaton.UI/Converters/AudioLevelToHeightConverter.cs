using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts audio level (0-1) to height based on parameter (max height).
/// </summary>
public class AudioLevelToHeightConverter : IValueConverter
{
    public static readonly AudioLevelToHeightConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is float audioLevel)
        {
            double maxHeight = 20;
            if (parameter is string paramStr && double.TryParse(paramStr, out var parsed))
            {
                maxHeight = parsed;
            }
            else if (parameter is double paramDbl)
            {
                maxHeight = paramDbl;
            }
            
            double height = Math.Clamp(audioLevel * maxHeight, 2.0, maxHeight);
            return height;
        }
        return 2.0;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
