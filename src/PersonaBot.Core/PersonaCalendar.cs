using System.Diagnostics;
using System.Globalization;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace PersonaBot;

/// <summary>
/// One persona's calendar entry (PERSONAS.md §4): when it works and on what. <see cref="Start"/> is local
/// time. A recurring entry appears once per occurrence, each with the same <see cref="TaskId"/>.
/// </summary>
public sealed record Booking
{
    public string TaskId { get; init; } = "";
    public required string PersonaId { get; init; }
    public required string Title { get; init; }

    /// <summary>What the persona should do; Automaton's "instructions for the assistant".</summary>
    public required string Instructions { get; init; }

    public required DateTime Start { get; init; }
    public int DurationMinutes { get; init; } = PersonaCalendar.DefaultDurationMinutes;

    /// <summary>Whether this work needs the one shared desktop; such bookings may not overlap (§5).</summary>
    public bool NeedsDesktop { get; init; } = true;

    public BookingRepeat Repeat { get; init; } = BookingRepeat.None;
    public int RepeatMinutes { get; init; } = 30;
    public string? LastRunError { get; init; }
    public DateTime? OriginalStart { get; init; }

    public DateTime End => Start.AddMinutes(DurationMinutes);

    public bool Overlaps(Booking other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Start < other.End && other.Start < End;
    }
}

/// <summary>A refused booking: it would share the desktop with <see cref="Clash"/>. <see cref="FreeSlots"/> are the next times that fit.</summary>
public sealed class BookingClashException(Booking clash, string holder, IReadOnlyList<DateTime> freeSlots)
    : InvalidOperationException(Loc.Format("{0} has the desktop for “{1}” from {2:ddd d MMM HH:mm} to {3:HH:mm}.", holder, clash.Title, clash.Start, clash.End))
{
    public Booking Clash { get; } = clash;
    public string Holder { get; } = holder;
    public IReadOnlyList<DateTime> FreeSlots { get; } = freeSlots;
}

/// <summary>
/// The personas' calendar, stored as Automaton calendar tasks (CalendarTasks, through
/// <see cref="CalendarService"/>) so Automaton's scheduling, recurrence and run history apply. Each
/// task targets one of its persona's chats (Schedule.TargetSessionId, as Automaton routes scheduled
/// runs); what Automaton has no column for (the persona, the duration, whether the desktop is needed)
/// is in PersonaBotBookings beside it. Desktop bookings never overlap: a clash is refused and the
/// next free times are offered, as people do with a meeting room (PERSONAS.md §5, decision 1).
/// </summary>
public sealed class PersonaCalendar
{
    public const int DefaultDurationMinutes = 30;
    public const string Tag = "personabot";

    /// <summary>How far ahead a repeating booking is checked for clashes.</summary>
    public static readonly TimeSpan RepeatCheckWindow = TimeSpan.FromDays(56);

    private readonly CalendarService _calendar = new();
    private readonly PersonaStore _personas;
    private readonly Automaton.Core.Services.ConfigDatabase _db;

    public PersonaCalendar(PersonaStore personas)
    {
        _personas = personas ?? throw new ArgumentNullException(nameof(personas));
        _db = PersonaBotDatabase.EnsureReady();
        Trace.WriteLine("PersonaCalendar ctor: ready");
    }

