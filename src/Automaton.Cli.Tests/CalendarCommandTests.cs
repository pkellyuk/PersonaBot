using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class CalendarCommandTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "calendar", Guid.NewGuid().ToString("N"))).FullName;
    private readonly CliCalendarService _service = new();
    private Task<object> Run(params string[] args) => CliScheduleCommand.Parse(["calendar", .. args]).ExecuteAsync(default);
    private async Task<string> Chat()
    {
        var workspace = new CliWorkspaceService();
        return (await workspace.CreateChatAsync(workspace.AddProject(_folder).Id, "Calendar target")).StateId;
    }
    private static string Definition(string kind = "repeating") => JsonSerializer.Serialize(new
    { title = "Scheduled work", instructions = "Verify this project", kind, dueDate = "2099-01-01", dueTime = "09:30", timeZoneId = "UTC", recurrence = "Daily", interval = 2 });
    private async Task<CalendarTask> Create(string kind = "repeating") => Assert.IsType<CalendarTask>(await Run("create", "--definition", Definition(kind), "--chat", await Chat()));

    [Theory]
    [InlineData("calendar")]
    [InlineData("calendar", "create", "--chat", "id")]
    [InlineData("calendar", "create", "--definition", "{}")]
    [InlineData("calendar", "edit", "id", "--definition", "{}", "--file", "file")]
    [InlineData("calendar", "delete", "id")]
    [InlineData("calendar", "skip", "id")]
    [InlineData("calendar", "complete", "id", "--yes", "--date", "wrong")]
    [InlineData("calendar", "complete", "id", "--yes", "--date", "2099-01-01", "--series")]
    [InlineData("calendar", "list", "--status", "nonsense")]
    [InlineData("calendar", "list", "--all", "--status", "pending")]
    [InlineData("inbox", "list", "--status", "nonsense")]
    [InlineData("inbox", "list", "--limit", "101")]
    [InlineData("inbox", "show")]
    [InlineData("inbox", "archive", "id", "--format", "xml")]
    public void Invalid_schedule_commands_fail_before_host_initialization(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    [Fact]
    public async Task Preview_does_not_save_and_creation_sets_a_real_next_run_and_exact_local_target()
    {
        var chat = await Chat(); var before = (await _service.Calendar.ListAllAsync()).Count;
        await Run("preview", "--definition", Definition(), "--chat", chat);
        Assert.Equal(before, (await _service.Calendar.ListAllAsync()).Count);
        var task = Assert.IsType<CalendarTask>(await Run("create", "--definition", Definition(), "--chat", chat));
        Assert.Equal(chat, task.Schedule.TargetSessionId); Assert.Equal(chat, task.SourceSessionId);
        Assert.NotNull(task.NextRunAt); Assert.False(task.RunWithoutAsking);
        Assert.Equal("UTC", task.Schedule.TimeZoneId); Assert.Equal(2, task.RecurrenceInterval);
        Assert.Equal(new DateTime(2099, 1, 1, 9, 30, 0, DateTimeKind.Utc), task.NextRunAt);
    }

    [Theory]
    [InlineData("{\"title\":\"x\",\"instructions\":\"y\",\"kind\":\"once\"}")]
    [InlineData("{\"title\":\"x\",\"instructions\":\"y\",\"kind\":\"check\",\"interval\":0}")]
    [InlineData("{\"title\":\"x\",\"instructions\":\"y\",\"kind\":\"check\",\"claimedRunId\":\"injected\"}")]
    public async Task Invalid_or_runtime_field_definitions_never_create_a_record(string json)
    {
        var count = (await _service.Calendar.ListAllAsync()).Count;
        var chat = await Chat();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Run("create", "--definition", json, "--chat", chat));
        Assert.Equal(count, (await _service.Calendar.ListAllAsync()).Count);
    }

    [Fact]
    public async Task Cosmetic_edits_preserve_schedule_runtime_permission_and_child_conversation_fields()
    {
        var task = await Create("check");
        task.LastObservation = "Baseline"; task.NotifyCriteria = "Only a change"; task.StopCondition = "When done";
        task.WatchSessionId = "watch/" + task.Id; task.RunWithoutAsking = true; task.Tags = ["retained"];
        await _service.Calendar.DeleteTaskAsync(task.Id); await _service.Calendar.CreateTaskAsync(task);
        var before = await _service.Get(task.Id);
        await Run("edit", task.Id, "--definition", "{\"title\":\"Renamed\"}");
        var saved = await _service.Get(task.Id);
        Assert.Equal("Renamed", saved.Title); Assert.Equal(before.NextRunAt, saved.NextRunAt);
        Assert.Equal("Baseline", saved.LastObservation); Assert.Equal("Only a change", saved.NotifyCriteria);
        Assert.Equal(before.WatchSessionId, saved.WatchSessionId); Assert.True(saved.RunWithoutAsking);
        Assert.Equal(before.Tags, saved.Tags); Assert.Equal(before.Schedule.TargetSessionId, saved.Schedule.TargetSessionId);
        await Run("edit", task.Id, "--definition", "{\"stopCondition\":\"\",\"baseline\":\"\",\"runWithoutAsking\":false}");
        saved = await _service.Get(task.Id); Assert.Null(saved.StopCondition); Assert.Null(saved.LastObservation); Assert.False(saved.RunWithoutAsking);
        var originalSource = saved.SourceSessionId;
        var nextChat = await Chat();
        await Run("edit", task.Id, "--definition", JsonSerializer.Serialize(new { conversationId = nextChat }));
        saved = await _service.Get(task.Id);
        Assert.Equal(nextChat, saved.Schedule.TargetSessionId); Assert.Equal(originalSource, saved.SourceSessionId);
    }

    [Fact]
    public async Task Stale_definition_or_active_scheduler_claim_refuses_an_edit_without_losing_observations()
    {
        var task = await Create("check");
        var stale = JsonSerializer.SerializeToElement(await Run("show", task.Id), CliGoalCommand.Json).GetProperty("editStamp").GetString()!;
        await _service.Calendar.RecordWatchRunAsync(task.Id, DateTime.UtcNow.AddMinutes(20), "New status");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("edit", task.Id, "--definition", "{\"title\":\"Stale\"}", "--stamp", stale));
        Assert.NotEqual("Stale", (await _service.Get(task.Id)).Title);
        Assert.Equal("New status", (await _service.Get(task.Id)).LastRunError);
        Assert.True(await _service.Calendar.TryClaimRunAsync(task.Id, "active-run", "test-owner"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("edit", task.Id, "--definition", "{\"title\":\"While running\"}"));
        await _service.Calendar.ReleaseRunClaimAsync(task.Id, "active-run");
        await Run("edit", task.Id, "--definition", "{\"title\":\"After run\"}"); Assert.Equal("After run", (await _service.Get(task.Id)).Title);
    }

    [Fact]
    public async Task Recurring_completion_requires_scope_and_rejects_dates_outside_the_recurrence()
    {
        var task = await Create();
        await Assert.ThrowsAsync<ArgumentException>(() => Run("complete", task.Id, "--yes"));
        await Assert.ThrowsAsync<ArgumentException>(() => Run("complete", task.Id, "--yes", "--date", "2099-01-02"));
        await Run("complete", task.Id, "--yes", "--date", "2099-01-03");
        Assert.Equal(CalendarTaskStatus.Pending, (await _service.Get(task.Id)).Status);
        Assert.Equal(new DateTime(2099, 1, 3), Assert.Single(await _service.Calendar.GetOccurrencesAsync(task.Id)).OccurrenceDate);
        await Run("complete", task.Id, "--yes", "--series"); Assert.Equal(CalendarTaskStatus.Completed, (await _service.Get(task.Id)).Status);
    }

    [Fact]
    public async Task Pause_resume_skip_history_and_invalid_legacy_details_use_shared_contracts()
    {
        var task = await Create();
        await Run("pause", task.Id); Assert.Equal(CalendarTaskStatus.Paused, (await _service.Get(task.Id)).Status);
        await Run("resume", task.Id); Assert.Equal(CalendarTaskStatus.Pending, (await _service.Get(task.Id)).Status);
        var next = (await _service.Get(task.Id)).NextRunAt;
        await Run("skip", task.Id, "--yes");
        Assert.True((await _service.Get(task.Id)).NextRunAt > next);
        var history = Assert.IsType<List<CalendarRun>>(await Run("history", task.Id)); Assert.Equal("Skipped", Assert.Single(history).Outcome);
        ConfigDatabase.Instance.Execute("UPDATE CalendarTasks SET DueTime='bad' WHERE Id=@id", new SqliteParameter("@id", task.Id));
        Assert.NotNull(await Run("show", task.Id)); // Invalid legacy entries can still be inspected/repaired.
    }

    [Fact]
    public async Task Inbox_commands_preserve_archival_status_and_never_assume_unknown_source_is_local()
    {
        var inbox = new InboxService(); var item = await inbox.AddAsync(new InboxItem { Title = "Alert", Message = "Full body", SourceSessionId = await Chat() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => CliScheduleCommand.Parse(["inbox", "source", item.Id]).ExecuteAsync(default));
        var origins = new CliInboxOrigins(); origins.Record(item.Id, origins.LocalDeviceId);
        var source = Assert.IsType<CliInboxSource>(await CliScheduleCommand.Parse(["inbox", "source", item.Id]).ExecuteAsync(default));
        Assert.True(source.Local); Assert.Equal(item.SourceSessionId, source.StateId);
        await CliScheduleCommand.Parse(["inbox", "archive", item.Id]).ExecuteAsync(default);
        await CliScheduleCommand.Parse(["inbox", "read", item.Id]).ExecuteAsync(default);
        Assert.Equal(InboxItemStatus.Archived, (await inbox.GetAsync(item.Id))!.Status);
        var shown = await CliScheduleCommand.Parse(["inbox", "show", item.Id]).ExecuteAsync(default);
        Assert.Contains("Full body", JsonSerializer.Serialize(shown, CliGoalCommand.Json));
    }

    [Fact]
    public async Task First_run_DI_keeps_a_scheduler_runner_available_without_starting_it_before_provider_setup()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig());
        var services = (IServiceProvider)typeof(Automaton.Cli.Services.Application).GetField("_serviceProvider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(app)!;
        var scheduler = (CalendarSchedulerService)services.GetService(typeof(CalendarSchedulerService))!;
        Assert.True(scheduler.IsAvailable); Assert.False(scheduler.IsRunning);
    }
}
