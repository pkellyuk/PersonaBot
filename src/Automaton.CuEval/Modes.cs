using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Automaton.Core.Services.ComputerUse;

namespace Automaton.CuEval;

/// <summary>
/// The two ways of getting from "the Install button" to a screen point.
/// </summary>
public static class Modes
{
    private const string SystemPrompt =
        "You are looking at a screenshot of a Windows desktop and locating one thing on it. " +
        "Answer with the requested value and nothing else — no explanation, no markdown.";

    /// <summary>
    /// One call: the model names a fraction of the image, the way cu_click_at takes it.
    /// </summary>
    public static async Task<EvalResult> DirectAsync(
        IModelClient client,
        EvalTarget target,
        ScreenRect region,
        ScreenRect truth,
        DesktopCaptureService capture,
        GridOverlayRenderer renderer)
    {
        var clock = Stopwatch.StartNew();

        client.Frame(region, 1, 1);
        using var bitmap = capture.CaptureRegion(region);
        var view = renderer.Render(bitmap, region, 1, 1);

        var question =
            $"Where is {target.Describe}?\n" +
            "Answer with the position of its centre as two fractions of this image, x then y, " +
            "each between 0 and 1, comma separated, like 0.42,0.71 — 0,0 is the top-left corner and 1,1 the bottom-right. " +
            "Answer with just the two numbers.";

        var answer = await client.AskAsync(SystemPrompt, question, view.ImageBytes, view.MediaType, CancellationToken.None);
        var fraction = ParseFraction(answer.Text);

        if (fraction is null)
        {
            return Score(target, "direct", null, truth, 1, clock.Elapsed, answer.PromptTokens, $"unparsable: \"{Trim(answer.Text)}\"");
        }

        var point = ComputerUseSession.PointFromFraction(region, fraction.Value.X, fraction.Value.Y);
        return Score(target, "direct", point, truth, 1, clock.Elapsed, answer.PromptTokens, string.Empty);
    }

    /// <summary>
    /// Grid descent: the model names the nearest marker, the view zooms into it, repeat
    /// until the markers are finer than a button — the loop XCU.md describes, counted.
    /// </summary>
    public static async Task<EvalResult> GridAsync(
        IModelClient client,
        EvalTarget target,
        ScreenRect region,
        ScreenRect truth,
        DesktopCaptureService capture,
        GridOverlayRenderer renderer,
        int maxSteps)
    {
        var clock = Stopwatch.StartNew();
        var current = region;
        var calls = 0;
        var tokens = 0;
        GridLabel? chosen = null;

        for (var step = 0; step < maxSteps; step++)
        {
            var rows = step == 0 ? 3 : 4;
            client.Frame(current, rows, 4);
            using var bitmap = capture.CaptureRegion(current);
            var view = renderer.Render(bitmap, current, rows, 4);

            var question =
                $"Which labelled marker is nearest {target.Describe}?\n" +
                "The green crosshairs are the markers; each is tagged with a label like C4 — a row letter and a column number. " +
                "Answer with just that one label.";

            var answer = await client.AskAsync(SystemPrompt, question, view.ImageBytes, view.MediaType, CancellationToken.None);
            calls++;
            tokens += answer.PromptTokens;

            var label = ParseLabel(answer.Text, view);
            if (label is null)
            {
                return Score(target, "grid", chosen?.Point, truth, calls, clock.Elapsed, tokens, $"unparsable: \"{Trim(answer.Text)}\"");
            }

            chosen = label;

            // The descent stops where the tools tell the model to stop: markers finer
            // than a button mean the nearest one is already inside the target.
            if (Math.Min(view.ScreenPitchX, view.ScreenPitchY) < 60)
            {
                break;
            }

            current = view.CellAround(label, capture.GetVirtualDesktopBounds());
        }

        return Score(target, "grid", chosen?.Point, truth, calls, clock.Elapsed, tokens, string.Empty);
    }

    private static EvalResult Score(EvalTarget target, string mode, ScreenPoint? point, ScreenRect truth, int calls, TimeSpan elapsed, int tokens, string note)
    {
        var box = target.Tolerance == 0
            ? truth
            : new ScreenRect(truth.X - target.Tolerance, truth.Y - target.Tolerance, truth.Width + 2 * target.Tolerance, truth.Height + 2 * target.Tolerance);

        var hit = point is { } p && p.X >= box.X && p.X < box.Right && p.Y >= box.Y && p.Y < box.Bottom;

        return new EvalResult
        {
            Target = target.Name,
            Mode = mode,
            Hit = hit,
            Calls = calls,
            Elapsed = elapsed,
            PromptTokens = tokens,
            MissBy = point is { } q ? Distance(q, box) : double.NaN,
            Point = point,
            Truth = truth,
            Note = note
        };
    }

    /// <summary>How far outside the box the point fell, 0 when inside it.</summary>
    private static double Distance(ScreenPoint point, ScreenRect box)
    {
        var dx = Math.Max(Math.Max(box.X - point.X, 0), point.X - (box.Right - 1));
        var dy = Math.Max(Math.Max(box.Y - point.Y, 0), point.Y - (box.Bottom - 1));
        return Math.Sqrt((double)dx * dx + (double)dy * dy);
    }

    /// <summary>
    /// The first pair of numbers in the reply. Tolerant on purpose: a model that says
    /// "about 0.42, 0.71" has answered the question, and an eval that scored that as a
    /// failure would be measuring instruction-following, not grounding.
    /// </summary>
    private static (double X, double Y)? ParseFraction(string text)
    {
        var match = Regex.Match(text, @"(-?\d+(?:\.\d+)?)\s*(%?)\s*[,; ]\s*(-?\d+(?:\.\d+)?)\s*(%?)");
        if (!match.Success)
        {
            return null;
        }

        var x = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var y = double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);

        if (match.Groups[2].Value == "%" || match.Groups[4].Value == "%" || x > 1 || y > 1)
        {
            x /= 100;
            y /= 100;
        }

        return x is >= 0 and <= 1 && y is >= 0 and <= 1 ? (x, y) : null;
    }

    private static GridLabel? ParseLabel(string text, GridView view)
    {
        foreach (Match match in Regex.Matches(text.ToUpperInvariant(), @"\b([A-M])\s?(\d{1,2})\b"))
        {
            var label = view.Resolve($"{match.Groups[1].Value}{match.Groups[2].Value}");
            if (label is not null)
            {
                return label;
            }
        }

        return null;
    }

    private static string Trim(string text) =>
        text.Length <= 60 ? text.ReplaceLineEndings(" ") : text.ReplaceLineEndings(" ")[..60] + "…";
}
