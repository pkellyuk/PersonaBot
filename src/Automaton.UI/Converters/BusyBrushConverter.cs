using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Automaton.UI.Converters;

/// <summary>
/// The colour of a chat's busy indicator: amber while its context is being compacted, the
/// usual accent while the model is simply working.
/// </summary>
public class BusyBrushConverter : IValueConverter
{
    public static readonly BusyBrushConverter Instance = new();

    public static IBrush For(bool isCompacting) =>
        Lookup(isCompacting ? "WarningBrush" : "ProcessingBrush") ?? (isCompacting ? Brushes.Orange : Brushes.DodgerBlue);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        For(value is true);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static IBrush? Lookup(string key)
    {
        var app = Application.Current;
        return app != null && app.TryGetResource(key, app.ActualThemeVariant, out var found) ? found as IBrush : null;
    }
}
