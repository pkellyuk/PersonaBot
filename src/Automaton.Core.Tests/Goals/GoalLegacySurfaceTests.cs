using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Tools;
using Xunit;
using CoreGoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Core.Tests.Goals;

[CollectionDefinition("goal-tool-services", DisableParallelization = true)]
public sealed class GoalToolServicesCollection
{
}

/// <summary>
/// The surfaces written before the goals update - the list-shaped GoalStore the desktop and
/// the CLI use, and the four tools - must keep doing what their callers expect while no
/// longer being able to lose data, cross a project, or step round the gate.
/// </summary>
[Collection("goal-tool-services")]
public sealed class GoalLegacySurfaceTests : GoalTrackingTestBase
{
    public GoalLegacySurfaceTests()
    {
        GoalToolServices.UseFactory(NewService);
    }

    public override void Dispose()
    {
        GoalToolServices.UseFactory(null);
        base.Dispose();
    }

    private GoalStore Store()
    {
        return new GoalStore(ProjectA, null, NewService());
    }

    private static ToolContext Chat(string? projectId, string sessionId = "chat-1", Func<PermissionRequest, Task>? ask = null)
    {
        return new ToolContext { ProjectId = projectId, SessionId = sessionId, AskPermissionCallback = ask };
    }

    private static string Args(object value)
    {
        return JsonSerializer.Serialize(value);
    }

    // ── GoalStore ─────────────────────────────────────────────────────────

    [Fact]
    public async Task AGoalCreatedByAnotherWriter_SurvivesASave()
    {
        var store = Store();
        var loaded = await store.LoadGoalsAsync();

        var elsewhere = CreateGoal();
        loaded.Add(new ProjectGoal { Description = "Mine", WorkingFolder = "C:\\work", Status = GoalStatus.Active });
        await store.SaveGoalsAsync(loaded);

        var all = Service.ListGoals(Human).Select(header => header.Goal.Description).ToList();
        Assert.Contains("Ship the transcript store", all);
        Assert.Contains("Mine", all);
        Assert.NotNull(Service.GetGoal(Human, elsewhere.Id));
    }

    [Fact]
    public async Task RemovingALoadedGoalFromTheList_DeletesIt_AsTheCliExpects()
    {
        var goal = CreateGoal();
        var store = Store();
        var loaded = await store.LoadGoalsAsync();

        Assert.Equal(1, loaded.RemoveAll(item => item.Id == goal.Id));
        await store.SaveGoalsAsync(loaded);

        Assert.Throws<GoalNotFoundException>(() => Service.GetGoal(Human, goal.Id));
    }

    [Fact]
    public async Task Load_FlattensTasksAndCriteriaIntoTheOldLists_AndCarriesTheDetail()
    {
        CreateGoal(Human, Criterion("It works", GoalProofKind.Any));

        var loaded = (await Store().LoadGoalsAsync()).Single();

        Assert.Equal(new[] { "Design the tables", "Write the store", "Write the docs" }, loaded.Plan);
        Assert.Equal(new[] { "It works" }, loaded.SuccessCriteria);
        Assert.Empty(loaded.Milestones);
        Assert.Equal(3, loaded.Tasks.Count);
        Assert.Equal(3, loaded.TasksTotal);
        Assert.Equal(DateTimeKind.Utc, loaded.CreatedAt.Kind);
    }

    [Fact]
    public async Task CompletingThroughTheLegacySave_HitsTheGate()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        var store = Store();
        var loaded = await store.LoadGoalsAsync();
        loaded.Single().Status = GoalStatus.Completed;

        var refused = await Assert.ThrowsAsync<GoalGateRefusedException>(() => store.SaveGoalsAsync(loaded));

