using Avalonia;

namespace PersonaBot;

public static class ChatLayout
{
    public static readonly string[] Positions = ["Left", "Right", "Top", "Bottom"];
    public static string NormalizePosition(string? position) => Positions.FirstOrDefault(p => string.Equals(p, position, StringComparison.OrdinalIgnoreCase)) ?? "Right";
    private static double Finite(double value, double fallback) => double.IsFinite(value) ? value : fallback;
    public static Rect OverlayBounds(Size available, double width, double height, double x, double y)
    {
        var w = Math.Max(0, available.Width); var h = Math.Max(0, available.Height);
        width = Math.Clamp(Finite(width, 460), Math.Min(360, w), w);
        height = Math.Clamp(Finite(height, 600), Math.Min(300, h), h);
        return new Rect(Math.Clamp(Finite(x, .95), 0, 1) * (w - width), Math.Clamp(Finite(y, .12), 0, 1) * (h - height), width, height);
    }
}
