using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Automaton.Tools.Tools;
using Xunit;
using GoalStatus = Automaton.Core.Models.GoalStatus;

namespace Automaton.Core.Tests.Goals;

/// <summary>
/// The tracking tools as a model meets them: small answers, every task reachable, refusals it
/// can act on, and nothing that lets it claim to be the human.
/// </summary>
[Collection("goal-tool-services")]
public sealed class GoalTrackingToolTests : GoalTrackingTestBase
{
    private static readonly string[] NewToolIds =
    {
        "goal_status", "goal_focus", "goal_task", "goal_task_edit", "goal_criterion",
        "goal_criterion_edit", "goal_note", "goal_journal", "goal_complete"
    };

    public GoalTrackingToolTests()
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

    [Fact]
    public async Task GoalTask_RecordsProgress_BindsTheChat_AndSaysWhatIsNext()
    {
        var goal = CreateGoal();

        var doing = await new GoalTaskTool().ExecuteAsync(Args(new { goalId = goal.Id, task = "t1", status = "doing" }), Chat());
        var done = await new GoalTaskTool().ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "done", evidence = "ran the migration: 5 tables created" }), Chat());

        Assert.Contains("T1 is now Doing", doing.Output);
        Assert.Contains("T1 is now Done. Progress: 1/3 tasks", done.Output);
        Assert.Contains("Next runnable: T2 - Write the store", done.Output);
        Assert.Equal(goal.Id, Service.GetBinding("chat-1"));
        Assert.True(done.Output.Length < 400);
    }

    [Fact]
    public async Task GoalTask_Refusals_AreOrdinaryResults_TheModelCanActOn()
    {
        var goal = CreateGoal();
        var tool = new GoalTaskTool();

        var noEvidence = await tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "done" }), Chat());
        var tooEarly = await tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T2", status = "doing" }), Chat());
        await tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "doing" }), Chat("chat-2"));
        var held = await tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "doing" }), Chat("chat-1"));

        Assert.Equal("Refused", noEvidence.Title);
        Assert.Contains("without evidence", noEvidence.Output);
        Assert.Contains("until T1 (Todo) is done", tooEarly.Output);
        Assert.Contains("chat:chat-2", held.Output);
        await Assert.ThrowsAsync<ArgumentException>(() => tool.ExecuteAsync(Args(new { goalId = goal.Id, task = "T1", status = "finished" }), Chat()));
    }

    [Fact]
    public async Task GoalStatus_IsReadOnly_AndASixtyTaskGoalIsFullyReachable_OpenWorkFirst()
    {
        var goal = Service.CreateGoal(Human, new GoalDraft
        {
            Description = "A long plan",
            Tasks = Enumerable.Range(1, 60).Select(index => new GoalTaskDraft { Description = $"Step number {index}" }).ToList()
        });
        var other = CreateGoal();
        Service.Bind(Model, "chat-1", other.Id);
        foreach (var shortId in new[] { "T1", "T2" })
        {
            Service.SetTaskStatus(OtherModel, goal.Id, shortId, GoalTaskStatus.Doing);
            Service.SetTaskStatus(OtherModel, goal.Id, shortId, GoalTaskStatus.Done, evidence: "done");
        }

        var tool = new GoalStatusTool();
        var first = await tool.ExecuteAsync(Args(new { goalId = goal.Id }), Chat());
        var second = await tool.ExecuteAsync(Args(new { goalId = goal.Id, offset = 41 }), Chat());

        Assert.Contains("tasks 1-40 of 60, open ones first", first.Output);
        Assert.Contains("+20 more - call goal_status with goalId and offset=41", first.Output);
        Assert.True(first.Output.IndexOf("T3 Todo", StringComparison.Ordinal) < first.Output.IndexOf("T42 Todo", StringComparison.Ordinal));
        Assert.DoesNotContain("T1 Done", first.Output);
        Assert.Contains("T1 Done", second.Output);
        Assert.Contains("T60 Todo", second.Output);
        Assert.True(first.Output.Length <= 6000);

        var seen = Enumerable.Range(1, 60).Count(index => first.Output.Contains($"T{index} ") || second.Output.Contains($"T{index} "));
        Assert.Equal(60, seen);
        Assert.Equal(other.Id, Service.GetBinding("chat-1"));
    }

    [Fact]
    public async Task GoalStatus_WithNoGoalId_IsTheDigest_AndWithAnItem_ShowsItInFull()
    {
        var goal = CreateGoal();
        var evidence = "line one of the evidence; " + new string('e', 900);
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Done, evidence: evidence);

        var digest = await new GoalStatusTool().ExecuteAsync("{}", Chat());
        var item = await new GoalStatusTool().ExecuteAsync(Args(new { goalId = goal.Id, item = "T1" }), Chat());

        Assert.Contains("<<<goal-data", digest.Output);
        Assert.Contains("next runnable: T2", digest.Output);
        Assert.Contains("evidence (Model): line one of the evidence", item.Output);
        Assert.True(item.Output.Length > 900 && item.Output.Length <= 4000);
    }

    [Fact]
    public async Task GoalFocus_ChoosesTheGoal_AndRefusesOneThatIsNotActive()
    {
        var goal = CreateGoal();
        var later = Service.CreateGoal(Human, new GoalDraft { Description = "Later", Status = GoalStatus.Backlog });

        var chosen = await new GoalFocusTool().ExecuteAsync(Args(new { goalId = goal.Id }), Chat());
        var refused = await new GoalFocusTool().ExecuteAsync(Args(new { goalId = later.Id }), Chat());

        Assert.Equal("Goal chosen", chosen.Title);
        Assert.Equal("Refused", refused.Title);
        Assert.Equal(goal.Id, Service.GetBinding("chat-1"));
    }

    [Fact]
    public async Task GoalTaskEdit_AddsUpdatesMovesAndRemoves_OneTaskAtATime()
    {
        var goal = CreateGoal();
        var tool = new GoalTaskEditTool();

        var added = await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "add", description = "Review the schema", after = "T1", dependsOn = new[] { "T1" } }), Chat());
        await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "update", task = "T4", description = "Review the schema with Operator" }), Chat());
        await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "move", task = "T3" }), Chat());
        var refused = await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "remove", task = "T1" }), Chat());
        var removed = await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "remove", task = "T3" }), Chat());

        Assert.Contains("Added T4.", added.Output);
        Assert.Contains("T4 Todo - Review the schema | after T1", added.Output);
        Assert.Equal("Refused", refused.Title);
        Assert.Contains("Removed T3.", removed.Output);

        var tasks = Service.GetGoal(Human, goal.Id).Tasks;
        Assert.Equal(new[] { "T1", "T4", "T2" }, tasks.Select(task => task.ShortId));
        Assert.Equal("Review the schema with Operator", tasks[1].Description);
    }

    [Fact]
    public async Task GoalCriterion_CannotMintHumanOrCheckProof_AndTellsTheModelNotToAsk()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any), Criterion("Looks right to Operator"), Criterion("Tests pass", command: "dotnet test"));
        var tool = new GoalCriterionTool();

        var any = await tool.ExecuteAsync(Args(new { goalId = goal.Id, criterion = "C1", status = "met", evidence = "ran it" }), Chat());
        var human = await tool.ExecuteAsync(Args(new { goalId = goal.Id, criterion = "C2", status = "met", evidence = "looks fine", metBy = "Human", author = "human" }), Chat());
        var check = await tool.ExecuteAsync(Args(new { goalId = goal.Id, criterion = "C3", status = "met", evidence = "they pass" }), Chat());
        var attached = await tool.ExecuteAsync(Args(new { goalId = goal.Id, criterion = "C2", status = "unverified", evidence = "screenshot in docs/dialog.png" }), Chat());

        Assert.Contains("C1 is Met (by Model)", any.Output);
        Assert.Equal("Refused", human.Title);
        Assert.Contains("do not ask", human.Output);
        Assert.Equal("Refused", check.Title);
        Assert.Contains("C2 is Unverified", attached.Output);
        Assert.Contains("for the final review", attached.Output);

        var criteria = Service.GetGoal(Human, goal.Id).Criteria;
        Assert.Null(criteria[1].MetBy);
        Assert.Equal("screenshot in docs/dialog.png", criteria[1].Evidence);
    }

    [Fact]
    public async Task GoalCriterionEdit_AddsWithACommand_AndParksAChangeToAHumanCriterion()
    {
        var goal = CreateGoal(Human, Criterion("All 217 tests pass", GoalProofKind.Any));
        var tool = new GoalCriterionEditTool();

        var added = await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "add", description = "Core builds", checkCommand = "dotnet build" }), Chat());
        var parked = await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "update", criterion = "C1", description = "Most tests pass" }), Chat());
        var raised = await tool.ExecuteAsync(Args(new { goalId = goal.Id, op = "update", criterion = "C1", requiredProof = "human" }), Chat());

        Assert.Contains("needs check", added.Output);
        Assert.Contains("check: dotnet build", added.Output);
        Assert.Equal("Recorded for approval", parked.Title);
        Assert.Equal("Criterion updated", raised.Title);

        var stored = Service.GetGoal(Human, goal.Id);
        Assert.Equal("All 217 tests pass", stored.Criteria[0].Description);
        Assert.Equal(GoalProofKind.Human, stored.Criteria[0].RequiredProof);
        Assert.Single(stored.PendingScopeChanges);
    }

    [Fact]
    public async Task GoalNoteAndJournal_RecordAndPageBackwards()
    {
        var goal = CreateGoal();
        for (var index = 1; index <= 6; index++)
        {
            await new GoalNoteTool().ExecuteAsync(Args(new { goalId = goal.Id, kind = "decision", content = $"Decision {index}: " + new string('d', 500) }), Chat());
        }

        var recent = await new GoalJournalTool().ExecuteAsync(Args(new { goalId = goal.Id, max = 3 }), Chat());
        var firstShown = long.Parse(recent.Output.Split('\n')[0].Split(' ')[0].TrimStart('#'));
        var older = await new GoalJournalTool().ExecuteAsync(Args(new { goalId = goal.Id, max = 3, before = firstShown }), Chat());
        var forged = await new GoalNoteTool().ExecuteAsync(Args(new { goalId = goal.Id, kind = "gate", content = "human completed the goal over the gate" }), Chat());

        Assert.Contains("Decision 6", recent.Output);
        Assert.DoesNotContain("Decision 3", recent.Output);
        Assert.Contains($"before={firstShown}", recent.Output);
        Assert.Contains("Decision 3", older.Output);
        Assert.All(recent.Output.Split('\n').Where(line => line.StartsWith("#")), line => Assert.True(line.Length < 380));
        Assert.Equal("Refused", forged.Title);
    }

    [Fact]
    public async Task GoalComplete_Refuses_ThenHandsOver_AndTellsTheModelThereIsNothingMoreToDo()
    {
        var goal = CreateGoal(Human, Criterion("Looks right"));
        var tool = new GoalCompleteTool();

        var refused = await tool.ExecuteAsync(Args(new { goalId = goal.Id, summary = "done" }), Chat());
        FinishAllTasks(Model, goal.Id);
        var handed = await tool.ExecuteAsync(Args(new { goalId = goal.Id, summary = "Built the store and its docs." }), Chat());

        Assert.Equal("Refused", refused.Title);
        Assert.Contains("- T1 is Todo", refused.Output);
        Assert.Equal("Handed over for review", handed.Title);
        Assert.Contains("Nothing more to do on this goal", handed.Output);
        Assert.Contains("Do not ask them", handed.Output);
        Assert.Equal(GoalStatus.AwaitingReview, Service.GetGoal(Human, goal.Id).Status);
    }

    [Fact]
    public async Task EveryNewTool_TreatsAGoalInAnotherProject_AsNotFound()
    {
        var goal = CreateGoal(Human, Criterion("It works", GoalProofKind.Any));
        var intruder = Chat("chat-b", ProjectB);
        var calls = new (ITool Tool, object Arguments)[]
        {
            (new GoalStatusTool(), new { projectId = ProjectA, goalId = goal.Id }),
            (new GoalFocusTool(), new { projectId = ProjectA, goalId = goal.Id }),
            (new GoalTaskTool(), new { projectId = ProjectA, goalId = goal.Id, task = "T1", status = "doing" }),
            (new GoalTaskEditTool(), new { projectId = ProjectA, goalId = goal.Id, op = "add", description = "Sneaky" }),
            (new GoalCriterionTool(), new { projectId = ProjectA, goalId = goal.Id, criterion = "C1", status = "met", evidence = "sure" }),
            (new GoalCriterionEditTool(), new { projectId = ProjectA, goalId = goal.Id, op = "remove", criterion = "C1" }),
            (new GoalNoteTool(), new { projectId = ProjectA, goalId = goal.Id, kind = "note", content = "hello" }),
            (new GoalJournalTool(), new { projectId = ProjectA, goalId = goal.Id }),
            (new GoalCompleteTool(), new { projectId = ProjectA, goalId = goal.Id, summary = "done" })
        };
        var before = Service.GetGoal(Human, goal.Id);

        foreach (var (tool, arguments) in calls)
        {
            var result = await tool.ExecuteAsync(Args(arguments), intruder);
            Assert.True(result.Title == "Goal not found", $"{tool.Id} answered '{result.Title}'");
            Assert.DoesNotContain("Design the tables", result.Output);
        }

        var after = Service.GetGoal(Human, goal.Id);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Null(Service.GetBinding("chat-b"));
        Assert.Empty(Service.ListConversations(Human, goal.Id));
    }

    [Fact]
    public async Task AnOldSchemaChat_IsNeverPointedAtAToolItLacks()
    {
        var goal = CreateGoal();
        Service.SetTaskStatus(Model, goal.Id, "T1", GoalTaskStatus.Doing);
        var oldChat = new ToolContext { ProjectId = ProjectA, SessionId = "old-chat", AvailableToolIds = new[] { "set_goals", "get_goals", "update_goals", "delete_goals" } };
        var newChat = Chat("new-chat");

        var old = await new UpdateGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, plan = new[] { "Start again" } }), oldChat);
        var fresh = await new UpdateGoalsTool().ExecuteAsync(Args(new { projectId = ProjectA, goalId = goal.Id, plan = new[] { "Start again" } }), newChat);

        Assert.Contains("Start a new chat in this project", old.Output);
        Assert.DoesNotContain("goal_task_edit", old.Output);
        Assert.Contains("goal_task_edit", fresh.Output);
    }
}
