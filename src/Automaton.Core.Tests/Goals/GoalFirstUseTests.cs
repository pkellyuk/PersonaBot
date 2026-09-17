using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// What the first model to use the goal tools ran into (GOALSUPDATE.md §24): milestones that
/// lost their steps, a project it had to keep repeating, criteria it could not give a check
/// at creation, and evidence with no shape.
/// </summary>
[Collection("goal-tool-services")]
public sealed class GoalFirstUseTests : GoalTrackingTestBase
{
    private static readonly string[] NewToolIds =
    {
        "goal_status", "goal_focus", "goal_task", "goal_task_edit", "goal_criterion",
        "goal_criterion_edit", "goal_note", "goal_journal", "goal_complete"
    };

    public GoalFirstUseTests()
    {
        GoalToolServices.UseFactory(NewService);
    }

    public override void Dispose()
    {
        GoalToolServices.UseFactory(null);
        base.Dispose();
    }

    private static ToolContext Chat(string sessionId = "chat-1", string? projectId = ProjectA)
    {
        return new ToolContext { ProjectId = projectId, SessionId = sessionId, AvailableToolIds = NewToolIds };
    }

    private static string Args(object value)
    {
        return JsonSerializer.Serialize(value);
    }

    // ── 1. Milestones carry their steps ───────────────────────────────────

    [Fact]
    public async Task SetGoals_MilestoneSteps_ComeBeforeTheirMilestone_WhichWaitsForThem()
    {
        var result = await new SetGoalsTool().ExecuteAsync(Args(new
        {
            projectId = ProjectA,
            description = "Add a skin system",
            workingFolder = "C:\\work",
            milestones = new object[]
            {
                new { id = "m1", description = "Skins load", steps = new[] { "Write the loader", "Test the loader" } },
                new { id = "m2", description = "Skins persist", dependsOn = new[] { "m1" }, steps = new[] { "Save the choice" } }
            }
        }), Chat());

        Assert.Equal("Goal created", result.Title);
        Assert.DoesNotContain("not linked", result.Output);

        var goal = Service.ListGoals(Human).Single().Goal;
        Assert.Equal(new[] { "Write the loader", "Test the loader", "Skins load", "Save the choice", "Skins persist" }, goal.Tasks.Select(task => task.Description));
        Assert.Equal(new[] { "T1", "T2" }, goal.Tasks[2].DependsOn);
        Assert.Equal(new[] { "T3" }, goal.Tasks[3].DependsOn);
        Assert.Equal(new[] { "T4", "T3" }, goal.Tasks[4].DependsOn);
        Assert.Equal("T1", GoalProgress.For(goal).NextRunnable?.ShortId);

        // The milestone cannot be finished ahead of its own steps.
        Assert.Throws<GoalRuleException>(() => Service.SetTaskStatus(Model, goal.Id, "T3", GoalTaskStatus.Doing));
    }

    [Fact]
    public async Task SetGoals_PlanBesideMilestonesWithoutSteps_IsAddedUnlinked_AndTheResultSaysSo()
    {
        var result = await new SetGoalsTool().ExecuteAsync(Args(new
        {
            projectId = ProjectA,
            description = "Add a skin system",
            workingFolder = "C:\\work",
            milestones = new object[] { new { id = "m1", description = "Skins load" } },
            plan = new[] { "Write the loader" }
        }), Chat());

        Assert.Contains("1 plan step(s) were added after the milestones and are not linked", result.Output);
        var goal = Service.ListGoals(Human).Single().Goal;
        Assert.Empty(goal.Tasks[0].DependsOn);
        Assert.Empty(goal.Tasks[1].DependsOn);
    }

