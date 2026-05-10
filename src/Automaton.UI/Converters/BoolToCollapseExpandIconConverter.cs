using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts a boolean IsExpanded value to an expand/collapse icon
/// </summary>
public class BoolToCollapseExpandIconConverter : IValueConverter
{
    public static readonly BoolToCollapseExpandIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isExpanded)
        {
            // Return expand icon when collapsed, collapse icon when expanded
            return isExpanded 
                ? UiIcons.Collapse 
                : UiIcons.Expand;
        }
        return UiIcons.Expand;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}