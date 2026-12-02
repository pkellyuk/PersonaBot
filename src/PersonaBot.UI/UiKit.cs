using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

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
    public const string Goals = "M21,12 A9,9 0 1 0 3,12 A9,9 0 1 0 21,12 M17,12 A5,5 0 1 0 7,12 A5,5 0 1 0 17,12 M12,11 V13";
    public const string ChevronLeft = "M15,5 L8,12 L15,19";
    public const string ChevronRight = "M9,5 L16,12 L9,19";
    public const string ChevronDown = "M5,9 L12,16 L19,9";
    public const string ChevronUp = "M5,15 L12,8 L19,15";
    public const string Plus = "M12,5 V19 M5,12 H19";
    public const string Chat = "M4,5 H20 V16 H10 L6,20 V16 H4 Z";
    public const string Calendar = "M4,6 H20 V20 H4 Z M4,10 H20 M8,3 V7 M16,3 V7 M8,14 H10 M14,14 H16 M8,17 H10";
    public const string Machine = "M3,5 H21 V16 H3 Z M9,20 H15 M12,16 V20";
    /// <summary>Two screens, one behind the other: switching between the main display and a bot's own.</summary>
    public const string Screens = "M7,7 V4 H21 V13 H18 M3,8 H17 V18 H3 Z M7,21 H13 M10,18 V21";
    public const string Settings = "M12,15 A3,3 0 1 0 12,9 A3,3 0 1 0 12,15 Z M12,2 V5 M12,19 V22 M2,12 H5 M19,12 H22 M4.9,4.9 L7,7 M17,17 L19.1,19.1 M4.9,19.1 L7,17 M17,7 L19.1,4.9";
    public const string Fullscreen = "M4,9 V4 H9 M20,9 V4 H15 M4,15 V20 H9 M20,15 V20 H15";
    public const string ExitFullscreen = "M9,4 V9 H4 M15,4 V9 H20 M9,20 V15 H4 M15,20 V15 H20";
    public const string Close = "M6,6 L18,18 M18,6 L6,18";
    public const string Folder = "M3,6 H9 L11,8 H21 V19 H3 Z";
    public const string Delete = "M5,7 H19 M10,7 V4 H14 V7 M7,7 L8,20 H16 L17,7 M10,11 V16 M14,11 V16";
    public const string Pin = "M12,16 V21 M8.5,3 H15.5 L14.5,8.5 L18,12.5 V13.5 H6 V12.5 L9.5,8.5 Z";
    public const string Minus = "M6,12 H18";
    /// <summary>Several lines with a return: multiline input.</summary>
    public const string Multiline = "M4,6 H20 M4,11 H20 M4,16 H11 M20,14 V17 A2,2 0 0 1 18,19 H14 M16,17 L14,19 L16,21";
    public const string Restart = "M19.5,12 A7.5,7.5 0 1 1 16.8,6.2 M17,2.5 V6.5 H13";
    /// <summary>Filled.</summary>
    public const string Send = "M4,4.5 L20.5,12 L4,19.5 L6.5,12 Z";
    /// <summary>Out of a box: open the full window, export.</summary>
    public const string OpenOut = "M14,4 H20 V10 M20,4 L11,13 M18,14 V20 H4 V6 H10";
    public const string Export = "M12,15 V3.5 M7.5,8 L12,3.5 L16.5,8 M5,13 V20 H19 V13";
    public const string ClearChat = "M4,5 H20 V16 H10 L6,20 V16 H4 Z M9.5,8 L14.5,13 M14.5,8 L9.5,13";
    public const string Thinking = "M9,17.5 H15 M10,20.5 H14 M12,3 A6,6 0 0 0 8.2,13.6 C9,14.3 9,15 9,15.5 H15 C15,15 15,14.3 15.8,13.6 A6,6 0 0 0 12,3 Z";
    public const string ToolCalls = "M8,7 L3.5,12 L8,17 M16,7 L20.5,12 L16,17 M13.5,5 L10.5,19";
    /// <summary>A window lifted off the page: float the chat.</summary>
    public const string Float = "M8,8 H20 V19 H8 Z M4,15 V4 H16";
    public const string PopOut = "M13,4 H20 V11 M20,4 L11,13 M9,5 H4 V20 H19 V15";
    public const string PopIn = "M13,4 H20 V20 H4 V11 M4,4 L12,12 M6,12 H12 V6";
    public const string DockLeft = "M3,5 H21 V19 H3 Z M9,5 V19";
    public const string DockRight = "M3,5 H21 V19 H3 Z M15,5 V19";
    public const string DockTop = "M3,5 H21 V19 H3 Z M3,10 H21";
    public const string DockBottom = "M3,5 H21 V19 H3 Z M3,14 H21";
    /// <summary>A microphone: speak instead of typing.</summary>
    public const string Microphone = "M9,5.5 A3,3 0 0 1 15,5.5 V11 A3,3 0 0 1 9,11 Z M5.5,10.5 A6.5,6.5 0 0 0 18.5,10.5 M12,17 V21 M8.5,21 H15.5";
    /// <summary>Broadcast waves round a dot: Live voice, a hands-free conversation.</summary>
    public const string Live = "M12,10.5 A1.5,1.5 0 1 1 12,13.5 A1.5,1.5 0 1 1 12,10.5 Z M8.2,8.2 A5.4,5.4 0 0 0 8.2,15.8 M15.8,8.2 A5.4,5.4 0 0 1 15.8,15.8 M5.3,5.3 A9.5,9.5 0 0 0 5.3,18.7 M18.7,5.3 A9.5,9.5 0 0 1 18.7,18.7";
    /// <summary>A loudspeaker struck through: muted.</summary>
    public const string SpeakerOff = "M4,9.5 H8 L13,5 V19 L8,14.5 H4 Z M16.5,9.5 L21.5,14.5 M21.5,9.5 L16.5,14.5";
    /// <summary>A loudspeaker with sound: read aloud.</summary>
    public const string Speaker = "M4,9.5 H8 L13,5 V19 L8,14.5 H4 Z M16.2,9.2 A4,4 0 0 1 16.2,14.8 M18.8,6.6 A7.6,7.6 0 0 1 18.8,17.4";
    public const string Report ="M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,12 H16 M9,15.5 H16 M9,19 H13";

    /// <summary>The dock icon for a chat position (Left, Right, Top or Bottom).</summary>
    public static string DockFor(string position) => position switch
    {
        "Left" => DockLeft,
        "Top" => DockTop,
        "Bottom" => DockBottom,
        _ => DockRight
    };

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

