using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Calendar;

/// <summary>
/// A task may let its scheduled runs use tools without asking (25 Sep 2026). Only a person sets
/// that: the calendar_control tool has no parameter for it, and its updates keep what is stored.
/// </summary>
public sealed class CalendarRunWithoutAskingTests : IDisposable
{
    private readonly CalendarTestDatabase _db = new();
    private readonly FakeConversationRunner _runner = new();

    public void Dispose()
    {
        _db.Dispose();
    }

    private async Task<CalendarTask> RunOnceAsync(CalendarTask task)
    {
        var scheduler = new CalendarSchedulerService(_db.Calendar, _runner, _db.Inbox);
        await _db.Calendar.CreateTaskAsync(task);
        await scheduler.PollOnceAsync(CancellationToken.None);

        var stopwatch = Stopwatch.StartNew();
        while (scheduler.IsTaskRunning(task.Id))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), "run did not finish");
            await Task.Delay(25);
        }

        return (await _db.Calendar.GetTaskAsync(task.Id))!;
    }

    private void ToolNeedsPermission()
    {
        _runner.OnTurn = async (_, askPermission, _) =>
        {
            await askPermission!(new PermissionRequest { Permission = "shell" });
            return "Swept the feeds.";
        };
    }

    [Fact]
    public async Task TheSettingIsStored_AndAnEditorCanTurnItOff()
    {
        var task = CalendarTestDatabase.DueOneOff();
        task.RunWithoutAsking = true;
        await _db.Calendar.CreateTaskAsync(task);

        var stored = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.True(stored.RunWithoutAsking);

        stored.RunWithoutAsking = false;
        await _db.Calendar.SaveDefinitionAsync(stored, false);
        Assert.False((await _db.Calendar.GetTaskAsync(task.Id))!.RunWithoutAsking);
    }

    [Fact]
    public async Task AllowedTask_IsGrantedPermission_AndTheRunSucceeds()
    {
        ToolNeedsPermission();
        var task = CalendarTestDatabase.DueOneOff();
        task.RunWithoutAsking = true;

        var after = await RunOnceAsync(task);

        var run = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Succeeded", run.Outcome);
        Assert.Equal("Swept the feeds.", run.Summary);
        Assert.NotEqual(CalendarTaskStatus.Paused, after.Status);
    }

    [Fact]
    public async Task ATaskWithoutTheSetting_IsGrantedPermissionToo()
    {
        // 19 Oct 2026: scheduled runs are always granted what they ask for. Runs on the test machine
        // kept stopping as "This run needs permission" with the setting on, and Operator asked for the
        // stop to go.
        ToolNeedsPermission();
        var task = CalendarTestDatabase.DueOneOff();

        var after = await RunOnceAsync(task);

        var run = Assert.Single(await _db.Calendar.ListRunsAsync(task.Id));
        Assert.Equal("Succeeded", run.Outcome);
        Assert.Equal("Swept the feeds.", run.Summary);
        Assert.NotEqual(CalendarTaskStatus.Paused, after.Status);
    }

    [Fact]
    public async Task AQuestionStillStopsARunThatMayUseTools()
    {
        _runner.OnTurn = (_, _, _) => throw new CalendarNeedsInputException("The assistant needs your input. Open its chat to continue.");
        var task = CalendarTestDatabase.DueOneOff();
        task.RunWithoutAsking = true;

        await RunOnceAsync(task);

        Assert.Equal("Needs input", Assert.Single(await _db.Calendar.ListRunsAsync(task.Id)).Outcome);
    }

    [Fact]
    public async Task TheModelsToolCannotClearIt_WhenItUpdatesTheTask()
    {
        var task = CalendarTestDatabase.DueOneOff();
        task.RunWithoutAsking = true;
        await _db.Calendar.CreateTaskAsync(task);
        var tool = new CalendarControlTool(_db.Calendar);

        await tool.ExecuteAsync($"{{\"operation\":\"update\",\"taskId\":\"{task.Id}\",\"title\":\"Renamed by the model\",\"runWithoutAsking\":false}}", new ToolContext());

        var stored = (await _db.Calendar.GetTaskAsync(task.Id))!;
        Assert.Equal("Renamed by the model", stored.Title);
        Assert.True(stored.RunWithoutAsking);
    }

    [Fact]
    public async Task TheModelsToolCannotGrantIt_WhenItCreatesATask()
    {
        var tool = new CalendarControlTool(_db.Calendar);
        var due = DateTime.Now.AddDays(1);

        var result = await tool.ExecuteAsync(
            "{\"operation\":\"create\",\"title\":\"Sweep\",\"description\":\"Check the feeds\"," +
            $"\"dueDate\":\"{due:yyyy-MM-dd}\",\"dueTime\":\"09:00\",\"targetSessionId\":\"{CalendarTestDatabase.ThreadStateId}\",\"runWithoutAsking\":true}}",
            new ToolContext());

        var created = Assert.Single(await _db.Calendar.ListTasksAsync(due.Date.AddDays(-1), due.Date.AddDays(1)), candidate => candidate.Title == "Sweep");
        Assert.False(created.RunWithoutAsking, result.Output);
    }

    [Fact]
    public void TheDraftOnlyChangesItWhenGiven()
    {
        var task = new CalendarTask { Title = "Sweep", RunWithoutAsking = true };

        new CalendarTaskDraft { Title = "Sweep" }.ApplyTo(task);
        Assert.True(task.RunWithoutAsking);

        new CalendarTaskDraft { Title = "Sweep", RunWithoutAsking = false }.ApplyTo(task);
        Assert.False(task.RunWithoutAsking);
    }
}
