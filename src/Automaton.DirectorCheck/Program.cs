using Automaton.AI.Director;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using System.Text.Json;

namespace Automaton.DirectorCheck;

/// <summary>
/// Focused regression check for the Director's worker monitor summary.
/// Run: dotnet run --project src/Automaton.DirectorCheck
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        var failures = new List<string>();
        CheckRunningWorker(failures);
        CheckFailedWorker(failures);
        await CheckDirectorToolAccessAsync(failures);
        CheckDirectorToolAccessConfig(failures);
        CheckWorkerActivityTracker(failures);
        CheckProactivePrompt(failures);
        CheckRoomStateIsAlwaysOffered(failures);

        if (failures.Count == 0)
        {
            Console.WriteLine("PASS: Director monitoring, proactivity, and tool-access checks passed.");
            return 0;
        }

        Console.WriteLine($"FAIL: {failures.Count} assertion(s)");
        foreach (var failure in failures)
        {
            Console.WriteLine($"  - {failure}");
        }

        return 1;
    }

    private static void CheckRunningWorker(List<string> failures)
    {
        var now = new DateTimeOffset(2026, 8, 13, 12, 0, 0, TimeSpan.Zero);
        var goal = new DirectorGoal
        {
            Id = "goal-running",
            Title = "Inspect the build",
            Status = DirectorGoalStatus.Running,
            LastStatus = "Running shell…",
            StartedAt = now.UtcDateTime.AddMinutes(-3)
        };
        var state = new ConversationState
        {
            LastSavedAt = now.AddSeconds(-12),
            Messages =
            [
                new Message
                {
                    Role = "assistant",
                    Content = "<think>PRIVATE PLAN</think>Found the relevant project and started validation.",
                    Parts =
                    [
                        new MessagePart { Type = "reasoning", Text = "PRIVATE CHAIN OF THOUGHT" },
                        Tool("call-1", "shell", "pending")
                    ]
                },
                new Message
                {
                    Role = "tool",
                    Parts = [Tool("call-1", "shell", "completed", "Build succeeded")]
                }
            ]
        };

        var summary = WorkerMonitorSummaryBuilder.Build(goal, state, now);
        ExpectContains(summary, "Status/activity: Running — Running shell…", "running activity", failures);
        ExpectContains(summary, "Found the relevant project and started validation.", "visible progress", failures);
        ExpectContains(summary, "shell (completed: Build succeeded)", "deduplicated completed tool", failures);
        ExpectContains(summary, "12s ago", "last activity", failures);
        ExpectContains(summary, "Errors: none", "no-error state", failures);
        ExpectContains(summary, "Completion: In progress", "in-progress completion", failures);
        ExpectNotContains(summary, "PRIVATE", "private reasoning redaction", failures);

        if (Count(summary, "shell (") != 1)
        {
            failures.Add("running worker: pending/completed records for one call were not deduplicated");
        }
    }

    private static void CheckFailedWorker(List<string> failures)
    {
        var now = new DateTimeOffset(2026, 8, 13, 12, 0, 0, TimeSpan.Zero);
        var finished = now.UtcDateTime.AddMinutes(-2);
        var goal = new DirectorGoal
        {
            Id = "goal-failed",
            Title = "Run deployment",
            Status = DirectorGoalStatus.Failed,
            LastStatus = "Running deploy…",
            Outcome = "Deployment process exited with code 1.",
            StartedAt = finished.AddMinutes(-4),
            FinishedAt = finished
        };
        var state = new ConversationState
        {
            LastSavedAt = now.AddMinutes(-2),
            Messages =
            [
                new Message
                {
                    Role = "tool",
                    Parts = [Tool("call-2", "shell", "error", error: "Command failed")]
                }
            ]
        };

        var summary = WorkerMonitorSummaryBuilder.Build(goal, state, now);
        ExpectContains(summary, "Errors: Command failed | Deployment process exited with code 1.", "error reporting", failures);
        ExpectContains(summary, "Completion: Failed at", "terminal completion", failures);
        ExpectContains(summary, "Outcome: Deployment process exited with code 1.", "terminal outcome", failures);
    }

    private static MessagePart Tool(string callId, string tool, string status, string? title = null, string? error = null) =>
        new()
        {
            Id = Guid.NewGuid().ToString(),
            Type = "tool",
            CallId = callId,
            Tool = tool,
            State = new ToolCallState { Status = status, Title = title, Error = error }
        };

    private static async Task CheckDirectorToolAccessAsync(List<string> failures)
    {
        var shared = new FakeRegistry(new StubTool("shell"));

        var restricted = new DirectorToolRegistry(shared);
        await restricted.RegisterAsync(new StubTool("queue_goal"));
        await restricted.RegisterAsync(new StubTool("say"));
        ExpectSet(await restricted.GetToolIdsAsync(), ["queue_goal", "say"], "restricted ids", failures);
        if (await restricted.GetToolAsync("shell") != null)
        {
            failures.Add("restricted lookup: shared shell tool was visible");
        }
        ExpectSet(
            (await restricted.GetToolDefinitionsAsync(new AgentModel())).Select(definition => definition.Id),
            ["queue_goal", "say"],
            "restricted definitions",
            failures);

        var full = new DirectorToolRegistry(shared, includeSharedTools: true);
        await full.RegisterAsync(new StubTool("queue_goal"));
        ExpectSet(await full.GetToolIdsAsync(), ["queue_goal", "shell"], "full ids", failures);
        if (await full.GetToolAsync("shell") == null)
        {
            failures.Add("full lookup: shared shell tool was not restored");
        }
        ExpectSet(
            (await full.GetToolDefinitionsAsync(new AgentModel())).Select(definition => definition.Id),
            ["queue_goal", "shell"],
            "full definitions",
            failures);
    }

    private static void CheckWorkerActivityTracker(List<string> failures)
    {
        var now = new DateTimeOffset(2026, 8, 16, 12, 0, 0, TimeSpan.Zero);
        var tracker = new WorkerActivityTracker(() => now);

        now = now.AddMinutes(2);
        if (!tracker.TryClaimInactive(TimeSpan.FromMinutes(2), out _))
        {
            failures.Add("inactivity tracker did not flag a worker at the threshold");
        }

        if (tracker.TryClaimInactive(TimeSpan.FromMinutes(2), out _))
        {
            failures.Add("inactivity tracker repeated an alert without new activity");
        }

        tracker.RecordActivity();
        now = now.AddMinutes(2);
        if (!tracker.TryClaimInactive(TimeSpan.FromMinutes(2), out _))
        {
            failures.Add("inactivity tracker did not rearm after worker activity");
        }
    }

    private static void CheckProactivePrompt(List<string> failures)
    {
        ExpectContains(
            DirectorConversationService.SystemPrompt,
            "Treat inactivity notices as a reason to call monitor_worker",
            "proactive inactivity prompt",
            failures);
        ExpectContains(
            DirectorConversationService.SystemPrompt,
            "follow up instead of silently waiting",
            "proactive follow-up prompt",
            failures);
    }

    private static void CheckDirectorToolAccessConfig(List<string> failures)
    {
        var defaults = JsonSerializer.Deserialize<AppConfig>("{}");
        if (defaults?.EnableDirectorFullToolAccess != false)
        {
            failures.Add("config default: Director full tool access was not disabled");
        }

        var optedIn = JsonSerializer.Deserialize<AppConfig>("{\"enableDirectorFullToolAccess\":true}");
        if (optedIn?.EnableDirectorFullToolAccess != true)
        {
            failures.Add("config opt-in: explicit Director full tool access was not enabled");
        }
    }

    private static void ExpectSet(
        IEnumerable<string> actual,
        IEnumerable<string> expected,
        string label,
        List<string> failures)
    {
        var actualSet = actual.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectedSet = expected.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actualSet.SetEquals(expectedSet))
        {
            failures.Add($"{label}: expected [{string.Join(", ", expectedSet)}], got [{string.Join(", ", actualSet)}]");
        }
    }

    private static void ExpectContains(string value, string expected, string label, List<string> failures)
    {
        if (!value.Contains(expected, StringComparison.Ordinal))
        {
            failures.Add($"{label}: missing '{expected}'");
        }
    }

    private static void ExpectNotContains(string value, string unexpected, string label, List<string> failures)
    {
        if (value.Contains(unexpected, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"{label}: unexpectedly contained '{unexpected}'");
        }
    }

    private static int Count(string value, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    /// <summary>
    /// The Director must always be able to find out what it can see.
    ///
    /// It exposes only a slice of its tools per turn, and anything outside the always-on
    /// set is reachable only when a word from the tool's id appears in what the human
    /// said. "What can you see?", "is anyone in there?" and "did I leave the light on?"
    /// share no word with "room_state" - so with the tool outside that set the Director
    /// was asked what it could see, given no way to find out, and answered honestly that
    /// it could not. Meanwhile the room watch held a current description of the room.
    /// </summary>
    private static void CheckRoomStateIsAlwaysOffered(List<string> failures)
    {
        var available = new Dictionary<string, JsonSchema>(StringComparer.OrdinalIgnoreCase)
        {
            ["room_state"] = new() { Type = "object" },
            ["say"] = new() { Type = "object" },
            ["list_goals"] = new() { Type = "object" },
            ["shell"] = new() { Type = "object" }
        };

        // Deliberately phrased the way a person actually asks, with no word in common
        // with the tool's id.
        string[] questions =
        [
            "what can you see?",
            "is anyone there?",
            "did I leave the light on?",
            "anything happening behind me?",
            "hello",
            string.Empty
        ];

        foreach (var question in questions)
        {
            var context = new ToolContext
            {
                Messages =
                [
                    new Message { Role = "user", Content = question }
                ]
            };

            var selected = DirectorConversationService.FilterDirectorToolSchemas(context, available);

            if (!selected.ContainsKey("room_state"))
            {
                failures.Add($"room_state was not offered for '{question}' - the Director cannot answer it");
            }
        }

        // And the filter must still be a filter: a tool nobody asked for stays out.
        var quiet = new ToolContext
        {
            Messages = [new Message { Role = "user", Content = "hello" }]
        };
        var quietSelection = DirectorConversationService.FilterDirectorToolSchemas(quiet, available);
        if (quietSelection.ContainsKey("shell"))
        {
            failures.Add("the tool filter offered 'shell' for a greeting, so it is no longer filtering");
        }
    }

    private sealed class StubTool(string id) : ITool
    {
        public string Id { get; } = id;
        public string Description => $"Stub {Id}";
        public JsonSchema Parameters { get; } = new();
        public Task<ToolResult> ExecuteAsync(string args, ToolContext context) =>
            Task.FromResult(new ToolResult { Title = Id });
    }

    private sealed class FakeRegistry(params ITool[] tools) : IToolRegistry
    {
        private readonly Dictionary<string, ITool> _tools = tools.ToDictionary(tool => tool.Id, StringComparer.OrdinalIgnoreCase);

        public Task RegisterAsync(ITool tool)
        {
            _tools[tool.Id] = tool;
            return Task.CompletedTask;
        }

        public Task<bool> UnregisterAsync(string toolId) => Task.FromResult(_tools.Remove(toolId));

        public Task<ITool?> GetToolAsync(string toolId) =>
            Task.FromResult(_tools.TryGetValue(toolId, out var tool) ? tool : null);

        public Task<List<string>> GetToolIdsAsync() => Task.FromResult(_tools.Keys.ToList());

        public Task<List<ToolDefinition>> GetToolDefinitionsAsync(AgentModel model, AgentInfo? agent = null) =>
            Task.FromResult(_tools.Values.Select(tool => new ToolDefinition
            {
                Id = tool.Id,
                Description = tool.Description,
                Parameters = tool.Parameters
            }).ToList());
    }
}
