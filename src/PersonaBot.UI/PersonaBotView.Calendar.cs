using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PersonaBot;

/// <summary>
/// The Calendar (PERSONAS.md §4): a week of every bot's bookings, beside Snapshots. Bookings are
/// Automaton calendar tasks (see <see cref="PersonaCalendar"/>); a desktop booking that would overlap
/// another is refused and the next free times are offered.
/// </summary>
public sealed partial class PersonaBotView
{
    private const double HourHeight = 44;
    private DateTime _calendarWeek = StartOfWeek(DateTime.Today);
    private PersonaCalendar? _calendar;
    private readonly Grid _floatLayer = new();
    private FloatingWindow? _calendarWindow;
    private bool _calendarOverviewOpen;

    /// <summary>
    /// Shows the calendar, or a booking, in its floating window (a dialog on a phone, which has no room
    /// to float one).
    /// </summary>
    private void ShowInCalendarWindow(string title, Control content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (_platform.PreferCompactLayout || _floatLayer.Parent == null)
        {
            Trace.WriteLine($"PersonaBotView.ShowInCalendarWindow: '{title}' as a dialog (compact={_platform.PreferCompactLayout}, float layer attached={_floatLayer.Parent != null})");
            ShowModal(title, content, 1100);
            return;
        }
        Trace.WriteLine($"PersonaBotView.ShowInCalendarWindow enter: '{title}', window exists={_calendarWindow != null}");
        _calendarWindow ??= new FloatingWindow(_floatLayer, title, _settings.CalendarWindowWidth, _settings.CalendarWindowHeight,
            _settings.CalendarWindowX, _settings.CalendarWindowY, () =>
            {
                (_settings.CalendarWindowWidth, _settings.CalendarWindowHeight, _settings.CalendarWindowX, _settings.CalendarWindowY) =
                    (_calendarWindow!.Width, _calendarWindow.Height, _calendarWindow.X, _calendarWindow.Y);
                SaveChatPreferences();
            });
        _calendarWindow.Title = title;
        _calendarWindow.Show(content);
        Trace.WriteLine("PersonaBotView.ShowInCalendarWindow exit: floating window shown");
    }

    private static DateTime StartOfWeek(DateTime day) => day.Date.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    private PersonaCalendar? Calendar => _calendar ??= _personas == null ? null : new PersonaCalendar(_personas);

    public async Task<CompanionReply> ReadCompanionCalendarAsync(DateOnly? week, int offset, CancellationToken token)
    {
        const int pageSize = 60;
        var current = StartOfWeek(DateTime.Today);
        if (week is { } date && (date < DateOnly.MinValue.AddDays(7) || date > DateOnly.MaxValue.AddDays(-8)) ||
            offset is < 0 or > 100_000)
            return new(Error: Loc.Text("Invalid companion request."));

        var start = week is { } requested ? StartOfWeek(requested.ToDateTime(TimeOnly.MinValue)) : current;
        try
        {
            if (Calendar is not { } calendar)
                return new(Error: Loc.Text("The calendar opens once PersonaBot has started."));

            var bookings = await calendar.ListAsync(start, start.AddDays(7));
            token.ThrowIfCancellationRequested();
            var people = Household.ToDictionary(persona => persona.Id);
            var page = bookings.Skip(offset).Take(pageSize).Select(booking =>
            {
                people.TryGetValue(booking.PersonaId, out var persona);
                return new CompanionBooking(CalendarPreview(booking.Title, 200),
                    persona == null ? null : CalendarPreview(persona.Name, 120), persona?.Colour,
                    DateTime.SpecifyKind(booking.Start, DateTimeKind.Unspecified),
                    DateTime.SpecifyKind(booking.End, DateTimeKind.Unspecified),
                    booking.NeedsDesktop, booking.Repeat, booking.RepeatMinutes,
                    CalendarPreview(booking.Instructions, 4_000), booking.TaskId, SupportsRunNow: true);
            }).ToArray();
            int? next = offset + page.Length < bookings.Count ? offset + page.Length : null;
            return new(Calendar: new(DateOnly.FromDateTime(start), page, next));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            return new(Error: Loc.Format("The calendar could not be read: {0}", ex.Message));
        }
    }

    private static string CalendarPreview(string text, int maximum) =>
        text.Length > maximum ? text[..maximum] + "…" : text;

    private static string BookingFailureText(string title, string error) =>
        $"{title} · {Loc.Text("The run failed.")} {error}";

