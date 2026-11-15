using System.Drawing;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace PersonaBot.Tests;

/// <summary>
/// Records what the GDI+ renderer produced from a real guest frame, before the move to
/// SkiaSharp (ANDROID.md §5 Phase 1). Set PERSONABOT_WRITE_GOLDENS=1 to (re)write the goldens.
/// </summary>
public sealed class ImagingGoldenTests
{
    internal static string FixtureDirectory => Path.Combine(AppContext.BaseDirectory, "Fixtures");
    internal static string GoldenDirectory =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "goldens"));

    /// <summary>Largest share of pixels allowed to differ noticeably (any channel by more than 48).</summary>
    private const double MaxChangedShare = 0.03;

    /// <summary>Largest mean per-channel difference allowed over the whole image (0-255 scale).</summary>
    private const double MaxMeanDifference = 3.0;

    [Fact]
    public void SkiaRendererMatchesGdiGoldens()
    {
        using var frame = SkiaImages.Decode(File.ReadAllBytes(Path.Combine(FixtureDirectory, "guest-frame.png")));
        var renderer = new GridOverlayRenderer();
        var full = new ScreenRect(0, 0, frame.Width, frame.Height);
        var labels = File.ReadAllLines(Path.Combine(GoldenDirectory, "labels.txt"));

        var grid = renderer.Render(frame, full, 3, 4, encoding: GridImageEncoding.Png);
        foreach (var line in labels.Where(l => l.Length > 0 && char.IsUpper(l[0]) && char.IsDigit(l[1])))
        {
            var parts = line.Split(' ');
            var point = grid.Labels[parts[0]].Point;
            Assert.Equal(parts[1], $"{point.X},{point.Y}");
        }
        Assert.Contains($"grid {grid.ImageWidth}x{grid.ImageHeight} mag={grid.Magnification:0.######}", labels);
        AssertClose("grid-3x4.png", grid.ImageBytes);

        using var zoomSource = SkiaImages.Crop(frame, new ScreenRect(400, 300, 480, 300));
        var zoom = renderer.Render(zoomSource, new ScreenRect(400, 300, 480, 300), 1, 1, encoding: GridImageEncoding.Png, pointer: new ScreenPoint(640, 400));
        Assert.Contains($"zoom {zoom.ImageWidth}x{zoom.ImageHeight} mag={zoom.Magnification:0.######}", labels);
        AssertClose("zoom-pointer.png", zoom.ImageBytes);

        using var peekSource = SkiaImages.Crop(frame, new ScreenRect(580, 340, 120, 120));
        var peek = renderer.RenderPeek(peekSource, new ScreenRect(580, 340, 120, 120), new ScreenPoint(640, 400));
        AssertClose("peek.jpg", peek.ImageBytes);

        var targets = new List<TextTarget>
        {
            new() { Label = "T1", Text = "documentation", Bounds = new ScreenRect(610, 330, 120, 20) },
            new() { Label = "T2", Text = "Example", Bounds = new ScreenRect(280, 34, 70, 16) }
        };
        AssertClose("text-targets.jpg", renderer.RenderTextTargets(frame, full, targets).ImageBytes);
    }

    private static void AssertClose(string golden, byte[] actualBytes)
    {
        using var expected = SkiaImages.Decode(File.ReadAllBytes(Path.Combine(GoldenDirectory, golden)));
        using var actual = SkiaImages.Decode(actualBytes);
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));

        var e = expected.GetPixelSpan();
        var a = actual.GetPixelSpan();
        long total = 0;
        var changed = 0;
        for (var i = 0; i < e.Length; i += 4)
        {
            var worst = 0;
            for (var c = 0; c < 3; c++)
            {
                var d = Math.Abs(e[i + c] - a[i + c]);
                total += d;
                worst = Math.Max(worst, d);
            }
            if (worst > 48)
            {
                changed++;
            }
        }

        var pixels = e.Length / 4;
        var share = (double)changed / pixels;
        var mean = (double)total / (pixels * 3);
        Console.WriteLine($"{golden}: changed={share:P2} mean={mean:0.00}");
        if (Environment.GetEnvironmentVariable("PERSONABOT_WRITE_GOLDENS") == "1")
        {
            File.WriteAllBytes(Path.Combine(GoldenDirectory, "skia-" + golden), actualBytes);
        }
        Assert.True(share <= MaxChangedShare, $"{golden}: {share:P2} of pixels changed noticeably (limit {MaxChangedShare:P0}).");
        Assert.True(mean <= MaxMeanDifference, $"{golden}: mean channel difference {mean:0.00} (limit {MaxMeanDifference}).");
    }

    [Fact]
    public void WriteGdiGoldens()
    {
        if (Environment.GetEnvironmentVariable("PERSONABOT_WRITE_GOLDENS") != "1")
        {
            return;
        }

        using var frame = new Bitmap(Path.Combine(FixtureDirectory, "guest-frame.png"));
        var renderer = new GridOverlayRenderer();
        var full = new ScreenRect(0, 0, frame.Width, frame.Height);
        Directory.CreateDirectory(GoldenDirectory);

        var grid = renderer.Render(frame, full, 3, 4, encoding: GridImageEncoding.Png);
        File.WriteAllBytes(Path.Combine(GoldenDirectory, "grid-3x4.png"), grid.ImageBytes);

        var zoomRegion = new ScreenRect(400, 300, 480, 300);
        using var zoomSource = frame.Clone(new Rectangle(400, 300, 480, 300), frame.PixelFormat);
        var zoom = renderer.Render(zoomSource, zoomRegion, 1, 1, encoding: GridImageEncoding.Png, pointer: new ScreenPoint(640, 400));
        File.WriteAllBytes(Path.Combine(GoldenDirectory, "zoom-pointer.png"), zoom.ImageBytes);

        var peekRegion = new ScreenRect(580, 340, 120, 120);
        using var peekSource = frame.Clone(new Rectangle(580, 340, 120, 120), frame.PixelFormat);
        var peek = renderer.RenderPeek(peekSource, peekRegion, new ScreenPoint(640, 400));
        File.WriteAllBytes(Path.Combine(GoldenDirectory, "peek.jpg"), peek.ImageBytes);

        var targets = new List<TextTarget>
        {
            new() { Label = "T1", Text = "documentation", Bounds = new ScreenRect(610, 330, 120, 20) },
            new() { Label = "T2", Text = "Example", Bounds = new ScreenRect(280, 34, 70, 16) }
        };
        var textView = renderer.RenderTextTargets(frame, full, targets);
        File.WriteAllBytes(Path.Combine(GoldenDirectory, "text-targets.jpg"), textView.ImageBytes);

        File.WriteAllText(Path.Combine(GoldenDirectory, "labels.txt"), string.Join('\n',
            grid.Labels.Values.Select(l => $"{l.Label} {l.Point.X},{l.Point.Y}")
                .Append($"grid {grid.ImageWidth}x{grid.ImageHeight} mag={grid.Magnification:0.######}")
                .Append($"zoom {zoom.ImageWidth}x{zoom.ImageHeight} mag={zoom.Magnification:0.######}")
                .Append($"peek {peek.ImageWidth}x{peek.ImageHeight}")
                .Append($"text {textView.ImageWidth}x{textView.ImageHeight}")));
    }
}
