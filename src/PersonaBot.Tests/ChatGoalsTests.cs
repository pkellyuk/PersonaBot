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
        var goal = goals.CreateGoal(caller, new GoalDraft { Description = "Verify checkout", WorkingFolder = "/home/tc" });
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

        var created = await tools.ExecuteAsync("set_goals", """{"description":"Verify checkout","workingFolder":"/home/tc"}""",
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
        var goal = goals.CreateGoal(caller, new GoalDraft { Description = "Verify checkout", WorkingFolder = "/home/tc" });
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

    private sealed class GoalProvider(Queue<AIResponse> responses) : IAIProvider
    {
        public string Id => "goal-fixture";
        public int Requests { get; private set; }
        public Task<AIResponse> GenerateResponseAsync(List<Message> messages, Dictionary<string, JsonSchema> tools, string model,
            double? temperature = null, int? maxTokens = null, CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null, RawStreamRecorder? rawStreamRecorder = null)
        {
            Requests++;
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
