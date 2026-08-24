using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.Versioning;

namespace Automaton.Core.Services.ComputerUse;

/// <summary>
/// Draws the labelled grid the model navigates by.
///
/// The grid is drawn onto the captured bitmap, not onto the real desktop. That
/// keeps it deterministic — no repaint races, no chance of the overlay window
/// appearing in its own screenshot, and cropping a region for a zoom step is just
/// a smaller capture. What the model sees and what the chat shows are the same
/// bytes.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GridOverlayRenderer
{
    /// <summary>
    /// Long edge of the rendered image, in pixels.
    ///
    /// 1536 rather than 1280 because of what the first view has to do on a 4K
    /// display: at 1280 the whole desktop renders at 1/3 scale, which puts a 40px
    /// taskbar icon at 13px — below the effective patch size of the vision model, so
    /// it cannot be identified at all. 1536 does not fix that on its own (see
    /// <see cref="DescribeResolvableDetail"/>), but it is the cheapest part of the fix.
    /// </summary>
    public const int DefaultTargetLongEdge = 1536;

    public const int DefaultRows = 3;
    public const int DefaultColumns = 4;

    /// <summary>
    /// Past this the chips crowd each other and the model starts misreading codes,
    /// which costs more round trips than the extra density saves.
    /// </summary>
    public const int MaxAxisDivisions = 12;

    private const long JpegQuality = 92L;

    private static readonly Color GridLineColor = Color.FromArgb(150, 0, 255, 102);
    private static readonly Color ChipFillColor = Color.FromArgb(205, 0, 58, 24);
    private static readonly Color ChipBorderColor = Color.FromArgb(235, 0, 255, 102);
    private static readonly Color ChipTextColor = Color.FromArgb(255, 255, 255, 255);
    private static readonly Color CrosshairColor = Color.FromArgb(255, 0, 255, 102);
    private static readonly Color CrosshairCoreColor = Color.FromArgb(255, 255, 255, 255);

    /// <summary>
    /// Renders one view.
    /// </summary>
    /// <param name="source">
    /// Bitmap covering exactly <paramref name="region"/> at native screen resolution.
    /// </param>
    /// <param name="region">The screen rect the bitmap covers.</param>
    /// <param name="rows">Cell rows; produces rows+1 labelled intersection rows.</param>
    /// <param name="columns">Cell columns; produces columns+1 labelled intersection columns.</param>
    /// <param name="targetLongEdge">Long edge of the output image in pixels.</param>
    public GridView Render(
        Bitmap source,
        ScreenRect region,
        int rows = DefaultRows,
        int columns = DefaultColumns,
        int targetLongEdge = DefaultTargetLongEdge,
        GridImageEncoding encoding = GridImageEncoding.Jpeg)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GridOverlayRenderer] Render: Entry - region={region}, rows={rows}, columns={columns}, targetLongEdge={targetLongEdge}");

        ArgumentNullException.ThrowIfNull(source);

        if (region.IsEmpty)
        {
            throw new ArgumentException($"Region must have a positive size, got {region}.", nameof(region));
        }

        if (rows < 1 || rows > MaxAxisDivisions)
        {
            throw new ArgumentOutOfRangeException(nameof(rows), rows, $"Rows must be between 1 and {MaxAxisDivisions}.");
        }

        if (columns < 1 || columns > MaxAxisDivisions)
        {
            throw new ArgumentOutOfRangeException(nameof(columns), columns, $"Columns must be between 1 and {MaxAxisDivisions}.");
        }

        if (targetLongEdge < 128 || targetLongEdge > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(targetLongEdge), targetLongEdge, "Target long edge must be between 128 and 4096 pixels.");
        }

        if (source.Width != region.Width || source.Height != region.Height)
        {
            throw new ArgumentException(
                $"Source bitmap is {source.Width}x{source.Height} but region is {region.Width}x{region.Height}; the bitmap must cover the region exactly or every label resolves to the wrong screen point.",
                nameof(source));
        }

        var scale = (double)targetLongEdge / Math.Max(region.Width, region.Height);
        var imageWidth = Math.Max(1, (int)Math.Round(region.Width * scale));
        var imageHeight = Math.Max(1, (int)Math.Round(region.Height * scale));

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GridOverlayRenderer] Render: scale={scale:0.###}, output={imageWidth}x{imageHeight}");

        var view = new GridView
        {
            Region = region,
            Rows = rows,
            Columns = columns,
            ImageWidth = imageWidth,
            ImageHeight = imageHeight,
            Magnification = scale,
            ScreenPitchX = (double)region.Width / columns,
            ScreenPitchY = (double)region.Height / rows
        };

        using var canvas = new Bitmap(imageWidth, imageHeight, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(canvas))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            graphics.DrawImage(source, new Rectangle(0, 0, imageWidth, imageHeight));

            BuildLabels(view, scale);
            DrawGridLines(graphics, view, scale, imageWidth, imageHeight);
            DrawLabelChips(graphics, view, scale, imageWidth, imageHeight);
        }

        view.ImageBytes = Encode(canvas, encoding);
        view.MediaType = encoding == GridImageEncoding.Png ? "image/png" : "image/jpeg";

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GridOverlayRenderer] Render: Exit - {view.Labels.Count} labels, screenPitch={view.ScreenPitchX:0.#}x{view.ScreenPitchY:0.#}px, {view.MediaType} {view.ImageBytes.Length} bytes");
        return view;
    }

    /// <summary>
    /// Encodes the annotated canvas.
    ///
    /// JPEG by default, and at a high quality rather than a default one: the whole
    /// image is base64 on the wire to llama-server, and a 4K desktop as PNG is over
    /// half a megabyte per step — enough to trip a reverse proxy body limit partway
    /// through a descent. Quality 92 keeps the thin grid lines and small chip text
    /// clean while cutting the payload by roughly an order of magnitude.
    /// </summary>
    private static byte[] Encode(Bitmap canvas, GridImageEncoding encoding)
    {
        ArgumentNullException.ThrowIfNull(canvas);

        using var stream = new MemoryStream();

        if (encoding == GridImageEncoding.Png)
        {
            canvas.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        var jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(codec => codec.FormatID == ImageFormat.Jpeg.Guid);

        if (jpegCodec is null)
        {
            AutomatonDebug.LogWarning("[GridOverlayRenderer] Encode: No JPEG encoder available, falling back to PNG");
            canvas.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        using var parameters = new EncoderParameters(1);
        using var qualityParameter = new EncoderParameter(Encoder.Quality, JpegQuality);
        parameters.Param[0] = qualityParameter;

        canvas.Save(stream, jpegCodec, parameters);
        return stream.ToArray();
    }

    /// <summary>
    /// A one-line description of the view for the model, alongside the image.
    ///
    /// The pitch is the useful number: it tells the model how precise the current
    /// view is, so it knows whether one more zoom is needed to land on a 24 px icon.
    /// </summary>
    public static string BuildLegend(GridView view, ScreenRect? desktop = null)
    {
        ArgumentNullException.ThrowIfNull(view);

        var first = GridLabelNaming.Build(0, 0);
        var last = GridLabelNaming.Build(view.Rows, view.Columns);

        var where = desktop.HasValue
            ? $"This view covers {DescribePosition(view.Region, desktop.Value)}. "
            : string.Empty;

        return
            $"{where}Grid {view.Rows}x{view.Columns} cells, {view.Labels.Count} labelled intersections from {first} (top-left) to {last} (bottom-right). " +
            $"Rows are letters top to bottom, columns are numbers left to right. " +
            $"Magnification {view.Magnification:0.##}x; adjacent labels are {view.ScreenPitchX:0} x {view.ScreenPitchY:0} screen pixels apart. " +
            $"{DescribeResolvableDetail(view)}" +
            $"Pick the label whose marker sits nearest the target, then zoom to it if the marker is not clearly on top of it.";
    }

    /// <summary>
    /// Warns when the view is too shrunken to identify small things in.
    ///
    /// This is the failure that sank the first live descent. On a 4K desktop the
    /// whole-screen view is drawn at about a third scale, which renders a taskbar
    /// icon at ~13 image pixels — too few for the model to actually read. It did not
    /// know that, so instead of zooming to look properly it answered from prior
    /// knowledge, put the Windows 11 centred Start button at the far left where
    /// Windows 10 keeps it, and then spent a dozen round trips zooming into empty
    /// taskbar.
    ///
    /// Telling it the floor turns "I think I see it" into "I cannot see this yet".
    /// </summary>
    public static string DescribeResolvableDetail(GridView view)
    {
        ArgumentNullException.ThrowIfNull(view);

        if (view.Magnification >= 0.9)
        {
            return string.Empty;
        }

        // Below roughly 24 rendered pixels an icon is a smudge. Converted back to
        // screen pixels, that is the smallest thing worth trusting in this view.
        var floor = (int)Math.Ceiling(24 / view.Magnification);

        return
            $"CAUTION: this view is shrunk to {view.Magnification:0.##}x, so anything smaller than about {floor} screen pixels — icons, small buttons, individual toolbar items — is NOT identifiable here and you must not guess at it from memory of how such an application usually looks. " +
            $"Zoom into the area you believe it is in and identify it there. ";
    }

    /// <summary>
    /// Describes where a region sits on the desktop in words.
    ///
    /// A deep zoom hands the model a picture with no landmarks in it, and it has no
    /// way to tell a crop of the taskbar from a crop of a window three quarters up
    /// the screen. Saying "the bottom-left corner of the desktop" costs a few tokens
    /// and lets it notice when a zoom went somewhere it did not intend.
    /// </summary>
    public static string DescribePosition(ScreenRect region, ScreenRect desktop)
    {
        if (desktop.IsEmpty)
        {
            return $"{region.Width}x{region.Height} pixels at ({region.X},{region.Y})";
        }

        if (region.Width >= desktop.Width && region.Height >= desktop.Height)
        {
            return "the whole desktop";
        }

        var centreX = region.X + region.Width / 2.0;
        var centreY = region.Y + region.Height / 2.0;

        var horizontal = Fraction(centreX - desktop.X, desktop.Width) switch
        {
            0 => "left",
            1 => "centre",
            _ => "right"
        };

        var vertical = Fraction(centreY - desktop.Y, desktop.Height) switch
        {
            0 => "top",
            1 => "middle",
            _ => "bottom"
        };

        var share = 100.0 * region.Width * region.Height / ((double)desktop.Width * desktop.Height);

        return $"the {vertical}-{horizontal} of the desktop — {region.Width}x{region.Height} screen pixels at ({region.X},{region.Y}), {share:0.##}% of the screen area";
    }

    private static int Fraction(double offset, int total)
    {
        if (total <= 0)
        {
            return 1;
        }

        var third = offset / total * 3.0;
        return Math.Clamp((int)third, 0, 2);
    }

    private static void BuildLabels(GridView view, double scale)
    {
        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GridOverlayRenderer] BuildLabels: Entry - {view.Rows + 1}x{view.Columns + 1} intersections");

        for (var row = 0; row <= view.Rows; row++)
        {
            for (var column = 0; column <= view.Columns; column++)
            {
                var screenX = view.Region.X + (int)Math.Round(column * view.ScreenPitchX);
                var screenY = view.Region.Y + (int)Math.Round(row * view.ScreenPitchY);

                // The far edge rounds to exactly Right/Bottom, which is one pixel
                // outside the region. Clicking there can land on the next window.
                screenX = Math.Min(screenX, view.Region.Right - 1);
                screenY = Math.Min(screenY, view.Region.Bottom - 1);

                var label = new GridLabel
                {
                    Label = GridLabelNaming.Build(row, column),
                    Row = row,
                    Column = column,
                    Point = new ScreenPoint(screenX, screenY)
                };

                view.Labels[label.Label] = label;
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, $"[GridOverlayRenderer] BuildLabels: Exit - built {view.Labels.Count} labels");
    }

    private static void DrawGridLines(Graphics graphics, GridView view, double scale, int imageWidth, int imageHeight)
    {
        using var pen = new Pen(GridLineColor, 1.5f);

        for (var column = 0; column <= view.Columns; column++)
        {
            var x = ToImageX(view, column * view.ScreenPitchX, scale, imageWidth);
            graphics.DrawLine(pen, x, 0, x, imageHeight);
        }

        for (var row = 0; row <= view.Rows; row++)
        {
            var y = ToImageY(view, row * view.ScreenPitchY, scale, imageHeight);
            graphics.DrawLine(pen, 0, y, imageWidth, y);
        }
    }

    private static void DrawLabelChips(Graphics graphics, GridView view, double scale, int imageWidth, int imageHeight)
    {
        var fontSize = Math.Clamp(imageHeight / 42f, 11f, 22f);
        using var font = new Font("Consolas", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var chipBrush = new SolidBrush(ChipFillColor);
        using var chipPen = new Pen(ChipBorderColor, 1f);
        using var textBrush = new SolidBrush(ChipTextColor);
        using var crosshairPen = new Pen(CrosshairColor, 2f);
        using var crosshairBrush = new SolidBrush(CrosshairColor);
        using var coreBrush = new SolidBrush(CrosshairCoreColor);

        var arm = Math.Max(6f, fontSize * 0.8f);

        foreach (var label in view.Labels.Values)
        {
            var x = ToImageX(view, label.Column * view.ScreenPitchX, scale, imageWidth);
            var y = ToImageY(view, label.Row * view.ScreenPitchY, scale, imageHeight);

            // The chip sits beside the intersection rather than on it, so the exact
            // click point stays visible. A label centred on the point would hide the
            // very pixels the model is trying to judge it against.
            var size = graphics.MeasureString(label.Label, font);
            var chipWidth = size.Width + 8f;
            var chipHeight = size.Height + 2f;

            var chipX = x + arm + 2f;
            var chipY = y + arm + 2f;

            if (chipX + chipWidth > imageWidth)
            {
                chipX = x - arm - 2f - chipWidth;
            }

            if (chipY + chipHeight > imageHeight)
            {
                chipY = y - arm - 2f - chipHeight;
            }

            chipX = Math.Clamp(chipX, 0f, Math.Max(0f, imageWidth - chipWidth));
            chipY = Math.Clamp(chipY, 0f, Math.Max(0f, imageHeight - chipHeight));

            var chip = new RectangleF(chipX, chipY, chipWidth, chipHeight);
            graphics.FillRectangle(chipBrush, chip);
            graphics.DrawRectangle(chipPen, chip.X, chip.Y, chip.Width, chip.Height);
            graphics.DrawString(label.Label, font, textBrush, chip.X + 4f, chip.Y + 1f);

            // The crosshair, not the chip, marks where a click lands, so it has to
            // read at a glance even against busy pixels: long green arms for the
            // axis, a white core so it stays visible on a green or bright target.
            graphics.DrawLine(crosshairPen, x - arm, y, x + arm, y);
            graphics.DrawLine(crosshairPen, x, y - arm, x, y + arm);
            graphics.FillEllipse(crosshairBrush, x - 3.5f, y - 3.5f, 7f, 7f);
            graphics.FillEllipse(coreBrush, x - 1.5f, y - 1.5f, 3f, 3f);
        }
    }

    private static float ToImageX(GridView view, double offsetFromRegionLeft, double scale, int imageWidth)
    {
        var x = (float)(offsetFromRegionLeft * scale);
        return Math.Clamp(x, 0.5f, imageWidth - 0.5f);
    }

    private static float ToImageY(GridView view, double offsetFromRegionTop, double scale, int imageHeight)
    {
        var y = (float)(offsetFromRegionTop * scale);
        return Math.Clamp(y, 0.5f, imageHeight - 0.5f);
    }
}
