using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.Diagnostics;
using Automaton.Core.Services.ComputerUse;
using SkiaSharp;

namespace PersonaBot;

/// <summary>Framebuffer, marks and independent labelled pointers share guest coordinates.</summary>
public sealed class DesktopSurface : Control, IDisposable
{
    private Bitmap? _frame;
    private byte[]? _bytes;
    private readonly List<List<Point>> _strokes = [];
    private List<Point>? _stroke;
    private Point _ai = new(640, 400), _human = new(700, 400);

    /// <summary>The standard guest screen, used when no machine size is given.</summary>
    public static readonly Size DefaultGuestSize = new(1280, 800);

    private Size _guestSize = DefaultGuestSize;
    private readonly List<ScreenMark> _aiMarks = [];
    private long _aiMarksAdded;
    private IReadOnlyList<ScreenTag> _tags = [];
    private string? _tagStatus;

    /// <summary>Raised when the bots' marks appear or are cleared, so the view can offer to clear them.</summary>
    public event Action? AiMarksChanged;

    public bool HasAiMarks => _aiMarks.Count > 0;
    internal long AiMarkSequence => _aiMarksAdded;

    /// <summary>Shows a bot's cu_mark shapes over the desktop (they never reach the guest).</summary>
    public void ShowAiMarks(IReadOnlyList<ScreenMark> marks, bool replace)
    {
        ArgumentNullException.ThrowIfNull(marks);
        Trace.WriteLine($"DesktopSurface.ShowAiMarks enter: {marks.Count} marks, replace={replace}, had {_aiMarks.Count}");
        if (replace) _aiMarks.Clear();
        _aiMarks.AddRange(marks);
        _aiMarksAdded += marks.Count;
        AiMarksChanged?.Invoke(); InvalidateVisual();
        Trace.WriteLine($"DesktopSurface.ShowAiMarks exit: now {_aiMarks.Count} marks");
    }

    /// <summary>xidentify: the latest frame's tags, drawn thinly over the view, with a status line (null hides it).</summary>
    public void ShowTags(IReadOnlyList<ScreenTag> tags, string? status)
    {
        _tags = tags ?? throw new ArgumentNullException(nameof(tags));
        _tagStatus = status;
        InvalidateVisual();
    }

    public void ClearTags()
    {
        Trace.WriteLine($"DesktopSurface.ClearTags: clearing {_tags.Count} tags");
        _tags = [];
        _tagStatus = null;
        InvalidateVisual();
    }

    /// <summary>How long a screen's name stays up in full when the view moves to that screen.</summary>
    public static readonly TimeSpan ScreenNameHold = TimeSpan.FromSeconds(2);

    /// <summary>How long a screen's name then takes to fade away.</summary>
    public static readonly TimeSpan ScreenNameFade = TimeSpan.FromMilliseconds(500);

    private string? _screenName;
    private long _screenNameShown;

    /// <summary>The screen name being announced, while it is still up; null when there is none.</summary>
    public string? AnnouncedScreen => _screenName;

