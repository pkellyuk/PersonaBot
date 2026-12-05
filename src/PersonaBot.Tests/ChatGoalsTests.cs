using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Models.Goals;
using Automaton.Core.Services.Goals;
using Automaton.Core.Streaming;
using PersonaBot;
using Xunit;

public sealed class ChatGoalsTests
{
    [Fact]
    public void ManagerCheckInsRespectWorkerStopsAndHumanDecisions()
    {
        var machineId = Guid.NewGuid().ToString("N");
        Assert.Equal(new ManagerSupervision(), ManagerSupervision.Load(machineId));
        var settings = new ManagerSupervision(ManagerMode.GetItDone, 12);
        settings.Save(machineId);
        Assert.Equal(settings, ManagerSupervision.Load(machineId));

        var goal = new TrackedGoal { Status = GoalStatus.Active };
        var paused = new GoalRun(GoalRunState.Paused, null);
        Assert.True(ManagerSupervision.CanPromptAutomatically(goal, paused, needsHuman: false));
        Assert.False(ManagerSupervision.CanPromptAutomatically(goal, paused, needsHuman: true));
        Assert.False(ManagerSupervision.CanPromptAutomatically(goal, new GoalRun(GoalRunState.Stopped, null), needsHuman: false));
        goal.Status = GoalStatus.Blocked;
        Assert.False(ManagerSupervision.CanPromptAutomatically(goal, paused, needsHuman: false));
        goal.Status = GoalStatus.Backlog;
        Assert.False(ManagerSupervision.CanPromptAutomatically(goal, paused, needsHuman: false));
    }

    [Fact]
    public void ClearAchievedKeepsUnfinishedGoalsAndOtherChatsGoals()
    {
        var store = new ChatStore("clear-achieved-" + Guid.NewGuid().ToString("N"));
        var first = store.ActiveId;
        var second = store.Create().Id;
        var caller = GoalCaller.ForHuman(ChatGoals.ScopeId(store.ProjectId, first));
        var other = GoalCaller.ForHuman(ChatGoals.ScopeId(store.ProjectId, second));
        var service = ChatGoals.Open();
        var achieved = service.CreateGoal(caller, new GoalDraft { Description = "Finished here", WorkingFolder = "/home/tc" });
        var unfinished = service.CreateGoal(caller, new GoalDraft { Description = "Still working", WorkingFolder = "/home/tc" });
        var elsewhere = service.CreateGoal(other, new GoalDraft { Description = "Finished elsewhere", WorkingFolder = "/home/tc" });
        service.SetGoalStatus(caller, achieved.Id, GoalStatus.Completed);
        service.SetGoalStatus(other, elsewhere.Id, GoalStatus.Completed);

        Assert.Equal(1, service.ClearCompletedGoals(caller));
        Assert.Equal(unfinished.Id, Assert.Single(service.ListGoals(caller)).Goal.Id);
        Assert.Equal(GoalStatus.Completed, service.GetGoal(other, elsewhere.Id).Status);
        Assert.Equal(0, service.ClearCompletedGoals(caller));
    }

