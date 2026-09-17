using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Xunit;
using GoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// The automaton loop has to stop on its own: when the goal is done, when nothing is being
/// recorded, and when its budget is spent - and a model must not be able to talk its way
/// past any of those.
/// </summary>
public sealed class GoalLoopTests : GoalTrackingTestBase
{
    private const string Chat = "chat-1";

    private GoalCaller ChatModel => GoalCaller.ForModel(ProjectA, Chat);

    // ── Starting ──────────────────────────────────────────────────────────

    [Fact]
    public void Start_BindsTheOnlyActiveGoal_AndRefusesWhenThereIsNoneOrSeveral()
    {
        Assert.False(Service.LoopStart(Chat, ProjectA, "C:\\work", startedByHuman: true).Proceed);

        var goal = CreateGoal();
        var started = Service.LoopStart(Chat, ProjectA, "C:\\work", startedByHuman: true);
        Assert.True(started.Proceed);
        Assert.Equal(goal.Id, started.GoalId);
        Assert.Equal(goal.Id, Service.GetBinding(Chat));

        CreateGoal();
        var refused = Service.LoopStart("chat-unbound", ProjectA, "C:\\work", startedByHuman: true);
        Assert.False(refused.Proceed);
        Assert.Contains("2 active goals", refused.StopReason);
    }

    [Fact]
    public void ThePrompt_NamesNoTool_AndAChatWithoutAProjectGetsTheLegacyOne()
    {
        CreateGoal();

        var withGoal = Service.LoopStart(Chat, ProjectA, "C:\\work", true).Prompt!;
        var without = Service.LoopStart("loose", null, "C:\\elsewhere", true).Prompt!;

        Assert.StartsWith("[AUTOMATION]", withGoal);
        Assert.DoesNotContain("goal_", withGoal);
        Assert.Contains("Do not ask the human", withGoal);
        Assert.Equal(GoalTrackingService.LegacyLoopPrompt, without);
    }

    // ── Stopping because the work is over ─────────────────────────────────

