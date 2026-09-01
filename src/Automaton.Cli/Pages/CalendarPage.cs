using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

/// <summary>
/// Workspace calendar page: upcoming tasks and AI-managed watches with the high-value
/// complete/cancel actions from the desktop view. Date bounds prevent recurring tasks
/// from being expanded over an unbounded range.
/// </summary>
internal sealed class CalendarPage : ListPageBase
{
    public CalendarPage()
        : base("calendar", "Calendar")
    {
    }

    public CalendarService? Service { get; set; }

    protected override async Task<List<PageListItem>> BuildItemsAsync()
    {
        var service = Service;
        if (service == null)
        {
            return [new PageListItem("Calendar service not attached yet.")];
        }

        var from = DateTime.Today.AddDays(-30);
        var to = DateTime.Today.AddYears(1);
        var tasks = (await service.ListTasksAsync(from, to, "pending"))
            .Where(task => !task.IsWatch)
            .ToList();
        var watches = (await service.ListWatchesAsync())
            .Where(watch => watch.Status == CalendarTaskStatus.Pending)
            .ToList();

        var rows = new List<PageListItem>(tasks.Count + watches.Count);
        rows.AddRange(tasks.Select(task => new PageListItem(FormatTask(task), task)));
        rows.AddRange(watches
            .OrderBy(watch => watch.NextRunAt ?? DateTime.MaxValue)
            .Select(watch => new PageListItem(FormatWatch(watch), watch)));

        return rows.Count == 0
            ? [new PageListItem("No pending calendar tasks or watches.")]
            : rows;
    }

    protected override string BuildFooter()
    {
        const string hint = "↑/↓ select   c complete   x cancel   r refresh   Esc back";
        if (SelectedItem?.Tag is not CalendarTask task)
        {
            return hint;
        }

        var type = task.IsWatch ? "watch" : task.TaskType.ToString().ToLowerInvariant();
        return $"{hint}   — {type}: {Truncate(task.Description ?? task.Objective, 55)}";
    }

    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.Key is (Key)'c' or Key.C)
        {
            args.Handled = true;
            _ = CompleteAsync();
        }
        else if (args.KeyEvent.Key is (Key)'x' or Key.X)
        {
            args.Handled = true;
            _ = CancelAsync();
        }
    }

    private async Task CompleteAsync()
    {
        if (SelectedItem?.Tag is not CalendarTask task || Service == null)
        {
            SetFooter("Select a calendar task or watch first.");
            return;
        }

        try
        {
            await Service.CompleteTaskAsync(
                task.Id,
                task.TaskType == CalendarTaskType.Recurring && !task.IsWatch ? task.DueDate : null);
            SetFooter($"Completed: {Truncate(task.Title, 50)}");
            Refresh();
        }
        catch (Exception ex)
        {
            SetFooter($"Complete failed: {ex.Message}");
        }
    }

    private async Task CancelAsync()
    {
        if (SelectedItem?.Tag is not CalendarTask task || Service == null)
        {
            SetFooter("Select a calendar task or watch first.");
            return;
        }

        try
        {
            await Service.CancelTaskAsync(task.Id);
            SetFooter($"Cancelled: {Truncate(task.Title, 50)}");
            Refresh();
        }
        catch (Exception ex)
        {
            SetFooter($"Cancel failed: {ex.Message}");
        }
    }

    private static string FormatTask(CalendarTask task)
    {
        var due = string.IsNullOrWhiteSpace(task.DueTime)
            ? task.DueDate.ToString("yyyy-MM-dd")
            : $"{task.DueDate:yyyy-MM-dd} {task.DueTime}";
        var recurring = task.TaskType == CalendarTaskType.Recurring ? " ↻" : string.Empty;
        return $"[TASK] {due}{recurring}  {Truncate(task.Title, 80)}";
    }

    private static string FormatWatch(CalendarTask watch)
    {
        var next = watch.NextRunAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "not scheduled";
        return $"[WATCH] {next}  {Truncate(watch.Title, 80)}";
    }
}
