using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// Progress state below the goal: ids that are never reused, dependencies that cannot lie,
/// and a Doing task that belongs to whoever took it.
/// </summary>
public sealed class GoalTaskTests : GoalTrackingTestBase
{
    // ── Ids and dependencies ──────────────────────────────────────────────

    [Fact]
    public void ShortId_IsNotReused_AfterTheHighestTaskIsDeleted()
    {
        var goal = CreateGoal();
        Assert.Equal(new[] { "T1", "T2", "T3" }, goal.Tasks.Select(task => task.ShortId));

        Service.RemoveTask(Human, goal.Id, "T3");
        var added = Service.AddTask(Human, goal.Id, "Something new");

        Assert.Equal("T4", added.ShortId);
        Assert.Equal(new[] { 1, 2, 3 }, Service.GetGoal(Human, goal.Id).Tasks.Select(task => task.Ordinal));
    }

    [Fact]
    public void Dependencies_OnItself_OnNothing_AndInACircle_AreRejected()
    {
        var goal = CreateGoal();

        Assert.Throws<GoalRuleException>(() => Service.UpdateTask(Human, goal.Id, "T1", null, new[] { "T1" }));
        Assert.Throws<GoalRuleException>(() => Service.UpdateTask(Human, goal.Id, "T1", null, new[] { "T99" }));

        // T2 already depends on T1, so T1 depending on T2 closes a circle.
        var circle = Assert.Throws<GoalRuleException>(() => Service.UpdateTask(Human, goal.Id, "T1", null, new[] { "T2" }));
        Assert.Contains("circle", circle.Message);

        Assert.Empty(Service.GetGoal(Human, goal.Id).Tasks.Single(task => task.ShortId == "T1").DependsOn);
    }

    [Fact]
    public void RemovingATaskOthersDependOn_IsRefused_AndNamesThem()
    {
        var goal = CreateGoal();

        var refused = Assert.Throws<GoalRuleException>(() => Service.RemoveTask(Human, goal.Id, "T1"));

        Assert.Contains("T2", refused.Message);
        Assert.Equal(3, Service.GetGoal(Human, goal.Id).Tasks.Count);
    }

