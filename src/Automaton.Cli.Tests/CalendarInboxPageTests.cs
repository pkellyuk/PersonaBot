using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class CalendarInboxPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly CalendarService _calendar = new();
    private readonly InboxService _inbox = new();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "calendar-ui", Guid.NewGuid().ToString("N"))).FullName;
    public CalendarInboxPageTests()
    {
        Tui.Init(new FakeDriver()); _shell = new AppShell(); _shell.InitializeUi();
        SynchronizationContext.SetSynchronizationContext(_previous);
        _shell.Calendar.Service = _calendar; _shell.Inbox.Service = _inbox;
        _shell.Calendar.MutationHandler = (_, action) => action(); _shell.Navigate("calendar"); Pump();
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }
    private async Task<string> Chat()
    {
        var workspace = new CliWorkspaceService(); return (await workspace.CreateChatAsync(workspace.AddProject(_folder).Id, "Calendar UI chat")).StateId;
    }
    private async Task<CalendarTask> Schedule(string kind = "repeating") => await new CliCalendarService(_calendar).Create(new CalendarTaskDraft
    { Title = "UI task " + Guid.NewGuid().ToString("N"), Instructions = "Verify it", Kind = kind, DueDate = "2099-01-01", DueTime = "08:00", TimeZoneId = "UTC", Recurrence = "Daily", Interval = 1 }, await Chat(), default);

    [Fact]
    public async Task Create_preview_and_edit_prompts_save_a_real_target_without_granting_unattended_tools()
    {
        var chat = await Chat(); var title = "Created with calendar keys " + Guid.NewGuid().ToString("N");
        Press('n'); await Answer(chat); await Answer(title); await Answer("Inspect the project"); await UiActionTestDriver.ChooseAsync(_shell.Calendar, "Once");
        await Answer("2099-01-01"); await Answer("08:00"); await Answer("UTC"); await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Save");
        await Until(async () => (await _calendar.ListAllAsync()).Any(task => task.Title == title)); await Idle(_shell.Calendar);
        var task = (await _calendar.ListAllAsync()).Single(task => task.Title == title); Assert.NotNull(task.NextRunAt); Assert.False(task.RunWithoutAsking);
        Assert.Equal(chat, task.Schedule.TargetSessionId); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        Press('s'); await Answer("Renamed with keys"); await Answer(""); await Idle(_shell.Calendar);
        Assert.Equal("Renamed with keys", (await _calendar.GetTaskAsync(task.Id))!.Title);
        Assert.Equal(task.NextRunAt, (await _calendar.GetTaskAsync(task.Id))!.NextRunAt);
    }

    [Fact]
    public async Task Recurring_completion_and_pause_resume_keep_series_identity_and_occurrence_history()
    {
        var task = await Schedule(); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        Press('p'); await Until(async () => (await _calendar.GetTaskAsync(task.Id))!.Status == CalendarTaskStatus.Paused); await Idle(_shell.Calendar);
        Press('p'); await Until(async () => (await _calendar.GetTaskAsync(task.Id))!.Status == CalendarTaskStatus.Pending); await Idle(_shell.Calendar);
        Press('c'); await UiActionTestDriver.ChooseAsync(_shell.Calendar, "One occurrence"); await Answer("2099-01-02"); await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Complete"); await Idle(_shell.Calendar);
        Assert.Equal(CalendarTaskStatus.Pending, (await _calendar.GetTaskAsync(task.Id))!.Status);
        Assert.Equal(new DateTime(2099, 1, 2), Assert.Single(await _calendar.GetOccurrencesAsync(task.Id)).OccurrenceDate);
        await _calendar.SaveRunAsync(new CalendarRun { TaskId = task.Id, Outcome = "Succeeded", Summary = "History detail", FinishedAt = DateTime.UtcNow });
        Press('h'); await Until(() => DetailsText().Contains("History detail")); await CloseDetails();
    }

    [Fact]
    public async Task Advanced_patch_refuses_a_runtime_update_that_arrives_during_confirmation()
    {
        var task = await Schedule("check"); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        var patch = Path.Combine(_folder, "patch.json"); await File.WriteAllTextAsync(patch, "{\"title\":\"Stale edit\"}");
        Press('w'); await Answer(patch); await Until(DetailsVisible);
        await _calendar.RecordWatchRunAsync(task.Id, DateTime.UtcNow.AddHours(2), "Latest result");
        await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Save"); await Idle(_shell.Calendar);
        Assert.Contains("changed", Footer(_shell.Calendar));
        var saved = (await _calendar.GetTaskAsync(task.Id))!; Assert.NotEqual("Stale edit", saved.Title); Assert.Equal("Latest result", saved.LastRunError);
    }

    [Fact]
    public async Task Run_controls_require_explicit_button_and_do_not_claim_success_when_runner_is_unavailable()
    {
        var task = await Schedule(); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        var requests = 0; _shell.Calendar.RunRequested = _ => { requests++; return Task.FromResult(false); };
        Press('g'); await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Cancel"); await Idle(_shell.Calendar); Assert.Equal(0, requests);
        Press('g'); await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Run now"); await Idle(_shell.Calendar);
        Assert.Equal(1, requests); Assert.Contains("No scheduler runner", Footer(_shell.Calendar));
    }

    [Fact]
    public async Task Repeat_unit_and_whole_series_completion_use_arrow_choices_and_visible_buttons()
    {
        var chat = await Chat(); var title = "Weekly choices " + Guid.NewGuid().ToString("N");
        Press('n'); await Answer(chat); await Answer(title); await Answer("Inspect it"); await UiActionTestDriver.ChooseAsync(_shell.Calendar, "Repeating");
        await Answer("2099-01-01"); await Answer("08:00"); await Answer("UTC"); await UiActionTestDriver.ChooseAsync(_shell.Calendar, "Weekly"); await Answer("2");
        await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Save"); await Idle(_shell.Calendar);
        var task = (await _calendar.ListAllAsync()).Single(value => value.Title == title); Assert.Equal(RecurrenceType.Weekly, task.Recurrence); Assert.Equal(2, task.RecurrenceInterval);
        await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        Press('c'); await UiActionTestDriver.ChooseAsync(_shell.Calendar, "Whole series"); await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Complete"); await Idle(_shell.Calendar);
        Assert.Equal(CalendarTaskStatus.Completed, (await _calendar.GetTaskAsync(task.Id))!.Status);
    }

    [Fact]
    public async Task Inbox_details_and_source_navigation_use_verified_origin_and_archival_is_not_undone_by_read()
    {
        var chat = await Chat(); var item = await _inbox.AddAsync(new InboxItem { Title = "Detailed alert", Message = "Complete alert body", SourceSessionId = chat });
        var origins = new CliInboxOrigins(); origins.Record(item.Id, origins.LocalDeviceId);
        _shell.Navigate("inbox"); await Select(_shell.Inbox, row => row.Tag is InboxItem value && value.Id == item.Id);
        Press('v'); await Until(() => DetailsText().Contains("Complete alert body")); await CloseDetails();
        CliInboxSource? selected = null; _shell.Inbox.SourceRequested = (source, _) => { selected = source; return Task.CompletedTask; };
        Press('o'); await Until(() => selected != null); await Idle(_shell.Inbox);
        Assert.True(selected!.Local); Assert.Equal(chat, selected.StateId);
        Press('a'); await Until(async () => (await _inbox.GetAsync(item.Id))!.Status == InboxItemStatus.Archived); await Idle(_shell.Inbox);
        Press('u'); await Select(_shell.Inbox, row => row.Tag is InboxItem value && value.Id == item.Id); await Idle(_shell.Inbox);
        Press('m'); await Idle(_shell.Inbox); Assert.Equal(InboxItemStatus.Archived, (await _inbox.GetAsync(item.Id))!.Status);
    }

    [Fact]
    public async Task Refresh_preserves_the_selected_schedule_when_an_earlier_entry_is_inserted()
    {
        var task = await Schedule(); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        var earlier = await Schedule("check");
        Assert.True(earlier.NextRunAt < task.NextRunAt);
        _shell.Calendar.Refresh();
        var list = _shell.Calendar.Root.Subviews.OfType<ListView>().Single();
        await Until(() => list.Source!.ToList().Cast<PageListItem>().Any(row => row.Key == earlier.Id));
        Assert.Equal(task.Id, list.Source!.ToList().Cast<PageListItem>().ElementAt(list.SelectedItem).Key);
        Press('p'); await Idle(_shell.Calendar);
        Assert.Equal(CalendarTaskStatus.Paused, (await _calendar.GetTaskAsync(task.Id))!.Status);
        Assert.Equal(CalendarTaskStatus.Pending, (await _calendar.GetTaskAsync(earlier.Id))!.Status);
    }

    private IShellPage Current => Tui.Top.Subviews.OfType<ContentHost>().Single().Current!;
    [Fact]
    public async Task Attached_services_refresh_calendar_and_inbox_when_background_records_change()
    {
        _shell.AttachPageServices(_inbox, _calendar, new DeviceTopologyService(), new ConnectionRuntimeStatusService());
        var task = await Schedule();
        var list = _shell.Calendar.Root.Subviews.OfType<ListView>().Single();
        await Until(() => list.Source?.ToList().Cast<PageListItem>().Any(row => row.Key == task.Id) == true);
        _shell.Navigate("inbox"); Pump();
        var item = await _inbox.AddAsync(new InboxItem { Title = "Background alert", Message = "New event" });
        var alerts = _shell.Inbox.Root.Subviews.OfType<ListView>().Single();
        await Until(() => alerts.Source?.ToList().Cast<PageListItem>().Any(row => row.Key == item.Id) == true);
    }
    [Fact]
    public async Task Timing_key_reaches_the_calendar_instead_of_a_global_tree_shortcut()
    {
        var task = await Schedule(); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        Press('e'); await Answer("2099-01-02"); await Answer("10:45"); await Answer("UTC"); await Idle(_shell.Calendar);
        var saved = (await _calendar.GetTaskAsync(task.Id))!;
        Assert.Equal(new DateTime(2099, 1, 2), saved.DueDate); Assert.Equal("10:45", saved.DueTime);
        Assert.Equal(new DateTime(2099, 1, 2, 10, 45, 0, DateTimeKind.Utc), saved.NextRunAt);
    }
    [Fact]
    public async Task Delete_refuses_a_scheduler_claim_acquired_while_confirmation_was_open()
    {
        var task = await Schedule(); await Select(_shell.Calendar, row => row.Tag is CalendarTask value && value.Id == task.Id);
        Press('d'); await Until(DetailsVisible);
        Assert.True(await _calendar.TryClaimRunAsync(task.Id, "late-claim", "test"));
        await UiActionTestDriver.ConfirmAsync(_shell.Calendar, "Delete"); await Idle(_shell.Calendar);
        Assert.NotNull(await _calendar.GetTaskAsync(task.Id)); Assert.Contains("running", Footer(_shell.Calendar));
        await _calendar.ReleaseRunClaimAsync(task.Id, "late-claim");
    }
    private bool DetailsVisible() => Current.Root.Subviews.OfType<Dialog>().Any();
    private string DetailsText() => string.Join("\n", Descendants(Current.Root).OfType<TextView>().Select(view => view.Text.ToString()));
    private static IEnumerable<View> Descendants(View root) => root.Subviews.SelectMany(view => new[] { view }.Concat(Descendants(view)));
    private static string Footer(ListPageBase page) => page.Root.Subviews.OfType<Label>().First().Text.ToString() ?? "";
    private async Task CloseDetails() { await Until(DetailsVisible); Press(Terminal.Gui.Key.Esc); await Until(() => !DetailsVisible()); }
    private async Task Select(ListPageBase page, Func<PageListItem, bool> predicate)
    {
        page.Refresh(); var list = page.Root.Subviews.OfType<ListView>().Single();
        await Until(() => list.Source != null && list.Source.ToList().Cast<PageListItem>().Any(predicate));
        list.SelectedItem = list.Source!.ToList().Cast<PageListItem>().ToList().FindIndex(item => predicate(item)); list.SetFocus();
    }
    private async Task Answer(string text)
    {
        await Until(() => Current.Root.Subviews.OfType<TextField>().Any()); Current.Root.Subviews.OfType<TextField>().Single().Text = text; Press(Terminal.Gui.Key.Enter); Pump();
    }
    private static void Press(char key) => Press((Key)key);
    private static void Press(Key key) => UiActionTestDriver.ActionOrKey(key);
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop?.MainIteration(); }
    private static async Task Idle(WorkspaceListPage page) => await Until(() => (int)typeof(WorkspaceListPage).GetField("_busy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)! == 0);
    private static Task Until(Func<bool> condition) => Until(() => Task.FromResult(condition()));
    private static async Task Until(Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5); while (!await condition() && DateTime.UtcNow < end) { Pump(); await Task.Delay(10); }
        Pump(); Assert.True(await condition(), "Calendar/inbox UI operation did not complete.");
    }
}
