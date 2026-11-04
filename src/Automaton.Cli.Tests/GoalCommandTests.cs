using System.Reflection;
using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services;
using Automaton.Core.Services.Goals;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CliApplication = Automaton.Cli.Services.Application;

namespace Automaton.Cli.Tests;

public sealed class GoalCommandTests
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "goal-command", Guid.NewGuid().ToString("N"))).FullName;
    private readonly CliGoalService _service = new();
    private string Project => new CliWorkspaceService().AddProject(_folder, "Goal command " + Path.GetFileName(_folder)).Id;
    private Task<object> Run(params string[] args) => CliGoalCommand.Parse(["goal", .. args, "--project", Project]).ExecuteAsync(default);
    private async Task<TrackedGoal> Create() => Assert.IsType<TrackedGoal>(await Run("create", "Deliver the change", "--cwd", _folder));

    [Theory]
    [InlineData("list")]
    [InlineData("create", "goal", "--project", "p")]
    [InlineData("delete", "id", "--project", "p")]
    [InlineData("complete", "id", "--project", "p")]
    [InlineData("check", "id", "--project", "p")]
    [InlineData("review-accept", "id", "--project", "p")]
    [InlineData("criterion-status", "id", "C1", "met", "--project", "p")]
    [InlineData("focus", "id", "--project", "p")]
    [InlineData("list", "--project", "p", "--format", "jsonl")]
    [InlineData("list", "--project", "p", "--project", "q")]
    [InlineData("edit", "id", "--project", "p", "--revision", "-1")]
    [InlineData("journal", "id", "--project", "p", "--limit", "0")]
    [InlineData("criterion-edit", "id", "C1", "--project", "p", "--check", "echo ok", "--clear-check")]
    [InlineData("task-edit", "id", "T1", "--project", "p", "--depends", "T2", "--clear-depends")]
    public void Invalid_goal_commands_are_rejected_before_initialization(params string[] args)
        => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(["goal", .. args]));

    [Fact]
    public async Task Creation_requires_an_existing_explicit_folder_and_never_selects_another_project()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Run("create", "No folder", "--cwd", Path.Combine(_folder, "missing")));
        var goal = await Create();
        Assert.Equal(Project, goal.ProjectId); Assert.Equal(_folder, goal.WorkingFolder);
        Assert.Equal(GoalAuthor.Human, _service.Tracking.ReadJournal(_service.Caller(Project), goal.Id, 100).First().Author);
        var other = new CliWorkspaceService().AddProject(Directory.CreateDirectory(Path.Combine(_folder, "other")).FullName).Id;
        await Assert.ThrowsAsync<GoalNotFoundException>(() => CliGoalCommand.Parse(["goal", "show", goal.Id, "--project", other]).ExecuteAsync(default));
        Assert.Equal(goal.Id, _service.Goal(Project, goal.Id).Id);
    }

    [Fact]
    public async Task Task_dependencies_and_completion_gate_are_enforced_and_edits_keep_other_tracking_data()
    {
        var goal = await Create();
        var first = Assert.IsType<GoalTask>(await Run("task-add", goal.Id, "First task"));
        var second = Assert.IsType<GoalTask>(await Run("task-add", goal.Id, "Dependent task", "--depends", first.ShortId));
        await Assert.ThrowsAsync<GoalRuleException>(() => Run("task-status", goal.Id, second.ShortId, "done", "--evidence", "Premature"));
        await Assert.ThrowsAsync<GoalGateRefusedException>(() => Run("complete", goal.Id, "--yes"));
        await Run("task-status", goal.Id, first.ShortId, "done", "--evidence", "First verified");
        await Run("task-status", goal.Id, second.ShortId, "done", "--evidence", "Second verified");
        var criterion = Assert.IsType<GoalCriterion>(await Run("criterion-add", goal.Id, "Human acceptance", "--proof", "human"));
        await Run("edit", goal.Id, "--name", "Renamed goal");
        var preserved = _service.Goal(Project, goal.Id);
        Assert.Equal(2, preserved.Tasks.Count); Assert.Single(preserved.Criteria);
        var done = Assert.IsType<GoalCompletionResult>(await Run("complete", goal.Id, "--yes"));
        Assert.Equal(GoalStatus.Completed, done.Goal.Status);
        Assert.Equal(GoalProofSource.Human, done.Goal.Criteria.Single(item => item.Id == criterion.Id).MetBy);
        Assert.Contains(_service.Tracking.ReadJournal(_service.Caller(Project), goal.Id, 100), entry => entry.Author == GoalAuthor.Human);
    }

    [Fact]
    public async Task Explicit_review_records_human_proof_while_the_model_can_only_request_review()
    {
        var goal = await Create();
        await Run("criterion-add", goal.Id, "Accept the behavior", "--proof", "human");
        var model = GoalCaller.ForModel(Project, "model-chat");
        Assert.Throws<GoalRuleException>(() => _service.Tracking.SetCriterionStatus(model, goal.Id, "C1", GoalCriterionStatus.Met, "Model claim"));
        var requested = _service.Tracking.RequestCompletion(model, goal.Id, "Ready for your review");
        Assert.Equal(GoalStatus.AwaitingReview, requested.Goal.Status);
        await Run("review-return", goal.Id, "Please improve it");
        Assert.Equal(GoalStatus.Active, _service.Goal(Project, goal.Id).Status);
        var reviewTask = Assert.Single(_service.Goal(Project, goal.Id).Tasks);
        Assert.Contains("Address review", reviewTask.Description);
        await Run("task-status", goal.Id, reviewTask.ShortId, "done", "--evidence", "Applied the requested improvement");
        _service.Tracking.RequestCompletion(model, goal.Id, "Revised for review");
        var accepted = Assert.IsType<TrackedGoal>(await Run("review-accept", goal.Id, "--yes"));
        Assert.Equal(GoalStatus.Completed, accepted.Status);
        Assert.Equal(GoalProofSource.Human, Assert.Single(accepted.Criteria).MetBy);
    }

    [Fact]
    public async Task Revision_conflicts_and_dependency_cycles_do_not_partially_overwrite_the_goal()
    {
        var goal = await Create();
        var first = Assert.IsType<GoalTask>(await Run("task-add", goal.Id, "One"));
        var second = Assert.IsType<GoalTask>(await Run("task-add", goal.Id, "Two", "--depends", first.ShortId));
        await Assert.ThrowsAsync<GoalRuleException>(() => Run("task-edit", goal.Id, first.ShortId, "--description", "Must roll back", "--depends", second.ShortId));
        Assert.Equal("One", _service.Goal(Project, goal.Id).Tasks[0].Description);
        await Assert.ThrowsAsync<GoalConflictException>(() => Run("edit", goal.Id, "--name", "Stale overwrite", "--revision", goal.Revision.ToString()));
        Assert.NotEqual("Stale overwrite", _service.Goal(Project, goal.Id).Title);
        await Run("task-edit", goal.Id, second.ShortId, "--clear-depends");
        Assert.Empty(_service.Goal(Project, goal.Id).Tasks.Single(item => item.Id == second.Id).DependsOn);
        await Run("task-move", goal.Id, second.ShortId);
        Assert.Equal(second.Id, _service.Goal(Project, goal.Id).Tasks[0].Id);
    }

    [Fact]
    public async Task Focus_binds_the_saved_session_for_model_digest_and_rejects_cross_project_chats()
    {
        var goal = await Create(); var workspace = new CliWorkspaceService();
        var chat = await workspace.CreateChatAsync(Project, "Focused chat");
        await Run("focus", goal.Id, "--chat", chat.StateId);
        var state = workspace.Export(chat.StateId).State!.Value.Deserialize<ConversationState>()!;
        Assert.Equal(goal.Id, _service.Tracking.GetBinding(state.SessionId));
        var digest = GoalDigestBuilder.Build(_service.Tracking, Project, state.SessionId, ["goal_task"]);
        Assert.Contains(goal.Id, digest);
        var other = workspace.AddProject(Directory.CreateDirectory(Path.Combine(_folder, "other-chat")).FullName);
        var otherChat = await workspace.CreateChatAsync(other.Id, "Other chat");
        await Assert.ThrowsAsync<ArgumentException>(() => Run("focus", goal.Id, "--chat", otherChat.StateId));
        Assert.Equal(goal.Id, _service.Tracking.GetBinding(state.SessionId));
    }

    [Fact]
    public async Task Checks_use_the_goals_folder_and_return_failure_exit_codes_with_their_outcomes()
    {
        var goal = await Create(); var marker = Path.Combine(_folder, "checked.txt");
        var command = OperatingSystem.IsWindows() ? "echo verified>checked.txt" : "printf verified > checked.txt";
        await Run("criterion-add", goal.Id, "Write in goal folder", "--proof", "check", "--check", command);
        Assert.NotNull(await Run("check-plan", goal.Id)); Assert.False(File.Exists(marker));
        var output = new StringWriter(); var error = new StringWriter();
        var check = CliGoalCommand.Parse(["goal", "check", goal.Id, "--project", Project, "--yes", "--format", "json"]);
        Assert.Equal(0, await CliGoalCommand.DispatchAsync(check, output, error, default));
        Assert.Contains("verified", await File.ReadAllTextAsync(marker));
        Assert.Equal(GoalProofSource.Check, _service.Goal(Project, goal.Id).Criteria[0].MetBy);
        await Run("criterion-add", goal.Id, "Fail", "--proof", "check", "--check", "exit 7");
        output.GetStringBuilder().Clear();
        Assert.Equal(1, await CliGoalCommand.DispatchAsync(check, output, error, default));
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(1, json.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Contains(json.RootElement.GetProperty("data").EnumerateArray(), item => item.GetProperty("result").GetString() == "NotMet");
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task Registered_model_tracking_tools_enforce_proof_and_task_claims_without_human_impersonation()
    {
        await using var app = new CliApplication(new AppConfig());
        var services = (ServiceProvider)typeof(CliApplication).GetField("_serviceProvider", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app)!;
        var tools = services.GetServices<ITool>().ToDictionary(tool => tool.Id);
        foreach (var id in new[] { "goal_status", "goal_focus", "goal_task", "goal_task_edit", "goal_criterion", "goal_criterion_edit", "goal_check", "goal_note", "goal_journal", "goal_complete", "task_list" }) Assert.Contains(id, tools.Keys);
        var goal = await Create(); var task = Assert.IsType<GoalTask>(await Run("task-add", goal.Id, "Verify it"));
        var context = new ToolContext { ProjectId = Project, SessionId = "model-" + Guid.NewGuid().ToString("N"), Directory = _folder, AvailableToolIds = tools.Keys.ToList() };
        var completed = await tools["goal_task"].ExecuteAsync(JsonSerializer.Serialize(new { goalId = goal.Id, task = task.ShortId, status = "done" }), context);
        Assert.Contains("evidence", completed.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(GoalTaskStatus.Todo, _service.Goal(Project, goal.Id).Tasks[0].Status);
        await tools["goal_task"].ExecuteAsync(JsonSerializer.Serialize(new { goalId = goal.Id, task = task.ShortId, status = "doing" }), context);
        Assert.Equal("chat:" + context.SessionId, _service.Goal(Project, goal.Id).Tasks[0].ClaimedBy);
        await tools["goal_task"].ExecuteAsync(JsonSerializer.Serialize(new { goalId = goal.Id, task = task.ShortId, status = "done", evidence = "Verified output" }), context);
        Assert.Equal(GoalTaskStatus.Done, _service.Goal(Project, goal.Id).Tasks[0].Status);
    }

    [Fact]
    public async Task Notes_scope_changes_and_deletion_are_project_scoped_and_preserve_workspace_files()
    {
        var goal = await Create();
        await Run("note", goal.Id, "Keep this decision", "--kind", "Decision");
        var journal = Assert.IsType<List<GoalJournalEntry>>(await Run("journal", goal.Id));
        Assert.Contains(journal, entry => entry.Content == "Keep this decision" && entry.Author == GoalAuthor.Human);
        await Run("criterion-add", goal.Id, "Human wording", "--proof", "human");
        var edit = _service.Tracking.UpdateCriterion(GoalCaller.ForModel(Project, "model"), goal.Id, "C1", "Model wording", GoalTrackingService.CheckCommandChange.None, null);
        Assert.True(edit.Parked);
        var change = Assert.Single(_service.Goal(Project, goal.Id).PendingScopeChanges);
        await Run("scope-reject", goal.Id, change.Id, "--yes");
        Assert.Equal("Human wording", _service.Goal(Project, goal.Id).Criteria[0].Description);
        await Run("delete", goal.Id, "--yes");
        Assert.Throws<GoalNotFoundException>(() => _service.Goal(Project, goal.Id));
        Assert.True(Directory.Exists(_folder));
    }
}