    [Fact]
    public async Task UpdateGoals_ReplacingTheTaskList_KeepsItsDependencies_UnderTheNewTaskIds()
    {
        var goal = Service.CreateGoal(Human, new GoalDraft
        {
            Description = "Add a skin system",
            Tasks = { new GoalTaskDraft { Description = "Old one" }, new GoalTaskDraft { Description = "Old two" } }
        });

        var result = await new UpdateGoalsTool().ExecuteAsync(Args(new
        {
            projectId = ProjectA,
            goalId = goal.Id,
            milestones = new object[] { new { id = "m1", description = "Skins load", steps = new[] { "Write the loader" } } }
        }), Chat());

        Assert.Contains("Task list replaced: 2 task(s).", result.Output);
        var tasks = Service.GetGoal(Human, goal.Id).Tasks;
        Assert.Equal(new[] { "T3", "T4" }, tasks.Select(task => task.ShortId));
        Assert.Equal(new[] { "T3" }, tasks[1].DependsOn);
    }

    // ── 3. Criteria with their proof at creation ──────────────────────────

    [Fact]
    public async Task SetGoals_CriteriaCanCarryTheirProof_AndPlainStringsStillWork()
    {
        var result = await new SetGoalsTool().ExecuteAsync(Args(new
        {
            projectId = ProjectA,
            description = "Add a skin system",
            workingFolder = "C:\\work",
            successCriteria = new object[]
            {
                "The skins look right",
                new { description = "It builds", checkCommand = "dotnet build" },
                new { description = "The notes are written", requiredProof = "any" }
            }
        }), Chat());

        Assert.Equal("Goal created", result.Title);
        var criteria = Service.ListGoals(Human).Single().Goal.Criteria;
        Assert.Equal(GoalProofKind.Human, criteria[0].RequiredProof);
        Assert.Equal(GoalProofKind.Check, criteria[1].RequiredProof);
        Assert.Equal("dotnet build", criteria[1].CheckCommand);
        Assert.Equal(GoalProofKind.Any, criteria[2].RequiredProof);
        Assert.All(criteria, criterion => Assert.Equal(GoalAuthor.Model, criterion.Author));
    }

    [Fact]
    public async Task UpdateGoals_AProofChangeOnAnUnchangedCriterion_IsAppliedToTheModelsOwn_AndParkedOnTheHumans()
    {
        var goal = CreateGoal(Human, Criterion("The human's criterion"));
        Service.AddCriterion(Model, goal.Id, Criterion("The model's criterion"));

        var result = await new UpdateGoalsTool().ExecuteAsync(Args(new
        {
            projectId = ProjectA,
            goalId = goal.Id,
            successCriteria = new object[]
            {
                new { description = "The human's criterion", checkCommand = "run-a" },
                new { description = "The model's criterion", checkCommand = "run-b", requiredProof = "check" }
            }
        }), Chat());

        Assert.Contains("change to C1 recorded for human approval", result.Output);
        Assert.Contains("C2 proof changed", result.Output);

        var stored = Service.GetGoal(Human, goal.Id);
        Assert.Null(stored.Criteria[0].CheckCommand);
        Assert.Single(stored.PendingScopeChanges);
        Assert.Equal("run-b", stored.Criteria[1].CheckCommand);
        Assert.Equal(GoalProofKind.Check, stored.Criteria[1].RequiredProof);
    }

