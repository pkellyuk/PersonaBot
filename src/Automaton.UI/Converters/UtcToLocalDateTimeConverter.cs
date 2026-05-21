using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts a UTC <see cref="DateTime"/> (as stored by the calendar/inbox services) to local
/// time for display. Pass the desired format string as the ConverterParameter (defaults to
/// "MMM dd HH:mm"). Values are stored and compared in UTC internally; this is display-only.
/// </summary>
public class UtcToLocalDateTimeConverter : IValueConverter
{
    public static readonly UtcToLocalDateTimeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateTime dt)
        {
            return null;
        }

        var utc = dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        var local = utc.ToLocalTime();
        var format = parameter as string ?? "MMM dd HH:mm";
        return local.ToString(format, culture);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