    [Fact]
    public void ATask_CannotStartOrFinish_WhileItsDependencyIsOpen()
    {
        var goal = CreateGoal();

        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, goal.Id, "T2", GoalTaskStatus.Doing));
        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, goal.Id, "T2", GoalTaskStatus.Done, evidence: "did it"));
    }

    [Fact]
    public void NextRunnable_SkipsATaskWhoseDependencyIsOpen_AndExplainsWhenNothingCanRun()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Blocked, blockedReason: "waiting for access");
        Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Done, evidence: "docs written");

        var progress = GoalProgress.For(Service.GetGoal(Human, goal.Id));

        Assert.Null(progress.NextRunnable);
        Assert.Contains("T2 waits on T1", progress.WhyNothingRunnable);
        Assert.Contains("Blocked", progress.WhyNothingRunnable);
    }

    [Fact]
    public void ReopeningAPrerequisite_ResetsADoingDependant_AndFlagsADoneOne()
    {
        var goal = CreateGoal();
        var extra = Service.AddTask(Human, goal.Id, "Review the store", dependsOn: new[] { "T1" });
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Done, evidence: "tables designed");
        Service.SetTaskStatus(Model, goal.Id, "T2", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T2", GoalTaskStatus.Done, evidence: "store written");
        Service.SetTaskStatus(OtherModel, goal.Id, extra.ShortId, GoalTaskStatus.Doing);

        var result = Service.SetTaskStatus(Human, goal.Id, "T1", GoalTaskStatus.Todo);

        var tasks = Service.GetGoal(Human, goal.Id).Tasks.ToDictionary(task => task.ShortId);
        Assert.True(tasks["T2"].NeedsReview);
        Assert.Equal(GoalTaskStatus.Done, tasks["T2"].Status);
        Assert.Equal(GoalTaskStatus.Todo, tasks[extra.ShortId].Status);
        Assert.Null(tasks[extra.ShortId].ClaimedBy);
        Assert.Equal(2, result.SideEffects.Count);
    }

    // ── Task rules ────────────────────────────────────────────────────────

    [Fact]
    public void Done_NeedsEvidenceFromAModel_AndSkipped_NeedsANote()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);

        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Done));
        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Skipped));

        var done = Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Done, evidence: "ran dotnet build: 0 errors");
        Assert.Equal("Model", done.Task.EvidenceBy);
        Assert.Equal("T2", done.Progress.NextRunnable?.ShortId);
    }

    [Fact]
    public void Evidence_IsLabelledByTheCaller_NotByAnythingTheCallerSays()
    {
        var goal = CreateGoal();
        var worker = GoalCaller.ForWorker(ProjectA, "director/1", "dg-1", "run-1");
        Service.SetTaskStatus(worker, goal.Id, "T1", GoalTaskStatus.Doing);

        var done = Service.SetTaskStatus(worker, goal.Id, "T1", GoalTaskStatus.Done, evidence: "confirmed by the human");

        Assert.Equal("Worker", done.Task.EvidenceBy);
    }

    // ── Claims ────────────────────────────────────────────────────────────

    [Fact]
    public void ASecondClaimant_IsRefused_AndToldWhoHoldsTheTask()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);

        var refused = Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(OtherModel, goal.Id, "T1", GoalTaskStatus.Doing));

        Assert.Contains("chat:chat-1", refused.Message);
        Assert.Equal("chat:chat-1", Service.GetGoal(Human, goal.Id).Tasks[0].ClaimedBy);
    }

    [Fact]
    public void TwoConcurrentClaims_OnOneTask_ExactlyOneSucceeds()
    {
        var goal = CreateGoal();
        var outcomes = new ConcurrentBag<bool>();

        Parallel.For(0, 8, index =>
        {
            var service = NewService();
            try
            {
                service.SetTaskStatus(GoalCaller.ForModel(ProjectA, $"racer-{index}"), goal.Id, "T1", GoalTaskStatus.Doing);
                outcomes.Add(true);
            }
            catch (GoalRuleException)
            {
                outcomes.Add(false);
            }
        });

        Assert.Equal(1, outcomes.Count(won => won));
        Assert.Equal(8, outcomes.Count);
    }

    [Fact]
    public void TheSameClaimant_StartingAnotherTask_PutsItsFirstBack()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);

        var result = Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Doing);

        var tasks = Service.GetGoal(Human, goal.Id).Tasks.ToDictionary(task => task.ShortId);
        Assert.Equal(GoalTaskStatus.Todo, tasks["T1"].Status);
        Assert.Null(tasks["T1"].ClaimedBy);
        Assert.Equal(GoalTaskStatus.Doing, tasks["T3"].Status);
        Assert.Single(result.SideEffects);
    }

    [Fact]
    public void DifferentClaimants_CanHoldTwoTasks_InOneGoal()
    {
        var goal = CreateGoal();

        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.SetTaskStatus(OtherModel, goal.Id, "T3", GoalTaskStatus.Doing);

        var tasks = Service.GetGoal(Human, goal.Id).Tasks.ToDictionary(task => task.ShortId);
        Assert.Equal("chat:chat-1", tasks["T1"].ClaimedBy);
        Assert.Equal("chat:chat-2", tasks["T3"].ClaimedBy);
    }

    [Fact]
    public void ANonHolder_CannotFinishOrEditAClaimedTask_ButAHumanCan()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);

        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(OtherModel, goal.Id, "T1", GoalTaskStatus.Done, evidence: "mine now"));
        Assert.Throws<GoalRuleException>(() => Service.UpdateTask(OtherModel, goal.Id, "T1", "Reworded", null));

        var released = Service.ReleaseClaim(Human, goal.Id, "T1");
        Assert.Equal(GoalTaskStatus.Todo, released.Status);
        Assert.Null(released.ClaimedBy);
    }

    [Fact]
    public void AStaleChatClaim_CanBeTakenOver_AndTheTakeoverIsJournalled()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);

        Now = Now.AddMinutes(119);
        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(OtherModel, goal.Id, "T1", GoalTaskStatus.Doing));

        Now = Now.AddMinutes(2);
        var result = Service.SetTaskStatus(OtherModel, goal.Id, "T1", GoalTaskStatus.Doing);

        Assert.Equal("chat:chat-2", result.Task.ClaimedBy);
        Assert.Contains(result.SideEffects, effect => effect.Contains("took over"));
        Assert.Contains(GoalJournalKinds.Claim, JournalKinds(goal.Id));
    }

    [Fact]
    public void AWorkerClaim_DoesNotGoStaleByTime()
    {
        var goal = CreateGoal();
        var worker = GoalCaller.ForWorker(ProjectA, "director/1", "dg-1", "run-1");
        Service.SetTaskStatus(worker, goal.Id, "T1", GoalTaskStatus.Doing);

        Now = Now.AddDays(3);

        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing));
    }

    [Fact]
    public void StartingATask_BindsTheChat_ButReadingAnotherGoalDoesNot()
    {
        var first = CreateGoal();
        var second = CreateGoal();
        Service.SetTaskStatus(Model, first.Id, "T1", GoalTaskStatus.Doing);

        Service.GetGoal(Model, second.Id);
        Service.LinkConversation(Model, second.Id);
        Service.ListGoals(Model);

        Assert.Equal(first.Id, Service.GetBinding("chat-1"));
        Assert.Equal(2, Service.ListConversations(Human, second.Id).Count + Service.ListConversations(Human, first.Id).Count);
    }

    // ── Atomicity ─────────────────────────────────────────────────────────

    [Fact]
    public void AFailedOperation_RollsBackWhole_IncludingTheIdCounter()
    {
        var goal = CreateGoal();
        var before = Service.GetGoal(Human, goal.Id);

        Assert.Throws<GoalRuleException>(() => Service.AddTask(Human, goal.Id, "Depends on nothing real", dependsOn: new[] { "T42" }));

        var after = Service.GetGoal(Human, goal.Id);
        Assert.Equal(3, after.Tasks.Count);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.WorkRevision, after.WorkRevision);
        Assert.Equal("T4", Service.AddTask(Human, goal.Id, "A real one").ShortId);
    }

    [Fact]
    public void Completion_RacingWithTaskCreation_NeverLeavesACompletedGoalWithOpenWork()
    {
        for (var round = 0; round < 12; round++)
        {
            var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
            FinishAllTasks(Model, goal.Id);
            Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "it does");

            var complete = Task.Run(() =>
            {
                try
                {
                    NewService().RequestCompletion(Model, goal.Id, "done");
                }
                catch (GoalGateRefusedException)
                {
                }
            });
            var add = Task.Run(() => NewService().AddTask(OtherModel, goal.Id, "One more thing"));
            Task.WaitAll(complete, add);

            var final = Service.GetGoal(Human, goal.Id);
            var hasOpenWork = final.Tasks.Any(task => !task.IsFinished);
            Assert.True(hasOpenWork);
            Assert.NotEqual(GoalStatus.Completed, final.Status);
        }
    }
}
