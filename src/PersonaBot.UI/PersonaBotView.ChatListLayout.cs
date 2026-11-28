using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private Border? _chatListDock;
    private Border? _chatListResize;
    private FloatingWindow? _floatingChatList;

    private bool ChatListIsFloating => !_platform.PreferCompactLayout && _settings.ChatListFloating;
    private bool ChatListIsCollapsed => !ChatListIsFloating && _settings.ChatListCollapsed;

    private void ToggleChatListFloating()
    {
        _settings.ChatListFloating = !_settings.ChatListFloating;
        BuildChatSidebarContent();
        ApplyChatListHost();
        RefreshChatList();
        SaveChatPreferences();
    }

    private void ApplyChatListHost()
    {
        if (_workspaceSidebar == null || _chatListDock == null || _workspaceRoot == null) return;
        var floating = ChatListIsFloating;
        _workspaceSidebar.IsVisible = !floating && !_desktopFullscreen;
        _workspaceRoot.ColumnSpacing = floating || _desktopFullscreen ? 0 : 10;
        if (floating)
        {
            _chatListDock.Child = null;
            if (!_desktopFullscreen)
            {
                _floatingChatList ??= new FloatingWindow(_floatLayer, Loc.Text("Chats"), _settings.ChatListFloatingWidth,
                    _settings.ChatListFloatingHeight, _settings.ChatListFloatingX, _settings.ChatListFloatingY,
                    () =>
                    {
                        var window = _floatingChatList!;
                        (_settings.ChatListFloatingWidth, _settings.ChatListFloatingHeight, _settings.ChatListFloatingX, _settings.ChatListFloatingY) =
                            (window.Width, window.Height, window.X, window.Y);
                        SaveChatPreferences();
                    }, dock: ToggleChatListFloating, scrollContent: false);
                _floatingChatList.Show(_chatSidebarContent);
            }
            else _floatingChatList?.Close();
        }
        else
        {
            _floatingChatList?.Close();
            _chatListDock.Child = _chatSidebarContent;
        }
        ApplyChatListWidth();
    }

    private double ClampChatListWidth(double width)
    {
        var workspace = _workspaceRoot?.Bounds.Width ?? 0;
        var maximum = workspace > 0 ? Math.Clamp(workspace * .4, 200, 520) : 520;
        return Math.Clamp(double.IsFinite(width) ? width : 220, 200, maximum);
    }

    private void ApplyChatListWidth()
    {
        _chatSidebarContent.Width = ChatListIsFloating || _platform.PreferCompactLayout && !ChatListIsCollapsed
            ? double.NaN : ChatListIsCollapsed ? ChatRailWidth : ClampChatListWidth(_settings.ChatListDockedWidth);
        if (_chatListResize != null) _chatListResize.IsVisible = !ChatListIsFloating && !ChatListIsCollapsed && !_desktopFullscreen;
    }

    private Border BuildChatListResize(Grid root)
    {
        var edge = new Border
        {
            Width = 8, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = new Cursor(StandardCursorType.SizeWestEast)
        };
        ToolTip.SetTip(edge, Loc.Text("Drag to resize the chat list"));
        Point? start = null;
        double startWidth = 0;
        edge.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(edge).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(root);
            startWidth = _chatSidebarContent.Bounds.Width;
            e.Pointer.Capture(edge);
            e.Handled = true;
        };
        edge.PointerMoved += (_, e) =>
        {
            if (start is not { } origin) return;
            _settings.ChatListDockedWidth = ClampChatListWidth(startWidth + e.GetPosition(root).X - origin.X);
            ApplyChatListWidth();
            e.Handled = true;
        };
        void Finish()
        {
            if (start == null) return;
            start = null;
            SaveChatPreferences();
        }
        edge.PointerReleased += (_, e) =>
        {
            if (start == null) return;
            Finish();
            e.Pointer.Capture(null);
            e.Handled = true;
        };
        edge.PointerCaptureLost += (_, _) => Finish();
        return edge;
    }
}
