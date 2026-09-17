using System;
using System.Linq;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// Migration from the legacy list columns, the project boundary, and the concurrency token.
/// </summary>
public sealed class GoalStorageTests : GoalTrackingTestBase
{
    // ── Migration ─────────────────────────────────────────────────────────

    [Fact]
    public void Migration_TurnsMilestonesPlanAndCriteria_IntoTasksAndCriteria()
    {
        var goalId = InsertLegacyGoal(
            ProjectA,
            plan: "[\"Write the code\",\"Write the docs\"]",
            milestones: "[{\"id\":\"m1\",\"description\":\"Design\",\"criteria\":[\"schema agreed\"],\"dependsOn\":[]},{\"id\":\"m2\",\"description\":\"Build\",\"criteria\":[],\"dependsOn\":[\"m1\",\"ghost\"]}]",
            criteria: "[\"All tests pass\"]");

        Assert.Equal(1, Service.MigratePending());

        var goal = Service.GetGoal(Human, goalId);
        Assert.Equal(GoalTrackingService.CurrentMigrationVersion, goal.MigrationVersion);
        Assert.Equal(new[] { "T1", "T2", "T3", "T4" }, goal.Tasks.Select(task => task.ShortId));
        Assert.Contains("- schema agreed", goal.Tasks[0].Description);
        Assert.Equal(new[] { "T1" }, goal.Tasks[1].DependsOn);
        Assert.Equal("Write the code", goal.Tasks[2].Description);
        Assert.Single(goal.Criteria);
        Assert.Equal(GoalProofKind.Human, goal.Criteria[0].RequiredProof);
        Assert.Equal(GoalAuthor.Human, goal.Criteria[0].Author);

        var journal = Service.ReadJournal(Human, goalId, 50);
        Assert.Contains(journal, entry => entry.Kind == GoalJournalKinds.Migration && entry.Content.Contains("ghost"));
    }

    [Fact]
    public void Migration_CoversCriteriaOnlyAndEmptyGoals()
    {
        var criteriaOnly = InsertLegacyGoal(ProjectA, criteria: "[\"It works\"]");
        var empty = InsertLegacyGoal(ProjectA);

        Assert.Equal(2, Service.MigratePending());

        Assert.Single(Service.GetGoal(Human, criteriaOnly).Criteria);
        Assert.Empty(Service.GetGoal(Human, criteriaOnly).Tasks);
        Assert.Equal(1, Service.GetGoal(Human, empty).MigrationVersion);
    }

    [Fact]
    public void Migration_OfACompletedGoal_MarksEverythingDone()
    {
        var goalId = InsertLegacyGoal(ProjectA, plan: "[\"Did it\"]", criteria: "[\"It worked\"]", status: GoalStatus.Completed);

        Service.MigratePending();

        var goal = Service.GetGoal(Human, goalId);
        Assert.All(goal.Tasks, task => Assert.Equal(GoalTaskStatus.Done, task.Status));
        Assert.All(goal.Criteria, criterion => Assert.True(criterion.IsSatisfied));
        Assert.Empty(Service.EvaluateGate(goal).Outstanding);
    }

    [Fact]
    public void Migration_RunTwice_ChangesNothing()
    {
        var goalId = InsertLegacyGoal(ProjectA, plan: "[\"One\",\"Two\"]");
        Service.MigratePending();
        var first = Service.GetGoal(Human, goalId);

        Assert.Equal(0, Service.MigratePending());
        Assert.Equal(0, NewService().MigratePending());

        var second = Service.GetGoal(Human, goalId);
        Assert.Equal(first.Revision, second.Revision);
        Assert.Equal(2, second.Tasks.Count);
    }

