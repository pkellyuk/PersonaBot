using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;
using Xunit;
using GoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// A Director worker on a project task: the task is claimed when the worker is dispatched,
/// the worker says how it ended, and a run that simply stops is never counted as finished.
/// </summary>
public sealed class GoalDirectorTests : GoalTrackingTestBase
{
    private readonly DirectorGoalService _queue;
    private readonly FakeConversations _conversations = new();
    private readonly VoiceDirectorService _director;

    public GoalDirectorTests()
    {
        _queue = new DirectorGoalService(Database);
        _director = new VoiceDirectorService(
            _queue,
            _conversations,
            NewService,
            (goal, _) => Task.FromResult(($"director/{goal.Id}", $"session-{goal.Id}")));
    }

    private async Task<DirectorGoal> QueueTaskAsync(TrackedGoal goal, string? taskRef = null, bool chain = false)
    {
        var (resolved, task) = Service.ResolveTaskForQueue(ProjectA, goal.Id, taskRef);
        return (await _queue.QueueUniqueActiveAsync(VoiceDirectorService.ForTask(resolved, task, "C:\\work", chain))).Goal;
    }

    private async Task<DirectorGoal> WaitUntilAsync(string directorGoalId, Func<DirectorGoal, bool> settled)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var current = await _queue.GetAsync(directorGoalId);
            if (current != null && settled(current))
            {
                return current;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Director goal {directorGoalId} did not settle: {(await _queue.GetAsync(directorGoalId))?.Status}");
    }

    private static bool NotRunning(DirectorGoal goal) => goal.Status != DirectorGoalStatus.Running;