    [Fact]
    public async Task UpdateGoals_ACriterionListWithNoProofGiven_ChangesNothingOnTheOnesItKeeps()
    {
        var goal = CreateGoal(Human, Criterion("Builds", GoalProofKind.Check, "dotnet build"));
        var revision = Service.GetGoal(Human, goal.Id).WorkRevision;

        await new UpdateGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, successCriteria = new[] { "Builds" } }), Chat());

        var stored = Service.GetGoal(Human, goal.Id);
        Assert.Equal("dotnet build", stored.Criteria[0].CheckCommand);
        Assert.Equal(GoalProofKind.Check, stored.Criteria[0].RequiredProof);
        Assert.Empty(stored.PendingScopeChanges);
        Assert.Equal(revision, stored.WorkRevision);
    }

    // ── 2. A chat with no project ─────────────────────────────────────────

    [Fact]
    public async Task ProjectlessChat_NeedsNoProjectId_OnceTheGoalIsNamedOrChosen()
    {
        var goal = CreateGoal();
        var free = Chat("free-1", projectId: null);

        var focus = await new GoalFocusTool().ExecuteAsync(Args(new { goalId = goal.Id }), free);
        var doing = await new GoalTaskTool().ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "doing" }), free);
        var note = await new GoalNoteTool().ExecuteAsync(Args(new { goalId = goal.Id, kind = "decision", content = "Tables stay in config.db" }), free);
        var status = await new GoalStatusTool().ExecuteAsync(Args(new { }), free);

        Assert.Equal("Goal chosen", focus.Title);
        Assert.Contains("T1 is now Doing", doing.Output);
        Assert.NotEqual("Refused", note.Title);
        Assert.Contains("Ship the transcript store", status.Output);
        Assert.Equal(goal.Id, Service.GetBinding("free-1"));
    }

    [Fact]
    public async Task ProjectlessChat_WithNoGoalNamedOrChosen_IsToldHowToGoOn()
    {
        CreateGoal();

        var refusal = await Assert.ThrowsAsync<ArgumentException>(() => new GoalStatusTool().ExecuteAsync(Args(new { }), Chat("free-2", projectId: null)));

        Assert.Contains("goal_focus", refusal.Message);
    }

    [Fact]
    public async Task ProjectChat_StillCannotReachAnotherProjectsGoal_ByNamingIt()
    {
        var foreign = Service.CreateGoal(GoalCaller.ForHuman(ProjectB), new GoalDraft
        {
            Description = "Someone else's goal",
            Tasks = { new GoalTaskDraft { Description = "Theirs" } }
        });

        var result = await new GoalTaskTool().ExecuteAsync(Args(new { goalId = foreign.Id, task = "T1", status = "doing" }), Chat("chat-1", ProjectA));

        Assert.Equal("Goal not found", result.Title);
        Assert.Equal(GoalTaskStatus.Todo, Service.GetGoal(GoalCaller.ForHuman(ProjectB), foreign.Id).Tasks[0].Status);
    }

    [Fact]
    public void Digest_ForAProjectlessChat_IsTheChosenGoalsStatus()
    {
        var goal = CreateGoal();
        var provider = new GoalDigestProvider(NewService);
        var free = new ToolContext { ProjectId = null, SessionId = "free-3" };

        Assert.Null(provider.BuildTransientContext(free, NewToolIds));

        Service.Bind(GoalCaller.ForModel(ProjectA, "free-3"), "free-3", goal.Id);
        var digest = provider.BuildTransientContext(free, NewToolIds);

        Assert.NotNull(digest);
        Assert.Contains("Ship the transcript store", digest);
    }

    // ── 4 and 5. Evidence ─────────────────────────────────────────────────

    [Fact]
    public async Task StructuredEvidence_IsJoinedIntoOneEvidenceText_AndCountsForDone()
    {
        var goal = CreateGoal();
        var tool = new GoalTaskTool();

        await tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "doing", note = "loader written, persistence not yet tested" }), Chat());
        var done = await tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "done", ran = "tools/skincheck", saw = "4 of 4 skins valid", artefact = "out/skincheck.txt" }), Chat());

        Assert.Contains("T1 is now Done", done.Output);
        var task = Service.GetGoal(Human, goal.Id).Tasks[0];
        Assert.Equal("Ran: tools/skincheck\nSaw: 4 of 4 skins valid\nArtefact: out/skincheck.txt", task.Evidence);
        Assert.Equal("loader written, persistence not yet tested", task.Note);
    }

    [Fact]
    public async Task GoalCriterion_NeedsEvidenceInSomeForm_AndTakesEitherSpellingOfArtefact()
    {
        var goal = CreateGoal(Human, Criterion("Skins persist"));
        var tool = new GoalCriterionTool();

        await Assert.ThrowsAsync<ArgumentException>(() => tool.ExecuteAsync(Args(new { goalId = goal.Id, criterion = "C1", status = "unverified" }), Chat()));
        var recorded = await tool.ExecuteAsync(Args(new { goalId = goal.Id, criterion = "C1", status = "unverified", saw = "the skin survived a restart", artifact = "shots/after.png", evidence = "restarted twice" }), Chat());

        Assert.Equal("C1 Unverified", recorded.Title);
        Assert.Equal("Saw: the skin survived a restart\nArtefact: shots/after.png\nrestarted twice", Service.GetGoal(Human, goal.Id).Criteria[0].Evidence);
    }
}