    [Fact]
    public async Task StoppingAPausedGoalKeepsItAvailableToStartAgain()
    {
        var store = new ChatStore("pause-goal-" + Guid.NewGuid().ToString("N"));
        var caller = GoalCaller.ForHuman(ChatGoals.ScopeId(store.ProjectId, store.ActiveId));
        var goals = ChatGoals.Open();
        var goal = goals.CreateGoal(caller, new GoalDraft
        {
            Description = "Verify checkout", WorkingFolder = "/home/tc", Criteria = [new GoalCriterionDraft { Description = "An order number is shown" }]
        });
        goals.SetCriterionStatus(caller, goal.Id, "C1", GoalCriterionStatus.Met, "Order 1042 shown");
        var provider = new GoalProvider(new Queue<AIResponse>([new() { ToolCalls = [new ToolCallRequest
        {
            Id = "finish", Tool = "goal_complete",
            Arguments = JsonSerializer.Serialize(new { goalId = goal.Id, summary = "Verified" })
        }] }]));
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), new RecordingShell(), enableGoals: true);
        using var chat = new TestingChat(new Settings { Model = "fixture" }, tools, provider)
        {
            ChatId = store.ActiveId, ChatProjectId = store.ProjectId
        };
        using var stop = new CancellationTokenSource();
        await chat.Control.PauseAsync(stop.Token);
        var pausedRun = chat.RunAsync(goal.Description, (_, _) => { }, stop.Token, goalId: goal.Id);
        Assert.False(pausedRun.IsCompleted);
        Assert.Equal(0, provider.Requests);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pausedRun);
        Assert.Equal(GoalStatus.Active, goals.GetGoal(caller, goal.Id).Status);

        chat.Control.Resume();
        await chat.RunAsync(goal.Description, (_, _) => { }, CancellationToken.None, goalId: goal.Id);
        Assert.Equal(GoalStatus.Completed, goals.GetGoal(caller, goal.Id).Status);
        Assert.Equal(1, provider.Requests);
    }

    [Fact]
    public async Task ToolsAndBoardShareGoalsButCannotReadOrChangeAnotherChatsGoals()
    {
        var store = new ChatStore("goals-test-" + Guid.NewGuid().ToString("N"));
        var first = store.ActiveId;
        var second = store.Create().Id;
        var other = new ChatStore("goals-other-persona-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), runtime.Shell, enableGoals: true);
        var schemas = tools.SchemasFor(guide: false, includeGoals: true);
        Assert.DoesNotContain("projectId", schemas["set_goals"].Required);
        Assert.DoesNotContain("projectId", schemas["goal_status"].Properties.Keys);
        Assert.DoesNotContain("goal_status", tools.Schemas.Keys);

        var created = await tools.ExecuteAsync("set_goals",
            """{"description":"Verify checkout","workingFolder":"/home/tc","successCriteria":[{"description":"An order number is shown"}]}""",
            CancellationToken.None, chatId: first, chatProjectId: store.ProjectId);
        var goalId = Assert.IsType<string>(created.Metadata!["goalId"]);
        var scope = ChatGoals.ScopeId(store.ProjectId, first);
        var human = GoalCaller.ForHuman(scope, scope);
        var service = ChatGoals.Open();
        Assert.Equal(goalId, Assert.Single(service.ListGoals(human)).Goal.Id);

        var spoofed = JsonSerializer.Serialize(new { goalId, projectId = scope });
        foreach (var (chat, project) in new[] { (second, store.ProjectId), (other.ActiveId, other.ProjectId) })
        {
            var read = await tools.ExecuteAsync("goal_status", spoofed, CancellationToken.None, chatId: chat, chatProjectId: project);
            Assert.DoesNotContain("Verify checkout", read.Output);
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync("delete_goals",
                spoofed, CancellationToken.None, chatId: chat, chatProjectId: project));
            Assert.Contains("Goal not found", refusal.Message);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync("goal_status", spoofed,
            CancellationToken.None, chatId: first, chatProjectId: other.ProjectId));

        await tools.ExecuteAsync("goal_criterion", JsonSerializer.Serialize(new { goalId, criterion = "C1", status = "met", evidence = "Order 1042 shown" }),
            CancellationToken.None, chatId: first, chatProjectId: store.ProjectId);
        await tools.ExecuteAsync("goal_complete", JsonSerializer.Serialize(new { goalId, summary = "Checkout verified" }),
            CancellationToken.None, chatId: first, chatProjectId: store.ProjectId);
        Assert.Equal(GoalStatus.Completed, ChatGoals.Open().GetGoal(human, goalId).Status);
        store.Delete(first);
        Assert.Empty(service.ListGoals(human));
    }

    [Theory]
    [InlineData("goal_complete", GoalStatus.Completed)]
    [InlineData("update_goals", GoalStatus.Blocked)]
    public async Task AchieveGoalContinuesAfterAProgressReplyAndStopsAtItsTargetStatus(string finalTool, GoalStatus expected)
    {
        var store = new ChatStore("goal-run-" + Guid.NewGuid().ToString("N"));
        var chatId = store.ActiveId;
        var scope = ChatGoals.ScopeId(store.ProjectId, chatId);
        var caller = GoalCaller.ForHuman(scope, scope);
        var goals = ChatGoals.Open();
        var goal = goals.CreateGoal(caller, new GoalDraft
        {
            Description = "Verify checkout", WorkingFolder = "/home/tc", Criteria = [new GoalCriterionDraft { Description = "An order number is shown" }]
        });
        goals.SetCriterionStatus(caller, goal.Id, "C1", GoalCriterionStatus.Met, "Order 1042 shown");
        var end = new ToolCallRequest
        {
            Id = "finish", Tool = finalTool,
            Arguments = JsonSerializer.Serialize(new { goalId = goal.Id, summary = "Verified", status = "blocked" })
        };
        var extra = new ToolCallRequest
        {
            Id = "extra", Tool = "delete_goals", Arguments = JsonSerializer.Serialize(new { goalId = goal.Id })
        };
        var provider = new GoalProvider(new Queue<AIResponse>([
            new() { Text = "I'm investigating checkout." },
            new() { ToolCalls = [end, extra] }
        ]));
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), new RecordingShell(), enableGoals: true);
        using var chat = new TestingChat(new Settings { Model = "fixture", MaxModelTurns = 10 }, tools, provider)
        {
            ChatId = chatId, ChatProjectId = store.ProjectId
        };
        var messages = new List<string>();
        await chat.RunAsync(goal.Description, (_, text) => messages.Add(text), CancellationToken.None, goalId: goal.Id);
        Assert.Equal(expected, goals.GetGoal(caller, goal.Id).Status);
        Assert.Contains(messages, text => text.StartsWith(expected == GoalStatus.Completed ? "Goal achieved" : "Goal blocked"));
        Assert.Equal(2, provider.Requests);
    }

    [Fact]
    public async Task TheModelCannotWeakenThePersonsCriteriaOrCompleteAGoalWithoutAny()
    {
        var store = new ChatStore("goal-criteria-" + Guid.NewGuid().ToString("N"));
        var chat = store.ActiveId;
        var scope = ChatGoals.ScopeId(store.ProjectId, chat);
        var person = GoalCaller.ForHuman(scope, scope);
        var goals = ChatGoals.Open();
        var goal = goals.CreateGoal(person, new GoalDraft
        {
            Description = "Verify checkout", WorkingFolder = "/home/tc", Criteria = [new GoalCriterionDraft { Description = "An order number is shown" }]
        });
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), new RecordingShell(), enableGoals: true);
        Task<ToolResult> Call(string tool, object arguments) => tools.ExecuteAsync(tool, JsonSerializer.Serialize(arguments),
            CancellationToken.None, chatId: chat, chatProjectId: store.ProjectId);

        var reworded = await Call("goal_criterion_edit", new { goalId = goal.Id, op = "update", criterion = "C1", description = "The page loads" });
        Assert.Contains("set by the person", reworded.Output);
        var removed = await Call("goal_criterion_edit", new { goalId = goal.Id, op = "remove", criterion = "C1" });
        Assert.Contains("set by the person", removed.Output);
        var own = await Call("goal_criterion_edit", new { goalId = goal.Id, op = "add", description = "The basket is empty afterwards" });
        Assert.DoesNotContain("set by the person", own.Output);
        var criteria = goals.GetGoal(person, goal.Id).Criteria;
        Assert.Equal(["An order number is shown", "The basket is empty afterwards"], criteria.Select(criterion => criterion.Description));
        Assert.Equal([GoalAuthor.Human, GoalAuthor.Model], criteria.Select(criterion => criterion.Author));

        // The person can still change their own.
        goals.RemoveCriterion(person, goal.Id, "C1");
        Assert.Single(goals.GetGoal(person, goal.Id).Criteria);

        var bare = goals.CreateGoal(person, new GoalDraft { Description = "Tidy the desktop", WorkingFolder = "/home/tc" });
        var refused = await Call("goal_complete", new { goalId = bare.Id, summary = "Tidied" });
        Assert.Contains("no success criteria", refused.Output);
        Assert.Equal(GoalStatus.Active, goals.GetGoal(person, bare.Id).Status);
    }

    [Fact]
    public async Task AGoalRunIsWorkingOnlyWhileItRunsAndRecordsHowItEnded()
    {
        var store = new ChatStore("goal-run-state-" + Guid.NewGuid().ToString("N"));
        var scope = ChatGoals.ScopeId(store.ProjectId, store.ActiveId);
        var caller = GoalCaller.ForHuman(scope, scope);
        var goals = ChatGoals.Open();
        var goal = goals.CreateGoal(caller, new GoalDraft { Description = "Verify checkout", WorkingFolder = "/home/tc" });
        var changes = 0;
        void OnChange(string id) { if (id == goal.Id) Interlocked.Increment(ref changes); }
        ChatGoals.RunStateChanged += OnChange;
        try
        {
            var never = ChatGoals.RunOf(goal.Id);
            Assert.Equal(GoalRunState.Paused, never.State);
            Assert.Contains("No run has started", never.Reason);

            await using var runtime = new QemuRuntime(Path.GetTempPath());
            using var tools = new GuestTools(new GuestComputer(runtime), new RecordingShell(), enableGoals: true);
            var settings = new Settings { Model = "fixture", MaxModelTurns = 10 };
            var during = new List<GoalRunState>();
            var idle = new GoalProvider(new Queue<AIResponse>([new() { Text = "Looking." }, new() { Text = "Still looking." }]),
                () => during.Add(ChatGoals.RunOf(goal.Id).State));
            using (var chat = new TestingChat(settings, tools, idle) { ChatId = store.ActiveId, ChatProjectId = store.ProjectId })
                await chat.RunAsync(goal.Description, (_, _) => { }, CancellationToken.None, goalId: goal.Id);
            Assert.Equal([GoalRunState.Working, GoalRunState.Working], during);
            var paused = ChatGoals.RunOf(goal.Id);
            Assert.Equal(GoalRunState.Paused, paused.State);
            Assert.Contains("stopped taking actions", paused.Reason);
            Assert.Equal(GoalStatus.Active, goals.GetGoal(caller, goal.Id).Status);

            using var cancel = new CancellationTokenSource();
            var interrupted = new GoalProvider(new Queue<AIResponse>(), () => { cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); });
            using (var chat = new TestingChat(settings, tools, interrupted) { ChatId = store.ActiveId, ChatProjectId = store.ProjectId })
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat.RunAsync("Continue", (_, _) => { }, cancel.Token, goalId: goal.Id));
            Assert.Equal(new GoalRun(GoalRunState.Paused, "The run was interrupted."), ChatGoals.RunOf(goal.Id));

            ChatGoals.EndRun(goal.Id, GoalRunState.Stopped, "You stopped this run.");
            Assert.Equal(new GoalRun(GoalRunState.Stopped, "You stopped this run."), ChatGoals.RunOf(goal.Id));
            Assert.Equal(5, changes);

            // The record goes with its goal.
            goals.DeleteGoal(caller, goal.Id);
            Assert.Contains("No run has started", ChatGoals.RunOf(goal.Id).Reason);
        }
        finally { ChatGoals.RunStateChanged -= OnChange; }
    }

    [Fact]
    public async Task AGoalTheAiSetsInAnOrdinaryMessageIsWorkingUntilThatReplyEnds()
    {
        var store = new ChatStore("goal-own-" + Guid.NewGuid().ToString("N"));
        var scope = ChatGoals.ScopeId(store.ProjectId, store.ActiveId);
        var caller = GoalCaller.ForHuman(scope, scope);
        var goals = ChatGoals.Open();
        var set = new ToolCallRequest
        {
            Id = "set", Tool = "set_goals",
            Arguments = """{"description":"Open a news page","workingFolder":"/home/tc","successCriteria":[{"description":"A news page is shown"}]}"""
        };
        var during = new List<GoalRunState>();
        var provider = new GoalProvider(new Queue<AIResponse>([new() { ToolCalls = [set] }, new() { Text = "Working on it." }]),
            () => during.AddRange(goals.ListGoals(caller).Select(row => ChatGoals.RunOf(row.Goal.Id).State)));
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), new RecordingShell(), enableGoals: true);
        using var chat = new TestingChat(new Settings { Model = "fixture", MaxModelTurns = 10 }, tools, provider)
        {
            ChatId = store.ActiveId, ChatProjectId = store.ProjectId
        };
        await chat.RunAsync("Set a goal to open a news page", (_, _) => { }, CancellationToken.None);

        var goal = Assert.Single(goals.ListGoals(caller)).Goal;
        Assert.Equal([GoalRunState.Working], during);
        Assert.Equal([goal.Id], chat.RunGoalIds);
        var after = ChatGoals.RunOf(goal.Id);
        Assert.Equal(GoalRunState.Paused, after.State);
        Assert.Contains("finished its reply", after.Reason);
    }

    [Fact]
    public void CriteriaAreOnePerLineWithoutBulletsOrNumbers() =>
        Assert.Equal(["An order number is shown", "The basket is empty", "3 items are listed"],
            ChatGoals.ParseCriteria("- An order number is shown\n\n2. The basket is empty\r\n* 3 items are listed\n1) The basket is empty"));

    [Fact]
    public async Task GoalCheckRunsInThePersonaGuestAccount()
    {
        var store = new ChatStore("goals-check-" + Guid.NewGuid().ToString("N"));
        var chat = store.ActiveId;
        var shell = new RecordingShell();
        await using var runtime = new QemuRuntime(Path.GetTempPath());
        using var tools = new GuestTools(new GuestComputer(runtime), shell, enableGoals: true);
        var account = GuestAccount.For(DefaultPersonas.All[0], GuestProfile.QemuTinyCore);
        var created = await tools.ExecuteAsync("set_goals", """
            {"description":"Verify fixture","workingFolder":"/home/tc","successCriteria":[{"description":"Fixture passes","checkCommand":"echo goal-check-fixture","requiredProof":"human"}]}
            """, CancellationToken.None, account, chat, store.ProjectId);
        var goalId = Assert.IsType<string>(created.Metadata!["goalId"]);
        var scope = ChatGoals.ScopeId(store.ProjectId, chat);
        Assert.Equal(GoalProofKind.Check, Assert.Single(ChatGoals.Open().GetGoal(GoalCaller.ForHuman(scope), goalId).Criteria).RequiredProof);
        var check = await tools.ExecuteAsync("goal_check", JsonSerializer.Serialize(new { goalId }),
            CancellationToken.None, account, chat, store.ProjectId);
        Assert.Equal("Checks: 1 of 1 passed", check.Title);
        Assert.Contains("goal-check-fixture", shell.Script);
        Assert.Contains(account.User, shell.Script);
    }

    private sealed class GoalProvider(Queue<AIResponse> responses, Action? onRequest = null) : IAIProvider
    {
        public string Id => "goal-fixture";
        public int Requests { get; private set; }
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            Requests++;
            onRequest?.Invoke();
            return Task.FromResult(responses.Dequeue());
        }
    }

    private sealed class RecordingShell : IGuestShell
    {
        public string Script { get; private set; } = "";
        public Task<string> ExecuteAsync(string script, CancellationToken token = default)
        {
            Script = script;
            return Task.FromResult("goal-check-fixture\nExit code: 0");
        }
        public Task SynchronizeAsync(CancellationToken token) => Task.CompletedTask;
    }
}