    /// <summary>
    /// Announces the screen now on show ("Helper Frank Chat Screen", "alex Screen"): its name, large, in the picture's
    /// top-left corner for <see cref="ScreenNameHold"/>, then fading away, so it can't be mistaken for another screen
    /// whatever desktop runs there. Null takes a name still up down at once. It is never part of a captured frame.
    /// </summary>
    public void AnnounceScreen(string? name)
    {
        var next = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        Trace.WriteLine($"DesktopSurface.AnnounceScreen: {(_screenName == null ? "none" : $"\"{_screenName}\"")} -> {(next == null ? "none" : $"\"{next}\"")}");
        _screenName = next;
        _screenNameShown = Stopwatch.GetTimestamp();
        if (next != null) _animation.Start();
        InvalidateVisual();
    }

    /// <summary>A screen name's opacity <paramref name="elapsed"/> after it went up: 1 while held, then fading to 0, when it is gone.</summary>
    public static double ScreenNameOpacity(TimeSpan elapsed)
    {
        if (elapsed <= ScreenNameHold) return 1;
        if (elapsed >= ScreenNameHold + ScreenNameFade) return 0;
        return 1 - (elapsed - ScreenNameHold) / ScreenNameFade;
    }

    private bool _showAiPointer;

    /// <summary>
    /// The blue "AI" pointer: shown only while the bots have the desktop (Control off), marking where they point.
    /// With Control on the pointer is the person's, so it hides.
    /// </summary>
    public bool ShowAiPointer
    {
        get => _showAiPointer;
        set { if (_showAiPointer == value) return; _showAiPointer = value; InvalidateVisual(); }
    }

    public void ClearAiMarks() => ClearAiMarksThrough(_aiMarksAdded);

    /// <summary>Remove marks included in a saved capture, keeping any that arrived since it was taken.</summary>
    internal void ClearAiMarksThrough(long sequence)
    {
        var count = (int)Math.Clamp(sequence - (_aiMarksAdded - _aiMarks.Count), 0, _aiMarks.Count);
        if (count == 0) return;
        Trace.WriteLine($"DesktopSurface.ClearAiMarksThrough: clearing {count} of {_aiMarks.Count} marks");
        _aiMarks.RemoveRange(0, count);
        AiMarksChanged?.Invoke(); InvalidateVisual();
    }

    /// <summary>The running machine's screen size (DISTROS.md: configurable per machine); drawing and input scale to it.</summary>
    public Size GuestSize
    {
        get => _guestSize;
        set
        {
            if (value.Width < 1 || value.Height < 1) throw new ArgumentException("The guest screen needs a size.");
            if (value != _guestSize) Trace.WriteLine($"DesktopSurface.GuestSize: {_guestSize.Width}x{_guestSize.Height} -> {value.Width}x{value.Height}");
            _guestSize = value; InvalidateVisual();
        }
    }
    private readonly List<(Point Point, bool Ai, long Started)> _ripples = [];
    private readonly DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(16) };

    // Touch: a tap clicks, a hold right-clicks, a drag scrolls (ANDROID.md Phase 4).
    private const double TouchSlop = 12;
    private const double PixelsPerNotch = 40;
    private static readonly TimeSpan HoldTime = TimeSpan.FromMilliseconds(550);
    private Point? _touchStart;
    private Point _touchGuestStart;
    private double _touchScrolled;
    private bool _touchMoved;
    private long _touchStarted;
    private bool _mouseDown;
    private bool _annotating;

    /// <summary>Drawing on the desktop (the person's pen) rather than using it; the pointer is a crayon meanwhile.</summary>
    public bool Annotating
    {
        get => _annotating;
        set
        {
            if (_annotating == value) return;
            _annotating = value;
            Trace.WriteLine($"DesktopSurface.Annotating: {value}");
            AnnotatingChanged?.Invoke(value);
        }
    }

    /// <summary>Raised when drawing starts or stops.</summary>
    public event Action<bool>? AnnotatingChanged;

    public bool HasAnnotations => _strokes.Count > 0;

    /// <summary>The person's strokes, in guest screen pixels.</summary>
    public IReadOnlyList<IReadOnlyList<Point>> Strokes => _strokes;

    private static Cursor? _penCursor;

    /// <summary>
    /// The pointer while drawing: a crayon in the strokes' pink, its tip (the hot spot) at the bottom left where the ink
    /// goes, so the person can see where they'll draw.
    /// </summary>
    public static Cursor PenCursor => _penCursor ??= MakePenCursor();

    private static Cursor MakePenCursor()
    {
        const int Size = 32;
        var bitmap = new RenderTargetBitmap(new PixelSize(Size, Size));
        var tip = new Point(2, 29);
        var axis = new Vector(0.7071, -0.7071);
        var across = new Vector(0.7071, 0.7071);
        Point At(double along, double width) => tip + axis * along + across * width;
        StreamGeometry Shape(params Point[] points)
        {
            var geometry = new StreamGeometry();
            using var g = geometry.Open();
            g.BeginFigure(points[0], true);
            foreach (var p in points.Skip(1)) g.LineTo(p);
            g.EndFigure(true);
            return geometry;
        }
        var outline = new Pen(new SolidColorBrush(Color.Parse("#2B0B1B")), 1.4);
        using (var context = bitmap.CreateDrawingContext())
        {
            // Body, a paper band, and the sharpened point.
            context.DrawGeometry(Brushes.HotPink, outline, Shape(At(8, -4), At(27, -4), At(29, 0), At(27, 4), At(8, 4)));
            context.DrawGeometry(new SolidColorBrush(Color.Parse("#FCE4EC")), null, Shape(At(13, -3.4), At(17, -3.4), At(17, 3.4), At(13, 3.4)));
            context.DrawGeometry(new SolidColorBrush(Color.Parse("#F8C9A0")), outline, Shape(At(0, 0), At(8, -4), At(8, 4)));
            context.DrawGeometry(new SolidColorBrush(Color.Parse("#C2185B")), null, Shape(At(0, 0), At(3.2, -1.6), At(3.2, 1.6)));
        }
        Trace.WriteLine("DesktopSurface.MakePenCursor: crayon cursor made");
        return new Cursor(bitmap, new PixelPoint((int)tip.X, (int)tip.Y));
    }
    public event Action<ScreenPoint, Automaton.Core.Services.ComputerUse.MouseButton, int>? GuestClick;
    public event Action<ScreenPoint, int>? GuestScroll;
    public Func<ScreenPoint, bool>? HelperMiddleClick { get; set; }
    public event Action<ScreenPoint, int, bool, GuestKeyModifiers>? GuestModifiedScroll;
    private double _wheelRemainder;
    private KeyModifiers _wheelModifiers;
    public event Action<ScreenPoint>? GuestHover;
    public event Action<ScreenPoint, Automaton.Core.Services.ComputerUse.MouseButton>? GuestPointerPressed;
    public event Action? GuestPointerReleased;
    public event Action? AnnotationsChanged;
    public DesktopSurface()
    {
        Focusable = true; ClipToBounds = true; Cursor = new Cursor(StandardCursorType.Arrow);
        _animation.Tick += (_, _) =>
        {
            _ripples.RemoveAll(r => Stopwatch.GetElapsedTime(r.Started).TotalMilliseconds >= 500);
            if (_screenName != null && ScreenNameOpacity(Stopwatch.GetElapsedTime(_screenNameShown)) <= 0)
            {
                Trace.WriteLine($"DesktopSurface: the screen name \"{_screenName}\" has faded");
                _screenName = null;
            }
            if (_ripples.Count == 0 && _screenName == null) _animation.Stop();
            InvalidateVisual();
        };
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
    /// <summary>Copy raw display pixels into one reusable bitmap; no image codec in the live path.</summary>
    public void SetDisplayFrame(GuestDisplayFrame frame)
    {
        if (_frame is not WriteableBitmap bitmap || bitmap.PixelSize != new PixelSize(frame.Width, frame.Height))
        {
            var next = CreateDisplayBitmap(frame);
            _frame?.Dispose();
            _frame = next;
        }
        else CopyDisplayPixels(bitmap, frame);
        _bytes = null; // Export encodes a PNG only when requested.
        InvalidateVisual();
    }

    private static WriteableBitmap CreateDisplayBitmap(GuestDisplayFrame frame)
    {
        var bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96),
            Avalonia.Platform.PixelFormats.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
        try { CopyDisplayPixels(bitmap, frame); return bitmap; }
        catch { bitmap.Dispose(); throw; }
    }

    private static void CopyDisplayPixels(WriteableBitmap bitmap, GuestDisplayFrame frame)
    {
        var stride = checked(frame.Width * 4);
        if (frame.Pixels.Length != checked(stride * frame.Height)) throw new ArgumentException("Incomplete display frame.", nameof(frame));
        if (!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame.Pixels, out var data))
            data = new ArraySegment<byte>(frame.Pixels.ToArray());
        using var target = bitmap.Lock();
        if (target.RowBytes == stride)
            System.Runtime.InteropServices.Marshal.Copy(data.Array!, data.Offset, target.Address, frame.Pixels.Length);
        else
            for (var row = 0; row < frame.Height; row++)
                System.Runtime.InteropServices.Marshal.Copy(data.Array!, data.Offset + row * stride,
                    target.Address + row * target.RowBytes, stride);
    }

    public void SetAiPointer(ScreenPoint point) { _ai = new Point(point.X, point.Y); InvalidateVisual(); }
    /// <summary>Puts strokes (guest pixels) back, replacing any: a drawing kept across a chat switch.</summary>
    public void SetAnnotations(IEnumerable<IReadOnlyList<Point>> strokes)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        _strokes.Clear();
        foreach (var stroke in strokes) _strokes.Add([.. stroke]);
        _stroke = null;
        Trace.WriteLine($"DesktopSurface.SetAnnotations: {_strokes.Count} strokes");
        AnnotationsChanged?.Invoke();
        InvalidateVisual();
    }
    public void ClearAnnotations() { Trace.WriteLine($"DesktopSurface.ClearAnnotations: clearing {_strokes.Count} strokes"); _strokes.Clear(); _stroke = null; AnnotationsChanged?.Invoke(); InvalidateVisual(); }
    public void UndoAnnotation() { Trace.WriteLine($"DesktopSurface.UndoAnnotation: {_strokes.Count} strokes before undo"); if (_strokes.Count > 0) _strokes.RemoveAt(_strokes.Count - 1); _stroke = null; AnnotationsChanged?.Invoke(); InvalidateVisual(); }
    public static Rect ImageRect(Size size, Size? guest = null)
    {
        var g = guest ?? DefaultGuestSize;
        var scale = Math.Min(size.Width / g.Width, size.Height / g.Height);
        return new Rect((size.Width - g.Width * scale) / 2, (size.Height - g.Height * scale) / 2, g.Width * scale, g.Height * scale);
    }
    public static Point? ToGuest(Point point, Size size, Size? guest = null)
    {
        var g = guest ?? DefaultGuestSize;
        var rect = ImageRect(size, g);
        if (rect.Width <= 0 || !rect.Contains(point)) return null;
        var maxX = g.Width - 1; var maxY = g.Height - 1;
        return new Point(Math.Clamp(Math.Round((point.X - rect.X) * maxX / Math.Max(1, rect.Width - 1)), 0, maxX), Math.Clamp(Math.Round((point.Y - rect.Y) * maxY / Math.Max(1, rect.Height - 1)), 0, maxY));
    }
    public static Point ToView(Point point, Size size, Size? guest = null)
    {
        var g = guest ?? DefaultGuestSize;
        var rect = ImageRect(size, g);
        var maxX = g.Width - 1; var maxY = g.Height - 1;
        return new Point(rect.X + Math.Clamp(point.X, 0, maxX) * Math.Max(0, rect.Width - 1) / maxX, rect.Y + Math.Clamp(point.Y, 0, maxY) * Math.Max(0, rect.Height - 1) / maxY);
    }
    private Point? GuestPoint(PointerEventArgs e) => ToGuest(e.GetPosition(this), Bounds.Size, _guestSize);
    private Point? DragPoint(PointerEventArgs e)
    {
        var rect = ImageRect(Bounds.Size, _guestSize);
        if (rect.Width <= 0 || rect.Height <= 0) return null;
        var point = e.GetPosition(this);
        return ToGuest(new Point(Math.Clamp(point.X, rect.Left, rect.Right - .001), Math.Clamp(point.Y, rect.Top, rect.Bottom - .001)), Bounds.Size, _guestSize);
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer.Type == PointerType.Touch && !Annotating)
        {
            TouchMoved(e);
            return;
        }
        if ((_mouseDown ? DragPoint(e) : GuestPoint(e)) is not { } point) return;
        _human = point;
        PersonPointerMovedAt = Environment.TickCount64;
        if (_stroke != null) _stroke.Add(point);
        else if (!Annotating && _frame != null) GuestHover?.Invoke(new ScreenPoint((int)point.X, (int)point.Y));
        InvalidateVisual();
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_frame == null || GuestPoint(e) is not { } point) return;
        Focus(); _human = point;
        if (e.Pointer.Type == PointerType.Touch && !Annotating)
        {
            // Decided on release: a tap, a hold or a scroll.
            _touchStart = e.GetPosition(this); _touchGuestStart = point; _touchScrolled = 0; _touchMoved = false;
            _touchStarted = Stopwatch.GetTimestamp();
            e.Pointer.Capture(this); InvalidateVisual(); e.Handled = true;
            return;
        }
        if (Annotating)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _stroke = [point]; _strokes.Add(_stroke); e.Pointer.Capture(this); AnnotationsChanged?.Invoke();
        }
        else
        {
            var properties = e.GetCurrentPoint(this).Properties;
            var button = properties.IsRightButtonPressed ? Automaton.Core.Services.ComputerUse.MouseButton.Right
                : properties.IsMiddleButtonPressed ? Automaton.Core.Services.ComputerUse.MouseButton.Middle : Automaton.Core.Services.ComputerUse.MouseButton.Left;
            if (button == Automaton.Core.Services.ComputerUse.MouseButton.Middle && HelperMiddleClick?.Invoke(new ScreenPoint((int)point.X, (int)point.Y)) == true)
            { e.Handled = true; return; }
            _mouseDown = true; e.Pointer.Capture(this);
            GuestPointerPressed?.Invoke(new ScreenPoint((int)point.X, (int)point.Y), button);
        }
        InvalidateVisual(); e.Handled = true;
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e); _stroke = null;
        if (_mouseDown)
        {
            if (DragPoint(e) is { } point) { _human = point; GuestHover?.Invoke(new ScreenPoint((int)point.X, (int)point.Y)); }
            _mouseDown = false; GuestPointerReleased?.Invoke(); e.Handled = true;
        }
        e.Pointer.Capture(null);
        if (e.Pointer.Type != PointerType.Touch || _touchStart == null)
        {
            return;
        }
        var guest = new ScreenPoint((int)_touchGuestStart.X, (int)_touchGuestStart.Y);
        if (!_touchMoved)
        {
            var held = Stopwatch.GetElapsedTime(_touchStarted) >= HoldTime;
            Trace.WriteLine($"DesktopSurface.OnPointerReleased: touch {(held ? "hold (right click)" : "tap (left click)")} at {guest.X},{guest.Y}");
            GuestClick?.Invoke(guest, held ? Automaton.Core.Services.ComputerUse.MouseButton.Right : Automaton.Core.Services.ComputerUse.MouseButton.Left, 1);
        }
        _touchStart = null;
        e.Handled = true;
    }

    /// <summary>A touch drag scrolls the guest under where it started, a notch per <see cref="PixelsPerNotch"/>.</summary>
    private void TouchMoved(PointerEventArgs e)
    {
        if (_touchStart is not { } start)
        {
            return;
        }
        var position = e.GetPosition(this);
        var dy = position.Y - start.Y;
        if (!_touchMoved && Math.Abs(dy) < TouchSlop && Math.Abs(position.X - start.X) < TouchSlop)
        {
            return;
        }
        _touchMoved = true;
        var notches = (int)((dy - _touchScrolled) / PixelsPerNotch);
        if (notches == 0)
        {
            return;
        }
        _touchScrolled += notches * PixelsPerNotch;
        // Finger down drags the page down, which is the wheel scrolling up.
        GuestScroll?.Invoke(new ScreenPoint((int)_touchGuestStart.X, (int)_touchGuestStart.Y), notches);
        e.Handled = true;
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e); _stroke = null;
        if (_mouseDown) { Trace.WriteLine("DesktopSurface.OnPointerCaptureLost: capture lost with a guest button down; releasing it"); _mouseDown = false; GuestPointerReleased?.Invoke(); }
    }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!Annotating && GuestPoint(e) is { } point)
        {
            if (_wheelModifiers != e.KeyModifiers) { _wheelRemainder = 0; _wheelModifiers = e.KeyModifiers; }
            var horizontal = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y);
            _wheelRemainder += horizontal ? e.Delta.X : e.Delta.Y;
            var notches = (int)Math.Truncate(_wheelRemainder); _wheelRemainder -= notches;
            var modifiers = GuestKeyModifiers.None;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) modifiers |= GuestKeyModifiers.Control;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) modifiers |= GuestKeyModifiers.Shift;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) modifiers |= GuestKeyModifiers.Alt;
            var position = new ScreenPoint((int)point.X, (int)point.Y);
            if (notches != 0)
            {
                if (modifiers != GuestKeyModifiers.None || horizontal) GuestModifiedScroll?.Invoke(position, notches, horizontal, modifiers);
                else GuestScroll?.Invoke(position, notches);
            }
        }
        e.Handled = true;
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        var rect = ImageRect(Bounds.Size, _guestSize);
        if (_frame != null) context.DrawImage(_frame, rect);
        if (rect.Width <= 0) return;
        using (context.PushClip(rect))
        using (context.PushTransform(Matrix.CreateScale(rect.Width / _guestSize.Width, rect.Height / _guestSize.Height) * Matrix.CreateTranslation(rect.X, rect.Y)))
        {
            var scale = Math.Max(0.0001, rect.Width / _guestSize.Width);
            foreach (var tag in _tags) DrawTag(context, tag, scale);
            DrawMarks(context, _aiMarks, scale, _guestSize);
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
            using (context.PushOpacity(1 - progress)) context.DrawEllipse(null, new Pen(new SolidColorBrush(color), 2.5), ToView(ripple.Point, Bounds.Size, _guestSize), 5 + progress * 28, 5 + progress * 28);
        }
        // Corner labels stack down from the picture's top-left: the screen's name while it's up, then the tag status.
        var labelTop = rect.Y + 8;
        if (_screenName is { } name && ScreenNameOpacity(Stopwatch.GetElapsedTime(_screenNameShown)) is var opacity and > 0)
        {
            using (context.PushOpacity(opacity)) labelTop = DrawCornerLabel(context, name, rect.X + 12, rect.Y + 12, 26) + 8;
        }
        if (_tagStatus is { Length: > 0 } status) DrawCornerLabel(context, status, rect.X + 8, labelTop, 12);
        if (ShowAiPointer) Pointer(context, ToView(_ai, Bounds.Size, _guestSize), "AI", "#4F8CFF", rect);
    }

    /// <summary>
    /// A line of white text on a dark rounded label at (<paramref name="x"/>, <paramref name="top"/>), its padding and
    /// corners in proportion to <paramref name="fontSize"/> (12 gives the tag status line); returns the label's bottom edge.
    /// </summary>
    private static double DrawCornerLabel(DrawingContext context, string text, double x, double top, double fontSize)
    {
        var line = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Inter", FontStyle.Normal, FontWeight.SemiBold), fontSize, Brushes.White);
        var scale = fontSize / 12;
        var box = new Rect(x, top, line.Width + 14 * scale, line.Height + 8 * scale);
        context.DrawRectangle(new SolidColorBrush(Colors.Black, 0.6), null, new RoundedRect(box, 5 * scale));
        context.DrawText(line, new Point(x + 7 * scale, top + 4 * scale));
        return box.Bottom;
    }
    /// <summary>
    /// One bot mark, in guest pixels. Line widths are divided by the view's scale so marks stay as bold on
    /// a small view as on a large one.
    /// </summary>
    private static void DrawMark(DrawingContext context, ScreenMark mark, double scale)
    {
        var colour = Color.Parse(mark.Colour);
        var brush = new SolidColorBrush(colour);
        var pen = new Pen(brush, 2.5 / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var halo = new Pen(new SolidColorBrush(Colors.Black, 0.35), 4.5 / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        Point P(int i) => new(mark.Points[i].X, mark.Points[i].Y);
        Rect Box() => new Rect(P(0), P(1)).Normalize();
        switch (mark.Kind)
        {
            case ScreenMarkKind.Box:
                context.DrawRectangle(null, halo, new RoundedRect(Box(), 6 / scale));
                context.DrawRectangle(null, pen, new RoundedRect(Box(), 6 / scale));
                break;
            case ScreenMarkKind.Circle:
                var c = Box();
                context.DrawEllipse(null, halo, c.Center, c.Width / 2 + 4 / scale, c.Height / 2 + 4 / scale);
                context.DrawEllipse(null, pen, c.Center, c.Width / 2 + 4 / scale, c.Height / 2 + 4 / scale);
                break;
            case ScreenMarkKind.Highlight:
                context.DrawRectangle(new SolidColorBrush(colour, 0.32), null, new RoundedRect(Box(), 3 / scale));
                break;
            case ScreenMarkKind.Underline:
                var u = Box();
                context.DrawLine(new Pen(brush, 4.5 / scale, lineCap: PenLineCap.Round), u.BottomLeft, u.BottomRight);
                break;
            case ScreenMarkKind.Arrow:
                var tail = P(0); var tip = P(1);
                var direction = tip - tail;
                var length = Math.Max(1e-6, Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y));
                var unit = direction / length;
                var normal = new Vector(-unit.Y, unit.X);
                var head = Math.Min(16 / scale, length * 0.65);
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(tip, true);
                    g.LineTo(tip - unit * head + normal * head * 0.55);
                    g.LineTo(tip - unit * head - normal * head * 0.55);
                    g.EndFigure(true);
                }
                context.DrawLine(halo, tail, tip - unit * head * 0.6);
                context.DrawLine(pen, tail, tip - unit * head * 0.6);
                context.DrawGeometry(brush, new Pen(new SolidColorBrush(Colors.Black, 0.45), 1.5 / scale), geometry);
                break;
            case ScreenMarkKind.Pen:
                for (var i = 1; i < mark.Points.Count; i++) { context.DrawLine(halo, P(i - 1), P(i)); }
                for (var i = 1; i < mark.Points.Count; i++) { context.DrawLine(pen, P(i - 1), P(i)); }
                break;
        }
    }

    private static void DrawMarks(DrawingContext context, IReadOnlyList<ScreenMark> marks, double scale, Size guestSize)
    {
        if (marks.Count == 0) return;
        foreach (var mark in marks) DrawMark(context, mark, scale);
        // Lay out in view pixels, so wrapping, spacing and type stay readable at every zoom level.
        using (context.PushTransform(Matrix.CreateScale(1 / scale, 1 / scale)))
        {
            var viewport = new Rect(new Size(guestSize.Width * scale, guestSize.Height * scale)).Deflate(6);
            if (viewport.Width < 24 || viewport.Height < 24) return;
            Rect Target(ScreenMark mark)
            {
                var points = mark.Points.Select(p => new Point(p.X * scale, p.Y * scale)).ToArray();
                return new Rect(new Point(points.Min(p => p.X), points.Min(p => p.Y)),
                    new Point(points.Max(p => p.X), points.Max(p => p.Y)));
            }
            var targets = marks.Where(m => m.Kind != ScreenMarkKind.Label).Select(Target).ToArray();
            var occupied = new List<Rect>();
            var captions = new List<(Rect Bubble, Rect Target, FormattedText Text, IBrush Colour)>();
            foreach (var mark in marks)
            {
                if (mark.Text is not { Length: > 0 } caption) continue;
                var colour = new SolidColorBrush(Color.Parse(mark.Colour));
                var text = new FormattedText(caption, System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface("Inter", FontStyle.Normal, FontWeight.SemiBold), 13, Brushes.White)
                {
                    MaxTextWidth = Math.Max(1, Math.Min(300, viewport.Width - 24)),
                    MaxTextHeight = Math.Max(1, Math.Min(100, viewport.Height - 16)),
                    Trimming = TextTrimming.CharacterEllipsis
                };
                var target = Target(mark);
                // An arrow's caption belongs at its tail, not the bounding box's bottom edge.
                if (mark.Kind is ScreenMarkKind.Arrow or ScreenMarkKind.Label or ScreenMarkKind.Pen)
                {
                    var point = mark.Points[mark.Kind == ScreenMarkKind.Pen ? mark.Points.Count - 1 : 0];
                    target = new Rect(point.X * scale, point.Y * scale, 0, 0);
                }
                var bubble = MarkCaptionLayout.Place(target, new Size(text.Width + 24, text.Height + 16), viewport, occupied, targets);
                occupied.Add(bubble);
                captions.Add((bubble, target, text, colour));
            }
            // Displaced captions retain their connection to the marked object. Draw leaders first so
            // a later caption's line cannot cross over an earlier caption's text.
            foreach (var (bubble, target, _, colour) in captions)
            {
                var end = new Point(Math.Clamp(target.Center.X, bubble.Left, bubble.Right), Math.Clamp(target.Center.Y, bubble.Top, bubble.Bottom));
                var start = new Point(Math.Clamp(end.X, target.Left, target.Right), Math.Clamp(end.Y, target.Top, target.Bottom));
                if (Math.Abs(end.X - start.X) + Math.Abs(end.Y - start.Y) <= 20) continue;
                context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#101B2B"), 0.65), 3), start, end);
                context.DrawLine(new Pen(colour, 1), start, end);
                context.DrawEllipse(colour, null, start, 2.5, 2.5);
            }
            foreach (var (bubble, _, text, colour) in captions)
            {
                context.DrawRectangle(new SolidColorBrush(Color.Parse("#101B2B"), 0.97),
                    new Pen(colour, 1), new RoundedRect(bubble, 6));
                context.DrawLine(new Pen(colour, 3, lineCap: PenLineCap.Round),
                    new Point(bubble.Left + 5, bubble.Top + 8), new Point(bubble.Left + 5, bubble.Bottom - 8));
                context.DrawText(text, new Point(bubble.Left + 13, bubble.Top + 8));
            }
        }
    }

    /// <summary>One tag: controls a thin cyan box with their number, objects an orange box with their name and score.</summary>
    private static void DrawTag(DrawingContext context, ScreenTag tag, double scale)
    {
        var ui = tag.Kind == "ui";
        var colour = Color.Parse(ui ? "#22D3EE" : "#F59E0B");
        var box = new Rect(tag.X, tag.Y, tag.Width, tag.Height);
        context.DrawRectangle(null, new Pen(new SolidColorBrush(colour, ui ? 0.85 : 1), (ui ? 1.5 : 2.5) / scale), box);
        var caption = ui ? tag.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{tag.Label} {tag.Score * 100:F0}%";
        var text = new FormattedText(caption, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Inter", FontStyle.Normal, FontWeight.SemiBold), (ui ? 10 : 12) / scale, Brushes.Black);
        var pad = 2 / scale;
        var label = new Rect(box.X, Math.Max(0, box.Y - text.Height - pad * 2), text.Width + pad * 4, text.Height + pad * 2);
        context.DrawRectangle(new SolidColorBrush(colour, 0.9), null, label);
        context.DrawText(text, new Point(label.X + pad * 2, label.Y + pad));
    }

    private static void Pointer(DrawingContext context, Point point, string label, string color, Rect bounds)
    {
        // The tip stays at the exact pixel. Like a native cursor, the upright body
        // may extend past the screen edge; the control clips it without moving the hotspot.
        Vector Offset(double x, double y) => new(x, y);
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
    /// <summary>
    /// One recorded frame, as the person sees the desktop: the screen at the guest's own size with the
    /// bots' marks, the person's strokes and the AI pointer drawn in. Renders on the UI thread and returns
    /// the raw pixels; <see cref="EncodeFrameJpeg"/> turns them into a JPEG off it. Null before the first
    /// frame. <paramref name="screenPng"/> draws that capture instead of the shown one (recording while
    /// the view is frozen).
    /// </summary>
    public (byte[] Pixels, int Width, int Height, bool Rgba)? CaptureFrame(byte[]? screenPng = null, GuestDisplayFrame? rawFrame = null)
    {
        if (_frame == null && screenPng == null && rawFrame == null) return null;
        using var other = screenPng != null ? new Bitmap(new MemoryStream(screenPng)) : null;
        using var raw = rawFrame != null ? CreateDisplayBitmap(rawFrame) : null;
        var source = raw ?? other ?? _frame!;
        var width = (int)_guestSize.Width;
        var height = (int)_guestSize.Height;
        using var target = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        using (var context = target.CreateDrawingContext())
        {
            var rect = new Rect(0, 0, width, height);
            context.DrawImage(source, rect);
            DrawMarks(context, _aiMarks, 1, new Size(width, height));
            var pen = new Pen(Brushes.HotPink, 4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            foreach (var stroke in _strokes)
            {
                if (stroke.Count == 1) context.DrawEllipse(Brushes.HotPink, null, stroke[0], 2, 2);
                for (var i = 1; i < stroke.Count; i++) context.DrawLine(pen, stroke[i - 1], stroke[i]);
            }
            if (ShowAiPointer) Pointer(context, _ai, "AI", "#4F8CFF", rect);
        }
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            target.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), pixels.Length, stride);
        }
        finally
        {
            handle.Free();
        }
        return (pixels, width, height, target.Format == Avalonia.Platform.PixelFormats.Rgba8888);
    }

    /// <summary>A captured frame (BGRA or RGBA as the platform renders, premultiplied, from <see cref="CaptureFrame"/>) as a JPEG; safe off the UI thread.</summary>
    public static byte[] EncodeFrameJpeg((byte[] Pixels, int Width, int Height, bool Rgba) frame, int quality = 82)
    {
        ArgumentNullException.ThrowIfNull(frame.Pixels);
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length < frame.Width * frame.Height * 4) throw new ArgumentException("The frame has no pixels.");
        using var bitmap = new SKBitmap(new SKImageInfo(frame.Width, frame.Height, frame.Rgba ? SKColorType.Rgba8888 : SKColorType.Bgra8888, SKAlphaType.Premul));
        System.Runtime.InteropServices.Marshal.Copy(frame.Pixels, 0, bitmap.GetPixels(), frame.Width * frame.Height * 4);
        return SkiaImages.EncodeJpeg(bitmap, quality);
    }

    /// <summary>The person's pointer on the desktop (guest pixels), as last seen over it.</summary>
    public Point PersonPointer => _human;

    /// <summary>When (Environment.TickCount64) the person's pointer last moved over the desktop; 0 if never.</summary>
    public long PersonPointerMovedAt { get; private set; }

    /// <summary>The frame on show as PNG (encoded once per frame), or null before the desktop appears.</summary>
    public byte[]? FramePng()
    {
        if (_frame == null) return null;
        if (_bytes != null) return _bytes;
        using var encoded = new MemoryStream();
        _frame.Save(encoded);
        _bytes = encoded.ToArray();
        return _bytes;
    }

    public byte[] ExportAnnotatedPng()
    {
        Trace.WriteLine($"DesktopSurface.ExportAnnotatedPng enter: frame={_frame != null}, cached png={_bytes != null}, {_strokes.Count} strokes, guest {_guestSize.Width}x{_guestSize.Height}");
        if (_frame == null) throw new InvalidOperationException(Loc.Text("Wait for the desktop to appear."));
        if (_bytes == null)
        {
            Trace.WriteLine("DesktopSurface.ExportAnnotatedPng: encoding the shown frame as PNG");
            using var encoded = new MemoryStream();
            _frame.Save(encoded);
            _bytes = encoded.ToArray();
        }
        var png = RenderAnnotatedPng(_bytes, _strokes, _guestSize);
        Trace.WriteLine($"DesktopSurface.ExportAnnotatedPng exit: {png.Length} bytes");
        return png;
    }
    /// <param name="guest">The guest screen size the strokes are in; the default 1280 × 800 when not given.</param>
    public static byte[] RenderAnnotatedPng(byte[] bytes, IEnumerable<IReadOnlyList<Point>> strokes, Size? guest = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(strokes);
        Trace.WriteLine($"DesktopSurface.RenderAnnotatedPng enter: {bytes.Length} source bytes, guest {(guest ?? DefaultGuestSize).Width}x{(guest ?? DefaultGuestSize).Height}");
        // A fresh raster avoids retaining the decoder's original PNG payload when encoding.
        using var image = SkiaImages.Decode(bytes);
        using (var canvas = new SKCanvas(image))
        {
            var g = guest ?? DefaultGuestSize;
            canvas.Scale(image.Width / (float)g.Width, image.Height / (float)g.Height);
            var hotPink = new SKColor(255, 105, 180);
            using var pen = new SKPaint { Color = hotPink, StrokeWidth = 4, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
            using var dot = new SKPaint { Color = hotPink, Style = SKPaintStyle.Fill, IsAntialias = true };
            foreach (var stroke in strokes)
            {
                var points = stroke.Select(p => new SKPoint((float)p.X, (float)p.Y)).ToArray();
                if (points.Length == 1) canvas.DrawOval(SKRect.Create(points[0].X - 2, points[0].Y - 2, 4, 4), dot);
                if (points.Length > 1)
                {
                    using var path = new SKPath();
                    path.AddPoly(points, close: false);
                    canvas.DrawPath(path, pen);
                }
            }
        }
        var result = SkiaImages.EncodePng(image);
        Trace.WriteLine($"DesktopSurface.RenderAnnotatedPng exit: {image.Width}x{image.Height}, {result.Length} bytes");
        return result;
    }
    public void Dispose() { Trace.WriteLine($"DesktopSurface.Dispose: frame={_frame != null}"); _animation.Stop(); _frame?.Dispose(); }
}
