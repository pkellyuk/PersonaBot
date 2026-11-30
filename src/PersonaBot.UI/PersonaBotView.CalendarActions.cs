using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Microsoft.Data.Sqlite;

namespace PersonaBot;

public sealed partial class PersonaBotView
{
    private ContextMenu BookingMenu(Booking booking)
    {
        MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }

        var edit = new MenuItem { Header = Loc.Text("Edit booking") };
        edit.Click += async (_, _) => await EditCalendarBookingAsync(booking);
        var deleteSeries = Item(Loc.Text("Delete series"), () => ConfirmBookingDeletion(booking, true));
        deleteSeries.IsEnabled = booking.Repeat != BookingRepeat.None;
        return new ContextMenu
        {
            ItemsSource = new object[]
            {
                Item(Loc.Text("Run now"), () => ShowBookingDetails(booking, runOnOpen: true)),
                edit,
                Item(Loc.Text("View history"), () => ShowBookingDetails(booking)),
                new Separator(),
                Item(Loc.Text("Delete"), () => ConfirmBookingDeletion(booking, false)),
                deleteSeries
            }
        };
    }

    private async Task EditCalendarBookingAsync(Booking booking)
    {
        if (Calendar is not { } calendar) return;
        try
        {
            var definition = await calendar.GetAsync(booking.TaskId)
                ?? throw new InvalidOperationException(Loc.Text("That calendar entry no longer exists."));
            ShowBookingEditor(definition, definition.Start);
        }
        catch (Exception ex) when (IsCalendarChangeError(ex))
        {
            ShowCalendarMessage(ex.Message);
        }
    }

    private void ConfirmBookingDeletion(Booking booking, bool wholeSeries)
    {
        if (Calendar is not { } calendar) return;
        var title = wholeSeries ? Loc.Text("Delete series") : Loc.Text("Delete");
        var message = wholeSeries
            ? Loc.Format("Delete every occurrence of “{0}”?", booking.Title)
            : Loc.Format("Delete “{0}” on {1:g}?", booking.Title, booking.Start);
        ShowCalendarChoice(title, message, ShowCalendarPanel,
            (title, async () =>
            {
                if (wholeSeries) await calendar.DeleteSeriesAsync(booking);
                else await calendar.DeleteOccurrenceAsync(booking);
                ShowCalendarPanel();
            }, ButtonKind.Danger));
    }

    private async Task DropBookingAsync(Booking booking, DateTime start)
    {
        if (Calendar is not { } calendar) return;
        async Task MoveAsync(bool wholeSeries)
        {
            await calendar.MoveAsync(booking, start, wholeSeries);
            _calendarWeek = StartOfWeek(start);
            ShowCalendarPanel();
        }

        if (booking.Repeat != BookingRepeat.None)
        {
            ShowCalendarChoice(Loc.Text("Move booking"), Loc.Format("Move “{0}” to {1:g}?", booking.Title, start), ShowCalendarPanel,
                (Loc.Text("Move this entry"), () => MoveAsync(false), ButtonKind.Primary),
                (Loc.Text("Move whole series"), () => MoveAsync(true), ButtonKind.Secondary));
            return;
        }

        try { await MoveAsync(false); }
        catch (Exception ex) when (IsCalendarChangeError(ex)) { ShowCalendarMessage(ex.Message); }
    }

    private static bool IsCalendarChangeError(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or IOException or SqliteException or TimeZoneNotFoundException;

    private void ShowCalendarMessage(string message) =>
        ShowCalendarChoice(Loc.Text("Calendar"), message, ShowCalendarPanel);

    private void ShowCalendarChoice(string title, string message, Action back, params (string Label, Func<Task> Act, ButtonKind Kind)[] choices)
    {
        _calendarOverviewOpen = false;
        var error = new TextBlock { Foreground = Brush("#F87171"), TextWrapping = TextWrapping.Wrap };
        var buttons = new WrapPanel { ItemSpacing = 8 };
        var panel = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            error, buttons } };
        var closed = false;
        panel.DetachedFromVisualTree += (_, _) => closed = true;
        foreach (var (label, act, kind) in choices)
            buttons.Children.Add(Button(label, async () =>
            {
                buttons.IsEnabled = false;
                try { await act(); }
                catch (Exception ex) when (IsCalendarChangeError(ex))
                {
                    if (!closed) error.Text = ex.Message;
                }
                finally { if (!closed) buttons.IsEnabled = true; }
            }, kind));
        buttons.Children.Add(Button(choices.Length == 0 ? Loc.Text("Back to calendar") : Loc.Text("Cancel"), back));
        ShowInCalendarWindow(title, panel);
    }

    private void AttachBookingDrag(Border block, Booking booking, DateTime week, int sourceDay, int firstHour,
        Grid grid, Canvas[] columns, Border outline)
    {
        IPointer? pointer = null;
        Point origin = default;
        var dragged = false;

        block.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(block).Properties.IsLeftButtonPressed) return;
            pointer = e.Pointer;
            origin = e.GetPosition(grid);
            dragged = false;
            pointer.Capture(block);
            e.Handled = true;
        };
        block.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer || !e.GetCurrentPoint(block).Properties.IsLeftButtonPressed) return;
            var point = e.GetPosition(grid);
            if (!dragged && Math.Abs(point.X - origin.X) < 6 && Math.Abs(point.Y - origin.Y) < 6) return;
            dragged = true;
            UpdateOutline(point);
            e.Handled = true;
        };
        block.PointerReleased += async (_, e) =>
        {
            if (pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
            var moved = dragged;
            var target = moved ? UpdateOutline(e.GetPosition(grid)) : null;
            pointer = null;
            outline.IsVisible = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (!moved) ShowBookingDetails(booking);
            else if (target is { } start && start != booking.Start) await DropBookingAsync(booking, start);
        };
        block.PointerCaptureLost += (_, _) =>
        {
            if (pointer == null) return;
            pointer = null;
            outline.IsVisible = false;
        };

        DateTime? UpdateOutline(Point point)
        {
            outline.IsVisible = false;
            for (var day = 0; day < columns.Length; day++)
            {
                var column = columns[day];
                if (column.TranslatePoint(default, grid) is not { } top || !new Rect(top, column.Bounds.Size).Contains(point)) continue;
                var minutes = 15 * Math.Round((point.Y - origin.Y) * 4 / HourHeight, MidpointRounding.AwayFromZero);
                var start = booking.Start.AddDays(day - sourceDay).AddMinutes(minutes);
                var startDay = (start.Date - week.Date).Days;
                if (startDay < 0 || startDay >= columns.Length ||
                    columns[startDay].TranslatePoint(default, grid) is not { } targetTop) return null;
                var y = (start.TimeOfDay.TotalHours - firstHour) * HourHeight;
                var end = Math.Min(columns[startDay].Bounds.Height, y + booking.DurationMinutes * HourHeight / 60);
                if (y >= columns[startDay].Bounds.Height || end <= 0) return null;
                var clipped = Math.Max(0, y);
                outline.Width = Math.Max(1, columns[startDay].Bounds.Width - 4);
                outline.Height = Math.Max(16, end - clipped);
                outline.Child = new TextBlock { Text = start.ToString("HH:mm", Loc.Culture) + " · " + booking.Title,
                    FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                Canvas.SetLeft(outline, targetTop.X + 2);
                Canvas.SetTop(outline, targetTop.Y + clipped);
                outline.IsVisible = true;
                return start;
            }
            return null;
        }
    }
}
