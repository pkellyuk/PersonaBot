using Automaton.AI.Director;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.DirectorCheck;

/// <summary>
/// Focused regression check for the Director's worker monitor summary.
/// Run: dotnet run --project src/Automaton.DirectorCheck
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var failures = new List<string>();
        CheckRunningWorker(failures);
        CheckFailedWorker(failures);

        if (failures.Count == 0)
        {
            Console.WriteLine("PASS: worker monitoring summary is concise, operational, and reasoning-safe.");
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
}
