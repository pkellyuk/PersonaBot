using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.AI.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;
using Xunit;

namespace Automaton.Desktop.Tests;

/// <summary>
/// What a role is shown of the turn: the tool calls it made and what they returned, the goal and
/// task list, and - for the "When a goal task is marked done" trigger - whether it claimed progress.
/// </summary>
public sealed class RoleTurnContextTests
{
    private static Message User(string text) => new() { Role = "user", Content = text };

    private static Message Call(string callId, string tool, Dictionary<string, object> input, string text = "") => new()
    {
        Role = "assistant",
        Content = text,
        Parts = [new MessagePart { Type = "tool", Tool = tool, CallId = callId, State = new ToolCallState { Status = "completed", Input = input } }]
    };

    private static Message Result(string callId, string tool, string output, bool failed = false) => new()
    {
        Role = "tool",
        Content = output,
        Parts = [new MessagePart { Type = "tool", Tool = tool, CallId = callId, State = new ToolCallState { Status = failed ? "error" : "completed", Error = failed ? output : null } }]
    };

    private static Message Reply(string text) => new() { Role = "assistant", Content = text };

    private static Dictionary<string, object> Args(params (string Key, object Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    [Fact]
    public void TheTurnsCallsAreListedWithTheirResults_AndFailuresStandOut()
    {
        List<Message> messages =
        [
            User("an earlier question"),
            Call("old", "read", Args(("path", "old.txt"))),
            Result("old", "read", "old contents"),
            User("run the tests"),
            Call("c1", "bash", Args(("command", "dotnet test"))),
            Result("c1", "bash", "Build FAILED. 3 errors", failed: true),
            Reply("All tests pass.")
        ];

        var activity = RoleExecutionService.DescribeTurnToolActivity(messages, "run the tests");

        Assert.Equal(1, activity.CallCount);
        Assert.Contains("1. bash {\"command\":\"dotnet test\"} -> FAILED: Build FAILED. 3 errors", activity.Text);
        Assert.DoesNotContain("old.txt", activity.Text);
        Assert.Null(activity.GoalWorkMarkedDone);
    }

    [Fact]
    public void ANudgeMidTurn_DoesNotCutTheTurnShort()
    {
        List<Message> messages =
        [
            User("fix the parser"),
            Call("c1", "edit", Args(("file", "Parser.cs"))),
            Result("c1", "edit", "edited"),
            User("[SYSTEM] Your previous response was rejected. Call the appropriate tool now."),
            Call("c2", "bash", Args(("command", "dotnet build"))),
            Result("c2", "bash", "Build succeeded")
        ];

        var activity = RoleExecutionService.DescribeTurnToolActivity(messages, "fix the parser");

        Assert.Equal(2, activity.CallCount);
        Assert.Contains("Parser.cs", activity.Text);
        Assert.Contains("Build succeeded", activity.Text);
    }

    [Fact]
    public void MarkingAGoalTaskDone_IsRecognised_ButStartingOneOrFailingIsNot()
    {
        JsonElement Json(string value) => JsonDocument.Parse($"\"{value}\"").RootElement;
        List<Message> messages =
        [
            User("carry on"),
            Call("c1", "goal_task", Args(("goalId", "G1"), ("task", "T1"), ("status", Json("doing")))),
            Result("c1", "goal_task", "T1 is Doing"),
            Call("c2", "goal_task", Args(("goalId", "G1"), ("task", "T1"), ("status", Json("done")))),
            Result("c2", "goal_task", "T1 is Done"),
            Call("c3", "goal_task", Args(("goalId", "G1"), ("task", "T2"), ("status", Json("done")))),
            Result("c3", "goal_task", "T2 cannot be done: it depends on T1", failed: true)
        ];

        var activity = RoleExecutionService.DescribeTurnToolActivity(messages, "carry on");

        Assert.Equal("goal_task T1 -> done", activity.GoalWorkMarkedDone);
    }

    [Fact]
    public void CompletingTheGoal_IsRecognised()
    {
        List<Message> messages =
        [
            User("finish up"),
            Call("c1", "goal_complete", Args(("goalId", "G1"))),
            Result("c1", "goal_complete", "G1 is awaiting review")
        ];

        Assert.NotNull(RoleExecutionService.DescribeTurnToolActivity(messages, "finish up").GoalWorkMarkedDone);
    }

    [Fact]
    public void AVeryBusyTurn_KeepsItsFirstAndLastCalls()
    {
        var messages = new List<Message> { User("do everything") };
        for (var index = 0; index < 200; index++)
        {
            messages.Add(Call($"c{index}", "bash", Args(("command", $"step {index}"))));
            messages.Add(Result($"c{index}", "bash", new string('x', 200)));
        }

        var activity = RoleExecutionService.DescribeTurnToolActivity(messages, "do everything");

        Assert.Equal(200, activity.CallCount);
        Assert.True(activity.Text.Length <= RoleExecutionService.MaxToolActivityChars + 100, $"was {activity.Text.Length}");
        Assert.Contains("step 0\"", activity.Text);
        Assert.Contains("step 199\"", activity.Text);
        Assert.Contains("call(s) in between left out", activity.Text);
    }

    [Theory]
    [InlineData("goal_task T1 -> done", true)]
    [InlineData(null, false)]
    public void TheGoalTrigger_FiresOnlyWhenGoalWorkWasMarkedDone(string? marked, bool expected)
    {
        var role = new AgentConfig { InvokeWhen = AgentInvocationMode.WhenGoalWorkIsMarkedDone, SystemPrompt = "x" };
        var context = new RoleExecutionContext("u", "a", new GitWorkingTreeSnapshot(false, "", "", "", ""), GoalWorkMarkedDone: marked);

        Assert.Equal(expected, RoleExecutionService.ShouldRunRoleForContext(role, context));
    }

    private sealed class CapturingProvider : IAIProvider
    {
        public string Id => "capture";

        public List<Message> Seen { get; } = new();

        public Task<AIResponse> GenerateResponseAsync(
            List<Message> messages,
            Dictionary<string, JsonSchema> tools,
            string model,
            double? temperature = null,
            int? maxTokens = null,
            CancellationToken cancellationToken = default,
            Action<string>? textDeltaCallback = null,
            RawStreamRecorder? rawStreamRecorder = null)
        {
            Seen.AddRange(messages);
            return Task.FromResult(new AIResponse { Text = "NO_ACTION", FinishReason = "stop" });
        }
    }

    [Fact]
    public async Task TheRoleIsShownTheCallsTheGoalAndTheTaskList_AndToldToCheckTheClaim()
    {
        var provider = new CapturingProvider();
        var config = new AppConfig
        {
            Agents = new Dictionary<string, AgentConfig>
            {
                ["critic"] = new() { Name = "Critic", SystemPrompt = "Be harsh.", InvokeWhen = AgentInvocationMode.WhenGoalWorkIsMarkedDone }
            }
        };
        List<Message> messages =
        [
            User("carry on"),
            Call("c1", "goal_task", Args(("task", "T1"), ("status", "done"))),
            Result("c1", "goal_task", "T1 is Done"),
            Reply("T1 is finished.")
        ];

        await RoleExecutionService.RunRolesAsync(
            config,
            provider,
            "model",
            maxTokens: 4096,
            messages,
            workingDirectory: null,
            projectPath: null,
            latestUserMessage: "carry on",
            isAutomationTurn: false,
            onRoleFailed: null,
            CancellationToken.None,
            workContext: new RoleWorkContext("GOAL BRIEF TEXT", "[x] design the tables"));

        var prompt = Assert.Single(provider.Seen, message => message.Role == "user").Content;
        Assert.Contains("Tool calls this turn", prompt);
        Assert.Contains("goal_task", prompt);
        Assert.Contains("GOAL BRIEF TEXT", prompt);
        Assert.Contains("[x] design the tables", prompt);
        Assert.Contains("This turn marked goal work done (goal_task T1 -> done)", prompt);
        Assert.Contains("not against its own description of them", prompt);
    }

    [Fact]
    public void TheTaskListIsOneLinePerItem()
    {
        var text = RoleExecutionService.DescribeTaskList(
        [
            new Automaton.Core.Services.TaskLists.TaskListItem { Text = "design", Status = "completed" },
            new Automaton.Core.Services.TaskLists.TaskListItem { Text = "build", Status = "in_progress" },
            new Automaton.Core.Services.TaskLists.TaskListItem { Text = "ship", Status = "pending" }
        ]);

        Assert.Equal("[x] design\n[~] build\n[ ] ship", text);
        Assert.Null(RoleExecutionService.DescribeTaskList([]));
    }
}