    private async void ShowCalendarPanel()
    {
        _calendarOverviewOpen = true;
        var week = _calendarWeek;
        Trace.WriteLine($"PersonaBotView.ShowCalendarPanel enter: week of {_calendarWeek:yyyy-MM-dd}");
        if (Calendar == null)
        {
            Trace.WriteLine("PersonaBotView.ShowCalendarPanel exit: no calendar yet (personas not loaded)");
            ShowInCalendarWindow(Loc.Text("Calendar"), new TextBlock { Text = Loc.Text("The calendar opens once PersonaBot has started."), TextWrapping = TextWrapping.Wrap });
            return;
        }
        IReadOnlyList<Booking> bookings;
        try
        {
            bookings = await Calendar.ListAsync(week, week.AddDays(7));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!_calendarOverviewOpen || week != _calendarWeek) return;
            Trace.TraceWarning($"PersonaBotView.ShowCalendarPanel: calendar could not be read, {ex.GetType().Name}: {ex.Message}");
            ShowInCalendarWindow(Loc.Text("Calendar"), new TextBlock { Text = Loc.Format("The calendar could not be read: {0}", ex.Message), TextWrapping = TextWrapping.Wrap });
            return;
        }
        if (!_calendarOverviewOpen || week != _calendarWeek) return;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(CalendarToolbar());
        foreach (var booking in bookings.Where(booking => !string.IsNullOrWhiteSpace(booking.LastRunError)).DistinctBy(booking => booking.TaskId))
            content.Children.Add(new TextBlock
            {
                Text = BookingFailureText(booking.Title, CalendarPreview(booking.LastRunError!, 500)),
                Foreground = Brush("#F87171"), TextWrapping = TextWrapping.Wrap
            });
        content.Children.Add(PersonaLegend());
        if (!_platform.PreferCompactLayout) content.Children.Add(WeekGrid(bookings));
        content.Children.Add(Agenda(bookings));
        content.Children.Add(new TextBlock
        {
            Text = Loc.Text("Bookings that need the desktop can't overlap, as with a meeting room. A booking starts in its bot's chat when its time comes, while PersonaBot is open; if a bot is still working, it waits and starts when the bots have finished."),
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("#8E9AB3")
        });
        ShowInCalendarWindow(Loc.Text("Calendar"), content);
        Trace.WriteLine($"PersonaBotView.ShowCalendarPanel exit: {bookings.Count} bookings");
    }

    private Control CalendarToolbar()
    {
        var bar = new DockPanel();
        var book = Button(Loc.Text("Book time"), () => ShowBookingEditor(null, NextHalfHour(DateTime.Now)), ButtonKind.Primary, UiIcons.Plus);
                DockPanel.SetDock(book, Dock.Right); bar.Children.Add(book);
        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nav.Children.Add(IconAction(UiIcons.ChevronLeft, Loc.Text("Previous week"), () =>
        {
            Trace.WriteLine("PersonaBotView.CalendarToolbar: Previous week clicked");
            _calendarWeek = _calendarWeek.AddDays(-7); ShowCalendarPanel();
        }));
        nav.Children.Add(Button(Loc.Text("This week"), () =>
        {
            Trace.WriteLine("PersonaBotView.CalendarToolbar: This week clicked");
            _calendarWeek = StartOfWeek(DateTime.Today); ShowCalendarPanel();
        }));
        nav.Children.Add(IconAction(UiIcons.ChevronRight, Loc.Text("Next week"), () =>
        {
            Trace.WriteLine("PersonaBotView.CalendarToolbar: Next week clicked");
            _calendarWeek = _calendarWeek.AddDays(7); ShowCalendarPanel();
        }));
        var end = _calendarWeek.AddDays(6);
        nav.Children.Add(new TextBlock
        {
            // Month names follow the language on show, not Windows' regional format.
            Text = _calendarWeek.Month == end.Month
                ? string.Create(Loc.Culture, $"{_calendarWeek:d} – {end:d MMMM yyyy}")
                : string.Create(Loc.Culture, $"{_calendarWeek:d MMM} – {end:d MMM yyyy}"),
            FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
        });
        bar.Children.Add(nav);
        return bar;
    }

    private Control PersonaLegend()
    {
        var legend = new WrapPanel();
        foreach (var persona in Household)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 0, 14, 4) };
            item.Children.Add(AvatarImage(persona.Avatar, 20));
            item.Children.Add(new TextBlock { Text = persona.Name, FontSize = 12, Foreground = Brush(persona.Colour), VerticalAlignment = VerticalAlignment.Center });
            legend.Children.Add(item);
        }
        return legend;
    }

    /// <summary>Seven day columns of hour rows, each booking a block in its bot's colour. Clicking an empty hour books it.</summary>
    private Control WeekGrid(IReadOnlyList<Booking> bookings)
    {
        var week = _calendarWeek;
        var first = Math.Min(7, bookings.Count == 0 ? 7 : bookings.Min(b => b.Start.Date < _calendarWeek ? 0 : b.Start.Hour));
        var last = Math.Max(22, bookings.Count == 0 ? 22 : bookings.Max(b => b.End.Date > b.Start.Date ? 24 : (int)Math.Ceiling(b.End.TimeOfDay.TotalHours)));
        var hours = last - first;
        Trace.WriteLine($"PersonaBotView.WeekGrid: {bookings.Count} bookings, hours {first:00}-{last:00}");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("44," + string.Join(",", Enumerable.Repeat("*", 7))), RowDefinitions = new RowDefinitions("Auto,*") };
        for (var day = 0; day < 7; day++)
        {
            var date = _calendarWeek.AddDays(day);
            var heading = new TextBlock
            {
                Text = date.ToString("ddd d", Loc.Culture), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6),
                FontWeight = date == DateTime.Today ? FontWeight.Bold : FontWeight.Normal, Foreground = Brush(date == DateTime.Today ? "#4F8CFF" : "#D7E0F0")
            };
            Grid.SetColumn(heading, day + 1); grid.Children.Add(heading);
        }
        var labels = new Canvas { Height = hours * HourHeight };
        for (var hour = first; hour < last; hour++)
        {
            var label = new TextBlock { Text = Loc.Format("{0:00}:00", hour), FontSize = 10, Foreground = Brush("#76839D") };
            Canvas.SetTop(label, (hour - first) * HourHeight - 6); labels.Children.Add(label);
        }
        Grid.SetRow(labels, 1); grid.Children.Add(labels);
        var columns = new Canvas[7];
        var dragOutline = new Border
        {
            Background = Brush("#16233A"), BorderBrush = Brush("#83B2FF"), BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(5), Padding = new Thickness(5, 1), IsVisible = false
        };
        for (var day = 0; day < 7; day++)
        {
            var date = _calendarWeek.AddDays(day);
            var column = new Canvas { Height = hours * HourHeight, Background = Brush(date == DateTime.Today ? "#16233A" : "#111827"), ClipToBounds = true, Margin = new Thickness(1, 0) };
            columns[day] = column;
            for (var hour = first; hour < last; hour++)
            {
                var slot = new Border { Height = HourHeight, Background = Brushes.Transparent, BorderBrush = Brush("#1F2A40"), BorderThickness = new Thickness(0, 1, 0, 0), Cursor = new Cursor(StandardCursorType.Hand) };
                var start = date.AddHours(hour);
                ToolTip.SetTip(slot, Loc.Format("Book {0:ddd HH:mm}", start));
                slot.PointerPressed += (_, e) =>
                {
                    if (e.GetCurrentPoint(slot).Properties.IsLeftButtonPressed) ShowBookingEditor(null, start);
                };
                Canvas.SetTop(slot, (hour - first) * HourHeight);
                column.SizeChanged += (_, e) => slot.Width = e.NewSize.Width;
                column.Children.Add(slot);
            }
            var dayStart = date.AddHours(first);
            var today = bookings.Where(b => b.End > date && b.Start < date.AddDays(1)).ToList();
            foreach (var (booking, lane, lanes) in Lanes(today))
            {
                var top = Math.Max(0, (booking.Start - dayStart).TotalHours) * HourHeight;
                var bottom = Math.Min(hours, (booking.End - dayStart).TotalHours) * HourHeight;
                var block = BookingBlock(booking, Math.Max(18, bottom - top - 2));
                AttachBookingDrag(block, booking, week, day, first, grid, columns, dragOutline);
                Canvas.SetTop(block, top + 1);
                column.SizeChanged += (_, e) =>
                {
                    var width = (e.NewSize.Width - 4) / lanes;
                    block.Width = Math.Max(10, width - 2);
                    Canvas.SetLeft(block, 2 + lane * width);
                };
                column.Children.Add(block);
            }
            Grid.SetRow(column, 1); Grid.SetColumn(column, day + 1); grid.Children.Add(column);
        }
        var dragLayer = new Canvas { IsHitTestVisible = false, Children = { dragOutline }, ZIndex = 1 };
        Grid.SetColumnSpan(dragLayer, 8);
        Grid.SetRowSpan(dragLayer, 2);
        grid.Children.Add(dragLayer);
        return grid;
    }

    /// <summary>Side-by-side lanes for bookings that overlap (only desktop-free work can).</summary>
    private static IEnumerable<(Booking Booking, int Lane, int Lanes)> Lanes(IReadOnlyList<Booking> day)
    {
        var placed = new List<(Booking Booking, int Lane)>();
        foreach (var booking in day.OrderBy(b => b.Start).ThenByDescending(b => b.DurationMinutes))
        {
            var lane = 0;
            while (placed.Any(p => p.Lane == lane && p.Booking.Overlaps(booking))) lane++;
            placed.Add((booking, lane));
        }
        foreach (var (booking, lane) in placed)
        {
            var lanes = placed.Where(p => p.Booking.Overlaps(booking)).Select(p => p.Lane).DefaultIfEmpty(0).Max() + 1;
            yield return (booking, lane, lanes);
        }
    }

    private Border BookingBlock(Booking booking, double height)
    {
        var persona = Household.FirstOrDefault(p => p.Id == booking.PersonaId);
        var colour = persona?.Colour ?? "#76839D";
        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = booking.Title, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis });
        if (height > 32)
            text.Children.Add(new TextBlock { Text = Loc.Format("{0:HH:mm}–{1:HH:mm} · {2}", booking.Start, booking.End, persona?.Name ?? "?"), FontSize = 10, Foreground = Brush("#E6ECF7"), TextTrimming = TextTrimming.CharacterEllipsis });
        var block = new Border
        {
            Height = height, CornerRadius = new CornerRadius(5), Padding = new Thickness(5, 3), Child = text, Cursor = new Cursor(StandardCursorType.SizeAll),
            Background = new SolidColorBrush(Color.Parse(colour), booking.NeedsDesktop ? 0.85 : 0.35),
            BorderBrush = Brush(colour), BorderThickness = new Thickness(booking.NeedsDesktop ? 0 : 1)
        };
        ToolTip.SetTip(block, Loc.Format("{0}: {1}\n{2:ddd d MMM HH:mm}–{3:HH:mm}{4}{5}\n{6}", persona?.Name, booking.Title, booking.Start, booking.End, (booking.NeedsDesktop ? Loc.Text(" · uses the desktop") : Loc.Text(" · no desktop")), RepeatText(booking.Repeat, booking.RepeatMinutes), booking.Instructions));
        block.ContextMenu = BookingMenu(booking);
        return block;
    }

    /// <summary>The week as a list: the whole view on a phone, a summary under the grid elsewhere.</summary>
    private Control Agenda(IReadOnlyList<Booking> bookings)
    {
        var list = new StackPanel { Spacing = 4 };
        list.Children.Add(new TextBlock { Text = Loc.Text("This week's bookings"), FontWeight = FontWeight.SemiBold });
        if (bookings.Count == 0)
        {
            list.Children.Add(new TextBlock { Text = Loc.Text("Nothing booked. Click an hour above, or Book time, to give a bot some work."), Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap });
            return list;
        }
        foreach (var booking in bookings)
        {
            var persona = Household.FirstOrDefault(p => p.Id == booking.PersonaId);
            var row = new DockPanel();
            var avatar = AvatarImage(persona?.Avatar ?? "your-own", 22); DockPanel.SetDock(avatar, Dock.Left); row.Children.Add(avatar);
            row.Children.Add(new TextBlock
            {
                Text = Loc.Format("{0:ddd d MMM HH:mm}–{1:HH:mm}   {2}: {3}{4}{5}", booking.Start, booking.End, persona?.Name, booking.Title, (booking.NeedsDesktop ? "" : Loc.Text("  (no desktop)")), RepeatText(booking.Repeat, booking.RepeatMinutes)),
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            });
            var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 4), Background = Brush("#162136") };
            var chosen = booking;
            button.Click += (_, _) => ShowBookingDetails(chosen);
            button.ContextMenu = BookingMenu(chosen);
            list.Children.Add(button);
        }
        return list;
    }

    private void ShowBookingDetails(Booking booking, bool runOnOpen = false)
    {
        _calendarOverviewOpen = false;
        var runNow = UiKit.TextButton(Loc.Text("Run now"), ButtonKind.Primary, UiIcons.Play);
        var runStatus = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var history = Label(Loc.Text("Run history"));
        var deleteSeries = Button(Loc.Text("Delete series"), () => ConfirmBookingDeletion(booking, true), ButtonKind.Danger);
        deleteSeries.IsEnabled = booking.Repeat != BookingRepeat.None;
        var actions = new WrapPanel
        {
            ItemSpacing = 8,
            Children =
            {
                Button(Loc.Text("Back to calendar"), ShowCalendarPanel),
                runNow,
                Button(Loc.Text("Edit booking"), async () => await EditCalendarBookingAsync(booking)),
                Button(Loc.Text("View history"), () => history.BringIntoView()),
                Button(Loc.Text("Delete"), () => ConfirmBookingDeletion(booking, false), ButtonKind.Danger),
                deleteSeries
            }
        };
        var rows = new StackPanel { Spacing = 6 };
        var status = new TextBlock { Foreground = Brush("#A9B5CC"), TextWrapping = TextWrapping.Wrap };
        var more = UiKit.TextButton(Loc.Text("Load more"));
        var details = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                actions,
                new TextBlock { Text = booking.Title, FontSize = 19, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = booking.Start.ToString("g", Loc.Culture), Foreground = Brush("#A9B5CC") },
                runStatus,
                history, rows, status, more,
                new Expander { Header = Loc.Text("Instructions"), Content = new SelectableTextBlock
                    { Text = booking.Instructions, TextWrapping = TextWrapping.Wrap } }
            }
        };
        var offset = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var closed = false;
        details.DetachedFromVisualTree += (_, _) => closed = true;
        runNow.Click += async (_, _) => await SubmitRunAsync();
        more.Click += async (_, _) => await LoadRunsAsync();
        ShowInCalendarWindow(Loc.Text("Calendar · Booking"), details);
        _ = LoadRunsAsync();
        if (runOnOpen) _ = SubmitRunAsync();

        async Task SubmitRunAsync()
        {
            runNow.IsEnabled = false;
            runStatus.Foreground = Brush("#A9B5CC");
            runStatus.Text = Loc.Text("Loading…");
            runStatus.IsVisible = true;
            try
            {
                var reply = await RunCalendarBookingNowAsync(booking.TaskId, _lifetime.Token);
                if (closed) return;
                runStatus.Text = reply.Error ?? reply.Notice;
                runStatus.Foreground = Brush(reply.Error == null ? "#A9B5CC" : "#F87171");
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            finally { if (!closed) runNow.IsEnabled = true; }
        }

        async Task LoadRunsAsync()
        {
            more.IsVisible = false;
            status.IsVisible = true;
            status.Text = Loc.Text("Loading…");
            try
            {
                var page = await Task.Run(() => ActivityLog.ReadBookingRuns(booking.TaskId, offset));
                if (closed) return;
                var projects = page.Items.Where(item => item.ChatAvailable)
                    .Select(item => (item.PersonaId, item.ProjectId)).Distinct()
                    .Where(scope => ActivityMachineId(scope.PersonaId, scope.ProjectId) != null).ToHashSet();
                foreach (var run in page.Items.Where(run => seen.Add(run.Id)))
                    rows.Children.Add(ActivityRow(run, projects.Contains((run.PersonaId, run.ProjectId)), bookingHistory: true));
                offset += page.Items.Count;
                status.Text = Loc.Text("No runs yet.");
                status.IsVisible = offset == 0;
                more.Content = Loc.Text("Load more");
                more.IsVisible = page.HasMore;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (closed) return;
                Trace.TraceWarning($"Calendar run history could not be read: {ex.Message}");
                status.Text = Loc.Text("Could not load run history.");
                more.Content = Loc.Text("Try again");
                more.IsVisible = true;
            }
        }
    }

    private static string RepeatText(BookingRepeat repeat, int repeatMinutes = 30) => repeat switch
    {
        BookingRepeat.Interval => Loc.Format(" · every {0} minutes", repeatMinutes),
        BookingRepeat.Daily => Loc.Text(" · every day"),
        BookingRepeat.Weekdays => Loc.Text(" · weekdays"),
        BookingRepeat.Weekly => Loc.Text(" · every week"),
        _ => ""
    };

    private static DateTime NextHalfHour(DateTime now)
    {
        var trimmed = now.Date.AddHours(now.Hour).AddMinutes(now.Minute >= 30 ? 30 : 0);
        return trimmed.AddMinutes(30);
    }

    /// <summary>Books time (<paramref name="existing"/> null) or changes a booking. A refused clash offers the next free times.</summary>
    private void ShowBookingEditor(Booking? existing, DateTime start)
    {
        if (Calendar == null)
        {
            Trace.WriteLine("PersonaBotView.ShowBookingEditor: no calendar yet, not shown");
            return;
        }
        _calendarOverviewOpen = false;
        Trace.WriteLine($"PersonaBotView.ShowBookingEditor enter: {existing?.TaskId ?? "new"} at {start:yyyy-MM-dd HH:mm}");
        var personas = Household.ToList();
        var persona = new ComboBox { ItemsSource = personas.Select(p => p.Name).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        persona.SelectedIndex = Math.Max(0, personas.FindIndex(p => p.Id == (existing?.PersonaId ?? _persona.Id)));
        var title = new TextBox { Text = existing?.Title ?? "", PlaceholderText = Loc.Text("e.g. Reconcile November") };
        var instructions = new TextBox
        {
            Text = existing?.Instructions ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110,
            PlaceholderText = Loc.Text("What the bot should do in this time")
        };
        var date = new CalendarDatePicker { SelectedDate = start.Date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var time = new TextBox { Text = start.ToString("HH:mm", CultureInfo.InvariantCulture), PlaceholderText = Loc.Text("HH:mm"), Width = 90 };
        int[] durations = [15, 30, 45, 60, 90, 120, 180, 240, 480];
        var duration = new ComboBox { ItemsSource = durations.Select(DurationText).ToList(), Width = 140 };
        var currentMinutes = existing?.DurationMinutes ?? PersonaCalendar.DefaultDurationMinutes;
        duration.SelectedIndex = Array.IndexOf(durations, currentMinutes) is var index and >= 0 ? index : 1;
        var desktop = new CheckBox { Content = Loc.Text("Needs the desktop (no other bot can book it at the same time)"), IsChecked = existing?.NeedsDesktop ?? true };
        var repeats = new[] { BookingRepeat.None, BookingRepeat.Daily, BookingRepeat.Weekdays, BookingRepeat.Weekly, BookingRepeat.Interval };
        var repeat = new ComboBox { ItemsSource = new[] { Loc.Mark("Doesn't repeat"), Loc.Mark("Every day"), Loc.Mark("Weekdays"), Loc.Mark("Every week"), Loc.Mark("Every N minutes") }.Select(Loc.Text).ToArray(), MinWidth = 160 };
        repeat.SelectedIndex = Array.IndexOf(repeats, existing?.Repeat ?? BookingRepeat.None);
        var interval = new NumericUpDown { Minimum = 1, Maximum = 10080, Value = existing?.RepeatMinutes ?? 30, Increment = 5, Width = 100, IsVisible = repeat.SelectedIndex == 4 };
        ToolTip.SetTip(interval, Loc.Text("Repeat interval in minutes"));
        repeat.SelectionChanged += (_, _) => interval.IsVisible = repeat.SelectedIndex == 4;
        foreach (var field in new Avalonia.Controls.Primitives.TemplatedControl[] { persona, title, instructions, date, time, duration, repeat, interval }) UiKit.FieldLook(field);
        var error = new TextBlock { Foreground = Brush("#F87171"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var suggestions = new WrapPanel();

        var form = new StackPanel { Spacing = 4 };
        form.Children.Add(Label(Loc.Text("Bot"))); form.Children.Add(persona);
        form.Children.Add(Label(Loc.Text("What for"))); form.Children.Add(title);
        form.Children.Add(Label(Loc.Text("Instructions"))); form.Children.Add(instructions);
        var when = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var field in new Control[] { date, time, duration, repeat, interval }) { field.Margin = new Thickness(0, 0, 8, 6); when.Children.Add(field); }
        form.Children.Add(Label(Loc.Text("When"))); form.Children.Add(when);
        form.Children.Add(desktop);
        form.Children.Add(error);
        form.Children.Add(suggestions);
        if (existing is { Repeat: not BookingRepeat.None })
            form.Children.Add(new TextBlock { Text = Loc.Text("Changes apply to every repeat of this booking."), FontSize = 11, Foreground = Brush("#8E9AB3") });

        Booking Read()
        {
            if (!TimeSpan.TryParseExact((time.Text ?? "").Trim(), @"h\:mm", CultureInfo.InvariantCulture, out var at) || at >= TimeSpan.FromDays(1))
                throw new ArgumentException(Loc.Text("Enter the start time as HH:mm, for example 14:30."));
            if (date.SelectedDate is not { } day) throw new ArgumentException(Loc.Text("Choose a date."));
            return new Booking
            {
                TaskId = existing?.TaskId ?? "", PersonaId = personas[Math.Max(0, persona.SelectedIndex)].Id, Title = title.Text ?? "", Instructions = instructions.Text ?? "",
                Start = day.Date + at, DurationMinutes = durations[Math.Max(0, duration.SelectedIndex)], NeedsDesktop = desktop.IsChecked == true,
                Repeat = repeats[Math.Max(0, repeat.SelectedIndex)], RepeatMinutes = (int)(interval.Value ?? 30)
            };
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(Button(existing == null ? Loc.Text("Book") : Loc.Text("Save booking"), async () =>
        {
            Trace.WriteLine($"PersonaBotView.ShowBookingEditor: {(existing == null ? "Book" : "Save booking")} clicked ({existing?.TaskId ?? "new"})");
            error.IsVisible = false; suggestions.Children.Clear();
            try
            {
                var booking = Read();
                Trace.WriteLine($"PersonaBotView.ShowBookingEditor: saving persona={booking.PersonaId} start={booking.Start:yyyy-MM-dd HH:mm} minutes={booking.DurationMinutes} desktop={booking.NeedsDesktop} repeat={booking.Repeat}");
                if (existing == null) await Calendar.CreateAsync(booking); else await Calendar.UpdateAsync(booking);
                Trace.WriteLine($"PersonaBotView.ShowBookingEditor: booking {(existing == null ? "created" : "updated")}");
                _calendarWeek = StartOfWeek(booking.Start);
                ShowCalendarPanel();
            }
            catch (BookingClashException clash)
            {
                Trace.TraceWarning($"PersonaBotView.ShowBookingEditor: booking clashes, {clash.FreeSlots.Count} free slot(s) offered");
                error.Text = clash.Message + (clash.FreeSlots.Count > 0 ? Loc.Text(" The desktop is free at:") : Loc.Text(" There's no free time in the next two weeks."));
                error.IsVisible = true;
                foreach (var free in clash.FreeSlots)
                {
                    var slot = free;
                    var pick = Button(slot.ToString("ddd d MMM HH:mm", Loc.Culture), () =>
                    {
                        Trace.WriteLine($"PersonaBotView.ShowBookingEditor: free slot {slot:yyyy-MM-dd HH:mm} picked");
                        date.SelectedDate = slot.Date; time.Text = slot.ToString("HH:mm", CultureInfo.InvariantCulture);
                        error.IsVisible = false; suggestions.Children.Clear();
                    });
                    pick.Margin = new Thickness(0, 4, 8, 0);
                    suggestions.Children.Add(pick);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeZoneNotFoundException)
            {
                Trace.TraceWarning($"PersonaBotView.ShowBookingEditor: booking not saved, {ex.GetType().Name}: {ex.Message}");
                error.Text = ex.Message; error.IsVisible = true;
            }
        }, ButtonKind.Primary));
        if (existing != null)
        {
            var series = existing.Repeat != BookingRepeat.None;
            buttons.Children.Add(Button(Loc.Text(series ? Loc.Mark("Delete series") : Loc.Mark("Delete")),
                () => ConfirmBookingDeletion(existing, series), ButtonKind.Danger));
        }
        buttons.Children.Add(Button(Loc.Text("Back to calendar"), ShowCalendarPanel));
        form.Children.Add(buttons);
        ShowInCalendarWindow(existing == null ? Loc.Text("Calendar · Book time") : Loc.Text("Calendar · Booking"), form);
        title.Focus();
        Trace.WriteLine("PersonaBotView.ShowBookingEditor exit: editor shown");
    }

    private static string DurationText(int minutes) => minutes < 60 ? $"{minutes} minutes" : minutes % 60 == 0 ? $"{minutes / 60} hour{(minutes == 60 ? "" : "s")}" : $"{minutes / 60.0:0.#} hours";
}
