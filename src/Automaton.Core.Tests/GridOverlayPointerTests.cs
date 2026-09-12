using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using Automaton.Core.Services.ComputerUse;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// The pointer crosshair is opt-in, and these exist to keep it that way.
///
/// Grid descent works well and the marker is a refinement, so the thing worth
/// proving is not that the crosshair draws - it is that nothing draws when it was
/// not asked for. The grid path calls Render without a pointer and must keep
/// producing exactly the bytes it always did.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(GdiRenderingCollection.Name)]
public sealed class GridOverlayPointerTests
{
    private static Bitmap BuildSource(ScreenRect region)
    {
        var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);

        // Something with structure, so a marker drawn over it would change bytes.
        graphics.Clear(Color.FromArgb(255, 240, 240, 240));
        using var brush = new SolidBrush(Color.FromArgb(255, 30, 90, 200));
        graphics.FillRectangle(brush, region.Width / 4, region.Height / 4, region.Width / 2, region.Height / 2);
        return bitmap;
    }

    private static readonly ScreenRect Region = new(100, 50, 640, 480);

    [Fact]
    public void TheGridPathIsByteIdenticalWithAndWithoutThePointerArgumentDefaulted()
    {
        // GDI is Windows-only; on anything else there is nothing to assert.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var renderer = new GridOverlayRenderer();
        using var source = BuildSource(Region);

        // How cu_grid calls it, and the same call with the new argument left at its
        // default. If these ever differ, the opt-in has stopped being opt-in.
        var withoutArgument = renderer.Render(source, Region, 3, 4);
        var withDefaultedArgument = renderer.Render(source, Region, 3, 4, pointer: null);

        Assert.Equal(withoutArgument.ImageBytes, withDefaultedArgument.ImageBytes);
    }

    [Fact]
    public void APointerInsideTheRegionOnlyChangesPixels_NotGeometryOrLabels()
    {
        // GDI is Windows-only; on anything else there is nothing to assert.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var renderer = new GridOverlayRenderer();
        using var source = BuildSource(Region);

        var plain = renderer.Render(source, Region, 3, 4);
        var marked = renderer.Render(source, Region, 3, 4, pointer: new ScreenPoint(Region.X + 320, Region.Y + 240));

        // The marker must not move a single clickable point: a label that resolved
        // differently depending on whether a crosshair was drawn would be the exact
        // regression this feature is not allowed to introduce.
        Assert.Equal(plain.Labels.Count, marked.Labels.Count);
        foreach (var (code, label) in plain.Labels)
        {
            Assert.Equal(label.Point.X, marked.Labels[code].Point.X);
            Assert.Equal(label.Point.Y, marked.Labels[code].Point.Y);
        }

        Assert.Equal(plain.ImageWidth, marked.ImageWidth);
        Assert.Equal(plain.ImageHeight, marked.ImageHeight);
        Assert.Equal(plain.Magnification, marked.Magnification);

        // ...and it did actually draw, or the test above proves nothing.
        Assert.NotEqual(plain.ImageBytes, marked.ImageBytes);
    }

    [Fact]
    public void EveryViewStatesItsImageSizeAndScale()
    {
        // GDI is Windows-only; on anything else there is nothing to assert.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var renderer = new GridOverlayRenderer();
        using var source = BuildSource(Region);

        var view = renderer.Render(source, Region, 3, 4);
        var legend = GridOverlayRenderer.BuildLegend(view);

        // Models estimate positions in image pixels whether asked to or not; without
        // the image size they converted wrongly and gridded empty page.
        Assert.Contains($"The image is {view.ImageWidth}x{view.ImageHeight} pixels", legend);
        Assert.Contains($"left edge is screen x={Region.X}", legend);
        Assert.Contains($"right edge x={Region.Right}", legend);
    }

    [Fact]
    public void APeekIsSmallMagnifiedAndMarkedAtThePoint()
    {
        // GDI is Windows-only; on anything else there is nothing to assert.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var renderer = new GridOverlayRenderer();
        var region = new ScreenRect(Region.X + 200, Region.Y + 100, 120, 120);
        using var source = BuildSource(region);
        var point = new ScreenPoint(region.X + 60, region.Y + 60);

        var peek = renderer.RenderPeek(source, region, point);

        // The whole reason for the tool: a fraction of a grid view's pixels, magnified.
        Assert.Equal(GridOverlayRenderer.DefaultPeekEdge, Math.Max(peek.ImageWidth, peek.ImageHeight));
        Assert.Equal(3.0, peek.Magnification, 3);
        Assert.True(peek.ImageBytes.Length < 60_000, $"{peek.ImageBytes.Length} bytes");

        // The crosshair is drawn: a peek at a point outside the crop must differ.
        var unmarked = renderer.RenderPeek(source, region, new ScreenPoint(region.X - 500, region.Y - 500));
        Assert.NotEqual(unmarked.ImageBytes, peek.ImageBytes);
    }

    [Fact]
    public void APointerOutsideTheRegionDrawsNothing()
    {
        // GDI is Windows-only; on anything else there is nothing to assert.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var renderer = new GridOverlayRenderer();
        using var source = BuildSource(Region);

        var plain = renderer.Render(source, Region, 3, 4);

        // Deep in a zoom the pointer is usually outside the crop. Clamping it to an
        // edge would put a crosshair somewhere the pointer is not, which is worse
        // than no crosshair - the whole point of it is to be trustworthy.
        var faraway = renderer.Render(source, Region, 3, 4, pointer: new ScreenPoint(Region.X - 500, Region.Y - 500));

        Assert.Equal(plain.ImageBytes, faraway.ImageBytes);
    }
}
