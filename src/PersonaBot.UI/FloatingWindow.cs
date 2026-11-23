using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PersonaBot;

/// <summary>
/// A window floating over the workspace, like the floating chat: a title bar with the ⠿ grip to drag it
/// by and × to close it, the same faint blue glow, and resizing from any edge or corner. Its size and
/// place are kept as <see cref="ChatLayout"/> does for the chat (width, height, and position as a share
/// of the free space) so it stays put when the app is resized.
/// </summary>
internal sealed class FloatingWindow
{
    private const double ResizeEdge = 6;
    private const double ResizeCorner = 14;
    private readonly Panel _layer;
    private readonly Border _frame;
    private readonly ContentControl _content = new();
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Action _saved;
    private Point? _dragStart;
    private Rect _dragBounds;
    private bool _resizing;

    public double Width { get; private set; }
    public double Height { get; private set; }
    public double X { get; private set; }
    public double Y { get; private set; }

    /// <param name="layer">The overlay panel the window floats in (it takes no clicks itself).</param>
    /// <param name="saved">Called after a move or resize, to keep <see cref="Width"/>, <see cref="Height"/>, <see cref="X"/> and <see cref="Y"/>.</param>
    public FloatingWindow(Panel layer, string title, double width, double height, double x, double y, Action saved,
        Action? dock = null, bool scrollContent = true)
    {
        _layer = layer ?? throw new ArgumentNullException(nameof(layer));
        _saved = saved ?? throw new ArgumentNullException(nameof(saved));
        (Width, Height, X, Y) = (width, height, x, y);
        _title.Text = title ?? "";
        Trace.WriteLine($"FloatingWindow ctor enter: '{_title.Text}' {width}x{height} at {x},{y}");
        var bar = new DockPanel { Margin = new Thickness(10, 0, 6, 0) };
        var close = dock == null ? UiKit.IconButton(UiIcons.Close, Loc.Text("Close"), small: true)
            : UiKit.IconButton(UiIcons.DockFor("Left"), Loc.Text("Dock the chat list"), small: true);
        close.Click += (_, _) => { if (dock == null) Close(); else dock(); };
        DockPanel.SetDock(close, Dock.Right); bar.Children.Add(close);
        var grip = new TextBlock { Text = "⠿", FontSize = 15, Foreground = UiAppearance.Brush("#76839D"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(grip, Dock.Left); bar.Children.Add(grip);
        bar.Children.Add(_title);
        var titleBar = new Border
        {
            Height = 34, Background = UiAppearance.Brush("#0B1222"), BorderBrush = UiAppearance.Brush("#2A3853"),
            BorderThickness = new Thickness(0, 0, 0, 1), Child = bar, Cursor = new Cursor(StandardCursorType.SizeAll)
        };
        ToolTip.SetTip(titleBar, Loc.Text("Drag to move. Drag any edge or corner to resize."));
        AttachMove(titleBar);
        var body = new DockPanel();
        DockPanel.SetDock(titleBar, Dock.Top); body.Children.Add(titleBar);
        body.Children.Add(scrollContent
            ? new ScrollViewer { Content = new Border { Padding = new Thickness(18, 14), Child = _content }, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }
            : _content);
        var card = new Border
        {
            Background = UiAppearance.Brush("#121A2B"), CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = body
        };
        var layerGrid = new Grid();
        layerGrid.Children.Add(card);
        foreach (var (h, v, cursor, left, top, right, bottom) in Edges)
        {
            var corner = (left || right) && (top || bottom);
            var handle = new Border
            {
                Background = Brushes.Transparent, Cursor = new Cursor(cursor), HorizontalAlignment = h, VerticalAlignment = v,
                Width = corner ? ResizeCorner : left || right ? ResizeEdge : double.NaN,
                Height = corner ? ResizeCorner : top || bottom ? ResizeEdge : double.NaN
            };
            AttachResize(handle, left, top, right, bottom);
            layerGrid.Children.Add(handle);
        }
        _frame = new Border
        {
            Child = layerGrid, CornerRadius = new CornerRadius(11), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            BoxShadow = BoxShadows.Parse("0 0 18 2 #664F8CFF"), BorderBrush = new SolidColorBrush(Color.Parse("#4F8CFF"), 0.45), BorderThickness = new Thickness(1)
        };
        _layer.SizeChanged += (_, _) => { if (IsOpen) Place(); };
        Trace.WriteLine($"FloatingWindow ctor exit: '{_title.Text}' built with {Edges.Length} resize handles");
    }

    public bool IsOpen => _layer.Children.Contains(_frame);

    public string Title
    {
        get => _title.Text ?? "";
        set => _title.Text = value;
    }

    /// <summary>Shows <paramref name="content"/> in the window, opening it if it was closed.</summary>
    public void Show(Control content)
    {
        ArgumentNullException.ThrowIfNull(content);
        _content.Content = content;
        if (!IsOpen)
        {
            Trace.WriteLine($"FloatingWindow.Show: '{Title}'");
            _layer.Children.Add(_frame);
        }
        Place();
    }

    public void Close()
    {
        if (!IsOpen)
        {
            Trace.WriteLine($"FloatingWindow.Close: '{Title}' already closed; nothing to do");
            return;
        }
        Trace.WriteLine($"FloatingWindow.Close: '{Title}'");
        _layer.Children.Remove(_frame);
        _content.Content = null;
    }

    private void Place()
    {
        var size = _layer.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            // Not measured yet (just opened): place it once the layer has a size.
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (IsOpen && _layer.Bounds.Width > 0) Place(); }, Avalonia.Threading.DispatcherPriority.Loaded);
            return;
        }
        var rect = ChatLayout.OverlayBounds(size, Width, Height, X, Y);
        _frame.Width = rect.Width; _frame.Height = rect.Height; _frame.Margin = new Thickness(rect.X, rect.Y, 0, 0);
    }

    private void Keep(Rect rect)
    {
        (Width, Height, X, Y) = ChatLayout.FromRect(_layer.Bounds.Size, rect);
        Place();
    }

    private Rect Current => new(_frame.Margin.Left, _frame.Margin.Top, _frame.Bounds.Width, _frame.Bounds.Height);

    private void AttachMove(Control handle)
    {
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed || e.Source is Button || (e.Source as Visual)?.FindAncestorOfType<Button>() != null) return;
            _dragStart = e.GetPosition(_layer); _dragBounds = Current; _resizing = false;
            Trace.WriteLine($"FloatingWindow.AttachMove: '{Title}' move started from {_dragBounds}");
            e.Pointer.Capture(handle); e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (_dragStart is not { } start || _resizing) return;
            var delta = e.GetPosition(_layer) - start;
            var size = _layer.Bounds.Size;
            var x = Math.Clamp(_dragBounds.X + delta.X, 0, Math.Max(0, size.Width - _dragBounds.Width));
            var y = Math.Clamp(_dragBounds.Y + delta.Y, 0, Math.Max(0, size.Height - _dragBounds.Height));
            Keep(new Rect(x, y, _dragBounds.Width, _dragBounds.Height)); e.Handled = true;
        };
        handle.PointerReleased += (_, e) => Finish(e.Pointer);
        handle.PointerCaptureLost += (_, _) => Finish(null);
    }

    private void AttachResize(Control handle, bool left, bool top, bool right, bool bottom)
    {
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            _dragStart = e.GetPosition(_layer); _dragBounds = Current; _resizing = true;
            Trace.WriteLine($"FloatingWindow.AttachResize: '{Title}' resize started from {_dragBounds} (left={left}, top={top}, right={right}, bottom={bottom})");
            e.Pointer.Capture(handle); e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (_dragStart is not { } start || !_resizing) return;
            Keep(ChatLayout.Resize(_dragBounds, e.GetPosition(_layer) - start, left, top, right, bottom, _layer.Bounds.Size)); e.Handled = true;
        };
        handle.PointerReleased += (_, e) => Finish(e.Pointer);
        handle.PointerCaptureLost += (_, _) => Finish(null);
    }

    private void Finish(IPointer? pointer)
    {
        if (_dragStart == null) return;
        _dragStart = null; _resizing = false;
        pointer?.Capture(null);
        Trace.WriteLine($"FloatingWindow: '{Title}' now {Current}");
        _saved();
    }

    private static readonly (HorizontalAlignment H, VerticalAlignment V, StandardCursorType Cursor, bool Left, bool Top, bool Right, bool Bottom)[] Edges =
    [
        (HorizontalAlignment.Left, VerticalAlignment.Stretch, StandardCursorType.LeftSide, true, false, false, false),
        (HorizontalAlignment.Right, VerticalAlignment.Stretch, StandardCursorType.RightSide, false, false, true, false),
        (HorizontalAlignment.Stretch, VerticalAlignment.Top, StandardCursorType.TopSide, false, true, false, false),
        (HorizontalAlignment.Stretch, VerticalAlignment.Bottom, StandardCursorType.BottomSide, false, false, false, true),
        (HorizontalAlignment.Left, VerticalAlignment.Top, StandardCursorType.TopLeftCorner, true, true, false, false),
        (HorizontalAlignment.Right, VerticalAlignment.Top, StandardCursorType.TopRightCorner, false, true, true, false),
        (HorizontalAlignment.Left, VerticalAlignment.Bottom, StandardCursorType.BottomLeftCorner, true, false, false, true),
        (HorizontalAlignment.Right, VerticalAlignment.Bottom, StandardCursorType.BottomRightCorner, false, false, true, true)
    ];
}
