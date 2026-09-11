using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The before/after comparison behind "did that click do anything?".
///
/// What matters is the shape of the answer, because the model acts on it: no false
/// alarm from noise, one area for one visual change, the change located where it
/// actually happened, and the case that prompted all this — a highlight near the click
/// with nothing else moving — reported as exactly that.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(GdiRenderingCollection.Name)]
public sealed class ScreenChangeAnalysisTests
{
    private static readonly ScreenRect Region = new(100, 50, 1600, 900);

    private static Bitmap Blank()
    {
        var bitmap = new Bitmap(Region.Width, Region.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(255, 245, 245, 245));
        return bitmap;
    }

    private static ScreenSnapshot Snap(Bitmap bitmap) => ScreenSnapshot.FromBitmap(bitmap, Region);

    private static void Fill(Bitmap bitmap, Color color, int x, int y, int width, int height)
    {
        using var graphics = Graphics.FromImage(bitmap);
        using var brush = new SolidBrush(color);
        graphics.FillRectangle(brush, x, y, width, height);
    }

    [Fact]
    public void IdenticalScreensReportNoChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var a = Blank();
        using var b = Blank();

        var report = ScreenChangeAnalysis.Compare(Snap(a), Snap(b));

        Assert.False(report.AnythingChanged);
        Assert.Equal(0, report.ChangedFraction);
    }

    /// <summary>
    /// Four samples of a caret-sized spot blinking, away from anything else: before,
    /// on, off, on. The pattern a quiet real desktop produced.
    /// </summary>
    private static ScreenChangeHistory BlinkingSpot(int x, int y, out bool[] unsettledAfterEachSample)
    {
        using var before = Blank();
        using var on = Blank();
        using var off = Blank();
        Fill(on, Color.Black, x, y, 2, 30);

        var sBefore = Snap(before);
        var sOn = Snap(on);
        var sOff = Snap(off);

        var history = new ScreenChangeHistory(sBefore);
        unsettledAfterEachSample = new[]
        {
            history.Add(sBefore, sOn),
            history.Add(sOn, sOff),
            history.Add(sOff, sOn)
        };

        return history;
    }

    [Fact]
    public void ASmallAnimationElsewhereIsIgnored()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var history = BlinkingSpot(400, 300, out _);
        var report = history.Analyse(actionPoint: new ScreenPoint(Region.X + 1400, Region.Y + 800));

        Assert.False(report.AnythingChanged);
        Assert.Equal(1, report.IgnoredSmallChanges);
    }

    [Fact]
    public void ASmallAnimationWhereTheModelActedIsKept()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // A caret appearing in a text field is how a click into that field shows it worked.
        var history = BlinkingSpot(400, 300, out _);
        var report = history.Analyse(actionPoint: new ScreenPoint(Region.X + 401, Region.Y + 310));

        var area = Assert.Single(report.Areas);
        Assert.True(area.Animating);
    }

    [Fact]
    public void ABackgroundAnimationDoesNotKeepTheWaitFromSettling()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        BlinkingSpot(400, 300, out var unsettled);

        // Its first changes could be a response, so they hold the wait open; once it has
        // changed often enough to be known as animation it stops doing so.
        Assert.Equal(new[] { true, true, false }, unsettled);
    }

    [Fact]
    public void AOneOffResponseIsNotAnimation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();
        Fill(after, Color.FromArgb(255, 60, 110, 200), 80, 400, 600, 40);

        var sBefore = Snap(before);
        var sAfter = Snap(after);
        var history = new ScreenChangeHistory(sBefore);

        Assert.True(history.Add(sBefore, sAfter));
        Assert.False(history.Add(sAfter, sAfter));

        var area = Assert.Single(history.Analyse(actionPoint: null).Areas);
        Assert.False(area.Animating);
    }

    [Fact]
    public void ASubtleDarkThemeHighlightIsAChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // A dark list, and a selected row only twenty levels lighter.
        using var before = new Bitmap(Region.Width, Region.Height, PixelFormat.Format32bppArgb);
        using var after = new Bitmap(Region.Width, Region.Height, PixelFormat.Format32bppArgb);
        Fill(before, Color.FromArgb(255, 27, 40, 56), 0, 0, Region.Width, Region.Height);
        Fill(after, Color.FromArgb(255, 27, 40, 56), 0, 0, Region.Width, Region.Height);
        Fill(after, Color.FromArgb(255, 42, 58, 78), 0, 300, 420, 32);

        Assert.Single(ScreenChangeAnalysis.Compare(Snap(before), Snap(after)).Areas);
    }

    [Fact]
    public void ATickedCheckboxWhereTheModelClickedIsAChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();

        // Small and not animating — including when it straddles block boundaries and so
        // covers more blocks one way than the other.
        Fill(after, Color.FromArgb(255, 0, 95, 184), 601, 503, 16, 16);

        var report = ScreenChangeAnalysis.Compare(Snap(before), Snap(after), new ScreenPoint(Region.X + 609, Region.Y + 511));

        Assert.Single(report.Areas);
    }

    [Fact]
    public void ASmallChangeFarFromAClickIsLeftOut()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();

        // A clock ticking over in the taskbar while the model clicks somewhere else.
        Fill(after, Color.FromArgb(255, 30, 30, 30), 1500, 860, 40, 14);

        var report = ScreenChangeAnalysis.Compare(Snap(before), Snap(after), new ScreenPoint(Region.X + 200, Region.Y + 200));

        Assert.False(report.AnythingChanged);
        Assert.Equal(1, report.IgnoredSmallChanges);
    }

    [Fact]
    public void ASmallChangeAfterTypingIsKept()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();

        // One typed character. Keyboard input has no point to be near, so a small change
        // anywhere is a candidate for where the text went.
        Fill(after, Color.FromArgb(255, 30, 30, 30), 700, 300, 9, 14);

        var report = ScreenChangeAnalysis.Compare(Snap(before), Snap(after), actionPoint: null);

        Assert.Single(report.Areas);
    }

    [Fact]
    public void AHighlightedRowIsOneAreaWhereItHappened()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();

        // A list row lighting up: 40px tall, 600px wide.
        Fill(after, Color.FromArgb(255, 60, 110, 200), 80, 400, 600, 40);

        var report = ScreenChangeAnalysis.Compare(Snap(before), Snap(after));

        var area = Assert.Single(report.Areas);

        // Screen coordinates, not bitmap ones, and snapped outward to whole blocks.
        Assert.InRange(area.Bounds.X, Region.X + 80 - ScreenSnapshot.DefaultBlockSize, Region.X + 80);
        Assert.InRange(area.Bounds.Y, Region.Y + 400 - ScreenSnapshot.DefaultBlockSize, Region.Y + 400);
        Assert.InRange(area.Bounds.Width, 600, 600 + 2 * ScreenSnapshot.DefaultBlockSize);
        Assert.InRange(area.Bounds.Height, 40, 40 + 2 * ScreenSnapshot.DefaultBlockSize);
    }

    [Fact]
    public void AChangedLineOfTextIsOneAreaNotOnePerGlyph()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();

        // Twelve glyph-sized marks with letter spacing between them.
        for (var i = 0; i < 12; i++)
        {
            Fill(after, Color.FromArgb(255, 30, 30, 30), 300 + i * 14, 200, 8, 14);
        }

        Assert.Single(ScreenChangeAnalysis.Compare(Snap(before), Snap(after)).Areas);
    }

    [Fact]
    public void SeparateChangesAreSeparateAreasLargestFirst()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();

        Fill(after, Color.FromArgb(255, 60, 110, 200), 40, 40, 120, 30);      // small, near the click
        Fill(after, Color.FromArgb(255, 20, 20, 20), 900, 200, 600, 600);      // a whole panel repainted

        var report = ScreenChangeAnalysis.Compare(Snap(before), Snap(after));

        Assert.Equal(2, report.Areas.Count);
        Assert.True(report.Areas[0].ChangedPixels > report.Areas[1].ChangedPixels);
        Assert.True(report.Areas[0].Bounds.X > Region.X + 800, "the large panel should be listed first");
    }

    [Fact]
    public void TheDescriptionSaysWhetherTheChangeIsWhereTheModelActed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var before = Blank();
        using var after = Blank();
        Fill(after, Color.FromArgb(255, 60, 110, 200), 80, 400, 600, 40);

        var report = ScreenChangeAnalysis.Compare(Snap(before), Snap(after));

        var onTheRow = report.Describe("the click", new ScreenPoint(Region.X + 300, Region.Y + 420), view: null);
        Assert.Contains("where you acted", onTheRow);
        Assert.DoesNotContain("Nothing changed at the point you acted on", onTheRow);

        var elsewhere = report.Describe("the click", new ScreenPoint(Region.X + 1400, Region.Y + 800), view: null);
        Assert.DoesNotContain("where you acted", elsewhere);
        Assert.Contains("Nothing changed at the point you acted on", elsewhere);
    }

    [Fact]
    public void NoChangeIsReportedPlainlyAsNothing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var a = Blank();
        using var b = Blank();

        var report = ScreenChangeAnalysis.Compare(Snap(a), Snap(b));
        report.Waited = TimeSpan.FromMilliseconds(1200);

        var text = report.Describe("the click", new ScreenPoint(Region.X + 10, Region.Y + 10), view: null);

        Assert.StartsWith("NOTHING on screen changed within 1.2s of the click", text);
    }

    [Fact]
    public void ScreensOfDifferentSizesAreNotCompared()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var a = Blank();
        using var smaller = new Bitmap(800, 600, PixelFormat.Format32bppArgb);

        var first = Snap(a);
        var second = ScreenSnapshot.FromBitmap(smaller, new ScreenRect(0, 0, 800, 600));

        Assert.Throws<InvalidOperationException>(() => ScreenChangeAnalysis.Compare(first, second));
    }
}