        Assert.Contains("T1", refused.Message);
        Assert.Equal(CoreGoalStatus.Active, Service.GetGoal(Human, goal.Id).Status);
    }

    [Fact]
    public async Task CompletingAFinishedGoalThroughTheLegacySave_IsTheHumansReview()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        FinishAllTasks(Model, goal.Id);
        var store = Store();
        var loaded = await store.LoadGoalsAsync();
        loaded.Single().Status = GoalStatus.Completed;

        await store.SaveGoalsAsync(loaded);

        var completed = Service.GetGoal(Human, goal.Id);
        Assert.Equal(CoreGoalStatus.Completed, completed.Status);
        Assert.Equal(GoalProofSource.Human, completed.Criteria[0].MetBy);
    }

    [Fact]
    public async Task AStaleSave_MergesUnrelatedChanges_AndRejectsARealConflict()
    {
        var goal = CreateGoal();
        var store = Store();
        var loaded = await store.LoadGoalsAsync();

        // Someone else makes progress and changes the folder while the editor is open.
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.UpdateGoalFields(Human, goal.Id, new GoalFieldChanges { WorkingFolder = "D:\\moved" });

        loaded.Single().Description = "Ship the transcript store, with docs";
        await store.SaveGoalsAsync(loaded);

        var merged = Service.GetGoal(Human, goal.Id);
        Assert.Equal("Ship the transcript store, with docs", merged.Description);
        Assert.Equal("D:\\moved", merged.WorkingFolder);
        Assert.Equal(GoalTaskStatus.Doing, merged.Tasks[0].Status);

        var second = Store();
        var again = await second.LoadGoalsAsync();
        Service.UpdateGoalFields(Human, goal.Id, new GoalFieldChanges { Description = "Changed elsewhere" });
        again.Single().Description = "Changed here";

        var conflict = await Assert.ThrowsAsync<GoalConflictException>(() => second.SaveGoalsAsync(again));
        Assert.Contains("description", conflict.Message);
        Assert.Equal("Changed elsewhere", Service.GetGoal(Human, goal.Id).Description);
    }

    [Fact]
    public async Task EditingThePlanAsAList_KeepsTheProgressOfStepsThatDidNotChange()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Done, evidence: "designed");
        var store = Store();
        var loaded = await store.LoadGoalsAsync();

        loaded.Single().Plan = new List<string> { "Design the tables", "Write the store", "Write the changelog" };
        await store.SaveGoalsAsync(loaded);

        var tasks = Service.GetGoal(Human, goal.Id).Tasks;
        Assert.Equal(new[] { "T1", "T2", "T4" }, tasks.Select(task => task.ShortId));
        Assert.Equal(GoalTaskStatus.Done, tasks[0].Status);
        Assert.Equal("Write the changelog", tasks[2].Description);
    }

    // ── The four tools ────────────────────────────────────────────────────

    [Fact]
    public async Task SetGoals_TurnsMilestonesAndPlanIntoTasks_AndAnswersInBoundedText()
    {
        var result = await new SetGoalsTool().ExecuteAsync(Args(new
        {
            projectId = ProjectA,
            description = "Add a date filter to search",
            workingFolder = "C:\\work",
            successCriteria = new[] { "Dialog looks right" },
            milestones = new object[]
            {
                new { id = "m1", description = "Query", criteria = new[] { "range predicate" } },
                new { id = "m2", description = "Dialog", dependsOn = new[] { "m1" } }
            },
            plan = new[] { "Write docs" }
        }), Chat(ProjectA));

        Assert.Equal("Goal created", result.Title);
        Assert.DoesNotContain("{", result.Output);
        Assert.Contains("T2 Todo - Dialog | after T1", result.Output);
        Assert.Contains("human, at final review", result.Output);
        Assert.True(result.Output.Length <= 6000);

        var goal = Service.ListGoals(Human).Single().Goal;
        Assert.Equal(3, goal.Tasks.Count);
        Assert.Equal(GoalAuthor.Model, goal.Criteria[0].Author);
    }

    [Fact]
    public async Task GetGoals_ListsHeadersOnly_UntilAGoalIsNamed()
    {
        var goal = CreateGoal();

        var list = await new GetGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA }), Chat(ProjectA));
        var one = await new GetGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id }), Chat(ProjectA));

        Assert.Contains(goal.Id, list.Output);
        Assert.DoesNotContain("Design the tables", list.Output);
        Assert.Contains("Design the tables", one.Output);
        Assert.Null(Service.GetBinding("chat-1"));
    }

    [Fact]
    public async Task GetGoals_AcceptsTheBacklogFilter()
    {
        Service.CreateGoal(Human, new GoalDraft { Description = "Later", Status = CoreGoalStatus.Backlog });

        var result = await new GetGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, status = "backlog" }), Chat(ProjectA));

        Assert.Contains("Later", result.Output);
    }

    [Fact]
    public async Task UpdateGoals_Completed_IsRefusedWithWhatIsOutstanding_ThenHandsOver()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        var tool = new UpdateGoalsTool();

        var refused = await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, status = "completed" }), Chat(ProjectA));
        Assert.Equal("Refused", refused.Title);
        Assert.Contains("- T1 is Todo", refused.Output);

        FinishAllTasks(Model, goal.Id);
        var handed = await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, status = "completed" }), Chat(ProjectA));

        Assert.Contains("Handed to the human for review", handed.Output);
        Assert.Contains("do not ask", handed.Output);
        Assert.Equal(CoreGoalStatus.AwaitingReview, Service.GetGoal(Human, goal.Id).Status);
    }

    [Fact]
    public async Task UpdateGoals_ReplacesThePlanOnlyBeforeAnyProgress_AndNamesNoToolTheChatLacks()
    {
        var goal = CreateGoal();
        var tool = new UpdateGoalsTool();

        var replaced = await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, plan = new[] { "One", "Two" } }), Chat(ProjectA));
        Assert.Contains("Task list replaced: 2", replaced.Output);

        Service.SetTaskStatus(Model, goal.Id, "T4", GoalTaskStatus.Doing);
        var refused = await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, plan = new[] { "Start again" } }), Chat(ProjectA));

        Assert.Equal("Refused", refused.Title);
        Assert.DoesNotContain("goal_task", refused.Output);
        Assert.Equal(2, Service.GetGoal(Human, goal.Id).Tasks.Count);
    }

    [Fact]
    public async Task UpdateGoals_CannotSetAwaitingReview()
    {
        var goal = CreateGoal();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new UpdateGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, status = "awaitingreview" }), Chat(ProjectA)));
    }

    // ── The project boundary, through the tools ───────────────────────────

    [Fact]
    public async Task AProjectChat_CannotReachAnotherProjectsGoal_EvenByNamingItsProject()
    {
        var goal = CreateGoal();
        var intruder = Chat(ProjectB, "chat-b");

        var read = await new GetGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id }), intruder);
        Assert.Equal("No goals found", read.Title);
        Assert.DoesNotContain("Design the tables", read.Output);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UpdateGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, description = "Hijacked" }), intruder));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DeleteGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id }), intruder));

        Assert.Equal("Ship the transcript store", Service.GetGoal(Human, goal.Id).Description);
    }

    [Fact]
    public async Task AProjectlessChat_ReadsFreely_IsAskedOnceBeforeChanging_AndTheGrantIsItsOwn()
    {
        var goal = CreateGoal();
        var asked = new List<string>();
        Task Ask(PermissionRequest request)
        {
            asked.Add($"{request.Permission}:{request.Patterns.Single()}");
            return Task.CompletedTask;
        }

        await new GetGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id }), Chat(null, "loose-1", Ask));
        Assert.Empty(asked);

        var tool = new UpdateGoalsTool();
        await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, description = "First change" }), Chat(null, "loose-1", Ask));
        await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, description = "Second change" }), Chat(null, "loose-1", Ask));
        Assert.Equal(new[] { $"goals_cross_project:{ProjectA}" }, asked);

        await tool.ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, description = "Another chat" }), Chat(null, "loose-2", Ask));
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task AProjectlessChat_ThatIsRefusedPermission_ChangesNothing()
    {
        var goal = CreateGoal();
        Task Deny(PermissionRequest request) => throw new UnauthorizedAccessException("no");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new UpdateGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, description = "Nope" }), Chat(null, "loose-1", Deny)));

        Assert.Equal("Ship the transcript store", Service.GetGoal(Human, goal.Id).Description);
        Assert.False(Service.HasProjectGrant("loose-1", ProjectA));
    }
}
