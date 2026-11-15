using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Grid? _layoutBody;
    private Control? _desktopCard;
    private Border? _chatCard;
    private GridSplitter? _chatSplitter;
    private Thumb? _chatResize;
    private Button? _floatChat;
    private ComboBox? _chatPosition;
    private bool _updatingChatPosition;
    private Control? _chatDragHandle;
    private TextBlock? _chatTitle;
    private Point? _chatDragStart;
    private Rect _chatDragBounds;

    private Control BuildChatLayoutToolbar(Control dragHandle)
    {
        _chatDragHandle = dragHandle;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 0, 12, 10) };
        _floatChat = Button("Float chat", () => { _settings.ChatFloating = !_settings.ChatFloating; ApplyChatLayout(); SaveChatPreferences(); });
        _chatPosition = new ComboBox { ItemsSource = ChatLayout.Positions, SelectedItem = ChatLayout.NormalizePosition(_settings.ChatDockPosition), MinWidth = 100, FontSize = 12, Padding = new Thickness(10, 5) };
        ToolTip.SetTip(_chatPosition, "Dock chat to the left, right, top or bottom of the desktop.");
        _chatPosition.SelectionChanged += (_, _) =>
        {
            if (_updatingChatPosition) return;
            _settings.ChatDockPosition = _chatPosition.SelectedItem as string ?? "Right";
            _settings.ChatFloating = false; ApplyChatLayout(); SaveChatPreferences();
        };
        _floatChat.Padding = new Thickness(10, 5); _floatChat.FontSize = 12;
        bar.Children.Add(_floatChat); bar.Children.Add(_chatPosition);
        ToolTip.SetTip(dragHandle, "Drag to move the chat. Drag any edge or corner to resize it.");
        dragHandle.PointerPressed += (_, e) =>
        {
            if (!ChatFloats || _layoutBody == null || _chatCard == null || !e.GetCurrentPoint(dragHandle).Properties.IsLeftButtonPressed) return;
            _chatDragStart = e.GetPosition(_layoutBody); _chatDragBounds = _chatCard.Bounds;
            e.Pointer.Capture(dragHandle); e.Handled = true;
        };
        dragHandle.PointerMoved += (_, e) =>
        {
            if (_chatDragStart is not { } start || _layoutBody == null) return;
            var delta = e.GetPosition(_layoutBody) - start;
            MoveChatOverlay(_chatDragBounds.X + delta.X, _chatDragBounds.Y + delta.Y); e.Handled = true;
        };
        dragHandle.PointerReleased += (_, e) =>
        {
            if (_chatDragStart == null) return;
            _chatDragStart = null; e.Pointer.Capture(null); SaveChatPreferences(); e.Handled = true;
        };
        dragHandle.PointerCaptureLost += (_, _) => { if (_chatDragStart != null) { _chatDragStart = null; SaveChatPreferences(); } };
        return bar;
    }

    private void InitializeChatLayout(Grid body, Control desktop, Border chat, GridSplitter splitter, Thumb resize)
    {
        _layoutBody = body; _desktopCard = desktop; _chatCard = chat; _chatSplitter = splitter; _chatResize = resize;
        body.SizeChanged += (_, _) => { if (ChatFloats) { PlaceChatOverlay(); PlaceChatBubble(); } };
        resize.DragDelta += (_, e) =>
        {
            if (!ChatFloats) return;
            _settings.ChatOverlayWidth = _chatCard.Bounds.Width + e.Vector.X;
            _settings.ChatOverlayHeight = _chatCard.Bounds.Height + e.Vector.Y;
            PlaceChatOverlay();
        };
        resize.DragCompleted += (_, _) => SaveChatPreferences();
        ApplyChatLayout();
    }
    /// <summary>Whether the chat floats now: the person's choice, or always in fullscreen (which never changes the choice).</summary>
    private bool ChatFloats => _settings.ChatFloating || _desktopFullscreen;

    private void ApplyChatLayout()
    {
        if (_layoutBody == null || _desktopCard == null || _chatCard == null || _chatSplitter == null) return;
        var body = _layoutBody; var chat = _chatCard; var desktop = _desktopCard; var splitter = _chatSplitter;
        _settings.ChatDockPosition = ChatLayout.NormalizePosition(_settings.ChatDockPosition);
        body.Children.Clear(); body.ColumnDefinitions.Clear(); body.RowDefinitions.Clear();
        body.ColumnSpacing = body.RowSpacing = 0;
        foreach (var control in new Control[] { chat, desktop, splitter })
        {
            Grid.SetColumn(control, 0); Grid.SetRow(control, 0); Grid.SetColumnSpan(control, 1); Grid.SetRowSpan(control, 1);
        }
        chat.Width = chat.Height = double.NaN; chat.Margin = new Thickness(0); chat.HorizontalAlignment = HorizontalAlignment.Stretch; chat.VerticalAlignment = VerticalAlignment.Stretch;
        chat.Opacity = ChatFloats ? Math.Clamp(double.IsFinite(_settings.ChatOverlayOpacity) ? _settings.ChatOverlayOpacity : .86, .4, 1) : 1;
        chat.ZIndex = 1;
        _chatResize!.IsVisible = ChatFloats;
        _floatChat!.Content = ChatFloats ? "Dock chat" : "Float chat";
        ApplyChatWindowChrome(ChatFloats);
        _chatDragHandle!.Cursor = new Cursor(ChatFloats ? StandardCursorType.SizeAll : StandardCursorType.Arrow);
        _updatingChatPosition = true;
        _chatPosition!.SelectedItem = _settings.ChatDockPosition;
        _updatingChatPosition = false;
        if (ChatFloats)
        {
            body.ColumnDefinitions = new ColumnDefinitions("*"); body.RowDefinitions = new RowDefinitions("*");
            body.Children.Add(desktop);
            if (_settings.ChatMinimized)
            {
                // Minimised: only the bot and its speech bubbles over the desktop.
                var bubble = BuildChatBubble();
                Grid.SetColumn(bubble, 0); Grid.SetRow(bubble, 0);
                body.Children.Add(bubble); PlaceChatBubble();
                ShowWorkingSpeech(null);
            }
            else { body.Children.Add(chat); PlaceChatOverlay(); }
        }
        else
        {
            var vertical = _settings.ChatDockPosition is "Top" or "Bottom";
            var leading = _settings.ChatDockPosition is "Left" or "Top";
            if (vertical)
            {
                body.RowDefinitions = new RowDefinitions(leading ? "2*,Auto,3*" : "3*,Auto,2*");
                splitter.Width = double.NaN; splitter.Height = 5; splitter.HorizontalAlignment = HorizontalAlignment.Stretch;
                splitter.VerticalAlignment = VerticalAlignment.Stretch; splitter.ResizeDirection = GridResizeDirection.Rows;
                Grid.SetRow(chat, leading ? 0 : 2); Grid.SetRow(splitter, 1); Grid.SetRow(desktop, leading ? 2 : 0); body.RowSpacing = 8;
            }
            else
            {
                body.ColumnDefinitions = new ColumnDefinitions(leading ? "2*,Auto,3*" : "3*,Auto,2*");
                splitter.Width = 5; splitter.Height = double.NaN; splitter.VerticalAlignment = VerticalAlignment.Stretch;
                splitter.HorizontalAlignment = HorizontalAlignment.Stretch; splitter.ResizeDirection = GridResizeDirection.Columns;
                Grid.SetColumn(chat, leading ? 0 : 2); Grid.SetColumn(splitter, 1); Grid.SetColumn(desktop, leading ? 2 : 0); body.ColumnSpacing = 8;
            }
            body.Children.Add(desktop); body.Children.Add(splitter); body.Children.Add(chat);
        }
    }
    private void PlaceChatOverlay()
    {
        if (_layoutBody == null || _chatCard == null || _layoutBody.Bounds.Width <= 0 || _layoutBody.Bounds.Height <= 0) return;
        var rect = ChatLayout.OverlayBounds(_layoutBody.Bounds.Size, _settings.ChatOverlayWidth, _settings.ChatOverlayHeight, _settings.ChatOverlayX, _settings.ChatOverlayY);
        _chatCard.HorizontalAlignment = HorizontalAlignment.Left; _chatCard.VerticalAlignment = VerticalAlignment.Top;
        _chatCard.Width = rect.Width; _chatCard.Height = rect.Height; _chatCard.Margin = new Thickness(rect.X, rect.Y, 0, 0);
    }
    private void MoveChatOverlay(double x, double y)
    {
        var remainingX = Math.Max(0, _layoutBody!.Bounds.Width - _chatCard!.Bounds.Width);
        var remainingY = Math.Max(0, _layoutBody.Bounds.Height - _chatCard.Bounds.Height);
        _settings.ChatOverlayX = remainingX > 0 ? Math.Clamp(x / remainingX, 0, 1) : 0;
        _settings.ChatOverlayY = remainingY > 0 ? Math.Clamp(y / remainingY, 0, 1) : 0;
        PlaceChatOverlay();
    }
}
