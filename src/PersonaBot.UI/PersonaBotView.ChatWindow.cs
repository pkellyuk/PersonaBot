using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The floating chat as a window: a title bar to drag it by (with the ⠿ grab handle), a faint glow
/// round its edge, and resizing from any edge or corner, as with a desktop window.
/// </summary>
public sealed partial class PersonaBotView
{
    private const double ResizeEdge = 6;
    private const double ResizeCorner = 14;
    private readonly TextBlock _windowTitle = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ContentControl _windowAvatar = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private Border? _chatTitleBar;
    private Button? _chatTitleDock;
    private readonly List<Control> _resizeHandles = [];
    private Point? _resizeStart;
    private Rect _resizeBounds;

    /// <summary>The floating window's title bar; hidden while the chat is docked.</summary>
    private Border BuildChatTitleBar()
    {
        Trace.WriteLine($"PersonaBotView.BuildChatTitleBar enter: dock side {_settings.ChatDockPosition}");
        var bar = new DockPanel { Margin = new Thickness(10, 0, 6, 0) };
        // Shows the side it will dock to (the last one chosen).
        var dock = UiKit.IconButton(UiIcons.DockFor(_settings.ChatDockPosition), Loc.Text("Dock the chat beside the desktop"), small: true);
        dock.Click += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.BuildChatTitleBar: Dock clicked, docking to {_settings.ChatDockPosition}");
            _settings.ChatFloating = false; ApplyChatLayout(); SaveChatPreferences();
        };
        _chatTitleDock = dock;
        DockPanel.SetDock(dock, Dock.Right); bar.Children.Add(dock);
        var minimise = BuildMinimiseButton();
        DockPanel.SetDock(minimise, Dock.Right); bar.Children.Add(minimise);
        var grip = new TextBlock { Text = "⠿", FontSize = 15, Foreground = Brush("#76839D"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(grip, Dock.Left); bar.Children.Add(grip);
        DockPanel.SetDock(_windowAvatar, Dock.Left); bar.Children.Add(_windowAvatar);
        bar.Children.Add(_windowTitle);
        _chatTitleBar = new Border
        {
            Height = 34, Background = Brush("#0B1222"), BorderBrush = Brush("#2A3853"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = bar, IsVisible = false
        };
        ToolTip.SetTip(_chatTitleBar, Loc.Text("Drag to move the chat. Drag any edge or corner to resize it."));
        Trace.WriteLine("PersonaBotView.BuildChatTitleBar exit");
        return _chatTitleBar;
    }

    /// <summary>The chat's title, in the title bar when floating and the header when docked.</summary>
    private void UpdateChatTitle()
    {
        Trace.WriteLine($"PersonaBotView.UpdateChatTitle: persona {_persona.Id} ({_persona.Name})");
        var title = Loc.Format("{0} · Chat", _persona.Name);
        _windowTitle.Text = title;
        _windowAvatar.Content = AvatarImage(_persona.Avatar, 20);
        if (_chatTitle != null) _chatTitle.Text = title;
        if (_chatWindow != null) _chatWindow.Title = title;
    }

    /// <summary>Wraps the chat card in a frame that carries the glow and the resize edges.</summary>
    private Border BuildChatFrame(Border card)
    {
        ArgumentNullException.ThrowIfNull(card);
        var layer = new Grid();
        layer.Children.Add(card);
        (HorizontalAlignment H, VerticalAlignment V, StandardCursorType Cursor, bool Left, bool Top, bool Right, bool Bottom)[] handles =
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
        foreach (var (h, v, cursor, left, top, right, bottom) in handles)
        {
            var corner = (left || right) && (top || bottom);
            var handle = new Border
            {
                Background = Brushes.Transparent, Cursor = new Cursor(cursor), HorizontalAlignment = h, VerticalAlignment = v, IsVisible = false,
                Width = corner || left || right ? (corner ? ResizeCorner : ResizeEdge) : double.NaN,
                Height = corner || top || bottom ? (corner ? ResizeCorner : ResizeEdge) : double.NaN
            };
            AttachResize(handle, left, top, right, bottom);
            _resizeHandles.Add(handle);
            layer.Children.Add(handle);
        }
        if (_platform.SupportsDetachedChat)
        {
            _chatAlertFrame = new Border
            {
                BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(10),
                BorderBrush = Brush("#FBBF24"), IsHitTestVisible = false, IsVisible = false
            };
            layer.Children.Add(_chatAlertFrame);
        }
        Trace.WriteLine($"PersonaBotView.BuildChatFrame: {_resizeHandles.Count} resize handles");
        return new Border { Child = layer, CornerRadius = new CornerRadius(11) };
    }

    /// <summary>Docked: a plain card. Floating: a faint glow and a lit edge, with the resize edges live.</summary>
    private void ApplyChatWindowChrome(bool floating)
    {
        if (_chatCard == null)
        {
            Trace.WriteLine("PersonaBotView.ApplyChatWindowChrome: no chat card yet, skipped");
            return;
        }
        Trace.WriteLine($"PersonaBotView.ApplyChatWindowChrome: floating={floating}");
        _chatCard.BoxShadow = floating ? BoxShadows.Parse("0 0 18 2 #664F8CFF") : default;
        _chatCard.BorderBrush = floating ? new SolidColorBrush(Color.Parse("#4F8CFF"), 0.45) : null;
        _chatCard.BorderThickness = new Thickness(floating ? 1 : 0);
        foreach (var handle in _resizeHandles) handle.IsVisible = floating;
        if (_chatTitleBar != null) _chatTitleBar.IsVisible = floating;
        if (_chatTitle != null) _chatTitle.IsVisible = !floating;
        UpdateChatTitle();
    }

    private void AttachResize(Control handle, bool left, bool top, bool right, bool bottom)
    {
        handle.PointerPressed += (_, e) =>
        {
            if (!ChatFloats || _layoutBody == null || _chatCard == null || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            _resizeStart = e.GetPosition(_layoutBody); _resizeBounds = _chatCard.Bounds;
            Trace.WriteLine($"PersonaBotView: chat resize start from {(left ? "left " : "")}{(top ? "top " : "")}{(right ? "right " : "")}{(bottom ? "bottom" : "")} at {_resizeBounds}");
            e.Pointer.Capture(handle); e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (_resizeStart is not { } start || _layoutBody == null) return;
            var delta = e.GetPosition(_layoutBody) - start;
            var size = ChatOverlaySize;
            var rect = ChatLayout.Resize(_resizeBounds, delta, left, top, right, bottom, size);
            (_settings.ChatOverlayWidth, _settings.ChatOverlayHeight, _settings.ChatOverlayX, _settings.ChatOverlayY) = ChatLayout.FromRect(size, rect);
            PlaceChatOverlay(); e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (_resizeStart == null) return;
            _resizeStart = null; e.Pointer.Capture(null); SaveChatPreferences(); e.Handled = true;
            Trace.WriteLine($"PersonaBotView: chat resized to {_chatCard?.Bounds}");
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            if (_resizeStart != null)
            {
                Trace.WriteLine($"PersonaBotView: chat resize ended by capture loss at {_chatCard?.Bounds}");
                _resizeStart = null; SaveChatPreferences();
            }
        };
    }
}
