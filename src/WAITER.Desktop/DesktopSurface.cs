using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.Diagnostics;
using Automaton.Core.Services.ComputerUse;
using Drawing = System.Drawing;

namespace Waiter;

/// <summary>Framebuffer, marks and independent labelled pointers share guest coordinates.</summary>
public sealed class DesktopSurface : Control, IDisposable
{
    private Bitmap? _frame;
    private byte[]? _bytes;
    private readonly List<List<Point>> _strokes = [];
    private List<Point>? _stroke;
    private Point _ai = new(640, 400), _human = new(700, 400);
    private readonly List<(Point Point, bool Ai, long Started)> _ripples = [];
    private readonly DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(16) };
    public bool Annotating { get; set; }
    public bool HasAnnotations => _strokes.Count > 0;
    public event Action<ScreenPoint, Automaton.Core.Services.ComputerUse.MouseButton, int>? GuestClick;
    public event Action<ScreenPoint, int>? GuestScroll;
    public event Action<ScreenPoint>? GuestHover;
    public event Action? AnnotationsChanged;
    public DesktopSurface()
    {
        Focusable = true; ClipToBounds = true; Cursor = new Cursor(StandardCursorType.None);
        _animation.Tick += (_, _) => { _ripples.RemoveAll(r => Stopwatch.GetElapsedTime(r.Started).TotalMilliseconds >= 500); if (_ripples.Count == 0) _animation.Stop(); InvalidateVisual(); };
    }
    public void ShowClick(ScreenPoint point, bool ai)
    {
        _ripples.Add((new Point(point.X, point.Y), ai, Stopwatch.GetTimestamp())); _animation.Start(); InvalidateVisual();
    }

    public void SetFrame(byte[] bytes)
    {
        var next = new Bitmap(new MemoryStream(bytes));
        _frame?.Dispose(); _frame = next; _bytes = bytes; InvalidateVisual();
    }
    public void SetAiPointer(ScreenPoint point) { _ai = new Point(point.X, point.Y); InvalidateVisual(); }
    public void ClearAnnotations() { _strokes.Clear(); _stroke = null; AnnotationsChanged?.Invoke(); InvalidateVisual(); }
    public void UndoAnnotation() { if (_strokes.Count > 0) _strokes.RemoveAt(_strokes.Count - 1); _stroke = null; AnnotationsChanged?.Invoke(); InvalidateVisual(); }
    public static Rect ImageRect(Size size)
    {
        var scale = Math.Min(size.Width / 1280, size.Height / 800);
        return new Rect((size.Width - 1280 * scale) / 2, (size.Height - 800 * scale) / 2, 1280 * scale, 800 * scale);
    }
    public static Point? ToGuest(Point point, Size size)
    {
        var rect = ImageRect(size);
        if (rect.Width <= 0 || !rect.Contains(point)) return null;
        return new Point(Math.Clamp(Math.Round((point.X - rect.X) * 1279 / Math.Max(1, rect.Width - 1)), 0, 1279), Math.Clamp(Math.Round((point.Y - rect.Y) * 799 / Math.Max(1, rect.Height - 1)), 0, 799));
    }
    public static Point ToView(Point point, Size size)
    {
        var rect = ImageRect(size);
        return new Point(rect.X + Math.Clamp(point.X, 0, 1279) * Math.Max(0, rect.Width - 1) / 1279, rect.Y + Math.Clamp(point.Y, 0, 799) * Math.Max(0, rect.Height - 1) / 799);
    }
    private Point? GuestPoint(PointerEventArgs e) => ToGuest(e.GetPosition(this), Bounds.Size);
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (GuestPoint(e) is not { } point) return;
        _human = point;
        if (_stroke != null) _stroke.Add(point);
        else if (!Annotating && _frame != null) GuestHover?.Invoke(new ScreenPoint((int)point.X, (int)point.Y));
        InvalidateVisual();
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_frame == null || GuestPoint(e) is not { } point) return;
        Focus(); _human = point;
        if (Annotating)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _stroke = [point]; _strokes.Add(_stroke); e.Pointer.Capture(this); AnnotationsChanged?.Invoke();
        }
        else GuestClick?.Invoke(new ScreenPoint((int)point.X, (int)point.Y), e.GetCurrentPoint(this).Properties.IsRightButtonPressed
            ? Automaton.Core.Services.ComputerUse.MouseButton.Right : Automaton.Core.Services.ComputerUse.MouseButton.Left, 1);
        InvalidateVisual(); e.Handled = true;
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e); _stroke = null; e.Pointer.Capture(null);
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _stroke = null; }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!Annotating && GuestPoint(e) is { } point) GuestScroll?.Invoke(new ScreenPoint((int)point.X, (int)point.Y), (int)Math.Round(e.Delta.Y));
        e.Handled = true;
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        var rect = ImageRect(Bounds.Size);
        if (_frame != null) context.DrawImage(_frame, rect);
        if (rect.Width <= 0) return;
        using (context.PushClip(rect))
        using (context.PushTransform(Matrix.CreateScale(rect.Width / 1280, rect.Height / 800) * Matrix.CreateTranslation(rect.X, rect.Y)))
        {
            var pen = new Pen(Brushes.HotPink, 4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            foreach (var stroke in _strokes)
            {
                if (stroke.Count == 1) context.DrawEllipse(Brushes.HotPink, null, stroke[0], 2, 2);
                for (var i = 1; i < stroke.Count; i++) context.DrawLine(pen, stroke[i - 1], stroke[i]);
            }
        }
        // Pointers stay readable even when the framebuffer is scaled down.
        foreach (var ripple in _ripples)
        {
            var progress = Math.Clamp(Stopwatch.GetElapsedTime(ripple.Started).TotalMilliseconds / 500, 0, 1);
            var color = Color.Parse(ripple.Ai ? "#4F8CFF" : "#FBBF24");
            using (context.PushOpacity(1 - progress)) context.DrawEllipse(null, new Pen(new SolidColorBrush(color), 2.5), ToView(ripple.Point, Bounds.Size), 5 + progress * 28, 5 + progress * 28);
        }
        Pointer(context, ToView(_ai, Bounds.Size), "AI", "#4F8CFF", rect);
        Pointer(context, ToView(_human, Bounds.Size), "YOU", "#FBBF24", rect);
    }
    private static void Pointer(DrawingContext context, Point point, string label, string color, Rect bounds)
    {
        // Keep the hotspot exact. Flip the arrow body inward at edges instead of shifting its tip.
        var sx = point.X + 22 > bounds.Right ? -1 : 1;
        var sy = point.Y + 27 > bounds.Bottom ? -1 : 1;
        Vector Offset(double x, double y) => new(x * sx, y * sy);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(point, true); path.LineTo(point + Offset(1, 22)); path.LineTo(point + Offset(7, 16));
            path.LineTo(point + Offset(12, 25)); path.LineTo(point + Offset(17, 22)); path.LineTo(point + Offset(12, 13));
            path.LineTo(point + Offset(20, 12)); path.EndFigure(true);
        }
        var brush = new SolidColorBrush(Color.Parse(color));
        context.DrawGeometry(brush, new Pen(Brushes.White, 1.5), geometry);
        var text = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Inter"), 11, Brushes.Black);
        var x = Math.Clamp(point.X + 22, bounds.Left, Math.Max(bounds.Left, bounds.Right - text.Width - 10));
        var y = Math.Clamp(point.Y + 20, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - 22));
        context.DrawRectangle(brush, null, new RoundedRect(new Rect(x, y, text.Width + 10, 21), 4));
        context.DrawText(text, new Point(x + 5, y + 3));
    }
    public byte[] ExportAnnotatedPng()
    {
        if (_bytes == null) throw new InvalidOperationException("Wait for the desktop to appear.");
        return RenderAnnotatedPng(_bytes, _strokes);
    }
    public static byte[] RenderAnnotatedPng(byte[] bytes, IEnumerable<IReadOnlyList<Point>> strokes)
    {
        using var input = new MemoryStream(bytes);
        using var source = new Drawing.Bitmap(input);
        // A fresh raster avoids retaining the decoder's original PNG payload when encoding.
        using var image = new Drawing.Bitmap(source.Width, source.Height, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Drawing.Graphics.FromImage(image))
        {
            graphics.DrawImage(source, 0, 0, source.Width, source.Height);
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.ScaleTransform(image.Width / 1280f, image.Height / 800f);
            using var pen = new Drawing.Pen(Drawing.Color.HotPink, 4) { StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round, LineJoin = Drawing.Drawing2D.LineJoin.Round };
            foreach (var stroke in strokes)
            {
                var points = stroke.Select(p => new Drawing.PointF((float)p.X, (float)p.Y)).ToArray();
                if (points.Length == 1) graphics.FillEllipse(Drawing.Brushes.HotPink, points[0].X - 2, points[0].Y - 2, 4, 4);
                if (points.Length > 1) graphics.DrawLines(pen, points);
            }
        }
        using var output = new MemoryStream(); image.Save(output, Drawing.Imaging.ImageFormat.Png); return output.ToArray();
    }
    public void Dispose() { _animation.Stop(); _frame?.Dispose(); }
}
