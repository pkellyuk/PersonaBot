using Avalonia;

namespace PersonaBot;

/// <summary>Places captions inside the image, preferring space outside targets and earlier captions.</summary>
internal static class MarkCaptionLayout
{
    internal static Rect Place(Rect target, Size caption, Rect viewport, IReadOnlyList<Rect> occupied, IReadOnlyList<Rect> targets)
    {
        var width = Math.Min(caption.Width, viewport.Width);
        var height = Math.Min(caption.Height, viewport.Height);
        Rect Fit(double x, double y) => new(
            Math.Clamp(x, viewport.Left, viewport.Right - width),
            Math.Clamp(y, viewport.Top, viewport.Bottom - height), width, height);
        var candidates = new List<Rect>
        {
            Fit(target.Left, target.Bottom + 8),
            Fit(target.Left, target.Top - height - 8),
            Fit(target.Right + 8, target.Top),
            Fit(target.Left - width - 8, target.Top)
        };
        // Nearby stacked captions need more than the four sides of their shared target.
        foreach (var other in occupied)
        {
            candidates.Add(Fit(target.Left, other.Bottom + 6));
            candidates.Add(Fit(target.Left, other.Top - height - 6));
            candidates.Add(Fit(other.Right + 6, target.Bottom + 8));
            candidates.Add(Fit(other.Left - width - 6, target.Bottom + 8));
        }
        double Area(Rect a, Rect b)
        {
            var overlap = a.Intersect(b);
            return overlap.Width * overlap.Height;
        }
        double Gap(Rect candidate) =>
            Math.Max(0, Math.Max(target.Left - candidate.Right, candidate.Left - target.Right))
            + Math.Max(0, Math.Max(target.Top - candidate.Bottom, candidate.Top - target.Bottom));
        return candidates.MinBy(candidate =>
            occupied.Sum(other => Area(candidate, other.Inflate(3))) * 100
            + targets.Sum(other => Area(candidate, other)) * 10
            + Gap(candidate) * 2
            + (Math.Abs(candidate.X - candidates[0].X) + Math.Abs(candidate.Y - candidates[0].Y)) * 0.05);
    }
}
