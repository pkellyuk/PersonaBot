using System.Diagnostics;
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
    private ToggleButton? _floatChat;
    private bool _updatingChatPosition;
    private Control? _chatDragHandle;
    private Control? _chatLayoutToolbar;
    private TextBlock? _chatTitle;
    private Point? _chatDragStart;
    private Rect _chatDragBounds;

    private Control BuildChatLayoutToolbar(Control dragHandle)
    {
        ArgumentNullException.ThrowIfNull(dragHandle);
        Trace.WriteLine("PersonaBotView.BuildChatLayoutToolbar enter");
        _chatDragHandle = dragHandle;
        // One quiet bar: float, the four dock sides (the lit one is where it's docked), then what the chat shows.
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        _chatLayoutToolbar = bar;
        _floatChat = new ToggleButton();
        _floatChat.Click += (_, _) => { _settings.ChatFloating = !_settings.ChatFloating; Trace.WriteLine($"PersonaBotView: chat float toggled to {_settings.ChatFloating}"); ApplyChatLayout(); SaveChatPreferences(); };
        AddChatHeaderLook(_floatChat, UiIcons.Float, Loc.Text("Float"), Loc.Text("Float the chat over the desktop, as a window you can move and resize"));
        bar.Children.Add(_floatChat);
        bar.Children.Add(UiKit.Separator());
        foreach (var position in ChatLayout.Positions)
        {
            var side = new ToggleButton();
            side.Click += (_, _) =>
            {
                if (_updatingChatPosition) return;
                Trace.WriteLine($"PersonaBotView: dock chat {position}");
                _settings.ChatDockPosition = position;
                _settings.ChatFloating = false; ApplyChatLayout(); SaveChatPreferences();
            };
            var (dockLabel, dockTip) = position switch
            {
                "Left" => (Loc.Text("Dock left"), Loc.Text("Dock the chat on the left of the desktop")),
                "Top" => (Loc.Text("Dock top"), Loc.Text("Dock the chat on the top of the desktop")),
                "Bottom" => (Loc.Text("Dock bottom"), Loc.Text("Dock the chat on the bottom of the desktop")),
                _ => (Loc.Text("Dock right"), Loc.Text("Dock the chat on the right of the desktop"))
            };
            UiKit.Look(side, UiIcons.DockFor(position), dockLabel, iconOnly: true, tip: dockTip);
            _chatDockSides[position] = side;
            bar.Children.Add(side);
        }
        ToolTip.SetTip(dragHandle, Loc.Text("Drag to move the chat. Drag any edge or corner to resize it."));
        dragHandle.PointerPressed += (_, e) =>
        {
            if (!ChatFloats || _layoutBody == null || _chatCard == null || !e.GetCurrentPoint(dragHandle).Properties.IsLeftButtonPressed) return;
            _chatDragStart = e.GetPosition(_layoutBody); _chatDragBounds = _chatCard.Bounds;
            Trace.WriteLine($"PersonaBotView.BuildChatLayoutToolbar: chat move started from {_chatDragBounds}");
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
            _chatDragStart = null; e.Pointer.Capture(null);
            Trace.WriteLine($"PersonaBotView.BuildChatLayoutToolbar: chat moved to x={_settings.ChatOverlayX:0.###}, y={_settings.ChatOverlayY:0.###}");
            SaveChatPreferences(); e.Handled = true;
        };
        dragHandle.PointerCaptureLost += (_, _) => { if (_chatDragStart != null) { _chatDragStart = null; Trace.WriteLine("PersonaBotView.BuildChatLayoutToolbar: chat move ended by capture loss"); SaveChatPreferences(); } };
        Trace.WriteLine("PersonaBotView.BuildChatLayoutToolbar exit");
        return bar;
    }

    /// <summary>The chat header's buttons that show a label beside their icon when the chat is wide enough.</summary>
    private readonly List<(ContentControl Button, string Icon, string Label, string Tip)> _chatHeaderLooks = [];
    private readonly Dictionary<string, ToggleButton> _chatDockSides = [];
    private bool? _chatHeaderWide;

    /// <summary>The chat width from which the header's buttons carry labels as well as icons.</summary>
    private const double ChatHeaderLabelWidth = 470;

    private void AddChatHeaderLook(ContentControl button, string icon, string label, string tip)
    {
        ArgumentNullException.ThrowIfNull(button);
        _chatHeaderLooks.Add((button, icon, label, tip));
        UiKit.Look(button, icon, label, iconOnly: _chatHeaderWide != true, tip: tip);
    }

    /// <summary>Labels beside the header's icons only when the chat is wide; icons alone (labels as tips) when narrow.</summary>
    private void FitChatHeader(double width)
    {
        var wide = width >= ChatHeaderLabelWidth;
        if (_chatHeaderWide == wide) return;
        _chatHeaderWide = wide;
        Trace.WriteLine($"PersonaBotView.FitChatHeader: {width:0}px, labels {(wide ? "shown" : "hidden")}");
        foreach (var (button, icon, label, tip) in _chatHeaderLooks) UiKit.Look(button, icon, label, iconOnly: !wide, tip: tip);
    }

    private void InitializeChatLayout(Grid body, Control desktop, Border chat, GridSplitter splitter, Thumb resize)
    {
        Trace.WriteLine($"PersonaBotView.InitializeChatLayout enter: floating={_settings.ChatFloating}, dock={_settings.ChatDockPosition}, minimized={_settings.ChatMinimized}");
        _layoutBody = body; _desktopCard = desktop; _chatCard = chat; _chatSplitter = splitter; _chatResize = resize;
        body.SizeChanged += (_, _) => RepositionFloatingChat();
        if (_bottomControls != null)
            _bottomControls.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) RepositionFloatingChat(); };
        resize.DragDelta += (_, e) =>
        {
            if (!ChatFloats) return;
            _settings.ChatOverlayWidth = _chatCard.Bounds.Width + e.Vector.X;
            _settings.ChatOverlayHeight = _chatCard.Bounds.Height + e.Vector.Y;
            PlaceChatOverlay();
        };
        resize.DragCompleted += (_, _) =>
        {
            Trace.WriteLine($"PersonaBotView.InitializeChatLayout: chat resized to {_settings.ChatOverlayWidth:0}x{_settings.ChatOverlayHeight:0}");
            SaveChatPreferences();
        };
        ApplyChatLayout();
        Trace.WriteLine("PersonaBotView.InitializeChatLayout exit");
    }
    /// <summary>Whether the chat floats now: the person's choice, or always in fullscreen (which never changes the choice).</summary>
    private bool ChatFloats => _chatWindow == null && !_recoveryLayoutActive && (_settings.ChatFloating || _desktopFullscreen);

    private void ApplyChatLayout()
    {
        if (_layoutBody == null || _desktopCard == null || _chatCard == null || _chatSplitter == null)
        {
            Trace.WriteLine("PersonaBotView.ApplyChatLayout: skipped, the layout is not built yet");
            return;
        }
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
        _miniChatActivity.IsVisible = ChatFloats || _chatWindow != null;
        _chatLayoutToolbar!.IsVisible = _chatWindow == null;
        _chatResize!.IsVisible = ChatFloats;
        // The float switch is lit while floating; the dock side is lit where the chat is docked.
        _floatChat!.IsChecked = ChatFloats;
        ToolTip.SetTip(_floatChat, ChatFloats ? Loc.Text("Floating: click to dock the chat again") : Loc.Text("Float the chat over the desktop, as a window you can move and resize"));
        ApplyChatWindowChrome(ChatFloats);
        _chatDragHandle!.Cursor = new Cursor(ChatFloats ? StandardCursorType.SizeAll : StandardCursorType.Arrow);
        _updatingChatPosition = true;
        foreach (var (position, side) in _chatDockSides) side.IsChecked = !ChatFloats && position == _settings.ChatDockPosition;
        if (_chatTitleDock != null) UiKit.SetIcon(_chatTitleDock, UiIcons.DockFor(_settings.ChatDockPosition), small: true);
        _updatingChatPosition = false;
        if (_chatAlert != null) UpdateChatAlert();
        if (_chatWindow != null)
        {
            body.ColumnDefinitions = new ColumnDefinitions("*"); body.RowDefinitions = new RowDefinitions("*");
            body.Children.Add(desktop);
            return;
        }
        Trace.WriteLine($"PersonaBotView.ApplyChatLayout: {(ChatFloats ? (_settings.ChatMinimized ? "floating, minimised to the bubble" : "floating") : "docked " + _settings.ChatDockPosition)} (fullscreen={_desktopFullscreen})");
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
    private void RepositionFloatingChat()
    {
        if (!ChatFloats) return;
        if (_settings.ChatMinimized) PlaceChatBubble();
        else PlaceChatOverlay();
    }

    private Size ChatOverlaySize
    {
        get
        {
            if (_layoutBody == null) return default;
            var size = _layoutBody.Bounds.Size;
            if (_bottomControls is not { IsVisible: true } footer || footer.TranslatePoint(default, _layoutBody) is not { } top)
                return size;
            return new Size(size.Width, Math.Clamp(top.Y - footer.Margin.Top, 0, size.Height));
        }
    }

    private void PlaceChatOverlay()
    {
        if (_layoutBody == null || _chatCard == null || _layoutBody.Bounds.Width <= 0 || _layoutBody.Bounds.Height <= 0) return;
        var rect = ChatLayout.OverlayBounds(ChatOverlaySize, _settings.ChatOverlayWidth, _settings.ChatOverlayHeight, _settings.ChatOverlayX, _settings.ChatOverlayY);
        _chatCard.HorizontalAlignment = HorizontalAlignment.Left; _chatCard.VerticalAlignment = VerticalAlignment.Top;
        _chatCard.Width = rect.Width; _chatCard.Height = rect.Height; _chatCard.Margin = new Thickness(rect.X, rect.Y, 0, 0);
    }
    private void MoveChatOverlay(double x, double y)
    {
        var size = ChatOverlaySize;
        var remainingX = Math.Max(0, size.Width - _chatCard!.Bounds.Width);
        var remainingY = Math.Max(0, size.Height - _chatCard.Bounds.Height);
        _settings.ChatOverlayX = remainingX > 0 ? Math.Clamp(x / remainingX, 0, 1) : 0;
        _settings.ChatOverlayY = remainingY > 0 ? Math.Clamp(y / remainingY, 0, 1) : 0;
        PlaceChatOverlay();
    }
}