    [Fact]
    public void DeletingEveryMigratedTask_DoesNotBringTheLegacyPlanBack()
    {
        var goalId = InsertLegacyGoal(ProjectA, plan: "[\"One\",\"Two\"]");
        Service.MigratePending();
        Service.RemoveTask(Human, goalId, "T1");
        Service.RemoveTask(Human, goalId, "T2");

        NewService().MigratePending();

        Assert.Empty(Service.GetGoal(Human, goalId).Tasks);
        Assert.Equal("T3", Service.AddTask(Human, goalId, "Fresh").ShortId);
    }

    [Fact]
    public void MalformedJson_LeavesThatGoalAtVersionZero_AndOthersStillMigrate()
    {
        var broken = InsertLegacyGoal(ProjectA, plan: "{not json");
        var fine = InsertLegacyGoal(ProjectA, plan: "[\"One\"]");

        Assert.Equal(1, Service.MigratePending());

        Assert.Equal(0, Service.GetGoal(Human, broken).MigrationVersion);
        Assert.Empty(Service.GetGoal(Human, broken).Tasks);
        Assert.Single(Service.GetGoal(Human, fine).Tasks);
        Assert.Contains(broken, Service.GoalsThatCouldNotMigrate);

        // Repaired, and retried at the next start.
        Database.Execute("UPDATE Goals SET Plan = '[\"Mended\"]' WHERE Id = @Id", new SqliteParameter("@Id", broken));
        Service.ResetMigrationFailures();
        NewService();
        Assert.Equal("Mended", Service.GetGoal(Human, broken).Tasks.Single().Description);
    }

    [Fact]
    public void AGoalWrittenByOldCode_IsMigratedTheNextTimeTheServiceIsBuilt()
    {
        var goalId = InsertLegacyGoal(ProjectA, plan: "[\"From an old build\"]");

        var goal = NewService().GetGoal(Human, goalId);

        Assert.Single(goal.Tasks);
    }

    // ── Project boundary ──────────────────────────────────────────────────

    [Fact]
    public void AGoalInAnotherProject_IsNotFound_ForEveryKindOfAccess()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        var stranger = GoalCaller.ForModel(ProjectB, "chat-b");
        var strangerHuman = GoalCaller.ForHuman(ProjectB);
        var before = Service.GetGoal(Human, goal.Id);

        Assert.Throws<GoalNotFoundException>(() => Service.GetGoal(stranger, goal.Id));
        Assert.Throws<GoalNotFoundException>(() => Service.SetTaskStatus(stranger, goal.Id, "T1", GoalTaskStatus.Doing));
        Assert.Throws<GoalNotFoundException>(() => Service.AddTask(stranger, goal.Id, "Sneaky"));
        Assert.Throws<GoalNotFoundException>(() => Service.SetCriterionStatus(strangerHuman, goal.Id, "C1", GoalCriterionStatus.Met, "sure"));
        Assert.Throws<GoalNotFoundException>(() => Service.RequestCompletion(strangerHuman, goal.Id, "done", overrideGate: true));
        Assert.Throws<GoalNotFoundException>(() => Service.AppendJournal(stranger, goal.Id, "note", "hello"));
        Assert.Throws<GoalNotFoundException>(() => Service.ReadJournal(stranger, goal.Id));
        Assert.Throws<GoalNotFoundException>(() => Service.Bind(stranger, "chat-b", goal.Id));
        Assert.Throws<GoalNotFoundException>(() => Service.LinkConversation(stranger, goal.Id));
        Assert.Throws<GoalNotFoundException>(() => Service.DeleteGoal(strangerHuman, goal.Id));
        Assert.Empty(Service.ListGoals(stranger));

