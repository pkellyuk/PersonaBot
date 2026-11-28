using Avalonia;

namespace PersonaBot;

public static class ChatLayout
{
    public static readonly string[] Positions = [Loc.Mark("Left"), Loc.Mark("Right"), Loc.Mark("Top"), Loc.Mark("Bottom")];
    public static string NormalizePosition(string? position) => Positions.FirstOrDefault(p => string.Equals(p, position, StringComparison.OrdinalIgnoreCase)) ?? "Right";
    private static double Finite(double value, double fallback) => double.IsFinite(value) ? value : fallback;
    public static Rect OverlayBounds(Size available, double width, double height, double x, double y)
    {
        var w = Math.Max(0, available.Width); var h = Math.Max(0, available.Height);
        width = Math.Clamp(Finite(width, 460), Math.Min(360, w), w);
        height = Math.Clamp(Finite(height, 600), Math.Min(300, h), h);
        return new Rect(Math.Clamp(Finite(x, .95), 0, 1) * (w - width), Math.Clamp(Finite(y, .12), 0, 1) * (h - height), width, height);
    }

    public const double MinWidth = 360;
    public const double MinHeight = 300;

    /// <summary>
    /// The floating chat after dragging one edge or corner by <paramref name="delta"/>: the opposite edge
    /// stays put, the size never drops below the minimum, and the window stays inside <paramref name="available"/>.
    /// </summary>
    public static Rect Resize(Rect start, Vector delta, bool left, bool top, bool right, bool bottom, Size available)
    {
        var minW = Math.Min(MinWidth, available.Width);
        var minH = Math.Min(MinHeight, available.Height);
        double x1 = start.Left, y1 = start.Top, x2 = start.Right, y2 = start.Bottom;
        if (left) x1 = Math.Clamp(start.Left + delta.X, 0, x2 - minW);
        if (right) x2 = Math.Clamp(start.Right + delta.X, x1 + minW, available.Width);
        if (top) y1 = Math.Clamp(start.Top + delta.Y, 0, y2 - minH);
        if (bottom) y2 = Math.Clamp(start.Bottom + delta.Y, y1 + minH, available.Height);
        return new Rect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
    }

    /// <summary>The saved settings (width, height and the position as a share of the free space) for a window rectangle; the inverse of <see cref="OverlayBounds"/>.</summary>
    public static (double Width, double Height, double X, double Y) FromRect(Size available, Rect rect)
    {
        var spareX = available.Width - rect.Width;
        var spareY = available.Height - rect.Height;
        return (rect.Width, rect.Height, spareX > 0 ? Math.Clamp(rect.X / spareX, 0, 1) : 0, spareY > 0 ? Math.Clamp(rect.Y / spareY, 0, 1) : 0);
    }
}
