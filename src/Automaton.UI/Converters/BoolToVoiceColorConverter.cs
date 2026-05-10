using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Automaton.UI.ViewModels;

namespace Automaton.UI.Converters;

/// <summary>
/// Converts bool to color for voice recognition button
/// True = Recording (accent red) / False = Idle (dim gray)
/// </summary>
public class BoolToVoiceColorConverter : IValueConverter
{
    public static readonly BoolToVoiceColorConverter Instance = new();

    // Accent red for recording state
    private static readonly SolidColorBrush RecordingBrush = new(Color.Parse("#E74C3C"));
    private static readonly SolidColorBrush IdleBrush = new(Color.Parse("#666666"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isRecording && isRecording)
        {
            return RecordingBrush;
        }
        return IdleBrush;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts bool to accent brush for voice recognition icon
/// True = Recording (white) / False = Idle (dim)
/// </summary>
public class BoolToVoiceIconColorConverter : IValueConverter
{
    public static readonly BoolToVoiceIconColorConverter Instance = new();

    private static readonly SolidColorBrush RecordingBrush = new(Colors.White);
    private static readonly SolidColorBrush IdleBrush = new(Color.Parse("#999999"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isRecording && isRecording)
        {
            return RecordingBrush;
        }
        return IdleBrush;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts bool to color for TTS summary mode indicator
/// True = Summary mode active (accent green) / False = Raw mode (dim gray)
/// </summary>
public class BoolToSummaryModeColorConverter : IValueConverter
{
    public static readonly BoolToSummaryModeColorConverter Instance = new();

    // Accent green for summary mode active
    private static readonly SolidColorBrush SummaryModeBrush = new(Color.Parse("#27AE60"));
    private static readonly SolidColorBrush RawModeBrush = new(Color.Parse("#555555"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool isSummaryMode && isSummaryMode)
        {
            return SummaryModeBrush;
        }
        return RawModeBrush;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts TtsMode to icon color
/// Off = dim gray, Raw = white (active), Summary = accent green
/// </summary>
public class TtsModeToColorConverter : IValueConverter
{
    public static readonly TtsModeToColorConverter Instance = new();
    
    private static readonly SolidColorBrush OffBrush = new(Color.Parse("#555555"));      // Dim gray
    private static readonly SolidColorBrush RawBrush = new(Colors.White);                 // White (active)
    private static readonly SolidColorBrush SummaryBrush = new(Color.Parse("#27AE60"));   // Green

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is MainWindowViewModel.TtsModeType mode)
        {
            return mode switch
            {
                MainWindowViewModel.TtsModeType.Off => OffBrush,
                MainWindowViewModel.TtsModeType.Raw => RawBrush,
                MainWindowViewModel.TtsModeType.Summary => SummaryBrush,
                _ => OffBrush
            };
        }
        return OffBrush;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts TtsModeType to a small indicator text for the mode
/// Off = nothing, Raw = "R", Summary = "S"
/// </summary>
public class TtsModeToIndicatorConverter : IValueConverter
{
    public static readonly TtsModeToIndicatorConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is MainWindowViewModel.TtsModeType mode)
        {
            return mode switch
            {
                MainWindowViewModel.TtsModeType.Off => "",
                MainWindowViewModel.TtsModeType.Raw => "R",
                MainWindowViewModel.TtsModeType.Summary => "S",
                _ => ""
            };
        }
        return "";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

/// <summary>
/// Converts TtsModeType to indicator background color
/// Off = transparent, Raw = blue, Summary = green
/// </summary>
public class TtsModeToIndicatorColorConverter : IValueConverter
{
    public static readonly TtsModeToIndicatorColorConverter Instance = new();
    
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush RawBrush = new(Color.Parse("#3498DB"));    // Blue for Raw
    private static readonly SolidColorBrush SummaryBrush = new(Color.Parse("#27AE60")); // Green for Summary

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is MainWindowViewModel.TtsModeType mode)
        {
            return mode switch
            {
                MainWindowViewModel.TtsModeType.Off => TransparentBrush,
                MainWindowViewModel.TtsModeType.Raw => RawBrush,
                MainWindowViewModel.TtsModeType.Summary => SummaryBrush,
                _ => TransparentBrush
            };
        }
        return TransparentBrush;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