    /// <summary>Every booking (each occurrence of a repeating one) that starts between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public async Task<IReadOnlyList<Booking>> ListAsync(DateTime from, DateTime to)
    {
        if (to <= from)
        {
            Trace.TraceWarning($"PersonaCalendar.ListAsync: refused range {from:yyyy-MM-dd HH:mm} to {to:yyyy-MM-dd HH:mm}");
            throw new ArgumentException(Loc.Text("The end of the range must be after its start."));
        }
        Trace.WriteLine($"PersonaCalendar.ListAsync enter: {from:yyyy-MM-dd HH:mm} to {to:yyyy-MM-dd HH:mm}");
        var extras = _db.Query("SELECT TaskId, PersonaId, DurationMinutes, NeedsDesktop FROM PersonaBotBookings")
            .ToDictionary(r => (string)r["TaskId"]!, r => r);
        // An exception may move a run into this window from outside it.
        var tasks = await _calendar.ListAllAsync();
        var result = new List<Booking>();
        var badTimes = 0;
        foreach (var task in tasks)
        {
            if (task.IsWatch || task.Status is CalendarTaskStatus.Cancelled || !extras.TryGetValue(task.Id, out var extra)) continue;
            if (!TimeSpan.TryParseExact(task.DueTime, @"hh\:mm", CultureInfo.InvariantCulture, out var time))
            {
                badTimes++;
                continue;
            }
            var booking = ReadBooking(task, extra, time);
            foreach (var occurrence in OccurrencesInRange(booking, from, to, task.Schedule.OccurrenceChanges, task.EndAfter, task.EndDate))
            {
                result.Add(occurrence);
                if (result.Count > 100000) throw new ArgumentException(Loc.Text("Choose a shorter calendar range for minute-based repeats."));
            }
        }
        if (badTimes > 0) Trace.TraceWarning($"PersonaCalendar.ListAsync: skipped {badTimes} task(s) with an unreadable due time");
        Trace.WriteLine($"PersonaCalendar.ListAsync exit: {result.Count} bookings of {tasks.Count} calendar tasks ({extras.Count} PersonaBot bookings)");
        return result.OrderBy(b => b.Start).ToList();
    }

    /// <summary>One booking by its id, as it was set up (a repeating one at its first time); null when there's no such booking.</summary>
    public async Task<Booking?> GetAsync(string taskId) => (await ReadDefinitionAsync(taskId))?.Booking;

    private async Task<(Booking Booking, CalendarTask Task)?> ReadDefinitionAsync(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        Trace.WriteLine($"PersonaCalendar.GetAsync enter: {taskId}");
        var extra = _db.Query("SELECT TaskId, PersonaId, DurationMinutes, NeedsDesktop FROM PersonaBotBookings WHERE TaskId = @Id", ChatStore.P("@Id", taskId)).FirstOrDefault();
        var task = extra == null ? null : await _calendar.GetTaskAsync(taskId);
        if (extra == null || task == null || task.Status is CalendarTaskStatus.Cancelled ||
            !TimeSpan.TryParseExact(task.DueTime, @"hh\:mm", CultureInfo.InvariantCulture, out var time))
        {
            Trace.WriteLine($"PersonaCalendar.GetAsync exit: {taskId} not found (extras={extra != null}, task={task != null})");
            return null;
        }
        var booking = ReadBooking(task, extra, time);
        Trace.WriteLine($"PersonaCalendar.GetAsync exit: {taskId} at {booking.Start:yyyy-MM-dd HH:mm}");
        return (booking, task);
    }

    private static Booking ReadBooking(CalendarTask task, Dictionary<string, object?> extra, TimeSpan time) => new()
    {
        TaskId = task.Id, PersonaId = (string)extra["PersonaId"]!, Title = task.Title, Instructions = task.Description ?? "",
        Start = task.DueDate.Date + time, DurationMinutes = Convert.ToInt32(extra["DurationMinutes"]),
        NeedsDesktop = Convert.ToInt64(extra["NeedsDesktop"]) != 0, Repeat = RepeatOf(task), RepeatMinutes = task.Recurrence == RecurrenceType.Minutely ? task.RecurrenceInterval : 30,
        LastRunError = task.LastRunError
    };

    /// <summary>Books time for a persona; refused with <see cref="BookingClashException"/> when it would share the desktop.</summary>
    public async Task<Booking> CreateAsync(Booking booking)
    {
        ArgumentNullException.ThrowIfNull(booking);
        Trace.WriteLine($"PersonaCalendar.CreateAsync enter: {booking.PersonaId} '{booking.Title}' {booking.Start:yyyy-MM-dd HH:mm} {booking.DurationMinutes}m");
        var persona = Validate(booking);
        await RefuseClashAsync(booking, ignoreTaskId: null);
        var task = ToTask(booking, persona, new CalendarTask());
        CalendarSchedule.Validate(task);
        await _calendar.CreateTaskAsync(task);
        await _calendar.SaveDefinitionAsync(task, reschedule: true);
        SaveExtras(task.Id, booking);
        Trace.WriteLine($"PersonaCalendar.CreateAsync exit: {task.Id}");
        return booking with { TaskId = task.Id };
    }

