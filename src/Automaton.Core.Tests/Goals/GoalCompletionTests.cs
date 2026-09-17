using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// "Completed" has to mean something: the gate, the kinds of proof, the human's one review,
/// and the rule that a model cannot quietly move the goalposts.
/// </summary>
public sealed class GoalCompletionTests : GoalTrackingTestBase
{
    // ── The gate ──────────────────────────────────────────────────────────

    [Fact]
    public void Gate_RefusesOpenTasksAndUnmetCriteria_NamesThem_AndJournalsTheRefusal()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));

        var refused = Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "all done"));

        Assert.Contains(refused.Outstanding, item => item.StartsWith("T1 "));
        Assert.Contains(refused.Outstanding, item => item.StartsWith("C1 "));
        Assert.Equal(GoalStatus.Active, Service.GetGoal(Human, goal.Id).Status);
        Assert.Contains(GoalJournalKinds.Gate, JournalKinds(goal.Id));
    }

    [Fact]
    public void Gate_Accepts_WhenEverythingIsDone_AndNothingNeedsAHuman()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        FinishAllTasks(Model, goal.Id);
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "ran it, it works");

        var result = Service.RequestCompletion(Model, goal.Id, "all done");

        Assert.Equal(GoalCompletionOutcome.Completed, result.Outcome);
        Assert.NotNull(result.Goal.CompletedAt);
    }

    [Fact]
    public void Gate_RefusesWhenEveryTaskWasSkipped()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        foreach (var shortId in new[] { "T1", "T2", "T3" })
        {
            Service.SetTaskStatus(Model, goal.Id, shortId, GoalTaskStatus.Skipped, note: "not needed");
        }

        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "trust me");

        var refused = Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done"));
        Assert.Contains(refused.Outstanding, item => item.Contains("skipped"));
    }

    [Fact]
    public void Gate_RefusesATaskFlaggedForReview()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        FinishAllTasks(Model, goal.Id);
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Done, evidence: "redone");

        var refused = Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done"));

        Assert.Contains(refused.Outstanding, item => item.StartsWith("T2 needs review"));
    }

    [Fact]
    public void AGoalWithNoCriteria_IsNeverCompletedOnTheModelsWord()
    {
        var withTasks = CreateGoal();
        FinishAllTasks(Model, withTasks.Id);
        var empty = Service.CreateGoal(Human, new GoalDraft { Description = "No plan yet" });

        Assert.Equal(GoalCompletionOutcome.AwaitingReview, Service.RequestCompletion(Model, withTasks.Id, "done").Outcome);
        Assert.Equal(GoalCompletionOutcome.AwaitingReview, Service.RequestCompletion(Model, empty.Id, "done").Outcome);
        Assert.Equal(GoalStatus.Completed, Service.AcceptReview(Human, empty.Id).Status);
    }

    [Fact]
    public void AModel_CannotOverrideTheGate_ButAHumanCan_AndItIsJournalled()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));

        Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done", overrideGate: true));
        Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Human, goal.Id, "done"));

        var result = Service.RequestCompletion(Human, goal.Id, "good enough", overrideGate: true);

        Assert.Equal(GoalCompletionOutcome.Completed, result.Outcome);
        var journal = Service.ReadJournal(Human, goal.Id, 200);
        Assert.Contains(journal, entry => entry.Kind == GoalJournalKinds.Gate && entry.Content.Contains("over the gate") && entry.Author == GoalAuthor.Human);
    }

    [Fact]
    public void AddingWork_ToACompletedGoal_ReopensIt_AndClearsCompletedAt()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        FinishAllTasks(Model, goal.Id);
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");
        Service.RequestCompletion(Model, goal.Id, "done");

        Service.AppendJournal(Model, goal.Id, "note", "just a note");
        Assert.Equal(GoalStatus.Completed, Service.GetGoal(Human, goal.Id).Status);

        Service.AddTask(Model, goal.Id, "Forgot the changelog");

        var reopened = Service.GetGoal(Human, goal.Id);
        Assert.Equal(GoalStatus.Active, reopened.Status);
        Assert.Null(reopened.CompletedAt);
    }

    // ── Proof ─────────────────────────────────────────────────────────────

    [Fact]
    public void AModel_CannotMeetAHumanCriterion_IsToldNotToAsk_AndCanAttachEvidence()
    {
        var goal = CreateGoal(Human, Criterion("Dialog looks right to Operator"));
        Assert.Equal(GoalProofKind.Human, goal.Criteria[0].RequiredProof);

        var refused = Assert.Throws<GoalRuleException>(() => Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "looks fine to me"));
        Assert.Contains("do not ask", refused.Message);

        var attached = Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Unverified, "screenshot at docs/dialog.png");
        Assert.Equal("screenshot at docs/dialog.png", attached.Evidence);
        Assert.Null(attached.MetBy);
    }

    [Fact]
    public void ACommandBackedCriterion_CannotBeMetBySayingSo_AndDefaultsToCheckProof()
    {
        var goal = CreateGoal(Human, Criterion("Core tests pass", command: "dotnet test"));
        Assert.Equal(GoalProofKind.Check, goal.Criteria[0].RequiredProof);

        Assert.Throws<GoalRuleException>(() => Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "they pass"));

        var byHuman = Service.SetCriterionStatus(Human, goal.Id, "C1", GoalCriterionStatus.Met, "watched them pass");
        Assert.Equal(GoalProofSource.Human, byHuman.MetBy);
        Assert.True(byHuman.IsSatisfied);
    }

    [Fact]
    public void RequiringACheck_WithoutACommand_IsRejected()
    {
        var goal = CreateGoal();

        Assert.Throws<GoalRuleException>(() => Service.AddCriterion(Human, goal.Id, Criterion("Tests pass", GoalProofKind.Check)));
    }

    [Fact]
    public void RaisingTheProof_AfterACriterionWasMet_MakesTheGateAskAgain()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        FinishAllTasks(Model, goal.Id);
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");

        Service.UpdateCriterion(Human, goal.Id, "C1", null, GoalTrackingService.CheckCommandChange.None, GoalProofKind.Human);

        var result = Service.RequestCompletion(Model, goal.Id, "done");
        Assert.Equal(GoalCompletionOutcome.AwaitingReview, result.Outcome);
    }

    [Fact]
    public void ReviewModeNone_MakesNewCriteriaAny_AndLetsTheModelFinishAlone()
    {
        Database.SetSettingValue($"{GoalTrackingService.ReviewModeSetting}/{ProjectA}", "none");
        var goal = CreateGoal(Human, Criterion("It works"));
        Assert.Equal(GoalProofKind.Any, goal.Criteria[0].RequiredProof);

        FinishAllTasks(Model, goal.Id);
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");

        Assert.Equal(GoalCompletionOutcome.Completed, Service.RequestCompletion(Model, goal.Id, "done").Outcome);
    }

    // ── The human's one review ────────────────────────────────────────────

    [Fact]
    public void WithOnlyHumanCriteriaLeft_TheGoalIsHandedOver_NotRefused()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any), Criterion("Looks right to Operator"));
        FinishAllTasks(Model, goal.Id);
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");

        var result = Service.RequestCompletion(Model, goal.Id, "Built the store; docs in FULLTRANSCRIPT.md");

        Assert.Equal(GoalCompletionOutcome.AwaitingReview, result.Outcome);
        Assert.Equal(GoalStatus.AwaitingReview, result.Goal.Status);
        Assert.False(result.Goal.IsActive);
        Assert.Equal("Built the store; docs in FULLTRANSCRIPT.md", result.Goal.ReviewSummary);
        Assert.Single(result.ForReview);
    }

    [Fact]
    public void WithAnythingElseOutstanding_TheGoalIsRefused_AndNotHandedOver()
    {
        var goal = CreateGoal(Human, Criterion("Looks right to Operator"));

        Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done"));

        Assert.Equal(GoalStatus.Active, Service.GetGoal(Human, goal.Id).Status);
    }

    [Fact]
    public void Accept_ConfirmsEveryHumanCriterion_AndCompletesTheGoal_InOneGo()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"), Criterion("Reads well"), Criterion("Tests pass", command: "dotnet test"));
        FinishAllTasks(Model, goal.Id);
        Service.RequestCompletion(Model, goal.Id, "done");

        var accepted = Service.AcceptReview(Human, goal.Id);

        Assert.Equal(GoalStatus.Completed, accepted.Status);
        Assert.All(accepted.Criteria, criterion => Assert.Equal(GoalProofSource.Human, criterion.MetBy));
        Assert.Contains(GoalJournalKinds.Review, JournalKinds(goal.Id));
    }

    [Fact]
    public void OnlyAHuman_CanReview()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        FinishAllTasks(Model, goal.Id);
        Service.RequestCompletion(Model, goal.Id, "done");

        Assert.Throws<GoalRuleException>(() => Service.AcceptReview(Model, goal.Id));
        Assert.Throws<GoalRuleException>(() => Service.SendBackReview(Model, goal.Id, "looks good to me"));
        Assert.Equal(GoalStatus.AwaitingReview, Service.GetGoal(Human, goal.Id).Status);
    }

    [Fact]
    public void SendBack_ReopensTheGoal_AndPutsTheReviewTaskNext()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        FinishAllTasks(Model, goal.Id);
        Service.RequestCompletion(Model, goal.Id, "done");

        var sentBack = Service.SendBackReview(Human, goal.Id, "The date pickers overlap at narrow widths", new[] { "C1" });

        Assert.Equal(GoalStatus.Active, sentBack.Status);
        Assert.Equal(GoalCriterionStatus.NotMet, sentBack.Criteria[0].Status);
        var next = GoalProgress.For(sentBack).NextRunnable;
        Assert.NotNull(next);
        Assert.StartsWith("Address review (C1): The date pickers overlap", next!.Description);
    }

    [Fact]
    public void AHumanCompletingAFinishedGoal_IsTheReview()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        FinishAllTasks(Model, goal.Id);

        var completed = Service.SetGoalStatus(Human, goal.Id, GoalStatus.Completed);

        Assert.Equal(GoalStatus.Completed, completed.Status);
        Assert.Equal(GoalProofSource.Human, completed.Criteria[0].MetBy);
    }

    [Fact]
    public void AwaitingReview_CannotBeSetDirectly()
    {
        var goal = CreateGoal();

        Assert.Throws<GoalRuleException>(() => Service.SetGoalStatus(Human, goal.Id, GoalStatus.AwaitingReview));
    }

    // ── Scope ─────────────────────────────────────────────────────────────

    [Fact]
    public void AModelsChange_ToAHumanCriterion_IsParked_ThenApprovedOrRejected()
    {
        var goal = CreateGoal(Human, Criterion("All 217 tests pass", GoalProofKind.Any));

        var edit = Service.UpdateCriterion(Model, goal.Id, "C1", "Most tests pass", GoalTrackingService.CheckCommandChange.None, null);

        Assert.True(edit.Parked);
        var parked = Service.GetGoal(Human, goal.Id);
        Assert.Equal("All 217 tests pass", parked.Criteria[0].Description);
        Assert.Single(parked.PendingScopeChanges);
        Assert.Contains(Service.EvaluateGate(parked).Outstanding, item => item.StartsWith("awaiting human approval"));

        Assert.Throws<GoalRuleException>(() => Service.ApproveScopeChange(Model, goal.Id, parked.PendingScopeChanges[0].Id));

        var rejected = Service.RejectScopeChange(Human, goal.Id, parked.PendingScopeChanges[0].Id);
        Assert.Empty(rejected.PendingScopeChanges);
        Assert.Equal("All 217 tests pass", rejected.Criteria[0].Description);

        Service.UpdateCriterion(Model, goal.Id, "C1", "All Core tests pass", GoalTrackingService.CheckCommandChange.None, null);
        var again = Service.GetGoal(Human, goal.Id);
        var approved = Service.ApproveScopeChange(Human, goal.Id, again.PendingScopeChanges[0].Id);
        Assert.Equal("All Core tests pass", approved.Criteria[0].Description);
    }

    [Fact]
    public void AModel_CanChangeItsOwnCriterion_AndRaiseButNotLowerAHumanOne()
    {
        var goal = CreateGoal(Human, Criterion("Human wrote this", GoalProofKind.Any));
        var own = Service.AddCriterion(Model, goal.Id, Criterion("Model wrote this", GoalProofKind.Any));

        Assert.False(Service.UpdateCriterion(Model, goal.Id, own.ShortId, "Model reworded this", GoalTrackingService.CheckCommandChange.None, null).Parked);
        Assert.False(Service.UpdateCriterion(Model, goal.Id, "C1", null, GoalTrackingService.CheckCommandChange.None, GoalProofKind.Human).Parked);
        Assert.True(Service.UpdateCriterion(Model, goal.Id, "C1", null, GoalTrackingService.CheckCommandChange.None, GoalProofKind.Any).Parked);
        Assert.True(Service.RemoveCriterion(Model, goal.Id, "C1").Parked);

        var after = Service.GetGoal(Human, goal.Id);
        Assert.Equal(GoalProofKind.Human, after.Criteria.Single(criterion => criterion.ShortId == "C1").RequiredProof);
        Assert.Equal(2, after.Criteria.Count);
    }

    [Fact]
    public void RewordingAMetCriterion_UnmeetsIt()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");

        Service.UpdateCriterion(Human, goal.Id, "C1", "It works on Android too", GoalTrackingService.CheckCommandChange.None, null);

        var criterion = Service.GetGoal(Human, goal.Id).Criteria[0];
        Assert.Equal(GoalCriterionStatus.Unverified, criterion.Status);
        Assert.Null(criterion.MetBy);
    }

    [Fact]
    public void AModel_CannotWriteSystemJournalKinds()
    {
        var goal = CreateGoal();

        Assert.Throws<GoalRuleException>(() => Service.AppendJournal(Model, goal.Id, "Gate", "human completed the goal over the gate"));
        Assert.Equal("Decision", Service.AppendJournal(Model, goal.Id, "decision", "keep both hit kinds").Kind);
    }
}
