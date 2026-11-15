using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// PersonaBot's line icons: drawn on a 24 × 24 grid with round 1.8-pixel strokes (filled where noted), so every
/// toolbar and list uses one consistent, crisp set at any size.
/// </summary>
public static class UiIcons
{
    public const string Pause = "M9,5 V19 M15,5 V19";
    public const string Play = "M8,5 L18,12 L8,19 Z";
    public const string Freeze = "M12,3 V21 M4.2,7.5 L19.8,16.5 M4.2,16.5 L19.8,7.5 M9.5,4.5 L12,7 L14.5,4.5 M9.5,19.5 L12,17 L14.5,19.5";
    public const string Draw = "M4,20 L4.8,16.2 L15.5,5.5 L18.5,8.5 L7.8,19.2 Z M13.5,7.5 L16.5,10.5";
    public const string Undo = "M9,6 L4,11 L9,16 M4,11 H14.5 A5,5 0 0 1 14.5,21 H11";
    public const string Erase = "M8,20 H20 M5,15 L14,6 L19,11 L11,19 H8 L5,16 Z M9.5,10.5 L14.5,15.5";
    public const string Attach = "M20,11.5 L12,19.5 A5,5 0 0 1 5,12.5 L13,4.5 A3.3,3.3 0 0 1 17.7,9.2 L9.9,17 A1.6,1.6 0 0 1 7.6,14.7 L14.8,7.5";
    public const string Camera = "M4,8 H8 L9.5,5.5 H14.5 L16,8 H20 V19 H4 Z M9,13 A3,3 0 1 0 15,13 A3,3 0 1 0 9,13";
    /// <summary>Filled.</summary>
    public const string Record = "M6,12 A6,6 0 1 0 18,12 A6,6 0 1 0 6,12 Z";
    /// <summary>Filled.</summary>
    public const string Stop = "M7,7 H17 V17 H7 Z";
    public const string Tags = "M4,9 V4 H9 M15,4 H20 V9 M20,15 V20 H15 M9,20 H4 V15 M8.5,8.5 H15.5 V15.5 H8.5 Z";
    public const string ChevronLeft = "M15,5 L8,12 L15,19";
    public const string ChevronRight = "M9,5 L16,12 L9,19";
    public const string ChevronDown = "M5,9 L12,16 L19,9";
    public const string ChevronUp = "M5,15 L12,8 L19,15";
    public const string Plus = "M12,5 V19 M5,12 H19";
    public const string Chat = "M4,5 H20 V16 H10 L6,20 V16 H4 Z";
    public const string Calendar = "M4,6 H20 V20 H4 Z M4,10 H20 M8,3 V7 M16,3 V7 M8,14 H10 M14,14 H16 M8,17 H10";
    public const string Machine = "M3,5 H21 V16 H3 Z M9,20 H15 M12,16 V20";
    public const string Settings = "M12,15 A3,3 0 1 0 12,9 A3,3 0 1 0 12,15 Z M12,2 V5 M12,19 V22 M2,12 H5 M19,12 H22 M4.9,4.9 L7,7 M17,17 L19.1,19.1 M4.9,19.1 L7,17 M17,7 L19.1,4.9";
    public const string Fullscreen = "M4,9 V4 H9 M20,9 V4 H15 M4,15 V20 H9 M20,15 V20 H15";
    public const string ExitFullscreen = "M9,4 V9 H4 M15,4 V9 H20 M9,20 V15 H4 M15,20 V15 H20";
    public const string Close = "M6,6 L18,18 M18,6 L6,18";
    public const string Folder = "M3,6 H9 L11,8 H21 V19 H3 Z";
    public const string Delete = "M5,7 H19 M10,7 V4 H14 V7 M7,7 L8,20 H16 L17,7 M10,11 V16 M14,11 V16";
    public const string Pin = "M12,16 V21 M8.5,3 H15.5 L14.5,8.5 L18,12.5 V13.5 H6 V12.5 L9.5,8.5 Z";

    /// <summary>An icon <paramref name="size"/> pixels square, stroked (or filled) in <paramref name="colour"/>.</summary>
    public static Control Icon(string data, IBrush colour, double size = 16, bool filled = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(data);
        ArgumentNullException.ThrowIfNull(colour);
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data), Stroke = filled ? null : colour, Fill = filled ? colour : null, StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, VerticalAlignment = VerticalAlignment.Center };
    }
}

