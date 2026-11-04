using System.Globalization;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;

namespace Automaton.Cli.Pages;

internal sealed class CalendarPage() : WorkspaceListPage("calendar", "Local calendar")
{
    public CalendarService? Service { get; set; }
    internal Func<string, Task>? OpenSourceRequested { get; set; }
    internal Func<string, Task<bool>>? RunRequested { get; set; }
    internal Action<string>? StopRequested { get; set; }
    private bool _all;
    protected override async Task<List<PageListItem>> BuildItemsAsync(CancellationToken refreshToken)
    {
        if (Service == null) return [new("Calendar service not attached yet.")];
        var rows = (await Service.ListAllAsync()).Where(task => _all || task.Status is CalendarTaskStatus.Pending or CalendarTaskStatus.Paused)
            .OrderBy(task => task.NextRunAt ?? DateTime.MaxValue).Select(task => new PageListItem(
                $"[{(task.IsClaimed ? "RUNNING" : task.Status.ToString())}] {(task.IsWatch ? "CHECK" : task.TaskType.ToString())} {task.NextRunAt?.ToLocalTime():yyyy-MM-dd HH:mm} {Truncate(task.Title, 80)}", task, task.Id)).ToList();
        return rows.Count == 0 ? [new("No local schedules. Choose Actions > New schedule, or Show all to include finished entries.")] : rows;
    }
    protected override string BuildFooter() => "LOCAL · CLI must stay running. Actions manages schedules.";
    protected override void HandleActionKey(View.KeyEventEventArgs args)
    {
        if (args.KeyEvent.IsCtrl || args.KeyEvent.IsAlt || (args.KeyEvent.Key & (Key.CtrlMask | Key.AltMask)) != 0) return;
        var key = args.KeyEvent.Key == Key.Enter ? 'v' : char.ToLowerInvariant((char)((uint)args.KeyEvent.Key & 0xffff));
        if (!"nsewvholpkcxdgzu".Contains(key)) return;
        args.Handled = true; var selected = SelectedItem?.Tag as CalendarTask;
        RunAction(async token =>
        {
            var service = new CliCalendarService(Service ?? throw new InvalidOperationException("Calendar service not attached."));
            if (key == 'u') { _all = !_all; Refresh(); return; }
            if (key == 'n')
            {
                var chat = await PromptOnUiAsync("Existing local chat id or exact name:", token); if (string.IsNullOrWhiteSpace(chat)) return;
                var title = await PromptOnUiAsync("Schedule title:", token); if (string.IsNullOrWhiteSpace(title)) return;
                var instructions = await PromptOnUiAsync("Instructions for the assistant:", token); if (string.IsNullOrWhiteSpace(instructions)) return;
                var kind = await ChooseOnUiAsync("Schedule kind", ["Once", "Repeating", "Check"], token); if (string.IsNullOrWhiteSpace(kind)) return;
                var draft = new CalendarTaskDraft { Title = title, Instructions = instructions, Kind = kind.Trim().ToLowerInvariant() };
                if (draft.Kind == "check")
                {
                    var interval = await PromptOnUiAsync("Check interval in minutes:", token); if (interval == null) return; draft.Interval = Positive(interval);
                }
                else if (!await Timing(draft, token)) return;
                if (draft.Kind == "repeating")
                {
                    draft.Recurrence = await ChooseOnUiAsync("Repeat unit", ["Minutely", "Hourly", "Daily", "Weekly", "Monthly"], token); if (draft.Recurrence == null) return;
                    var interval = await PromptOnUiAsync("Repeat interval (positive integer):", token); if (interval == null) return; draft.Interval = Positive(interval);
                }
                var prepared = service.PrepareNew(draft, chat);
                if (!await ConfirmDetailsAndWaitAsync("Save schedule — CLI must stay running", JsonSerializer.Serialize(new { task = prepared, schedule = CalendarTaskDraft.Preview(prepared, DateTime.UtcNow) }, CliGoalCommand.Json), "Save", token)) return;
                await MutateAsync(null, async () => { await service.Create(draft, chat, token); }, token); Refresh(); return;
            }
            if (selected == null) throw new InvalidOperationException("Select a local calendar entry first.");
            var current = await service.Get(selected.Id);
            if (key == 'v') { ShowDetailsOnUi("Calendar details", JsonSerializer.Serialize(await service.Show(current.Id), CliGoalCommand.Json), token); return; }
            if (key == 'h') { ShowDetailsOnUi("Run history", JsonSerializer.Serialize((await service.Calendar.ListRunsAsync(current.Id)).Take(100), CliGoalCommand.Json), token); return; }
            if (key is 'o' or 'l')
            {
                var reference = key == 'o' ? current.SourceSessionId ?? current.Schedule.TargetSessionId : current.WatchSessionId ?? current.TaskSessionId;
                var state = await service.LocalSource(reference);
                await (OpenSourceRequested ?? throw new InvalidOperationException("Chat navigation is still initializing."))(state); return;
            }
            if (key is 's' or 'e' or 'w')
            {
                var stamp = service.Stamp(current.Id); CalendarTaskDraft draft;
                if (key == 's')
                {
                    var title = await PromptOnUiAsync("New title (empty keeps current):", token); if (title == null) return;
                    var instructions = await PromptOnUiAsync("New instructions (empty keeps current):", token); if (instructions == null) return;
                    draft = new() { Title = title.Length == 0 ? null : title, Instructions = instructions.Length == 0 ? null : instructions };
                }
                else if (key == 'e')
                {
                    draft = new();
                    if (current.IsWatch) { var interval = await PromptOnUiAsync("New check interval in minutes:", token); if (interval == null) return; draft.Interval = Positive(interval); }
                    else if (!await Timing(draft, token)) return;
                }
                else
                {
                    var path = await PromptOnUiAsync("Calendar draft JSON patch file:", token); if (string.IsNullOrWhiteSpace(path)) return;
                    if (new FileInfo(path).Length > 65536) throw new ArgumentException("Patch file must be at most 64 KiB.");
                    draft = CliCalendarService.Draft(await File.ReadAllTextAsync(path, token));
                    if (!await ConfirmDetailsAndWaitAsync("Apply schedule patch", JsonSerializer.Serialize(draft, CliGoalCommand.Json), "Save", token)) return;
                }
                await MutateAsync(null, async () => { await service.Edit(current.Id, draft, token, stamp); }, token); Refresh(); return;
            }
            Func<Task> action;
            switch (key)
            {
                case 'p': action = () => current.Status == CalendarTaskStatus.Paused ? service.Calendar.ResumeAsync(current.Id) : service.Calendar.SetStatusAsync(current.Id, CalendarTaskStatus.Paused); break;
                case 'z': action = () => { (StopRequested ?? throw new InvalidOperationException("Run controls are not available."))(current.Id); return Task.CompletedTask; }; break;
                case 'g':
                    if (!await ConfirmDetailsAndWaitAsync("Run schedule now", JsonSerializer.Serialize(await service.Show(current.Id), CliGoalCommand.Json), "Run now", token)) return;
                    action = async () => { if (!await (RunRequested ?? throw new InvalidOperationException("Run controls require the interactive host."))(current.Id)) throw new InvalidOperationException("No scheduler runner is available, or the entry is already running."); }; break;
                case 'c':
                    DateTime? occurrence = null;
                    if (!current.IsWatch && current.TaskType == CalendarTaskType.Recurring)
                    {
                        var scope = await ChooseOnUiAsync("Complete recurring schedule", ["One occurrence", "Whole series"], token); if (scope == null) return;
                        if (scope == "One occurrence")
                        {
                            var value = await PromptOnUiAsync("Occurrence YYYY-MM-DD:", token); if (value == null) return;
                            occurrence = CliCalendarService.Occurrence(current, value);
                        }
                    }
                    if (!await ConfirmDetailsAndWaitAsync("Complete schedule", $"{current.Title}\n{current.Id}\n\n{(occurrence == null ? "Complete this entry/series." : $"Complete occurrence {occurrence:yyyy-MM-dd}.")}", "Complete", token)) return;
                    action = () => service.Calendar.CompleteTaskAsync(current.Id, occurrence); break;
                case 'k':
                    if (!await ConfirmDetailsAndWaitAsync("Skip next run", $"{current.Title}\n{current.Id}\n\nSkip the next occurrence?", "Skip", token)) return;
                    action = () => service.Calendar.SkipNextAsync(current.Id); break;
                case 'x':
                    if (!await ConfirmDetailsAndWaitAsync("Cancel schedule", $"{current.Title}\n{current.Id}\n\nCancel this schedule? Saved run history is retained.", "Cancel schedule", token)) return;
                    action = () => service.Calendar.CancelTaskAsync(current.Id); break;
                default:
                    if (current.IsClaimed) throw new InvalidOperationException("Stop the run and wait before deleting.");
                    if (!await ConfirmDetailsAndWaitAsync("Delete schedule", $"{current.Title}\n{current.Id}\n\nPermanently delete this schedule and its run history?", "Delete", token)) return;
                    action = () => service.Calendar.DeleteTaskAsync(current.Id, onlyIfIdle: true); break;
            }
            await MutateAsync(null, action, token); Refresh();
        });
    }
    private async Task<bool> Timing(CalendarTaskDraft draft, CancellationToken token)
    {
        var date = await PromptOnUiAsync("Start date YYYY-MM-DD:", token); if (string.IsNullOrWhiteSpace(date)) return false;
        var time = await PromptOnUiAsync("Time HH:mm:", token); if (string.IsNullOrWhiteSpace(time)) return false;
        var zone = await PromptOnUiAsync($"Timezone id (empty uses {TimeZoneInfo.Local.Id}):", token); if (zone == null) return false;
        draft.DueDate = date; draft.DueTime = time; draft.TimeZoneId = zone.Length == 0 ? TimeZoneInfo.Local.Id : zone; return true;
    }
    private static int Positive(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : throw new ArgumentException("Use a positive integer.");
}
