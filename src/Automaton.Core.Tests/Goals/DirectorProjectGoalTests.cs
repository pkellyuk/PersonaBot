using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.AI.Director;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// The Director after the goals update (GOALSUPDATE.md §25): it can see the projects and their
/// tracked goals, name them as a person would, and queuing a goal starts it.
/// </summary>
public sealed class DirectorProjectGoalTests : GoalTrackingTestBase
{
    private readonly DirectorGoalService _queue;
    private readonly HeldWorkers _workers = new();
    private readonly VoiceDirectorService _director;

    public DirectorProjectGoalTests()
    {
        var now = DateTime.UtcNow.ToString("O");
        Database.Execute("INSERT INTO Projects(Id, Name, Path, CreatedAt, UpdatedAt) VALUES(@Id, 'VRX', 'C:\\vrx', @Now, @Now)",
            new SqliteParameter("@Id", ProjectA), new SqliteParameter("@Now", now));
        Database.Execute("INSERT INTO Projects(Id, Name, Path, CreatedAt, UpdatedAt) VALUES(@Id, 'VR Tools', 'C:\\vrtools', @Now, @Now)",
            new SqliteParameter("@Id", ProjectB), new SqliteParameter("@Now", now));

        _queue = new DirectorGoalService(Database);
        _director = new VoiceDirectorService(
            _queue,
            _workers,
            NewService,
            (goal, _) => Task.FromResult(($"director/{goal.Id}", $"session-{goal.Id}")));
    }


    private static async Task<string> RunAsync(ITool tool, string args)
    {
        // A fresh context per call: the tools refuse a repeat of the same call within one turn.
        var result = await tool.ExecuteAsync(args, new ToolContext { Messages = new List<Message>() });
        return result.Output;
    }

    private QueueProjectGoalTool QueueProjectGoal() =>
        new(_queue, () => "C:\\work", null, NewService, _director);

    // ── Naming projects and goals ─────────────────────────────────────────

    [Fact]
    public void AProjectIsFoundByNameIgnoringCase_OrByAUniquePartOfIt()
    {
        Assert.Equal(ProjectA, Service.ResolveProject("vrx").Id);
        Assert.Equal(ProjectA, Service.ResolveProject(ProjectA).Id);
        Assert.Equal(ProjectB, Service.ResolveProject("tools").Id);
    }

    [Fact]
    public void AnAmbiguousProjectNameIsRefusedWithBothNames()
    {
        var refused = Assert.Throws<GoalRuleException>(() => Service.ResolveProject("VR"));
        Assert.Contains("VRX", refused.Message);
        Assert.Contains("VR Tools", refused.Message);

        var unknown = Assert.Throws<GoalRuleException>(() => Service.ResolveProject("Yvette"));
        Assert.Contains("VRX", unknown.Message);
    }

    [Fact]
    public void AGoalIsFoundByItsNumber_ItsId_OrWordsFromItsTitle()
    {
        var first = CreateGoal();

        // Goals are numbered in listing order (priority, then creation time).
        Now = Now.AddMinutes(1);
        var second = Service.CreateGoal(Human, new GoalDraft
        {
            Description = "Promote VRX on gaming subreddits",
            Tasks = { new GoalTaskDraft { Description = "Find the subreddits" } }
        });

        Assert.Equal(first.Id, Service.ResolveGoalReference(ProjectA, "1").Id);
        Assert.Equal(second.Id, Service.ResolveGoalReference(ProjectA, "#2").Id);
        Assert.Equal(second.Id, Service.ResolveGoalReference(ProjectA, second.Id).Id);
        Assert.Equal(second.Id, Service.ResolveGoalReference(ProjectA, "subreddits").Id);
        Assert.Throws<GoalRuleException>(() => Service.ResolveGoalReference(ProjectA, "3"));
    }

    [Fact]
    public void AGoalFromAnotherProjectIsNotFound()
    {
        var other = Service.CreateGoal(GoalCaller.ForHuman(ProjectB), new GoalDraft
        {
            Description = "Tidy the tools",
            Tasks = { new GoalTaskDraft { Description = "Delete dead code" } }
        });

        Assert.Throws<GoalRuleException>(() => Service.ResolveGoalReference(ProjectA, other.Id));
    }

    // ── list_project_goals ────────────────────────────────────────────────

    [Fact]
    public async Task ListProjectGoals_ShowsTheProjects_ThenOneProjectsNumberedGoals()
    {
        CreateGoal();
        var tool = new ListProjectGoalsTool(NewService);

        var projects = await RunAsync(tool, "{}");
        Assert.Contains("VRX: 1 open goal(s), 1 active", projects);
        Assert.Contains("VR Tools: no open goals", projects);

        var goals = await RunAsync(tool, "{\"project\":\"vrx\"}");
        Assert.Contains("Project VRX:", goals);
        Assert.Contains("1. Ship the transcript store - Active, 0/3 tasks", goals);
        Assert.Contains("Next: T1 Design the tables", goals);
        Assert.Contains("queue_project_goal", goals);
    }