/// <summary>
/// The look shared by PersonaBot's toolbars and lists: quiet transparent buttons that light up on hover and when
/// checked, inside a rounded bar. Done by overriding Fluent's button resources on the container, so every button
/// in it, including toggles, follows without its own styling.
/// </summary>
public static class UiKit
{
    public const string BarBackground = "#0E1628";
    public const string BarBorder = "#22304A";
    public const string Hover = "#1C2944";
    public const string Pressed = "#26365A";
    public const string Checked = "#2A4579";
    public const string Text = "#D7E0F0";
    public const string Muted = "#8E9AB3";

    /// <summary>Applies the quiet button look to everything inside <paramref name="container"/>.</summary>
    public static void QuietButtons(Control container)
    {
        ArgumentNullException.ThrowIfNull(container);
        var transparent = Brushes.Transparent;
        IBrush B(string colour) => new SolidColorBrush(Color.Parse(colour));
        var r = container.Resources;
        r["ButtonBackground"] = transparent; r["ButtonBackgroundPointerOver"] = B(Hover); r["ButtonBackgroundPressed"] = B(Pressed); r["ButtonBackgroundDisabled"] = transparent;
        r["ButtonBorderBrush"] = transparent; r["ButtonBorderBrushPointerOver"] = transparent; r["ButtonBorderBrushPressed"] = transparent; r["ButtonBorderBrushDisabled"] = transparent;
        r["ButtonForeground"] = B(Text); r["ButtonForegroundPointerOver"] = Brushes.White; r["ButtonForegroundPressed"] = Brushes.White; r["ButtonForegroundDisabled"] = B(Text);
        r["ToggleButtonBackground"] = transparent; r["ToggleButtonBackgroundPointerOver"] = B(Hover); r["ToggleButtonBackgroundPressed"] = B(Pressed); r["ToggleButtonBackgroundDisabled"] = transparent;
        r["ToggleButtonBackgroundChecked"] = B(Checked); r["ToggleButtonBackgroundCheckedPointerOver"] = B("#33528C"); r["ToggleButtonBackgroundCheckedPressed"] = B(Pressed);
        r["ToggleButtonBorderBrush"] = transparent; r["ToggleButtonBorderBrushPointerOver"] = transparent; r["ToggleButtonBorderBrushPressed"] = transparent;
        r["ToggleButtonBorderBrushChecked"] = transparent; r["ToggleButtonBorderBrushCheckedPointerOver"] = transparent; r["ToggleButtonBorderBrushDisabled"] = transparent;
        r["ToggleButtonForeground"] = B(Text); r["ToggleButtonForegroundPointerOver"] = Brushes.White; r["ToggleButtonForegroundChecked"] = Brushes.White;
        r["ToggleButtonForegroundCheckedPointerOver"] = Brushes.White; r["ToggleButtonForegroundDisabled"] = B(Text);
    }

    /// <summary>The rounded bar a toolbar sits in.</summary>
    public static Border Bar(Control content) => new()
    {
        Child = content ?? throw new ArgumentNullException(nameof(content)),
        Background = new SolidColorBrush(Color.Parse(BarBackground)), BorderBrush = new SolidColorBrush(Color.Parse(BarBorder)),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(4)
    };

    /// <summary>A thin upright line between groups.</summary>
    public static Control Separator() => new Border
    {
        Width = 1, Height = 22, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.Parse("#2A3853"))
    };

    /// <summary>
    /// Gives a toolbar button its icon and label (icon only when <paramref name="iconOnly"/>, with the label as its tip),
    /// and dims it while disabled. Call again to change either; the button keeps its own click handling.
    /// </summary>
    public static void Look(ContentControl button, string icon, string label, bool iconOnly, string? colour = null, bool filled = false, string? tip = null)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var brush = new SolidColorBrush(Color.Parse(colour ?? Text));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(UiIcons.Icon(icon, brush, 16, filled));
        if (!iconOnly) row.Children.Add(new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center });
        button.Content = row;
        button.Padding = iconOnly ? new Thickness(8, 7) : new Thickness(10, 7);
        button.CornerRadius = new CornerRadius(7);
        button.MinHeight = 32;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(button, tip ?? label);
        if (button.Tag is not "dims")
        {
            button.Tag = "dims";
            button.Opacity = button.IsEnabled ? 1 : 0.38;
            button.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Input.InputElement.IsEnabledProperty) button.Opacity = button.IsEnabled ? 1 : 0.38; };
        }
        Trace.WriteLineIf(Debugger.IsAttached, $"UiKit.Look: {label}{(iconOnly ? " (icon only)" : "")}");
    }
}