    /// <summary>Waits for something to become true, so no test depends on how fast the machine is.</summary>
    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The condition the test was waiting for never became true.");
    }

    // ── Claim and dispatch ────────────────────────────────────────────────

    [Fact]
    public async Task Dispatch_ClaimsTheTaskInTheRunsName_AndTellsTheWorkerWhatDoneMeans()
    {
        var goal = CreateGoal(Human, Criterion("All Core tests pass", command: "dotnet test"));
        var queued = await QueueTaskAsync(goal);
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "done", "Designed the five tables.", null);

        var started = await _director.StartGoalAsync(queued.Id);
        Assert.NotNull(started);
        Assert.False(string.IsNullOrWhiteSpace(started!.RunId));

        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal(GoalClaimKind.Worker, task.ClaimKind);
        Assert.Equal($"worker:{queued.Id}:{started.RunId}", task.ClaimedBy);

        await WaitUntilAsync(queued.Id, NotRunning);
        var brief = _conversations.Calls[0].Message;
        Assert.Contains("your task: T1 - Design the tables", brief);
        Assert.Contains("the goal is done when: C1 All Core tests pass", brief);
        Assert.Contains("report_outcome", brief);
        Assert.Equal(goal.Id, Service.GetBinding($"session-{queued.Id}"));
    }

    [Fact]
    public async Task ATaskSomeoneElseHolds_LeavesTheGoalQueued_AndDoesNotStarveTheOneBehindIt()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        var held = await QueueTaskAsync(goal, "T1");
        var free = await QueueTaskAsync(goal, "T3");
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "done", "Docs written.", null);

        var started = await _director.DispatchNextAsync();

        Assert.Equal(free.Id, started?.Id);
        var waiting = await _queue.GetAsync(held.Id);
        Assert.Equal(DirectorGoalStatus.Queued, waiting!.Status);
        Assert.Contains("chat:chat-1", waiting.LastStatus);
        Assert.Equal("chat:chat-1", Service.GetGoal(Human, goal.Id).Tasks[0].ClaimedBy);
    }

    [Fact]
    public void QueueingAGoalFromAnotherProject_IsNotFound_AndAFinishedTaskIsRefused()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Done, evidence: "written");

        Assert.Throws<GoalNotFoundException>(() => Service.ResolveTaskForQueue(ProjectB, goal.Id, null));
        Assert.Throws<GoalRuleException>(() => Service.ResolveTaskForQueue(ProjectA, goal.Id, "T3"));
        Assert.Throws<GoalRuleException>(() => Service.ResolveTaskForQueue(string.Empty, goal.Id, null));
        Assert.Equal("T1", Service.ResolveTaskForQueue(ProjectA, goal.Id, null).Task.ShortId);
    }

    // ── report_outcome ────────────────────────────────────────────────────

    [Fact]
    public async Task ReportedDone_FinishesTheGoalAndTheTaskTogether_AndTouchesNoCriterion()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        var queued = await QueueTaskAsync(goal);
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "done", "Designed the five tables.", null);

        await _director.StartGoalAsync(queued.Id);
        var finished = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Done, finished.Status);
        Assert.Equal("Designed the five tables.", finished.Outcome);
        var tracked = Service.GetGoal(Human, goal.Id);
        Assert.Equal(GoalTaskStatus.Done, tracked.Tasks[0].Status);
        Assert.Equal("Worker", tracked.Tasks[0].EvidenceBy);
        Assert.Null(tracked.Tasks[0].ClaimedBy);
        Assert.Equal(GoalCriterionStatus.Unverified, tracked.Criteria[0].Status);
        Assert.Contains(GoalJournalKinds.Worker, JournalKinds(goal.Id));
        Assert.Single(_conversations.Calls);
    }

    [Fact]
    public async Task ReportedBlocked_ParksTheGoalWithTheQuestion_AndBlocksTheTask()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "blocked", "Two schemas are possible.", "Should deletes cascade?");
        var asked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _director.WorkerBlocked += (_, question) => asked.TrySetResult(question);

        await _director.StartGoalAsync(queued.Id);
        var parked = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Blocked, parked.Status);
        Assert.Equal("Should deletes cascade?", parked.BlockedQuestion);
        Assert.Equal("Should deletes cascade?", await asked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal(GoalTaskStatus.Blocked, task.Status);
        Assert.Equal("Should deletes cascade?", task.BlockedReason);
    }

    [Fact]
    public async Task ReportedFailed_FailsTheGoal_AndBlocksTheTaskWithWhy()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "failed", "The build server is unreachable.", null);

        await _director.StartGoalAsync(queued.Id);
        var failed = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Failed, failed.Status);
        Assert.Contains("unreachable", Service.GetGoal(Human, goal.Id).Tasks[0].BlockedReason);
    }

    [Fact]
    public async Task ARunThatSaysNothing_IsRemindedOnce_ThenParkedAsAQuestion_NeverDone()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        _conversations.LastWords = "I looked around but could not find the schema file.";

        await _director.StartGoalAsync(queued.Id);
        var parked = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal(2, _conversations.Calls.Count);
        Assert.Equal(VoiceDirectorService.ReportReminder, _conversations.Calls[1].Message);
        Assert.Equal(DirectorGoalStatus.Blocked, parked.Status);
        Assert.Equal("Unreported", parked.ReportedOutcome);
        Assert.Contains("stopped without saying whether it finished", parked.BlockedQuestion);
        Assert.Contains("could not find the schema file", parked.BlockedQuestion);
        Assert.Equal(GoalTaskStatus.Blocked, Service.GetGoal(Human, goal.Id).Tasks[0].Status);
    }

    [Fact]
    public async Task ARunThatReportsOnlyWhenReminded_IsBelieved()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        _conversations.OnMessage = call =>
        {
            if (call.Message == VoiceDirectorService.ReportReminder)
            {
                Service.ReportWorkerOutcome(call.SessionId, "done", "Finished; I forgot to say so.", null);
            }
        };

        await _director.StartGoalAsync(queued.Id);
        var finished = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Done, finished.Status);
        Assert.Equal(2, _conversations.Calls.Count);
    }

    [Fact]
    public async Task TheFirstReportStands_TheSameAgainIsAcknowledged_ADifferentOneIsRefused()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        var results = new List<string>();
        _conversations.OnMessage = call =>
        {
            results.Add(Service.ReportWorkerOutcome(call.SessionId, "done", "Done.", null).ToString());
            results.Add(Service.ReportWorkerOutcome(call.SessionId, "done", "Done, again.", null).ToString());
            try
            {
                Service.ReportWorkerOutcome(call.SessionId, "failed", "Actually no.", null);
            }
            catch (GoalRuleException ex)
            {
                results.Add(ex.Message);
            }
        };

        await _director.StartGoalAsync(queued.Id);
        var finished = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal("Recorded", results[0]);
        Assert.Equal("AlreadyRecorded", results[1]);
        Assert.Contains("the first report stands", results[2]);
        Assert.Equal(DirectorGoalStatus.Done, finished.Status);
        Assert.Equal("Done.", finished.Outcome);
    }

    [Fact]
    public async Task AReportFromARunThatNoLongerHoldsItsTask_IsRefused_AndTheTaskIsLeftAlone()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        string? refusal = null;
        _conversations.OnMessage = call =>
        {
            // The human takes the task back while the worker is still going.
            Service.ReleaseClaim(Human, goal.Id, "T1");
            Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
            try
            {
                Service.ReportWorkerOutcome(call.SessionId, "done", "Finished it.", null);
            }
            catch (GoalRuleException ex)
            {
                refusal = ex.Message;
            }
        };

        await _director.StartGoalAsync(queued.Id);
        await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Contains("no longer owns its task", refusal);
        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal(GoalTaskStatus.Doing, task.Status);
        Assert.Equal("chat:chat-1", task.ClaimedBy);
        Assert.Contains(Service.ReadJournal(Human, goal.Id, 100), entry => entry.Kind == GoalJournalKinds.Worker && entry.Content.Contains("refused"));
    }

    [Fact]
    public void ReportOutcome_FromAConversationThatIsNotARunningWorker_IsRefused()
    {
        Assert.Throws<GoalRuleException>(() => Service.ReportWorkerOutcome("chat-1", "done", "Sure.", null));
        Assert.Throws<GoalRuleException>(() => Service.ReportWorkerOutcome("chat-1", "finished", "Sure.", null));
    }

    // ── Cancel, crash, question, answer ───────────────────────────────────

    [Fact]
    public async Task StoppingAWorker_PutsItsTaskBack_ButAReportMadeFirstStillStands()
    {
        var goal = CreateGoal();
        var first = await QueueTaskAsync(goal, "T1");
        _conversations.OnMessageAsync = async (call, token) => await Task.Delay(Timeout.Infinite, token);

        await _director.StartGoalAsync(first.Id);
        await WaitForAsync(() => Task.FromResult(_conversations.Calls.Count >= 1));
        Assert.True(_director.StopGoal(first.Id));
        var cancelled = await WaitUntilAsync(first.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Cancelled, cancelled.Status);
        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal(GoalTaskStatus.Todo, task.Status);
        Assert.Null(task.ClaimedBy);

        var second = await QueueTaskAsync(goal, "T3");
        _conversations.OnMessageAsync = async (call, token) =>
        {
            Service.ReportWorkerOutcome(call.SessionId, "done", "Docs written.", null);
            await Task.Delay(Timeout.Infinite, token);
        };

        await _director.StartGoalAsync(second.Id);
        await WaitForAsync(async () => (await _queue.GetAsync(second.Id))?.HasReportForCurrentRun == true);
        _director.StopGoal(second.Id);
        var kept = await WaitUntilAsync(second.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Done, kept.Status);
        Assert.Equal(GoalTaskStatus.Done, Service.GetGoal(Human, goal.Id).Tasks[2].Status);
    }

    [Fact]
    public async Task AWorkerThatCrashes_FailsTheGoal_AndBlocksItsTask()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        _conversations.OnMessage = _ => throw new InvalidOperationException("provider returned 500");

        await _director.StartGoalAsync(queued.Id);
        var failed = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Failed, failed.Status);
        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal(GoalTaskStatus.Blocked, task.Status);
        Assert.Contains("provider returned 500", task.BlockedReason);
    }

    [Fact]
    public async Task AHumansAnswer_IsClearedOnceTheWorkerShowsLife_EvenIfTheRunThenFails()
    {
        var goal = CreateGoal();
        var queued = await QueueTaskAsync(goal);
        await _queue.RecordAnswerAsync(queued.Id, "Yes, cascade the deletes.");
        _conversations.OnMessage = call =>
        {
            call.SignalActivity();
            throw new InvalidOperationException("provider returned 500");
        };

        await _director.StartGoalAsync(queued.Id);
        var failed = await WaitUntilAsync(queued.Id, NotRunning);

        Assert.Contains("Yes, cascade the deletes.", _conversations.Calls[0].Message);
        Assert.Equal(DirectorGoalStatus.Failed, failed.Status);
        for (var attempt = 0; attempt < 40 && (await _queue.GetAsync(queued.Id))!.PendingAnswer != null; attempt++)
        {
            await Task.Delay(50);
        }

        Assert.Null((await _queue.GetAsync(queued.Id))!.PendingAnswer);
    }

    // ── How many run at once ──────────────────────────────────────────────

    [Fact]
    public async Task RaisingMaxWorkers_StartsAQueuedGoalAtOnce_AndTheLimitIsHeldToOneToTen()
    {
        var goal = CreateGoal();
        _director.MaxConcurrentWorkers = 1;
        _conversations.OnMessageAsync = async (call, token) => await Task.Delay(Timeout.Infinite, token);

        var first = await QueueTaskAsync(goal, "T1");
        var second = await QueueTaskAsync(goal, "T3");
        await _director.DispatchNextAsync();
        await WaitForAsync(() => Task.FromResult(_conversations.Calls.Count >= 1));
        Assert.Null(await _director.DispatchNextAsync());
        Assert.Equal(DirectorGoalStatus.Queued, (await _queue.GetAsync(second.Id))!.Status);

        _director.SetMaxConcurrentWorkers(2);

        await WaitForAsync(async () => (await _queue.GetAsync(second.Id))?.Status == DirectorGoalStatus.Running);
        Assert.Equal(2, _director.RunningCount);

        _director.SetMaxConcurrentWorkers(0);
        Assert.Equal(1, _director.MaxConcurrentWorkers);
        Assert.Equal(2, _director.RunningCount);
        _director.SetMaxConcurrentWorkers(99);
        Assert.Equal(10, _director.MaxConcurrentWorkers);

        _director.StopGoal(first.Id);
        _director.StopGoal(second.Id);
        await WaitUntilAsync(first.Id, NotRunning);
        await WaitUntilAsync(second.Id, NotRunning);
    }

    // ── Working down a plan ───────────────────────────────────────────────

    [Fact]
    public async Task AChainedGoal_QueuesTheNextRunnableTask_WhenItsOwnIsDone_AndStopsAtTheEnd()
    {
        var goal = Service.CreateGoal(Human, new GoalDraft
        {
            Description = "Two steps",
            WorkingFolder = "C:\\work",
            Tasks = { new GoalTaskDraft { Description = "First" }, new GoalTaskDraft { Description = "Second", DependsOn = { "T1" } } }
        });
        _director.MaxConcurrentWorkers = 1;
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "done", "Step finished.", null);

        var first = await QueueTaskAsync(goal, chain: true);
        await _director.StartGoalAsync(first.Id);

        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (Service.GetGoal(Human, goal.Id).Tasks.All(task => task.Status == GoalTaskStatus.Done) && _director.RunningCount == 0)
            {
                break;
            }

            await Task.Delay(50);
        }

        var all = await _queue.ListAsync();
        Assert.Equal(2, all.Count);
        Assert.All(all, item => Assert.Equal(DirectorGoalStatus.Done, item.Status));
        Assert.All(Service.GetGoal(Human, goal.Id).Tasks, task => Assert.Equal(GoalTaskStatus.Done, task.Status));
        Assert.StartsWith("T2:", all.Single(item => item.Id != first.Id).Title);
    }

    // ── Restart ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AfterARestart_InterruptedRunsAreRequeued_TheirTasksFreed_AndAReportedRunEndsAsItSaid()
    {
        var goal = CreateGoal();
        var interrupted = await QueueTaskAsync(goal, "T1");
        var reported = await QueueTaskAsync(goal, "T3");

        Service.DispatchWorkerOnTask(interrupted, "run-a", $"director/{interrupted.Id}", "session-a");
        Service.DispatchWorkerOnTask(reported, "run-b", $"director/{reported.Id}", "session-b");
        Service.ReportWorkerOutcome("session-b", "done", "Docs written before the crash.", null);

        var requeued = await _queue.ReconcileInterruptedAsync();

        Assert.Equal(1, requeued);
        var first = await _queue.GetAsync(interrupted.Id);
        Assert.Equal(DirectorGoalStatus.Queued, first!.Status);
        Assert.Null(first.RunId);
        var second = await _queue.GetAsync(reported.Id);
        Assert.Equal(DirectorGoalStatus.Done, second!.Status);
        Assert.Equal("Docs written before the crash.", second.Outcome);

        var tasks = Service.GetGoal(Human, goal.Id).Tasks;
        Assert.Equal(GoalTaskStatus.Todo, tasks[0].Status);
        Assert.Null(tasks[0].ClaimedBy);
        Assert.Equal(GoalTaskStatus.Done, tasks[2].Status);
    }

    [Fact]
    public async Task AnUnlinkedGoal_StillNeedsAReport_ToCountAsDone()
    {
        var plain = (await _queue.QueueUniqueActiveAsync(new DirectorGoal { Title = "Tidy the logs", WorkingDirectory = "C:\\work" })).Goal;
        _conversations.OnMessage = call => Service.ReportWorkerOutcome(call.SessionId, "done", "Logs tidied.", null);

        await _director.StartGoalAsync(plain.Id);
        var finished = await WaitUntilAsync(plain.Id, NotRunning);

        Assert.Equal(DirectorGoalStatus.Done, finished.Status);
        Assert.Equal("Logs tidied.", finished.Outcome);
    }

    /// <summary>Stands in for the conversation service: each message to a worker is scripted.</summary>
    private sealed class FakeConversations : IRemoteConversationService
    {
        public sealed class Call
        {
            public string StateId { get; init; } = string.Empty;
            public string SessionId { get; init; } = string.Empty;
            public string Message { get; init; } = string.Empty;
            public Action SignalActivity { get; init; } = () => { };
        }

        public List<Call> Calls { get; } = new();
        public Action<Call>? OnMessage { get; set; }
        public Func<Call, CancellationToken, Task>? OnMessageAsync { get; set; }
        public string LastWords { get; set; } = "Understood.";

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
            var call = new Call
            {
                StateId = stateId,
                SessionId = "session-" + stateId.Substring("director/".Length),
                Message = userMessage,
                SignalActivity = () => onTextDelta?.Invoke("…")
            };
            lock (Calls)
            {
                Calls.Add(call);
            }

            OnMessage?.Invoke(call);
            if (OnMessageAsync != null)
            {
                await OnMessageAsync(call, cancellationToken);
            }

            return new RemoteConversationTranscript
            {
                StateId = stateId,
                Messages = { new RemoteConversationTranscriptMessage { Role = "assistant", Content = LastWords } }
            };
        }

        public void ClearConversation(string stateId)
        {
        }
    }
}
