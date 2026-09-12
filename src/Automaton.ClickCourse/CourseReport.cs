using System.Text;

namespace Automaton.ClickCourse;

/// <summary>
/// Turns a run into the four numbers that matter: how often the first click landed,
/// how that falls off with target size, whether the misses point the same way (a bias
/// in the pipeline, not the model), and what the near misses hit instead.
/// </summary>
public static class CourseReport
{
    private static readonly (string Name, int Min, int Max)[] Bands =
    {
        ("48px and larger", 48, int.MaxValue),
        ("24-47px", 24, 47),
        ("16-23px", 16, 23),
        ("under 16px", 0, 15)
    };

    public static string Build(StartRecord? start, IReadOnlyList<ClickRecord> attempts, string label)
    {
        var b = new StringBuilder();
        var first = attempts.Where(a => a.Attempt == 1).ToList();
        var stages = attempts.Select(a => a.Stage).Distinct().ToList();

        b.AppendLine($"# Click accuracy obstacle course — {DateTime.Now:yyyy-MM-dd HH:mm}");
        b.AppendLine();
        b.AppendLine(label);

        if (start is not null)
        {
            b.AppendLine();
            b.AppendLine($"Browser viewport {start.InnerWidth}x{start.InnerHeight} at desktop ({start.ScreenX},{start.ScreenY}), device pixel ratio {start.DevicePixelRatio}. "
                         + "All offsets below are physical screen pixels.");
        }

        if (first.Count == 0)
        {
            b.AppendLine();
            b.AppendLine("No clicks recorded.");
            return b.ToString();
        }

        var hits = first.Count(a => a.Hit);
        var eventual = stages.Count(s => attempts.Any(a => a.Stage == s && a.Hit));

        b.AppendLine();
        b.AppendLine("## Headline");
        b.AppendLine();
        b.AppendLine($"- **First-click accuracy: {hits}/{first.Count} ({(double)hits / first.Count:P0})** — the number to move.");
        b.AppendLine($"- Eventually hit (up to three tries): {eventual}/{stages.Count}");
        b.AppendLine($"- Clicks per stage: {(double)attempts.Count / stages.Count:0.00}");
        // Only the small targets. On a 700px-wide list row the model aims at the
        // label at the left-hand end, which is the right thing to do, and averaging
        // that in reads as a 300px aiming error when nothing was wrong.
        var tight = first.Where(a => a.TargetWPhysical is > 0 and <= 60 && a.TargetHPhysical <= 60).ToList();
        if (tight.Count > 0)
        {
            b.AppendLine($"- Median distance from centre, on the {tight.Count} targets small enough for centre to mean anything: "
                         + $"{Median(tight.Select(a => Math.Sqrt((double)a.Dx * a.Dx + (double)a.Dy * a.Dy))):0}px");
        }

        var missed = first.Where(a => !a.Hit).ToList();
        if (missed.Count > 0)
        {
            b.AppendLine($"- Median overshoot when it missed: {Median(missed.Select(a => (double)a.Outside)):0}px past the target's edge");
        }

        // A constant offset in one direction is not the model being vague, it is a
        // coordinate bug somewhere in capture, scaling or SendInput — and it is worth
        // far more than a percentage point of accuracy, so it gets its own heading.
        // Per axis, and only where the target is narrow (or short) enough that its
        // centre is the obvious place to aim. A wide row invites a click on its text.
        var aimX = first.Where(a => a.TargetWPhysical is > 0 and <= 60).ToList();
        var aimY = first.Where(a => a.TargetHPhysical is > 0 and <= 60).ToList();
        var mx = aimX.Count > 0 ? aimX.Average(a => (double)a.Dx) : 0;
        var my = aimY.Count > 0 ? aimY.Average(a => (double)a.Dy) : 0;
        var sameX = Share(aimX, a => a.Dx);
        var sameY = Share(aimY, a => a.Dy);

        b.AppendLine();
        b.AppendLine("## Aim: is there a systematic offset?");
        b.AppendLine();
        b.AppendLine($"Mean offset from centre on targets narrow or short enough to have one: **{mx:+0.0;-0.0;0}, {my:+0.0;-0.0;0} px** "
                     + $"(across {aimX.Count} and {aimY.Count} targets; {sameX:P0} of the horizontal offsets fall the same side, {sameY:P0} of the vertical). "
                     + "Wide targets are left out of this: aiming at the label rather than the middle of a 700px row is correct, not an error.");
        b.AppendLine();
        b.AppendLine(Math.Abs(mx) >= 4 || Math.Abs(my) >= 4
            ? $"> A mean of this size is a lead, not noise. If the sign agreement is also high, the whole pipeline is aiming "
              + $"{Describe(mx, my)} and every miss is that error plus scatter — look at capture origin, DPI scaling and the "
              + "grid label positions before blaming the model."
            : "> No meaningful bias: the aim point is centred, and misses are scatter rather than a pipeline offset.");

        b.AppendLine();
        b.AppendLine("## Accuracy against target size");
        b.AppendLine();
        b.AppendLine("| target size (physical px) | stages | first-click hits | median offset | median overshoot |");
        b.AppendLine("|---|---|---|---|---|");

        foreach (var band in Bands)
        {
            var inBand = first.Where(a => a.SmallestSide >= band.Min && a.SmallestSide <= band.Max).ToList();
            if (inBand.Count == 0)
            {
                continue;
            }

            var bandHits = inBand.Count(a => a.Hit);
            var bandMiss = inBand.Where(a => !a.Hit).ToList();
            b.AppendLine($"| {band.Name} | {inBand.Count} | {bandHits}/{inBand.Count} ({(double)bandHits / inBand.Count:P0}) | "
                         + $"{Median(inBand.Select(a => Math.Sqrt((double)a.Dx * a.Dx + (double)a.Dy * a.Dy))):0}px | "
                         + $"{(bandMiss.Count == 0 ? "-" : Median(bandMiss.Select(a => (double)a.Outside)).ToString("0") + "px")} |");
        }

        // At 175% display scaling a 13px radio is a 23px target, so the hard end of the
        // course quietly disappears unless the browser is zoomed out to put it back.
        var smallest = first.Min(a => a.SmallestSide);
        if (smallest >= 20)
        {
            b.AppendLine();
            b.AppendLine($"> The smallest target in this run was {smallest} physical px. Display scaling has made the whole course "
                         + "easier than it reads: zoom the browser out (Ctrl+minus) and run it again to test genuinely small targets.");
        }

        b.AppendLine();
        b.AppendLine("## Every stage");
        b.AppendLine();
        b.AppendLine("| stage | obstacle | target (css / physical) | tries | first offset | outcome | first click landed on |");
        b.AppendLine("|---|---|---|---|---|---|---|");

        foreach (var stage in stages)
        {
            var all = attempts.Where(a => a.Stage == stage).OrderBy(a => a.Attempt).ToList();
            var f = all[0];
            var outcome = f.Hit ? "hit" : all.Any(a => a.Hit) ? $"hit on try {all.First(a => a.Hit).Attempt}" : "**failed**";

            b.AppendLine($"| {stage} | {f.Kind} | {f.TargetW}x{f.TargetH} / {f.TargetWPhysical}x{f.TargetHPhysical} | {all.Count} | {f.Dx:+0;-0;0},{f.Dy:+0;-0;0} | {outcome} | "
                         + $"{(f.Hit ? string.Empty : f.LandedOn + $" ({f.Outside}px out)")} |");
        }

        // Landing on the neighbouring row is a different failure from landing on empty
        // space: one is a fine-aim problem, the other is a wrong-place problem.
        var neighbours = missed.Where(a => !a.LandedOn.Contains("background", StringComparison.OrdinalIgnoreCase)).ToList();
        if (missed.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("## What the misses hit instead");
            b.AppendLine();
            b.AppendLine($"{neighbours.Count} of {missed.Count} misses landed on another widget rather than empty space"
                         + (neighbours.Count > 0 ? " — near misses on a neighbour, not lost clicks:" : "."));

            foreach (var a in missed.OrderByDescending(a => a.Outside))
            {
                b.AppendLine($"- **{a.Stage}** ({a.TargetW}x{a.TargetH}): {a.Outside}px out, on `{a.LandedOn}`, offset {a.Dx:+0;-0;0},{a.Dy:+0;-0;0}");
            }
        }

        return b.ToString();
    }

    private static string Describe(double dx, double dy)
    {
        var parts = new List<string>();
        if (Math.Abs(dx) >= 2) parts.Add($"{Math.Abs(dx):0} px too far {(dx > 0 ? "right" : "left")}");
        if (Math.Abs(dy) >= 2) parts.Add($"{Math.Abs(dy):0} px too far {(dy > 0 ? "down" : "up")}");
        return parts.Count == 0 ? "on centre" : string.Join(" and ", parts);
    }

    /// <summary>How lopsided the offsets are on one axis: 0.5 is noise, 1.0 is every click the same side.</summary>
    private static double Share(IReadOnlyList<ClickRecord> attempts, Func<ClickRecord, int> axis)
    {
        var nonZero = attempts.Select(axis).Where(v => v != 0).ToList();
        return nonZero.Count == 0 ? 0 : Math.Max(nonZero.Count(v => v > 0), nonZero.Count(v => v < 0)) / (double)nonZero.Count;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0)
        {
            return 0;
        }

        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }
}
