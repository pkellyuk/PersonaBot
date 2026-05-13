using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Automaton.UI.Converters;

public sealed class ContextUsageRingGeometryConverter : IValueConverter
{
    public static readonly ContextUsageRingGeometryConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var percent = ExtractPercent(value?.ToString());
        if (percent <= 0)
        {
            return null;
        }

        if (percent >= 100)
        {
            return Geometry.Parse("M8,2.5 A5.5,5.5 0 1 1 8,13.5 A5.5,5.5 0 1 1 8,2.5");
        }

        var angle = (-90 + (360 * percent / 100.0)) * Math.PI / 180.0;
        var x = 8 + 5.5 * Math.Cos(angle);
        var y = 8 + 5.5 * Math.Sin(angle);
        var largeArc = percent > 50 ? 1 : 0;

        return Geometry.Parse(FormattableString.Invariant($"M8,2.5 A5.5,5.5 0 {largeArc} 1 {x:0.###},{y:0.###}"));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }

    private static int ExtractPercent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var percentIndex = text.IndexOf('%');
        var numericText = percentIndex >= 0 ? text[..percentIndex] : text;
        return int.TryParse(numericText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent)
            ? Math.Clamp(percent, 0, 100)
            : 0;
    }
}