        var after = Service.GetGoal(Human, goal.Id);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Null(Service.GetBinding("chat-b"));
    }

    [Fact]
    public void NotFound_ReadsTheSame_WhetherTheGoalExistsElsewhereOrNotAtAll()
    {
        var goal = CreateGoal();
        var stranger = GoalCaller.ForModel(ProjectB, "chat-b");

        var foreign = Assert.Throws<GoalNotFoundException>(() => Service.GetGoal(stranger, goal.Id));
        var missing = Assert.Throws<GoalNotFoundException>(() => Service.GetGoal(stranger, "no-such-goal"));

        Assert.Equal(foreign.Message.Replace(goal.Id, "X"), missing.Message.Replace("no-such-goal", "X"));
    }

    [Fact]
    public void ATaskGuid_FromAnotherGoal_DoesNotResolve()
    {
        var first = CreateGoal();
        var second = CreateGoal();
        var foreignTaskId = second.Tasks[0].Id;

        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, first.Id, foreignTaskId, GoalTaskStatus.Doing));
        Assert.Equal(GoalTaskStatus.Todo, Service.GetGoal(Human, second.Id).Tasks[0].Status);
    }

    [Fact]
    public void ModelAndHumanCallers_MustNameAProject()
    {
        Assert.Throws<ArgumentException>(() => GoalCaller.ForModel(" ", "chat"));
        Assert.Throws<ArgumentException>(() => GoalCaller.ForHuman(string.Empty));
    }

    [Fact]
    public void ACrossProjectGrant_BelongsToOneChat()
    {
        Assert.False(Service.HasProjectGrant("chat-1", ProjectB));

        Service.RecordProjectGrant("chat-1", ProjectB);

        Assert.True(Service.HasProjectGrant("chat-1", ProjectB));
        Assert.False(Service.HasProjectGrant("chat-2", ProjectB));
        Assert.False(Service.HasProjectGrant("chat-1", ProjectA));
    }

    // ── Revisions and timestamps ──────────────────────────────────────────

    [Fact]
    public void AnExpectedRevision_ThatHasMovedOn_IsAConflict_NotAnOverwrite()
    {
        var goal = CreateGoal();
        Service.AddTask(Model, goal.Id, "Someone else got in first");

        Assert.Throws<GoalConflictException>(() =>
            Service.UpdateGoalFields(Human, goal.Id, new GoalFieldChanges { Description = "Stale edit" }, goal.Revision));

        Assert.Equal("Ship the transcript store", Service.GetGoal(Human, goal.Id).Description);
    }

    [Fact]
    public void WorkRevision_MovesWithTheWork_AndNotWithNotesOrCriterionStatus()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        var start = Service.GetGoal(Human, goal.Id).WorkRevision;

        Service.AppendJournal(Model, goal.Id, "note", "thinking");
        Service.SetCriterionStatus(Model, goal.Id, "C1", GoalCriterionStatus.Met, "works");
        Assert.Throws<GoalGateRefusedException>(() => Service.RequestCompletion(Model, goal.Id, "done"));
        Assert.Equal(start, Service.GetGoal(Human, goal.Id).WorkRevision);

        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Assert.Equal(start + 1, Service.GetGoal(Human, goal.Id).WorkRevision);

        Service.UpdateGoalFields(Human, goal.Id, new GoalFieldChanges { WorkingFolder = "D:\\elsewhere" });
        Assert.Equal(start + 2, Service.GetGoal(Human, goal.Id).WorkRevision);
    }

    [Fact]
    public void Timestamps_RoundTripAsUtc()
    {
        var goal = CreateGoal();

        var loaded = Service.GetGoal(Human, goal.Id);

        Assert.Equal(DateTimeKind.Utc, loaded.CreatedAt.Kind);
        Assert.Equal(Now, loaded.CreatedAt);
        Assert.Equal(Now, loaded.Tasks[0].CreatedAt);
    }

    [Fact]
    public void DeletingAGoal_TakesItsTasksCriteriaAndJournalWithIt()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));

        Service.DeleteGoal(Human, goal.Id);

        Assert.Throws<GoalNotFoundException>(() => Service.GetGoal(Human, goal.Id));
        foreach (var table in new[] { "GoalTasks", "GoalCriteria", "GoalJournal" })
        {
            Assert.Empty(Database.Query($"SELECT 1 FROM {table} WHERE GoalId = @Id", new SqliteParameter("@Id", goal.Id)));
        }
    }
}
