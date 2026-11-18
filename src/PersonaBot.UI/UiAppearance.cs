using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace PersonaBot;

/// <summary>VRX's nine material palettes, applied to the main app and its panels. Guest pixels are never tinted.</summary>
public static class UiAppearance
{
    public sealed record Palette(string Id, string Name, string Symbol, string Accent, string Page, string Card, string Ink, string Muted, bool Light = false)
    { public override string ToString() => Symbol + " " + Loc.Text(Name); }
    public static IReadOnlyList<Palette> Themes { get; } =
    [
        new("default", "Default", "✦", "#76DCC6", "#101827", "#192438", "#E8EEF8", "#9EAFC7"),
        new("robots", "Robots", "🤖", "#61D9EF", "#101C29", "#1B3042", "#E7F8FF", "#98BACA"),
        new("dinosaurs", "Dinosaurs", "🦖", "#9FE1A0", "#14221C", "#233A2E", "#EFF8E9", "#ACC1A7"),
        new("aquarium", "Aquarium", "🐠", "#67DDFA", "#0C1D2C", "#14364A", "#E0F8FF", "#96BECE"),
        new("hell", "Hell", "🔥", "#FFAB79", "#27191C", "#42262B", "#FFF1E7", "#D3ADA3"),
        new("heaven", "Heaven", "☁", "#547EC0", "#EAF2FC", "#FBFDFF", "#183258", "#596F90", true),
        new("dark", "Dark", "◐", "#B7C5DE", "#101114", "#1C1E24", "#EDEFF5", "#A1A7B3"),
        new("light", "Light", "☀", "#367D95", "#EFF2F6", "#FFFFFF", "#182536", "#5B6A7C", true),
        new("grape", "Grape", "🍇", "#D0AEFF", "#201A2E", "#332843", "#F4EBFF", "#BBACCF")
    ];
    private static readonly Dictionary<string, SolidColorBrush> BrushesBySource = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<WeakReference<TextBlock>> Decorations = [];
    public static Palette Current { get; private set; } = Themes[0];

    public static void Configure(string? theme)
    {
        Current = Themes.FirstOrDefault(p => p.Id == theme) ?? Themes[0];
        foreach (var (source, brush) in BrushesBySource) brush.Color = Resolve(source);
        foreach (var weak in Decorations.ToArray())
            if (weak.TryGetTarget(out var decoration)) decoration.Text = Current.Symbol;
            else Decorations.Remove(weak);
        if (Application.Current != null) Application.Current.RequestedThemeVariant = Current.Light ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    public static SolidColorBrush Brush(string source)
    {
        if (!BrushesBySource.TryGetValue(source, out var brush)) BrushesBySource[source] = brush = new SolidColorBrush(Resolve(source));
        return brush;
    }

    private static Color Mix(string a, string b, double amount)
    {
        var x = Color.Parse(a); var y = Color.Parse(b);
        return Color.FromRgb((byte)(x.R + (y.R - x.R) * amount), (byte)(x.G + (y.G - x.G) * amount), (byte)(x.B + (y.B - x.B) * amount));
    }

    private static Color Resolve(string source) => source.ToUpperInvariant() switch
    {
        "ON_ACCENT" => Color.Parse(Current.Light ? "#FFFFFF" : Current.Page),
        "#0B1020" or "#0B1320" or "#0E1628" or "#0F1728" or "#0B1222" or "#0F172A" or "#111827" => Color.Parse(Current.Page),
        "#121A2B" or "#111A2E" or "#162136" or "#182235" or "#17213A" or "#1B263B" or "#16233A" or "#121C30" or "#111A2D" => Color.Parse(Current.Card),
        "#2A3853" or "#22304A" or "#1E2B42" or "#415271" or "#2A3B57" or "#3A4C70" or "#2A3A5A" or "#1F2A40" => Mix(Current.Card, Current.Accent, .23),
        "#1C2944" or "#22324C" or "#1F2C44" => Mix(Current.Card, Current.Accent, .12),
        "#26365A" or "#2E4262" or "#2A4579" or "#33528C" or "#253D65" or "#1F3358" or "#26406B" => Mix(Current.Card, Current.Accent, .25),
        "#F3F7FF" or "#D7E0F0" or "#E8EEF8" or "#C9D5E8" or "#E6ECF7" => Color.Parse(Current.Ink),
        "#A9B5CC" or "#76839D" or "#8E9AB3" or "#8C9AB3" => Color.Parse(Current.Muted),
        "#3D6FE0" or "#4F8CFF" or "#2DD4BF" or "#2C5EE8" => Color.Parse(Current.Accent),
        "#4C7EF0" => Mix(Current.Accent, Current.Ink, .12),
        "#3260C8" => Mix(Current.Accent, Current.Page, .16),
        _ => Color.Parse(source)
    };

    public static Control Decorate(Control content)
    {
        var panel = new Grid { ClipToBounds = true };
        var mark = new TextBlock { Text = Current.Symbol, FontFamily = new FontFamily("Segoe UI Emoji"), FontSize = 110,
            Foreground = Brush("#2DD4BF"), Opacity = .07, Focusable = false };
        Decorations.Add(new(mark));
        // A Canvas contributes no desired size, so the watermark cannot widen a collapsed card.
        var watermark = new Canvas { IsHitTestVisible = false };
        Canvas.SetRight(mark, 24);
        Canvas.SetBottom(mark, 24);
        watermark.Children.Add(mark);
        panel.Children.Add(watermark);
        panel.Children.Add(content);
        return panel;
    }
}