/// <summary>The app's button looks.</summary>
public enum ButtonKind
{
    /// <summary>A page's or dialog's main action: filled blue.</summary>
    Primary,
    /// <summary>Every other action: a quiet filled button with a faint edge.</summary>
    Secondary,
    /// <summary>Deleting or removing, offered among other actions: red text, red when pointed at.</summary>
    Danger,
    /// <summary>The confirming button of a "this can't be undone" dialog: filled red.</summary>
    Destroy,
    /// <summary>Headers, title bars and toolbars: no fill until pointed at.</summary>
    Quiet
}

/// <summary>
/// The look shared by PersonaBot's toolbars and lists: quiet transparent buttons that light up on hover and when
/// checked, inside a rounded bar. Done by overriding Fluent's button resources on the container, so every button
/// in it, including toggles, follows without its own styling.
/// </summary>
public static class UiKit
{
    /// <summary>A choice in a list whose saved value stays English (an id) while the person reads it in their language.</summary>
    public sealed record Choice(string Id, string Label) { public override string ToString() => Label; }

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
        IBrush B(string colour) => UiAppearance.Brush(colour);
        var r = container.Resources;
        r["ButtonBackground"] = transparent; r["ButtonBackgroundPointerOver"] = B(Hover); r["ButtonBackgroundPressed"] = B(Pressed); r["ButtonBackgroundDisabled"] = transparent;
        r["ButtonBorderBrush"] = transparent; r["ButtonBorderBrushPointerOver"] = transparent; r["ButtonBorderBrushPressed"] = transparent; r["ButtonBorderBrushDisabled"] = transparent;
        r["ButtonForeground"] = B(Text); r["ButtonForegroundPointerOver"] = B(Text); r["ButtonForegroundPressed"] = B(Text); r["ButtonForegroundDisabled"] = B(Text);
        r["ToggleButtonBackground"] = transparent; r["ToggleButtonBackgroundPointerOver"] = B(Hover); r["ToggleButtonBackgroundPressed"] = B(Pressed); r["ToggleButtonBackgroundDisabled"] = transparent;
        r["ToggleButtonBackgroundChecked"] = B(Checked); r["ToggleButtonBackgroundCheckedPointerOver"] = B("#33528C"); r["ToggleButtonBackgroundCheckedPressed"] = B(Pressed);
        r["ToggleButtonBorderBrush"] = transparent; r["ToggleButtonBorderBrushPointerOver"] = transparent; r["ToggleButtonBorderBrushPressed"] = transparent;
        r["ToggleButtonBorderBrushChecked"] = transparent; r["ToggleButtonBorderBrushCheckedPointerOver"] = transparent; r["ToggleButtonBorderBrushDisabled"] = transparent;
        r["ToggleButtonForeground"] = B(Text); r["ToggleButtonForegroundPointerOver"] = B(Text); r["ToggleButtonForegroundChecked"] = B(Text);
        r["ToggleButtonForegroundCheckedPointerOver"] = B(Text); r["ToggleButtonForegroundDisabled"] = B(Text);
    }

    public const string Accent = "#3D6FE0";
    public const string AccentHover = "#4C7EF0";
    public const string AccentPressed = "#3260C8";
    public const string Field = "#17213A";
    public const string FieldBorder = "#2A3853";
    public const string Danger = "#F08A8A";
    public const string DangerFill = "#7F1D1D";

    /// <summary>
    /// Gives a button one of the app's four looks (see <see cref="ButtonKind"/>) by overriding Fluent's resources on the
    /// button itself, so hover, pressed and disabled follow, and rounds and sizes it like the toolbars.
    /// </summary>
    public static T Kind<T>(T button, ButtonKind kind) where T : Button
    {
        ArgumentNullException.ThrowIfNull(button);
        IBrush B(string colour) => UiAppearance.Brush(colour);
        var r = button.Resources;
        var transparent = Brushes.Transparent;
        var (fill, hover, pressed, border, text, hoverText) = kind switch
        {
            ButtonKind.Primary => (B(Accent), B(AccentHover), B(AccentPressed), (IBrush)transparent, B("ON_ACCENT"), B("ON_ACCENT")),
            ButtonKind.Danger => (B(Field), B(DangerFill), B("#6A1818"), B(FieldBorder), B(Danger), Brushes.White),
            ButtonKind.Destroy => (B("#B4232F"), B("#C83440"), B("#9A1E28"), transparent, Brushes.White, Brushes.White),
            ButtonKind.Quiet => (transparent, B(Hover), B(Pressed), transparent, B(Text), B(Text)),
            _ => (B(Field), B(Hover), B(Pressed), B(FieldBorder), B(Text), B(Text))
        };
        r["ButtonBackground"] = fill; r["ButtonBackgroundPointerOver"] = hover; r["ButtonBackgroundPressed"] = pressed;
        r["ButtonBackgroundDisabled"] = kind == ButtonKind.Quiet ? transparent : B(Field);
        r["ButtonBorderBrush"] = border; r["ButtonBorderBrushPointerOver"] = kind is ButtonKind.Primary or ButtonKind.Quiet or ButtonKind.Destroy ? transparent : B("#3A4C70");
        r["ButtonBorderBrushPressed"] = border; r["ButtonBorderBrushDisabled"] = kind is ButtonKind.Primary or ButtonKind.Quiet or ButtonKind.Destroy ? transparent : B(FieldBorder);
        r["ButtonForeground"] = text; r["ButtonForegroundPointerOver"] = hoverText; r["ButtonForegroundPressed"] = hoverText; r["ButtonForegroundDisabled"] = B(Muted);
        button.CornerRadius = new CornerRadius(7);
        button.BorderThickness = new Thickness(kind is ButtonKind.Secondary or ButtonKind.Danger ? 1 : 0);
        button.FontWeight = FontWeight.Medium;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        // Opacity shows disabled for every kind, as on the toolbars.
        if (button.Tag is not "dims")
        {
            button.Tag = "dims";
            button.Opacity = button.IsEnabled ? 1 : 0.45;
            button.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Input.InputElement.IsEnabledProperty) button.Opacity = button.IsEnabled ? 1 : 0.45; };
        }
        return button;
    }

    /// <summary>A text button of the given kind, optionally with an icon before the label.</summary>
    public static Button TextButton(string label, ButtonKind kind = ButtonKind.Secondary, string? icon = null, bool filledIcon = false, bool small = false, bool enabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var button = Kind(new Button { IsEnabled = enabled }, kind);
        SetText(button, label, icon, filledIcon, small, IconColour(kind));
        Trace.WriteLineIf(Debugger.IsAttached, $"UiKit.TextButton: {label} ({kind})");
        return button;
    }

    /// <summary>The colour an icon is drawn in on a button of this kind (matching its text).</summary>
    public static string IconColour(ButtonKind kind) => kind switch
    {
        ButtonKind.Primary => "ON_ACCENT",
        ButtonKind.Destroy => "#FFFFFF",
        ButtonKind.Danger => Danger,
        _ => Text
    };

    /// <summary>Changes a text button's label (and icon) keeping its kind and size.</summary>
    public static void SetText(ContentControl button, string label, string? icon = null, bool filledIcon = false, bool small = false, string? iconColour = null)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var text = new TextBlock { Text = label, FontSize = small ? 12 : 13, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        if (icon == null) button.Content = text;
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(UiIcons.Icon(icon, UiAppearance.Brush(iconColour ?? Text), small ? 13 : 15, filledIcon));
            row.Children.Add(text);
            button.Content = row;
        }
        button.Padding = small ? new Thickness(10, 4) : new Thickness(14, 7);
        button.MinHeight = small ? 26 : 34;
    }

    /// <summary>Gives a drop-down the field look of the Secondary buttons beside it (fill, faint edge, rounded, same height).</summary>
    public static T FieldLook<T>(T combo) where T : Avalonia.Controls.Primitives.TemplatedControl
    {
        ArgumentNullException.ThrowIfNull(combo);
        IBrush B(string colour) => UiAppearance.Brush(colour);
        var r = combo.Resources;
        combo.Background = B(Field); combo.Foreground = B(Text); combo.BorderBrush = B(FieldBorder);
        combo.BorderThickness = new Thickness(1);
        r["TextControlBackground"] = B(Field); r["TextControlBackgroundPointerOver"] = B(Hover); r["TextControlBackgroundFocused"] = B(Field);
        r["TextControlForeground"] = B(Text); r["TextControlForegroundFocused"] = B(Text);
        r["TextControlBorderBrush"] = B(FieldBorder); r["TextControlBorderBrushFocused"] = B(Accent);
        r["TextControlPlaceholderForeground"] = B(Muted); r["TextControlPlaceholderForegroundFocused"] = B(Muted);
        r["ComboBoxBackground"] = B(Field); r["ComboBoxBackgroundPointerOver"] = B(Hover); r["ComboBoxBackgroundPressed"] = B(Pressed);
        r["ComboBoxBackgroundFocused"] = B(Field); r["ComboBoxBackgroundDisabled"] = B(Field);
        r["ComboBoxBorderBrush"] = B(FieldBorder); r["ComboBoxBorderBrushPointerOver"] = B("#3A4C70"); r["ComboBoxBorderBrushPressed"] = B("#3A4C70");
        r["ComboBoxBorderBrushFocused"] = B(FieldBorder); r["ComboBoxBorderBrushDisabled"] = B(FieldBorder);
        r["ComboBoxForeground"] = B(Text); r["ComboBoxForegroundPointerOver"] = B(Text); r["ComboBoxDropDownGlyphForeground"] = B(Muted);
        combo.CornerRadius = new CornerRadius(7);
        combo.MinHeight = 32;
        combo.FontSize = 12.5;
        combo.FontWeight = FontWeight.Medium;
        combo.Padding = new Thickness(12, 5, 8, 5);
        combo.VerticalAlignment = VerticalAlignment.Center;
        return combo;
    }

    /// <summary>A quiet icon-only button, with its label as the tip.</summary>
    public static Button IconButton(string icon, string tip, bool small = false, bool filled = false, string? colour = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        ArgumentException.ThrowIfNullOrWhiteSpace(tip);
        var button = Kind(new Button(), ButtonKind.Quiet);
        SetIcon(button, icon, small, filled, colour);
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>Changes an icon button's icon.</summary>
    public static void SetIcon(ContentControl button, string icon, bool small = false, bool filled = false, string? colour = null)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        button.Content = UiIcons.Icon(icon, UiAppearance.Brush(colour ?? Text), small ? 14 : 16, filled);
        button.Padding = small ? new Thickness(6, 5) : new Thickness(8, 7);
        button.MinHeight = small ? 26 : 32;
        button.CornerRadius = new CornerRadius(small ? 6 : 7);
        button.VerticalAlignment = VerticalAlignment.Center;
    }

    /// <summary>
    /// A collapsible section, after VRX's Expert settings: a rounded card whose header row (a chevron that turns, the
    /// title, and an optional one-line summary) opens and closes it. <paramref name="toggled"/> hears each change, so
    /// the open sections can be remembered.
    /// </summary>
    public static Border Section(string title, Control body, bool open, Action<bool>? toggled = null, string? summary = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(body);
        IBrush B(string colour) => UiAppearance.Brush(colour);
        var chevron = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 0 0 L 5 5 L 0 10"), Stroke = B("#4F8CFF"), StrokeThickness = 2, Width = 8, Height = 10,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0),
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative)
        };
        var heading = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        heading.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold });
        var line = new TextBlock { Text = summary ?? "", FontSize = 12, Foreground = B(Muted), TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = !string.IsNullOrEmpty(summary) };
        heading.Children.Add(line);
        var row = new DockPanel();
        DockPanel.SetDock(chevron, Dock.Left);
        row.Children.Add(chevron);
        row.Children.Add(heading);
        var header = new Avalonia.Controls.Primitives.ToggleButton
        {
            Content = row, IsChecked = open, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(18, 12), CornerRadius = new CornerRadius(12), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        var r = header.Resources;
        r["ToggleButtonBackground"] = Brushes.Transparent; r["ToggleButtonBackgroundChecked"] = Brushes.Transparent;
        r["ToggleButtonBackgroundPointerOver"] = B("#1F2C44"); r["ToggleButtonBackgroundCheckedPointerOver"] = B("#1F2C44");
        r["ToggleButtonBackgroundPressed"] = B(Pressed); r["ToggleButtonBackgroundCheckedPressed"] = B(Pressed);
        foreach (var key in new[] { "ToggleButtonBorderBrush", "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushPointerOver", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushPressed", "ToggleButtonBorderBrushCheckedPressed" })
            r[key] = Brushes.Transparent;
        foreach (var key in new[] { "ToggleButtonForeground", "ToggleButtonForegroundChecked", "ToggleButtonForegroundPointerOver", "ToggleButtonForegroundCheckedPointerOver", "ToggleButtonForegroundPressed", "ToggleButtonForegroundCheckedPressed" })
            r[key] = B(Text);
        var content = new Border { Child = body, Padding = new Thickness(22, 0, 22, 18), IsVisible = open };
        void Show(bool isOpen)
        {
            content.IsVisible = isOpen;
            chevron.RenderTransform = new RotateTransform(isOpen ? 90 : 0);
        }
        Show(open);
        header.IsCheckedChanged += (_, _) =>
        {
            var isOpen = header.IsChecked == true;
            Show(isOpen);
            Trace.WriteLine($"UiKit.Section: {title} {(isOpen ? "opened" : "closed")}");
            toggled?.Invoke(isOpen);
        };
        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(content);
        return new Border
        {
            Child = stack, Background = B("#121C30"), BorderBrush = B(BarBorder), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 0, 10)
        };
    }

    /// <summary>
    /// Gives every right-click menu in the app PersonaBot's look: a dark rounded card with a faint edge and padding,
    /// rounded rows that light up like the toolbar's buttons, and muted dividers. Done once, on the application, by
    /// overriding Fluent's menu resources (names checked in Avalonia.Themes.Fluent 12.0.2) and two small styles.
    /// </summary>
    public static void StyleMenus(Avalonia.Application app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Trace.WriteLine("UiKit.StyleMenus enter: overriding the application's menu resources");
        IBrush B(string colour) => UiAppearance.Brush(colour);
        var r = app.Resources;
        r["MenuFlyoutPresenterBackground"] = B("#111A2D");
        r["MenuFlyoutPresenterBorderBrush"] = B("#2A3A5A");
        r["MenuFlyoutPresenterBorderThemeThickness"] = new Thickness(1);
        r["MenuFlyoutPresenterThemePadding"] = new Thickness(5);
        r["OverlayCornerRadius"] = new CornerRadius(10);
        r["MenuFlyoutItemBackground"] = Brushes.Transparent;
        r["MenuFlyoutItemBackgroundPointerOver"] = B(Hover);
        r["MenuFlyoutItemBackgroundPressed"] = B(Pressed);
        r["MenuFlyoutItemBackgroundDisabled"] = Brushes.Transparent;
        r["MenuFlyoutItemForeground"] = B(Text);
        r["MenuFlyoutItemForegroundPointerOver"] = B(Text);
        r["MenuFlyoutItemForegroundPressed"] = B(Text);
        r["MenuFlyoutItemForegroundDisabled"] = B("#5E6B85");
        r["MenuFlyoutItemThemePadding"] = new Thickness(10, 7, 14, 7);
        r["MenuFlyoutItemThemePaddingNarrow"] = new Thickness(10, 6, 14, 6);
        r["MenuFlyoutThemeMinWidth"] = 190.0;
        app.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<MenuItem>())
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.TemplatedControl.CornerRadiusProperty, new CornerRadius(6)),
                        new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.TemplatedControl.FontSizeProperty, 13.0) }
        });
        app.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ContextMenu>().Descendant().OfType<Avalonia.Controls.Separator>())
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Separator.BackgroundProperty, B("#26324B")),
                        new Avalonia.Styling.Setter(Layoutable.MarginProperty, new Thickness(8, 4)) }
        });
        Trace.WriteLine("UiKit.StyleMenus: right-click menus styled");
    }

    /// <summary>A right-click menu row: an icon, its words, and what it does; red for deleting.</summary>
    public static MenuItem MenuEntry(string header, string icon, Action action, bool danger = false, bool enabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(header);
        ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        ArgumentNullException.ThrowIfNull(action);
        var colour = UiAppearance.Brush(danger ? Danger : Muted);
        var item = new MenuItem { Header = header, Icon = UiIcons.Icon(icon, colour, 15), IsEnabled = enabled };
        if (danger) item.Foreground = colour;
        item.Click += (_, _) =>
        {
            Trace.WriteLine($"UiKit.MenuEntry: '{header}' chosen{(danger ? " (danger)" : "")}");
            action();
        };
        return item;
    }

    /// <summary>A short muted explanation under a setting.</summary>
    public static TextBlock Hint(string text) => new()
    {
        Text = text ?? throw new ArgumentNullException(nameof(text)), TextWrapping = TextWrapping.Wrap, FontSize = 12,
        Foreground = UiAppearance.Brush(Muted), Margin = new Thickness(0, 2, 0, 4)
    };

    /// <summary>The rounded bar a toolbar sits in.</summary>
    public static Border Bar(Control content) => new()
    {
        Child = content ?? throw new ArgumentNullException(nameof(content)),
        Background = UiAppearance.Brush(BarBackground), BorderBrush = UiAppearance.Brush(BarBorder),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(4)
    };

    /// <summary>A thin upright line between groups.</summary>
    public static Control Separator() => new Border
    {
        Width = 1, Height = 22, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center,
        Background = UiAppearance.Brush("#2A3853")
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
        var brush = UiAppearance.Brush(colour ?? Text);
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
