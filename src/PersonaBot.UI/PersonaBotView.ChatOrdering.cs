using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private static readonly DataFormat<string> ChatDragFormat = DataFormat.CreateStringApplicationFormat("personabot-chat");
    private (ChatStore Store, SavedChat Chat)? _draggedChat;

    private Control ChatDragRow(Button button, ChatStore store, SavedChat chat)
    {
        var marker = new Border
        {
            Height = 2, Background = Brush(_persona.Colour), CornerRadius = new CornerRadius(1),
            IsVisible = false, IsHitTestVisible = false, ZIndex = 1
        };
        var row = new Grid { Children = { button, marker } };
        PointerPressedEventArgs? pressed = null;
        Point origin = default;
        bool dragged = false;
        button.AddHandler(PointerPressedEvent, (_, e) =>
        {
            dragged = false;
            if (e.Pointer.Type != PointerType.Mouse || !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            pressed = e;
            origin = e.GetPosition(button);
        }, RoutingStrategies.Tunnel);
        button.PointerReleased += (_, _) => pressed = null;
        button.PointerCaptureLost += (_, _) => pressed = null;
        button.AddHandler(PointerMovedEvent, async (_, e) =>
        {
            if (pressed is not { } start || e.Pointer != start.Pointer || _switchingChat || _draggedChat != null ||
                !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            var delta = e.GetPosition(button) - origin;
            if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
            pressed = null;
            dragged = true;
            _draggedChat = (store, chat);
            e.Handled = true;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(ChatDragFormat, chat.Id));
            try { await DragDrop.DoDragDropAsync(start, data, DragDropEffects.Move); }
            finally { _draggedChat = null; }
        }, RoutingStrategies.Tunnel);
        button.Click += async (_, _) =>
        {
            if (dragged) { dragged = false; return; }
            await SwitchChatAsync(chat.Id);
        };

        bool Accept(DragEventArgs e) => _draggedChat is { } source && ReferenceEquals(source.Store, store) &&
            ReferenceEquals(store, _chatStore) && source.Chat.Id != chat.Id && source.Chat.Pinned == chat.Pinned &&
            e.DataTransfer.TryGetValue(ChatDragFormat) == source.Chat.Id;
        bool Below(DragEventArgs e) => e.GetPosition(row).Y >= row.Bounds.Height / 2;
        DragDrop.SetAllowDrop(row, true);
        row.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!e.DataTransfer.Contains(ChatDragFormat)) return;
            marker.IsVisible = Accept(e);
            marker.VerticalAlignment = Below(e) ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            e.DragEffects = marker.IsVisible ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        });
        row.AddHandler(DragDrop.DragLeaveEvent, (_, _) => marker.IsVisible = false);
        row.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (!e.DataTransfer.Contains(ChatDragFormat)) return;
            marker.IsVisible = false;
            e.DragEffects = Accept(e) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
            if (e.DragEffects == DragDropEffects.Move && _draggedChat is { } source)
            {
                var after = Below(e);
                Dispatcher.UIThread.Post(() => MoveChat(store, source.Chat.Id, chat.Id, after));
            }
        });
        return row;
    }

    private void MoveChat(ChatStore store, string id, string targetId, bool after)
    {
        if (!ReferenceEquals(_chatStore, store)) return;
        ChangeChat(() => { if (store.Move(id, targetId, after)) RefreshChatList(); });
    }

    private void EnableChatDragScroll(ScrollViewer scroll)
    {
        var speed = 0.0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        timer.Tick += (_, _) =>
        {
            if (_draggedChat == null) { timer.Stop(); return; }
            scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + speed);
        };
        DragDrop.SetAllowDrop(scroll, true);
        scroll.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!e.DataTransfer.Contains(ChatDragFormat)) return;
            var y = e.GetPosition(scroll).Y;
            speed = y < 26 ? -12 : y > scroll.Bounds.Height - 26 ? 12 : 0;
            if (speed == 0) timer.Stop(); else timer.Start();
        }, RoutingStrategies.Tunnel);
        scroll.AddHandler(DragDrop.DragLeaveEvent, (_, _) => timer.Stop());
        scroll.AddHandler(DragDrop.DropEvent, (_, _) => timer.Stop(), RoutingStrategies.Tunnel);
        scroll.DetachedFromVisualTree += (_, _) => timer.Stop();
    }
}