    [Fact]
    public void TheLoop_StopsWhenTheGoalIsHandedOver_AndSaysSo()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        var stopped = new List<string>();
        void Record(string session, string reason) => stopped.Add($"{session}|{reason}");
        GoalTrackingService.LoopStopped += Record;
        try
        {
            Service.LoopStart(Chat, ProjectA, "C:\\work", true);
            FinishAllTasks(ChatModel, goal.Id);
            Service.RequestCompletion(ChatModel, goal.Id, "done");

            var after = Service.LoopAfterIteration(Chat, null);

            Assert.False(after.Proceed);
            Assert.Contains("handed over for your review", after.StopReason);
            Assert.False(Service.GetLoop(Chat)!.IsRunning);
            Assert.Contains(stopped, entry => entry.StartsWith(Chat + "|"));
            Assert.All(Service.GetGoal(Human, goal.Id).Tasks, task => Assert.NotEqual(GoalTaskStatus.Blocked, task.Status));
            Assert.False(Service.LoopBeforeIteration(Chat).Proceed);
        }
        finally
        {
            GoalTrackingService.LoopStopped -= Record;
        }
    }

    [Fact]
    public void TheLoop_StopsBeforeATurn_WhenTheGoalWasCompletedOrCancelledMeanwhile()
    {
        var goal = CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);

        Service.SetGoalStatus(Human, goal.Id, GoalStatus.Cancelled);

        var before = Service.LoopBeforeIteration(Chat);
        Assert.False(before.Proceed);
        Assert.False(Service.GetLoop(Chat)!.IsRunning);
    }

    [Fact]
    public void WaitingForTheHumansApproval_IsNotAStall()
    {
        var goal = CreateGoal(Human, Criterion("All 217 tests pass", GoalProofKind.Any));
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);
        FinishAllTasks(ChatModel, goal.Id);
        Service.UpdateCriterion(ChatModel, goal.Id, "C1", "Most tests pass", GoalTrackingService.CheckCommandChange.None, null);
        Service.SetCriterionStatus(ChatModel, goal.Id, "C1", GoalCriterionStatus.Met, "217 pass");

        var after = Service.LoopAfterIteration(Chat, null);

        Assert.False(after.Proceed);
        Assert.Contains("waiting for you to approve", after.StopReason);
        Assert.DoesNotContain(Service.GetGoal(Human, goal.Id).Tasks, task => task.Status == GoalTaskStatus.Blocked);
    }

    // ── Stalls ────────────────────────────────────────────────────────────

    [Fact]
    public void RepeatedNotes_WithUnchangedWork_Stall_AndTheHeldTaskIsBlocked()
    {
        var goal = CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);
        Service.SetTaskStatus(ChatModel, goal.Id, "T1", GoalTaskStatus.Doing);
        Assert.True(Service.LoopAfterIteration(Chat, null).Proceed);

        GoalLoopDecision last = GoalLoopDecision.Go(string.Empty, null);
        for (var turn = 0; turn < 3; turn++)
        {
            Service.AppendJournal(ChatModel, goal.Id, "note", $"Still thinking about it, turn {turn}");
            last = Service.LoopAfterIteration(Chat, null);
        }

        Assert.False(last.Proceed);
        Assert.Contains("no recorded progress in 3 automated turns", last.StopReason);
        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal(GoalTaskStatus.Blocked, task.Status);
        Assert.Contains("no recorded progress", task.BlockedReason);
        Assert.Contains(GoalJournalKinds.Loop, JournalKinds(goal.Id));
    }

    [Fact]
    public void RepeatedGateRefusals_Stall_TheyAreNotProgress()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);

        GoalLoopDecision last = GoalLoopDecision.Go(string.Empty, null);
        for (var turn = 0; turn < 3; turn++)
        {
            Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(ChatModel, goal.Id, "done, honest"));
            last = Service.LoopAfterIteration(Chat, null);
        }

        Assert.False(last.Proceed);
        Assert.Equal(GoalStatus.Active, Service.GetGoal(Human, goal.Id).Status);
    }

    [Fact]
    public void RealProgress_ResetsTheStallCount()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);

        Service.LoopAfterIteration(Chat, null);
        Service.LoopAfterIteration(Chat, null);
        Assert.Equal(2, Service.GetLoop(Chat)!.StalledIterations);

        Service.SetTaskStatus(ChatModel, goal.Id, "T1", GoalTaskStatus.Doing);
        Assert.True(Service.LoopAfterIteration(Chat, null).Proceed);
        Assert.Equal(0, Service.GetLoop(Chat)!.StalledIterations);

        // A criterion becoming met is progress too, though it does not change the work.
        Service.LoopAfterIteration(Chat, null);
        Service.SetCriterionStatus(ChatModel, goal.Id, "C1", GoalCriterionStatus.Met, "ran it");
        Assert.True(Service.LoopAfterIteration(Chat, null).Proceed);
        Assert.Equal(0, Service.GetLoop(Chat)!.StalledIterations);
    }

    [Fact]
    public void ATurnThatErrors_CountsAsNoProgress()
    {
        CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);

        Service.LoopAfterIteration(Chat, "connection refused");
        Service.LoopAfterIteration(Chat, "connection refused");
        var third = Service.LoopAfterIteration(Chat, "connection refused");

        Assert.False(third.Proceed);
        Assert.Equal(3, Service.GetLoop(Chat)!.Iterations);
    }

    // ── Budget ────────────────────────────────────────────────────────────

    [Fact]
    public void TheIterationBudget_StopsTheLoop_SurvivesAModelRestart_AndIsRefilledByTheHuman()
    {
        Database.SetSettingValue(GoalTrackingService.LoopMaxIterationsSetting, "4");
        Database.SetSettingValue(GoalTrackingService.LoopStallLimitSetting, "100");
        CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);

        for (var turn = 0; turn < 4; turn++)
        {
            Assert.True(Service.LoopBeforeIteration(Chat).Proceed);
            Service.LoopAfterIteration(Chat, null);
        }

        var spent = Service.LoopBeforeIteration(Chat);
        Assert.False(spent.Proceed);
        Assert.Contains("budget of 4 turns", spent.StopReason);

        // The model stops and starts its own loop: same budget, still spent.
        Service.LoopStart(Chat, ProjectA, "C:\\work", startedByHuman: false);
        Assert.Equal(4, Service.GetLoop(Chat)!.Iterations);
        Assert.False(Service.LoopBeforeIteration(Chat).Proceed);

        Service.LoopStart(Chat, ProjectA, "C:\\work", startedByHuman: true);
        Assert.Equal(0, Service.GetLoop(Chat)!.Iterations);
        Assert.True(Service.LoopBeforeIteration(Chat).Proceed);
    }

    [Fact]
    public void TheWallClockBudget_IsFinite_AndStopsTheLoop()
    {
        CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);
        Assert.True(Service.LoopBeforeIteration(Chat).Proceed);

        Now = Now.AddHours(4).AddMinutes(1);

        var late = Service.LoopBeforeIteration(Chat);
        Assert.False(late.Proceed);
        Assert.Contains("4 hours", late.StopReason);
    }

    [Fact]
    public void ChoosingAnotherGoal_MovesTheLoopToIt_WithAFreshBudget()
    {
        Database.SetSettingValue(GoalTrackingService.LoopStallLimitSetting, "100");
        var first = CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);
        Service.LoopAfterIteration(Chat, null);
        Service.LoopAfterIteration(Chat, null);

        var second = CreateGoal();
        Service.Bind(ChatModel, Chat, second.Id);

        var next = Service.LoopBeforeIteration(Chat);
        Assert.True(next.Proceed);
        Assert.Equal(second.Id, next.GoalId);
        Assert.Equal(0, Service.GetLoop(Chat)!.Iterations);
        Assert.NotEqual(first.Id, Service.GetLoop(Chat)!.GoalId);
    }

    // ── Per chat, and across a restart ────────────────────────────────────

    [Fact]
    public void Loops_ArePerChat_OneStoppingLeavesTheOtherRunning()
    {
        var goal = CreateGoal();
        Service.LoopStart("chat-a", ProjectA, "C:\\work", true);
        Service.LoopStart("chat-b", ProjectA, "C:\\work", true);

        Service.LoopStop("chat-a", "stopped on request");

        Assert.False(Service.GetLoop("chat-a")!.IsRunning);
        Assert.True(Service.GetLoop("chat-b")!.IsRunning);
        Assert.True(Service.LoopBeforeIteration("chat-b").Proceed);
        Assert.Equal(goal.Id, Service.GetBinding("chat-b"));
    }

    [Fact]
    public void ARestart_MarksEveryLoopStopped_AndNoneIsResumed()
    {
        CreateGoal();
        Service.LoopStart(Chat, ProjectA, "C:\\work", true);

        Assert.Equal(1, NewService().LoopReconcileAtStartup());

        var loop = Service.GetLoop(Chat)!;
        Assert.False(loop.IsRunning);
        Assert.Equal("stopped by restart", loop.LastError);
        Assert.False(Service.LoopBeforeIteration(Chat).Proceed);
    }

    // ── The timing service on top ─────────────────────────────────────────

    [Fact]
    public async Task TheControlService_RunsOneLoopPerChat_EvenInOneDirectory()
    {
        CreateGoal();
        var control = new AutomatonLoopService(NewService);
        var chatA = new ToolContext { SessionId = "chat-a", ProjectId = ProjectA, Directory = "C:\\work" };
        var chatB = new ToolContext { SessionId = "chat-b", ProjectId = ProjectA, Directory = "C:\\work" };
        IAutomatonControlService service = control;

        Assert.True((await service.StartAsync(chatA, startedByHuman: true)).Success);
        Assert.False(service.IsRunningFor(chatB));
        Assert.True((await service.StartAsync(chatB, startedByHuman: true)).Success);
        Assert.False((await service.StartAsync(chatA, startedByHuman: true)).Success);

        var now = DateTimeOffset.UtcNow;
        var turn = service.TryBeginIteration(chatA, now);
        Assert.NotNull(turn);
        Assert.StartsWith("[AUTOMATION]", turn!.Prompt);
        Assert.Null(service.TryBeginIteration(chatA, now));
        Assert.NotNull(service.TryBeginIteration(chatB, now));

        service.CompleteIteration(chatA, now);
        Assert.Null(service.TryBeginIteration(chatA, now.AddSeconds(1)));
        Assert.NotNull(service.TryBeginIteration(chatA, now.AddSeconds(6)));

        Assert.True((await service.StopAsync(chatA)).Success);
        Assert.False(service.IsRunningFor(chatA));
        Assert.True(service.IsRunningFor(chatB));
    }

    [Fact]
    public async Task TheControlService_ReportsWhyItStopped_AndRefusesToStartWithNothingToDo()
    {
        var control = new AutomatonLoopService(NewService);
        IAutomatonControlService service = control;
        var chat = new ToolContext { SessionId = Chat, ProjectId = ProjectA, Directory = "C:\\work" };

        var refused = await service.StartAsync(chat, startedByHuman: true);
        Assert.False(refused.Success);
        Assert.Contains("no active goal", refused.Message);

        var goal = CreateGoal();
        Assert.True((await service.StartAsync(chat, startedByHuman: true)).Success);
        Service.SetGoalStatus(Human, goal.Id, GoalStatus.Cancelled);

        Assert.Null(service.TryBeginIteration(chat, DateTimeOffset.UtcNow));
        Assert.False(service.IsRunningFor(chat));
        Assert.False(string.IsNullOrWhiteSpace(service.GetStatus().StopReason));
    }

    [Fact]
    public async Task TheDirectoryForm_StillWorks_ForCallersWrittenBeforeLoopsWerePerChat()
    {
        CreateGoal();
        IAutomatonControlService service = new AutomatonLoopService(NewService);
        var chat = new ToolContext { SessionId = Chat, ProjectId = ProjectA, Directory = "C:\\work" };

        Assert.True((await service.StartAsync(chat)).Success);
        Assert.Equal(TimeSpan.Zero, service.GetDelayUntilNextIteration("C:\\work", DateTimeOffset.UtcNow));
        Assert.NotNull(service.TryBeginIteration("c:\\WORK", DateTimeOffset.UtcNow));
        service.CompleteIteration(DateTimeOffset.UtcNow);
        Assert.True(service.GetStatus().IsRunning);
        Assert.True((await service.StopAsync()).Success);
        Assert.False(service.GetStatus().IsRunning);
    }
}
