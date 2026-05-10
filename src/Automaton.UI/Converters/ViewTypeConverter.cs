using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Automaton.UI.Converters;

public class ViewTypeToStringConverter : IValueConverter
{
    public static readonly ViewTypeToStringConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string viewType && parameter is string param)
        {
            return viewType == param;
        }
        return false;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class StringEqualsChatConverter : IValueConverter
{
    public static readonly StringEqualsChatConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // Show chat for "Chat", "ProjectThread", and "RemoteConversation" view types
        var viewType = value?.ToString();
        return viewType == "Chat" || viewType == "ProjectThread" || viewType == "RemoteConversation";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class ViewTypeToChatVisibilityConverter : IValueConverter
{
    public static readonly ViewTypeToChatVisibilityConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // Show chat for "Chat", "ProjectThread", and "RemoteConversation" view types
        var viewType = value?.ToString();
        return viewType == "Chat" || viewType == "ProjectThread" || viewType == "RemoteConversation";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class StringEqualsSettingsConverter : IValueConverter
{
    public static readonly StringEqualsSettingsConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value?.ToString() == "Settings";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converter for EffectiveViewType - handles both base ViewType and project-specific types like GoalsProject, FilesProject, ToolsProject
/// </summary>
public class EffectiveViewTypeConverter : IValueConverter
{
    public static readonly EffectiveViewTypeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string effectiveViewType && parameter is string baseParam)
        {
            // Check if the effective view type starts with the base parameter (e.g., "GoalsProject" starts with "Goals")
            return effectiveViewType.StartsWith(baseParam, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converter for ContextMenu visibility - shows context menu items only for specific ViewTypes
/// </summary>
public class ViewTypeConverter : IValueConverter
{
    public static readonly ViewTypeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string viewType && parameter is string expectedType)
        {
            return viewType == expectedType;
        }
        return false;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