    [Fact]
    public async Task ListProjectGoals_ExplainsAnUnknownProject_WithoutFailing()
    {
        var output = await RunAsync(new ListProjectGoalsTool(NewService), "{\"project\":\"Yvette\"}");

        Assert.Contains("There is no project called \"Yvette\"", output);
        Assert.DoesNotContain("Error", output);
    }

    // ── Queuing starts the work ───────────────────────────────────────────

    [Fact]
    public async Task QueueProjectGoal_ByNameAndNumber_StartsAWorkerOnTheNextTask()
    {
        var goal = CreateGoal();

        var output = await RunAsync(QueueProjectGoal(), "{\"projectId\":\"VRX\",\"projectGoalId\":\"1\"}");

        Assert.Contains("task T1", output);
        Assert.Contains("A worker has started on it", output);
        var running = (await _queue.ListActiveAsync()).Single();
        Assert.Equal(DirectorGoalStatus.Running, running.Status);
        Assert.Equal(goal.Id, running.ProjectGoalId);
        Assert.Equal(GoalTaskStatus.Doing, Service.GetGoal(Human, goal.Id).Tasks.Single(task => task.ShortId == "T1").Status);

        _workers.ReleaseAll();
    }

    [Fact]
    public async Task QueueGoal_StartsAPlainGoal_UnlessAskedNotTo()
    {
        var tool = new QueueGoalTool(_queue, () => "C:\\work", null, NewService, _director);

        var held = await RunAsync(tool, "{\"title\":\"Check the date\",\"startNow\":false}");
        Assert.Contains("queued, not started", held);
        Assert.Equal(DirectorGoalStatus.Queued, (await _queue.ListActiveAsync()).Single().Status);

        // Asking again for the same goal starts the one already waiting, not a duplicate.
        var again = await RunAsync(tool, "{\"title\":\"Check the date\"}");
        Assert.Contains("Not queued again", again);
        Assert.Contains("A worker has started on it", again);
        Assert.Equal(DirectorGoalStatus.Running, (await _queue.ListActiveAsync()).Single().Status);

        _workers.ReleaseAll();
    }

    [Fact]
    public async Task QueueGoal_WaitsWhenEverySlotIsBusy()
    {
        _director.MaxConcurrentWorkers = 1;
        var tool = new QueueGoalTool(_queue, () => "C:\\work", null, NewService, _director);

        await RunAsync(tool, "{\"title\":\"First job\"}");
        var second = await RunAsync(tool, "{\"title\":\"Second job\"}");

        Assert.Contains("slot(s) are busy, so it starts as soon as one is free", second);
        var active = await _queue.ListActiveAsync();
        Assert.Equal(1, active.Count(goal => goal.Status == DirectorGoalStatus.Running));
        Assert.Equal(1, active.Count(goal => goal.Status == DirectorGoalStatus.Queued));

        _workers.ReleaseAll();
    }

    [Fact]
    public async Task WithoutADirector_TheToolSaysItIsOnlyQueued()
    {
        var tool = new QueueGoalTool(_queue, () => "C:\\work", null, NewService);

        var output = await RunAsync(tool, "{\"title\":\"Check the date\"}");

        Assert.Contains("use start_goal to start it", output);
    }

    [Fact]
    public void TheOperatingRulesTellTheModelToLookBeforeSayingItCannotSee()
    {
        Assert.Contains("list_project_goals", DirectorConversationService.OperatingRules);
        Assert.Contains("queue_project_goal", DirectorConversationService.OperatingRules);
        Assert.Contains("answer_worker", DirectorConversationService.OperatingRules);
        Assert.DoesNotContain("queue_project_goal", DirectorConversationService.SystemPrompt);
    }

    /// <summary>Workers that stay busy until the test lets them go, so a started goal stays Running.</summary>
    private sealed class HeldWorkers : IRemoteConversationService
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseAll() => _release.TrySetResult();

        public Task<RemoteConversationTranscript> SendMessageAsync(string stateId, string displayName, string fallbackWorkingDirectory, string userMessage, CancellationToken cancellationToken = default)
        {
            return SendMessageWithStreamingAsync(stateId, displayName, fallbackWorkingDirectory, userMessage, cancellationToken: cancellationToken);
        }

        public async Task<RemoteConversationTranscript> SendMessageWithStreamingAsync(
            string stateId,
            string displayName,
            string fallbackWorkingDirectory,
            string userMessage,
            Action<string>? onTextDelta = null,
            Action<RemoteConversationStreamEvent>? onStreamEvent = null,
            Func<PermissionRequest, Task>? askPermission = null,
            Func<QuestionRequest, Task<QuestionResponse>>? askQuestion = null,
            string? calendarTaskId = null,
            RawStreamRecorder? rawStreamRecorder = null,
            IReadOnlyList<ChatAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            await _release.Task.WaitAsync(cancellationToken);
            return new RemoteConversationTranscript { StateId = stateId, DisplayName = displayName };
        }

        public void ClearConversation(string stateId)
        {
        }
    }
}
