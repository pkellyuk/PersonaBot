using Android.Views;
using Android.Widget;

namespace PersonaBot;

public sealed partial class MainActivity
{
    private DateOnly? _companionCalendarWeek;

    private void ShowCalendar(ICompanionClient client, CancellationToken token)
    {
        _body.AddView(Label(Loc.Text("Calendar"), 26, bold: true));
        var range = Label("", 17, bold: true);
        AddSpaced(_body, range, 4);
        var nav = new LinearLayout(this);
        var previous = ActionButton("‹");
        previous.ContentDescription = Loc.Text("Previous week");
        var current = ActionButton(Loc.Text("This week"));
        var next = ActionButton("›");
        next.ContentDescription = Loc.Text("Next week");
        nav.AddView(previous, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        nav.AddView(current, new LinearLayout.LayoutParams(0, Dp(48), 1) { LeftMargin = Dp(6), RightMargin = Dp(6) });
        nav.AddView(next, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        AddSpaced(_body, nav, 4);
        AddSpaced(_body, Label(Loc.Text("Times are shown in your PC’s time zone."), 13, Muted), 4);
        var content = ScrollBody();
        var bookings = Column();
        content.AddView(bookings);
        var status = Label("", 14, Muted);
        AddSpaced(content, status);
        var more = ActionButton(Loc.Text("Load more"));
        more.Visibility = ViewStates.Gone;
        AddSpaced(content, more);
        DateOnly? lastDay = null;
        int? nextOffset = null;
        var retry = false;
        var loading = false;

        previous.Click += async (_, _) =>
        {
            if (_companionCalendarWeek is { } week) await LoadAsync(week.AddDays(-7));
        };
        current.Click += async (_, _) => await LoadAsync(null);
        next.Click += async (_, _) =>
        {
            if (_companionCalendarWeek is { } week) await LoadAsync(week.AddDays(7));
        };
        more.Click += async (_, _) => await LoadAsync(_companionCalendarWeek, nextOffset ?? 0);
        _ = LoadAsync(_companionCalendarWeek);

        async Task LoadAsync(DateOnly? week, int offset = 0)
        {
            if (loading || token.IsCancellationRequested) return;
            loading = true;
            previous.Enabled = current.Enabled = next.Enabled = more.Enabled = false;
            retry = false;
            if (offset == 0)
            {
                _companionCalendarWeek = week;
                nextOffset = null;
                lastDay = null;
                bookings.RemoveAllViews();
                range.Text = week is { } requested ? CalendarRange(requested) : "";
            }
            status.Visibility = ViewStates.Visible;
            status.Text = Loc.Text("Loading…");
            try
            {
                var reply = await client.RequestAsync(new("calendar", CalendarWeek: week, CalendarOffset: offset), token);
                if (token.IsCancellationRequested) return;
                if (!reply.SupportsCalendar)
                {
                    status.Text = Loc.Text("Update PersonaBot on your PC to view the calendar.");
                    retry = true;
                    return;
                }
                if (reply.Calendar is not { } page)
                {
                    status.Text = reply.Error ?? Loc.Text("Could not load the calendar.");
                    retry = true;
                    return;
                }

                _companionCalendarWeek = page.Start;
                range.Text = CalendarRange(page.Start);
                foreach (var booking in page.Bookings)
                {
                    var day = DateOnly.FromDateTime(booking.Start);
                    if (lastDay != day)
                    {
                        AddSpaced(bookings, Label(day.ToString("dddd, d MMMM", Loc.Culture), 15, bold: true), 12);
                        lastDay = day;
                    }
                        AddSpaced(bookings, CalendarBookingCard(booking, client, token), 4);
                }
                nextOffset = page.NextOffset;
                status.Text = offset == 0 && page.Bookings.Count == 0 ? Loc.Text("No bookings this week.") : "";
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                if (token.IsCancellationRequested) return;
                status.Text = Loc.Text("Could not load the calendar.");
                retry = true;
            }
            finally
            {
                loading = false;
                if (!token.IsCancellationRequested)
                {
                    previous.Enabled = next.Enabled = _companionCalendarWeek != null;
                    current.Enabled = more.Enabled = true;
                    more.Text = retry ? Loc.Text("Try again") : Loc.Text("Load more");
                    more.Visibility = retry || nextOffset.HasValue ? ViewStates.Visible : ViewStates.Gone;
                    status.Visibility = string.IsNullOrEmpty(status.Text) ? ViewStates.Gone : ViewStates.Visible;
                }
            }
        }
    }

    private static string CalendarRange(DateOnly week)
    {
        var end = week.AddDays(6);
        return $"{week.ToString(week.Year == end.Year ? "d MMM" : "d MMM yyyy", Loc.Culture)} – {end.ToString("d MMM yyyy", Loc.Culture)}";
    }

    private View CalendarBookingCard(CompanionBooking booking, ICompanionClient client, CancellationToken token)
    {
        var when = $"{booking.Start.ToString("t", Loc.Culture)}–{booking.End.ToString(
            booking.Start.Date == booking.End.Date ? "t" : "g", Loc.Culture)}";
        var repeat = booking.Repeat switch
        {
            BookingRepeat.Daily => Loc.Text(" · every day"),
            BookingRepeat.Weekdays => Loc.Text(" · weekdays"),
            BookingRepeat.Weekly => Loc.Text(" · every week"),
            BookingRepeat.Interval => Loc.Format(" · every {0} minutes", booking.RepeatMinutes),
            _ => ""
        };
        var info = when + (booking.Persona is { Length: > 0 } persona ? $" · {persona}" : "") +
            (booking.NeedsDesktop ? Loc.Text(" · uses the desktop") : Loc.Text(" · no desktop")) + repeat;
        var card = Card(Label(booking.Title, 16, bold: true),
            Label(info, 13, booking.Colour is { } colour ? PersonaColour(colour) : Muted));
        card.Clickable = true;
        card.Focusable = true;
        card.Click += (_, _) =>
        {
            if (token.IsCancellationRequested) return;
            var details = Column();
            details.SetPadding(Dp(18), 0, Dp(18), Dp(12));
            details.AddView(Label(info, 14, Muted));
            var runNow = ActionButton(Loc.Text("Run now"), primary: true);
            var runStatus = Label("", 14, Muted);
            runNow.Visibility = booking.SupportsRunNow && booking.BookingId != null ? ViewStates.Visible : ViewStates.Gone;
            runStatus.Visibility = ViewStates.Gone;
            AddSpaced(details, runNow, 6);
            details.AddView(runStatus);
            AddSpaced(details, Label(Loc.Text("Run history"), 15, bold: true));
            var rows = Column();
            details.AddView(rows);
            var status = Label("", 14, Muted);
            details.AddView(status);
            var more = ActionButton(Loc.Text("Load more"));
            more.Visibility = ViewStates.Gone;
            AddSpaced(details, more, 6);
            if (!string.IsNullOrWhiteSpace(booking.Instructions))
            {
                AddSpaced(details, Label(Loc.Text("Instructions"), 15, bold: true));
                details.AddView(Label(booking.Instructions, 15, selectable: true));
            }
            var scroll = new ScrollView(this);
            scroll.AddView(details);
            using var builder = Dialog();
            builder.SetTitle(booking.Title);
            builder.SetView(scroll);
            builder.SetPositiveButton(Loc.Text("Done"), (_, _) => { });
            var dialog = builder.Create()!;
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stop = lifetime.Token;
            var registration = token.Register(() => RunOnUiThread(dialog.Dismiss));
            dialog.DismissEvent += (_, _) => { registration.Dispose(); lifetime.Cancel(); lifetime.Dispose(); };
            var offset = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var loading = false;
            more.Click += async (_, _) => await LoadRunsAsync();
            runNow.Click += async (_, _) =>
            {
                if (stop.IsCancellationRequested) return;
                runNow.Enabled = false;
                runStatus.Visibility = ViewStates.Visible;
                runStatus.Text = Loc.Text("Loading…");
                try
                {
                    var reply = await client.RequestAsync(new("calendar-run-now", BookingId: booking.BookingId), stop);
                    if (!stop.IsCancellationRequested)
                        runStatus.Text = reply.Error ?? reply.Notice ?? Loc.Text("Could not start the booking.");
                }
                catch (Exception ex) when (IsConnectionFailure(ex))
                {
                    if (!stop.IsCancellationRequested) runStatus.Text = Loc.Text("Could not start the booking.");
                }
                finally { if (!stop.IsCancellationRequested) runNow.Enabled = true; }
            };
            dialog.Show();
            _ = LoadRunsAsync();

            async Task LoadRunsAsync()
            {
                if (loading || stop.IsCancellationRequested) return;
                if (booking.BookingId == null)
                {
                    status.Text = Loc.Text("Update PersonaBot on your PC to view run history.");
                    return;
                }
                loading = true;
                more.Visibility = ViewStates.Gone;
                status.Visibility = ViewStates.Visible;
                status.Text = Loc.Text("Loading…");
                try
                {
                    var reply = await client.RequestAsync(new("calendar-runs", CalendarOffset: offset, BookingId: booking.BookingId), stop);
                    if (stop.IsCancellationRequested) return;
                    if (!reply.SupportsActivityLog)
                    {
                        status.Text = Loc.Text("Update PersonaBot on your PC to view run history.");
                        return;
                    }
                    if (reply.ActivityLog is not { } page)
                    {
                        ShowError(reply.Error ?? Loc.Text("Could not load run history."));
                        return;
                    }
                    foreach (var run in page.Items.Where(run => seen.Add(run.Id)))
                        AddSpaced(rows, ActivityCard(run, client, stop, bookingHistory: true), 6);
                    offset += page.Items.Count;
                    status.Text = Loc.Text("No runs yet.");
                    status.Visibility = offset == 0 ? ViewStates.Visible : ViewStates.Gone;
                    more.Text = Loc.Text("Load more");
                    more.Visibility = page.HasMore ? ViewStates.Visible : ViewStates.Gone;
                }
                catch (Exception ex) when (IsConnectionFailure(ex))
                {
                    if (!stop.IsCancellationRequested) ShowError(Loc.Text("Could not load run history."));
                }
                finally { loading = false; }
            }

            void ShowError(string text)
            {
                status.Text = text;
                more.Text = Loc.Text("Try again");
                more.Visibility = ViewStates.Visible;
            }
        };
        return card;
    }
}