    /// <summary>Changes a booking (all its occurrences when it repeats); the same clash rule applies.</summary>
    public Task<Booking> UpdateAsync(Booking booking) => UpdateAsync(booking, previous: null);

    private async Task<Booking> UpdateAsync(Booking booking, CalendarTask? previous)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentException.ThrowIfNullOrWhiteSpace(booking.TaskId);
        Trace.WriteLine($"PersonaCalendar.UpdateAsync enter: {booking.TaskId}");
        var persona = Validate(booking);
        var existing = previous ?? (await ReadDefinitionAsync(booking.TaskId))?.Task;
        if (existing == null)
        {
            Trace.TraceWarning($"PersonaCalendar.UpdateAsync: {booking.TaskId} no longer exists");
            throw new ArgumentException(Loc.Text("That calendar entry no longer exists."));
        }
        var revision = existing.UpdatedAt.ToString("O");
        var previousStart = existing.DueDate.Date + TimeSpan.ParseExact(existing.DueTime!, @"hh\:mm", CultureInfo.InvariantCulture);
        var sameCadence = RepeatOf(existing) == booking.Repeat &&
            (booking.Repeat != BookingRepeat.Interval || existing.RecurrenceInterval == booking.RepeatMinutes);
        var changes = sameCadence ? ShiftChanges(existing.Schedule.OccurrenceChanges, previousStart, booking.Start, booking.Repeat) : null;
        existing.Schedule.OccurrenceChanges = changes;
        if (sameCadence && existing.EndDate is { } endDate)
            existing.EndDate = endDate.AddDays((booking.Start.Date - previousStart.Date).Days);
        await RefuseClashAsync(booking, ignoreTaskId: booking.TaskId, changes: changes);
        var task = ToTask(booking, persona, existing);
        await _calendar.SaveDefinitionAsync(task, reschedule: true, expectedUpdatedAt: revision);
        SaveExtras(task.Id, booking);
        Trace.WriteLine($"PersonaCalendar.UpdateAsync exit: {booking.TaskId} {booking.Start:yyyy-MM-dd HH:mm} {booking.DurationMinutes}m, repeat {booking.Repeat}");
        return booking;
    }

    public async Task MoveAsync(Booking occurrence, DateTime start, bool wholeSeries)
    {
        if (occurrence.Repeat != BookingRepeat.None && !wholeSeries)
        {
            await ChangeOccurrenceAsync(occurrence, start);
            return;
        }

        var (booking, task) = await ReadDefinitionAsync(occurrence.TaskId)
            ?? throw new InvalidOperationException(Loc.Text("That calendar entry no longer exists."));
        RequireOccurrence(occurrence, booking, task);
        if (booking.Repeat == BookingRepeat.Weekdays && start.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            throw new ArgumentException(Loc.Text("Choose a weekday for the series."));
        var shifted = booking with { Start = booking.Start + (start - occurrence.Start) };
        await UpdateAsync(shifted, task);
    }

    public Task DeleteOccurrenceAsync(Booking occurrence) => RemoveAsync(occurrence, wholeSeries: false);
    public Task DeleteSeriesAsync(Booking occurrence) => RemoveAsync(occurrence, wholeSeries: true);

    private async Task RemoveAsync(Booking occurrence, bool wholeSeries)
    {
        var (series, task) = await ReadDefinitionAsync(occurrence.TaskId)
            ?? throw new InvalidOperationException(Loc.Text("That calendar entry no longer exists."));
        RequireOccurrence(occurrence, series, task);
        if (series.Repeat != BookingRepeat.None && !wholeSeries)
            await ChangeOccurrenceAsync(occurrence, replacement: null, series, task);
        else
            await DeleteAsync(task.Id, task.UpdatedAt.ToString("O"));
    }

    private async Task ChangeOccurrenceAsync(Booking occurrence, DateTime? replacement)
    {
        var (series, task) = await ReadDefinitionAsync(occurrence.TaskId)
            ?? throw new InvalidOperationException(Loc.Text("That calendar entry no longer exists."));
        await ChangeOccurrenceAsync(occurrence, replacement, series, task);
    }

    private async Task ChangeOccurrenceAsync(Booking occurrence, DateTime? replacement, Booking series, CalendarTask task)
    {
        var original = RequireOccurrence(occurrence, series, task);
        var revision = task.UpdatedAt.ToString("O");
        var changes = task.Schedule.OccurrenceChanges ??= [];

        if (series.Repeat == BookingRepeat.None)
            throw new InvalidOperationException(Loc.Text("That calendar entry changed. Refresh the calendar and try again."));
        var previousDue = CalendarSchedule.NextRunUtc(task);
        if (replacement is { } start)
        {
            var moved = series with { Start = start, Repeat = BookingRepeat.None };
            Validate(moved);
            if ((await ListAsync(start, moved.End)).Any(item => item.TaskId == series.TaskId && (item.OriginalStart ?? item.Start) != original && item.Start == start))
                throw new ArgumentException(Loc.Text("This series already has an entry at that time."));
            await RefuseClashAsync(moved, occurrence.TaskId, original);
        }

        if (replacement == original) changes.Remove(original);
        else changes[original] = replacement is { } newStart ? DateTime.SpecifyKind(newStart, DateTimeKind.Unspecified) : null;
        if (changes.Count == 0) task.Schedule.OccurrenceChanges = null;
        // Recalculate from now, retaining an earlier due slot if the scheduler has not run it yet.
        var now = DateTime.UtcNow;
        var floor = previousDue is { } due && due <= now ? due.AddTicks(-1) : now;
        task.Schedule.NextOverrideUtc = null;
        task.NextRunAt = CalendarSchedule.NextAfter(task, floor);
        await _calendar.SaveDefinitionAsync(task, reschedule: false, expectedUpdatedAt: revision);
    }

    private static DateTime RequireOccurrence(Booking occurrence, Booking series, CalendarTask task)
    {
        var original = DateTime.SpecifyKind(occurrence.OriginalStart ?? occurrence.Start, DateTimeKind.Unspecified);
        var current = task.Schedule.OccurrenceChanges?.TryGetValue(original, out var replacement) == true ? replacement : original;
        if (series.Repeat != occurrence.Repeat || current != occurrence.Start ||
            !OccurrencesInRange(series, original, original.AddMinutes(1), null, task.EndAfter, task.EndDate).Any(item => item.Start == original))
            throw new InvalidOperationException(Loc.Text("That calendar entry changed. Refresh the calendar and try again."));
        return original;
    }

    private static Dictionary<DateTime, DateTime?>? ShiftChanges(Dictionary<DateTime, DateTime?>? changes,
        DateTime oldStart, DateTime newStart, BookingRepeat repeat)
    {
        if (changes is not { Count: > 0 }) return null;
        if (repeat != BookingRepeat.Weekdays)
        {
            var delta = newStart - oldStart;
            return changes.ToDictionary(change => change.Key + delta, change => change.Value + delta);
        }

        // Match weekdays by their position in the series, including when the move crosses a weekend.
        var oldFirst = NextWeekday(oldStart.Date);
        var newFirst = NextWeekday(newStart.Date);
        var direction = newFirst < oldFirst ? -1 : 1;
        var shift = 0;
        for (var day = oldFirst; day != newFirst; shift += direction) day = StepWeekday(day, direction);
        var shifted = new Dictionary<DateTime, DateTime?>();
        foreach (var (original, replacement) in changes)
        {
            var date = original.Date.AddDays(shift / 5 * 7);
            for (var remaining = shift % 5; remaining != 0; remaining -= direction)
                date = StepWeekday(date, direction);
            var key = date + newStart.TimeOfDay;
            shifted.Add(key, replacement + (key - original));
        }
        return shifted;

        static DateTime NextWeekday(DateTime date) => date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            ? StepWeekday(date, 1) : date;

        static DateTime StepWeekday(DateTime date, int direction)
        {
            do { date = date.AddDays(direction); }
            while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
            return date;
        }
    }

    public Task DeleteAsync(string taskId) => DeleteAsync(taskId, expectedUpdatedAt: null);

    private async Task DeleteAsync(string taskId, string? expectedUpdatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        Trace.WriteLine($"PersonaCalendar.DeleteAsync enter: {taskId}");
        await _calendar.DeleteTaskAsync(taskId, onlyIfIdle: true, expectedUpdatedAt: expectedUpdatedAt);
        _db.Execute("DELETE FROM PersonaBotBookings WHERE TaskId = @Id", ChatStore.P("@Id", taskId));
        Trace.WriteLine($"PersonaCalendar.DeleteAsync exit: {taskId}");
    }

    /// <summary>The next <paramref name="count"/> start times after <paramref name="after"/> when the desktop is free for <paramref name="minutes"/>, on the quarter hour.</summary>
    public async Task<IReadOnlyList<DateTime>> FreeSlotsAsync(DateTime after, int minutes, int count = 3, string? ignoreTaskId = null)
    {
        if (minutes <= 0)
        {
            Trace.TraceWarning($"PersonaCalendar.FreeSlotsAsync: refused {minutes} minutes");
            throw new ArgumentException(Loc.Text("The duration must be positive."));
        }
        Trace.WriteLine($"PersonaCalendar.FreeSlotsAsync enter: after {after:yyyy-MM-dd HH:mm}, {minutes}m, {count} wanted, ignoring {ignoreTaskId ?? "none"}");
        var start = RoundUpToQuarter(after);
        var taken = (await ListAsync(start, start.AddDays(14))).Where(b => b.NeedsDesktop && b.TaskId != ignoreTaskId).ToList();
        var slots = new List<DateTime>();
        for (var candidate = start; slots.Count < count && candidate < start.AddDays(14); candidate = candidate.AddMinutes(15))
        {
            var end = candidate.AddMinutes(minutes);
            var blocker = taken.FirstOrDefault(b => candidate < b.End && b.Start < end);
            if (blocker != null)
            {
                candidate = RoundUpToQuarter(blocker.End).AddMinutes(-15);
                continue;
            }
            slots.Add(candidate);
            candidate = end.AddMinutes(-15);
        }
        Trace.WriteLine($"PersonaCalendar.FreeSlotsAsync exit: {slots.Count} free slot(s) around {taken.Count} desktop booking(s){(slots.Count > 0 ? $", first {slots[0]:yyyy-MM-dd HH:mm}" : "")}");
        return slots;
    }

    private async Task RefuseClashAsync(Booking booking, string? ignoreTaskId, DateTime? ignoreOccurrence = null,
        Dictionary<DateTime, DateTime?>? changes = null)
    {
        if (!booking.NeedsDesktop)
        {
            Trace.WriteLine($"PersonaCalendar.RefuseClashAsync: {booking.PersonaId}'s booking doesn't need the desktop");
            return;
        }
        var now = DateTime.Now;
        var from = booking.Repeat == BookingRepeat.None || booking.Start > now ? booking.Start : now;
        if (changes != null)
            from = changes.Values.OfType<DateTime>().Where(time => time >= now && time < from).DefaultIfEmpty(from).Min();
        var until = booking.Repeat == BookingRepeat.None ? booking.End : from + RepeatCheckWindow;
        var others = (await ListAsync(from, until))
            .Where(b => b.NeedsDesktop && (b.TaskId != ignoreTaskId ||
                (ignoreOccurrence.HasValue && (b.OriginalStart ?? b.Start) != ignoreOccurrence))).OrderBy(b => b.Start).ToList();
        var index = 0;
        Booking? previous = null;
        foreach (var occurrence in OccurrencesInRange(booking, from, until, changes).OrderBy(item => item.Start))
        {
            if (previous?.Overlaps(occurrence) == true)
                throw new ArgumentException(Loc.Text("This series already has an entry at that time."));
            previous = occurrence;
            while (index < others.Count && others[index].End <= occurrence.Start) index++;
            var clash = others.Skip(index).TakeWhile(b => b.Start < occurrence.End).FirstOrDefault(occurrence.Overlaps);
            if (clash == null) continue;
            var holder = _personas.All.FirstOrDefault(p => p.Id == clash.PersonaId)?.Name ?? Loc.Text("Another bot");
            var free = await FreeSlotsAsync(occurrence.Start, booking.DurationMinutes, 3, ignoreTaskId);
            Trace.WriteLine($"PersonaCalendar: refused, clashes with {clash.TaskId} ({holder})");
            throw new BookingClashException(clash, holder, free);
        }
        Trace.WriteLine($"PersonaCalendar.RefuseClashAsync: no clash with {others.Count} other desktop booking(s)");
    }

    private static IEnumerable<Booking> OccurrencesInRange(Booking booking, DateTime from, DateTime to,
        Dictionary<DateTime, DateTime?>? changes, int? endAfter = null, DateTime? endDate = null)
    {
        if (booking.Repeat == BookingRepeat.None)
        {
            if (booking.End > from && booking.Start < to) yield return booking;
            yield break;
        }

        var interval = booking.Repeat switch
        {
            BookingRepeat.Interval => booking.RepeatMinutes,
            BookingRepeat.Weekly => 7 * 1440,
            _ => 1440
        };
        var skip = Math.Max(0L, (long)Math.Floor(((from - booking.Start).TotalMinutes - booking.DurationMinutes) / interval));
        var limit = endDate is { } last && last.Date < DateTime.MaxValue.Date && last.Date.AddDays(1) < to
            ? last.Date.AddDays(1) : to;
        var first = booking with { Start = booking.Start.AddMinutes((double)skip * interval) };
        foreach (var occurrence in Occurrences(first, limit))
        {
            if (endAfter is { } count && (occurrence.Start - booking.Start).TotalMinutes / interval >= count) break;
            if (occurrence.End > from && changes?.ContainsKey(occurrence.Start) != true)
                yield return occurrence;
        }

        if (changes == null) yield break;
        foreach (var (original, replacement) in changes)
            if (replacement is { } start && start < to && start.AddMinutes(booking.DurationMinutes) > from &&
                (endDate == null || start.Date <= endDate.Value.Date))
                yield return booking with { Start = start, OriginalStart = original };
    }

    /// <summary>The occurrences of a booking starting before <paramref name="until"/>.</summary>
    public static IEnumerable<Booking> Occurrences(Booking booking, DateTime until)
    {
        ArgumentNullException.ThrowIfNull(booking);
        if (booking.Repeat == BookingRepeat.None)
        {
            yield return booking;
            yield break;
        }
        if (booking.Repeat == BookingRepeat.Interval && booking.RepeatMinutes is < 1 or > 10080) throw new ArgumentException(Loc.Text("Repeat every 1 to 10,080 minutes."));
        for (var start = booking.Start; start < until; start = booking.Repeat == BookingRepeat.Interval ? start.AddMinutes(booking.RepeatMinutes) : start.AddDays(booking.Repeat == BookingRepeat.Weekly ? 7 : 1))
        {
            if (booking.Repeat == BookingRepeat.Weekdays && start.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            yield return booking with { Start = start };
        }
    }

    private Persona Validate(Booking booking)
    {
        if (!Enum.IsDefined(booking.Repeat)) throw new ArgumentException(Loc.Text("Choose a valid recurrence."));
        if (booking.Repeat == BookingRepeat.Interval)
        {
            if (booking.RepeatMinutes is < 1 or > 10080) throw new ArgumentException(Loc.Text("Repeat every 1 to 10,080 minutes."));
            if (booking.NeedsDesktop && booking.DurationMinutes > booking.RepeatMinutes)
                throw new ArgumentException(Loc.Text("The desktop booking's duration cannot exceed its repeat interval."));
        }
        if (string.IsNullOrWhiteSpace(booking.Title))
        {
            Trace.TraceWarning($"PersonaCalendar.Validate: refused {booking.PersonaId}'s booking: no title");
            throw new ArgumentException(Loc.Text("Enter what the booking is for."));
        }
        if (string.IsNullOrWhiteSpace(booking.Instructions))
        {
            Trace.TraceWarning($"PersonaCalendar.Validate: refused {booking.PersonaId}'s booking: no instructions");
            throw new ArgumentException(Loc.Text("Enter what the bot should do."));
        }
        if (booking.DurationMinutes is < 5 or > 24 * 60)
        {
            Trace.TraceWarning($"PersonaCalendar.Validate: refused {booking.PersonaId}'s booking: {booking.DurationMinutes} minutes");
            throw new ArgumentException(Loc.Text("A booking lasts from 5 minutes to 24 hours."));
        }
        if (booking.Start.Ticks % TimeSpan.TicksPerMinute != 0)
        {
            Trace.TraceWarning($"PersonaCalendar.Validate: refused {booking.PersonaId}'s booking: start {booking.Start:HH:mm:ss.fff} isn't on the minute");
            throw new ArgumentException(Loc.Text("Bookings start on the minute."));
        }
        return _personas.Get(booking.PersonaId);
    }

    private static CalendarTask ToTask(Booking booking, Persona persona, CalendarTask task)
    {
        task.Title = booking.Title.Trim();
        task.Description = booking.Instructions.Trim();
        task.DueDate = booking.Start.Date;
        task.DueTime = booking.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
        task.TaskType = booking.Repeat == BookingRepeat.None ? CalendarTaskType.OneOff : CalendarTaskType.Recurring;
        task.Recurrence = booking.Repeat switch
        {
            BookingRepeat.Daily or BookingRepeat.Weekdays => RecurrenceType.Daily,
            BookingRepeat.Weekly => RecurrenceType.Weekly,
            BookingRepeat.Interval => RecurrenceType.Minutely,
            _ => null
        };
        task.RecurrenceInterval = booking.Repeat == BookingRepeat.Interval ? booking.RepeatMinutes : 1;
        task.Schedule.WeekdaysOnly = booking.Repeat == BookingRepeat.Weekdays;
        task.Schedule.TimeZoneId = TimeZoneInfo.Local.Id;
        // Automaton routes a scheduled run to its target chat: the persona's open chat.
        if (task.Schedule.TargetSessionId == null || !task.Tags.Contains("persona:" + persona.Id))
        {
            var chats = new ChatStore(persona.ProjectId, projectName: persona.Name);
            task.Schedule.TargetSessionId = chats.StateId(chats.ActiveId);
        }
        Trace.WriteLine($"PersonaCalendar.ToTask: {persona.Id} {task.TaskType} at {task.DueDate:yyyy-MM-dd} {task.DueTime}, repeat {booking.Repeat}, target chat {task.Schedule.TargetSessionId}");
        if (!task.Tags.Contains(Tag)) task.Tags.Add(Tag);
        if (!task.Tags.Contains("persona:" + persona.Id))
        {
            task.Tags.RemoveAll(t => t.StartsWith("persona:", StringComparison.Ordinal));
            task.Tags.Add("persona:" + persona.Id);
        }
        return task;
    }

    private void SaveExtras(string taskId, Booking booking)
    {
        Trace.WriteLine($"PersonaCalendar.SaveExtras: {taskId} for {booking.PersonaId}, {booking.DurationMinutes}m, needs desktop={booking.NeedsDesktop}");
        _db.Execute(@"INSERT INTO PersonaBotBookings (TaskId, PersonaId, DurationMinutes, NeedsDesktop) VALUES (@Id, @Persona, @Minutes, @Desktop)
                ON CONFLICT(TaskId) DO UPDATE SET PersonaId = excluded.PersonaId, DurationMinutes = excluded.DurationMinutes, NeedsDesktop = excluded.NeedsDesktop",
            ChatStore.P("@Id", taskId), ChatStore.P("@Persona", booking.PersonaId), ChatStore.P("@Minutes", booking.DurationMinutes), ChatStore.P("@Desktop", booking.NeedsDesktop ? 1 : 0));
    }

    private static BookingRepeat RepeatOf(CalendarTask task) => task.TaskType != CalendarTaskType.Recurring ? BookingRepeat.None : task.Recurrence switch
    {
        RecurrenceType.Minutely => BookingRepeat.Interval,
        RecurrenceType.Weekly => BookingRepeat.Weekly,
        RecurrenceType.Daily when task.Schedule.WeekdaysOnly => BookingRepeat.Weekdays,
        RecurrenceType.Daily => BookingRepeat.Daily,
        _ => BookingRepeat.None
    };

    private static DateTime RoundUpToQuarter(DateTime time)
    {
        var trimmed = new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0, time.Kind);
        var remainder = trimmed.Minute % 15;
        var rounded = remainder == 0 ? trimmed : trimmed.AddMinutes(15 - remainder);
        return rounded < time ? rounded.AddMinutes(15) : rounded;
    }
}
