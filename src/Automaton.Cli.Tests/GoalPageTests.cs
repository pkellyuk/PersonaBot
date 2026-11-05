using System.Collections;
using System.Reflection;
using Automaton.Cli.Pages;
using Automaton.Cli.Services;
using Automaton.Cli.Shell;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Terminal.Gui;
using Xunit;
using Tui = Terminal.Gui.Application;

namespace Automaton.Cli.Tests;

[Collection("Tui")]
public sealed class GoalPageTests : IDisposable
{
    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
    private readonly AppShell _shell;
    private readonly CliGoalService _service = new();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(CliTestEnvironment.HomeDirectory, "goal-page", Guid.NewGuid().ToString("N"))).FullName;
    private readonly string _project;
    public GoalPageTests()
    {
        _project = new CliWorkspaceService().AddProject(_folder, "Goal page " + Path.GetFileName(_folder)).Id;
        Tui.Init(new FakeDriver()); _shell = new AppShell(); _shell.InitializeUi();
        SynchronizationContext.SetSynchronizationContext(_previous);
        _shell.Goals.MutationHandler = (_, action) => action();
        _shell.Navigate("goals"); Pump();
    }
    public void Dispose() { _shell.Dispose(); Tui.Shutdown(); SynchronizationContext.SetSynchronizationContext(_previous); }

    [Fact]
    public async Task New_goal_prompts_for_project_and_working_folder_and_navigation_cancels_pending_creation()
    {
        Key('n'); await Answer(_project); await Answer("Goal made with keys"); await Answer(_folder);
        await Until(() => _service.List(_project).Count == 1);
        var goal = _service.List(_project)[0].Goal;
        Assert.Equal(_folder, goal.WorkingFolder); Assert.Equal(_project, goal.ProjectId);
        await Idle(); Key('n'); await Answer(_project); await Answer("Must be cancelled");
        await Until(() => PromptVisible());
        _shell.Navigate("chat"); Pump();
        await Idle(); Assert.Single(_service.List(_project));
    }

    [Fact]
    public async Task Completion_does_not_bypass_tasks_and_human_proof_survives_status_and_detail_actions()
    {
        var goal = _service.Create(_project, "Tracked UI goal", _folder);
        var caller = _service.Caller(_project);
        var task = _service.Tracking.AddTask(caller, goal.Id, "Required work");
        _service.Tracking.AddCriterion(caller, goal.Id, new GoalCriterionDraft { Description = "Human accepts", RequiredProof = GoalProofKind.Human });
        await Select(goal.Id);
        Key('c'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Complete");
        await Until(() => Footer.Contains("Outstanding")); await Idle();
        Assert.Equal(GoalStatus.Active, _service.Goal(_project, goal.Id).Status);
        Key('s'); await Answer(task.ShortId); await UiActionTestDriver.ChooseAsync(_shell.Goals, "Done"); await Answer("Verified from UI");
        await Until(() => _service.Goal(_project, goal.Id).Tasks[0].Status == GoalTaskStatus.Done); await Idle();
        Key('v'); await CloseDetails(); await Idle();
        Key('c'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Complete");
        await Until(() => _service.Goal(_project, goal.Id).Status == GoalStatus.Completed);
        Assert.Equal(GoalProofSource.Human, _service.Goal(_project, goal.Id).Criteria[0].MetBy);
        Assert.Equal("Verified from UI", _service.Goal(_project, goal.Id).Tasks[0].Evidence);
    }

    [Fact]
    public async Task Check_preview_requires_Run_check_button_and_executes_in_the_explicit_goal_folder()
    {
        var goal = _service.Create(_project, "Check UI goal", _folder);
        _service.Tracking.AddCriterion(_service.Caller(_project), goal.Id, new GoalCriterionDraft { Description = "Command proves it",
            RequiredProof = GoalProofKind.Check, CheckCommand = OperatingSystem.IsWindows() ? "echo proof>ui-check.txt" : "printf proof > ui-check.txt" });
        var marker = Path.Combine(_folder, "ui-check.txt"); await Select(goal.Id);
        Key('k'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Cancel"); await Idle();
        Assert.False(File.Exists(marker));
        Assert.Equal("Checks cancelled.", Footer);
        Assert.False(DetailsVisible());
        Key('k'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Run check");
        await Until(() => File.Exists(marker)); await Idle();
        Assert.Equal(GoalProofSource.Check, _service.Goal(_project, goal.Id).Criteria[0].MetBy);
        Assert.Contains("proof", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task Navigating_away_cancels_a_running_check_instead_of_leaving_it_alive()
    {
        var goal = _service.Create(_project, "Cancellable check", _folder);
        var command = OperatingSystem.IsWindows() ? "echo started>started.txt & ping -n 30 127.0.0.1 >nul & echo completed>completed.txt"
            : "printf started > started.txt; sleep 30; printf completed > completed.txt";
        _service.Tracking.AddCriterion(_service.Caller(_project), goal.Id, new GoalCriterionDraft { Description = "Slow check", CheckCommand = command, RequiredProof = GoalProofKind.Check });
        await Select(goal.Id); Key('k'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Run check");
        await Until(() => File.Exists(Path.Combine(_folder, "started.txt")));
        _shell.Navigate("chat"); Pump(); await Idle();
        Assert.False(File.Exists(Path.Combine(_folder, "completed.txt")));
        Assert.Equal("Cancelled", _service.Tracking.ListCheckRuns(_service.Caller(_project), goal.Id).First().Result);
    }

    [Fact]
    public async Task Proof_choice_and_status_choice_cancellation_preserve_goal_state()
    {
        var goal = _service.Create(_project, "Goal choices", _folder); var task = _service.Tracking.AddTask(_service.Caller(_project), goal.Id, "Task"); await Select(goal.Id);
        Key('s'); await Answer(task.ShortId); await CloseDetails(); await Idle(); Assert.Equal(GoalTaskStatus.Todo, _service.Goal(_project, goal.Id).Tasks.Single().Status);
        Key('i'); await Answer("Human proof"); await UiActionTestDriver.ChooseAsync(_shell.Goals, "Human"); await Answer(""); await Idle();
        Assert.Equal(GoalProofKind.Human, _service.Goal(_project, goal.Id).Criteria.Single().RequiredProof);
    }

    [Fact]
    public async Task Goal_delete_is_confirmed_and_never_deletes_the_working_folder()
    {
        var goal = _service.Create(_project, "Delete UI goal", _folder); await Select(goal.Id);
        Key('d'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Cancel"); await Idle(); Assert.Equal(goal.Id, _service.Goal(_project, goal.Id).Id);
        Key('d'); await UiActionTestDriver.ConfirmAsync(_shell.Goals, "Delete"); await Until(() => _service.List(_project).Count == 0);
        Assert.True(Directory.Exists(_folder));
    }

    [Fact]
    public async Task Listing_goal_details_remains_consistent_while_goals_are_deleted()
    {
        var goals = Enumerable.Range(0, 30).Select(i => _service.Create(_project, $"Concurrent goal {i}", _folder)).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(async () =>
        {
            await start.Task;
            for (var i = 0; i < 60; i++)
            {
                var snapshot = _service.List(_project);
                Assert.Equal(snapshot.Count, snapshot.Select(header => header.Goal.Id).Distinct().Count());
                Assert.All(snapshot, header => Assert.Equal(_project, header.Goal.ProjectId));
                await Task.Yield();
            }
        });
        var writer = Task.Run(async () =>
        {
            await start.Task;
            foreach (var goal in goals) { _service.Tracking.DeleteGoal(_service.Caller(_project), goal.Id); await Task.Yield(); }
        });
        start.SetResult(); await Task.WhenAll(reader, writer).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(_service.List(_project)); Assert.True(Directory.Exists(_folder));
    }

    [Fact]
    public async Task Ctrl_action_letters_do_not_create_or_delete_goals()
    {
        var goal = _service.Create(_project, "Modifier-safe goal", _folder); await Select(goal.Id);
        _shell.Goals.HandleGlobalKeyFallback(new View.KeyEventEventArgs(new KeyEvent(Terminal.Gui.Key.CtrlMask | Terminal.Gui.Key.D, new KeyModifiers())));
        _shell.Goals.HandleGlobalKeyFallback(new View.KeyEventEventArgs(new KeyEvent(Terminal.Gui.Key.CtrlMask | Terminal.Gui.Key.N, new KeyModifiers())));
        Pump(); Assert.False(PromptVisible()); Assert.Equal(goal.Id, _service.Goal(_project, goal.Id).Id);
    }

    [Fact]
    public async Task Focus_key_binds_the_active_saved_chat_and_goal_mutations_obey_the_turn_gate()
    {
        await using var app = new Automaton.Cli.Services.Application(new AppConfig { DefaultProvider = "mock", Providers = new()
            { ["mock"] = new ProviderConfig { Type = "mock", DefaultModel = "model" } } });
        var chat = await new CliWorkspaceService().CreateChatAsync(_project, "Goal focus chat");
        var context = new Automaton.Core.Interfaces.ToolContext();
        var provider = await app.SwitchToSavedChatAsync(_shell.Chat, context, chat.StateId);
        app.ConfigureWorkspacePages(_shell, context, () => provider, selected => provider = selected);
        var goal = _service.Create(_project, "Focus from page", _folder); await Select(goal.Id);
        Key('f'); await Until(() => _service.Tracking.GetBinding(context.SessionId) == goal.Id); await Idle();
        Assert.Equal(chat.StateId, context.ConversationStateId);
        var turns = (CliTurnCoordinator)typeof(Automaton.Cli.Services.Application).GetField("_turns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(app)!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = turns.RunAsync(_shell.Chat, context, default, async _ => { entered.SetResult(); await release.Task; });
        await entered.Task;
        var changed = false;
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => _shell.Goals.MutationHandler!(null, () => { changed = true; return Task.CompletedTask; })); }
        finally { release.SetResult(); await running; }
        Assert.False(changed);
    }

    private string Footer => _shell.Goals.Root.Subviews.OfType<Label>().First().Text.ToString() ?? "";
    private bool PromptVisible() => _shell.Goals.Root.Subviews.OfType<TextField>().Any();
    private bool DetailsVisible() => _shell.Goals.Root.Subviews.OfType<Dialog>().Any();
    private async Task CloseDetails() { await Until(DetailsVisible); Key((char)Terminal.Gui.Key.Esc); await Until(() => !DetailsVisible()); }
    private async Task Select(string id)
    {
        _shell.Goals.Refresh();
        var list = _shell.Goals.Root.Subviews.OfType<ListView>().Single();
        await Until(() => list.Source != null && list.Source.ToList().Cast<PageListItem>().Any(item => GoalId(item) == id));
        list.SelectedItem = list.Source!.ToList().Cast<PageListItem>().ToList().FindIndex(item => GoalId(item) == id); list.SetFocus();
    }
    private static string? GoalId(PageListItem item) => item.Tag?.GetType().GetProperty("Goal")?.GetValue(item.Tag) is TrackedGoal goal ? goal.Id : null;
    private async Task Answer(string text)
    {
        await Until(PromptVisible); _shell.Goals.Root.Subviews.OfType<TextField>().Single().Text = text;
        Key((char)Terminal.Gui.Key.Enter); Pump();
    }
    private async Task Idle() => await Until(() => (int)typeof(WorkspaceListPage).GetField("_busy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_shell.Goals)! == 0);
    private static void Key(char key) => UiActionTestDriver.ActionOrKey((Key)key);
    private static void Pump() { for (var i = 0; i < 8; i++) Tui.MainLoop?.MainIteration(); }
    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) { Pump(); await Task.Delay(10); }
        Pump(); Assert.True(condition(), "Goal UI operation did not complete.");
    }
}
