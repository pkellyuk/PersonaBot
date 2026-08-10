using System.Text.Json;
using System.Runtime.CompilerServices;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.AI.Director;

/// <summary>
/// Shared plumbing for the Director's tools: argument parsing, entry/exit logging, and
/// turning an exception into a result the model can read rather than a thrown error
/// that kills the turn.
/// </summary>
public abstract class DirectorToolBase : ITool
{
    private static readonly ConditionalWeakTable<ToolContext, ExecutedToolCalls> ExecutedCallsByTurn = new();

    private sealed class ExecutedToolCalls
    {
        public object SyncRoot { get; } = new();
        public HashSet<string> Signatures { get; } = new(StringComparer.Ordinal);
    }

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public abstract string Id { get; }
    public abstract string Description { get; }
    public abstract JsonSchema Parameters { get; }

    protected abstract Task<string> RunAsync(JsonElement args, ToolContext context);

    public async Task<ToolResult> ExecuteAsync(string args, ToolContext context)
    {
        AutomatonDebug.Log($"[DirectorTool.{Id}] ExecuteAsync - entry, args={Truncate(args)}");

        try
        {
            JsonElement parsed = default;
            if (!string.IsNullOrWhiteSpace(args))
            {
                using var document = JsonDocument.Parse(args, ParseOptions);
                parsed = document.RootElement.Clone();
            }

            var calls = ExecutedCallsByTurn.GetValue(context, _ => new ExecutedToolCalls());
            var signature = $"{Id}\n{(parsed.ValueKind == JsonValueKind.Undefined ? string.Empty : parsed.GetRawText())}";
            lock (calls.SyncRoot)
            {
                if (!calls.Signatures.Add(signature))
                {
                    var blocked = $"Repeated {Id} call blocked: these exact arguments already ran in this turn. " +
                                  "Use the earlier result and give the human a final response; do not call it again.";
                    AutomatonDebug.LogWarning($"[DirectorTool.{Id}] {blocked}");
                    return new ToolResult { Title = $"{Id} repetition blocked", Output = blocked };
                }
            }

            var output = await RunAsync(parsed, context).ConfigureAwait(false);

            AutomatonDebug.Log($"[DirectorTool.{Id}] ExecuteAsync - exit, output={Truncate(output)}");
            return new ToolResult { Title = Id, Output = output };
        }
        catch (Exception ex)
        {
            // Returned rather than thrown: a malformed argument should be something the
            // Director can apologise for and retry, not something that ends the turn.
            AutomatonDebug.LogError($"[DirectorTool.{Id}] ExecuteAsync - failed: {ex.Message}");
            return new ToolResult { Title = $"{Id} failed", Output = $"Error: {ex.Message}" };
        }
    }

    protected static string? GetString(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.ToString()
        };
    }

    protected static int? GetInt(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        // Models routinely send numbers as strings.
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    /// <summary>
    /// Renders a goal as one line the model can read back aloud without further work.
    /// </summary>
    protected static string Describe(DirectorGoal goal)
    {
        var line = $"[{goal.Id}] {goal.Title} — {goal.Status}";

        if (goal.Status == DirectorGoalStatus.Running && !string.IsNullOrWhiteSpace(goal.LastStatus))
        {
            line += $" ({goal.LastStatus})";
        }

        if (goal.Status == DirectorGoalStatus.Blocked && !string.IsNullOrWhiteSpace(goal.BlockedQuestion))
        {
            line += $" — needs an answer: {goal.BlockedQuestion}";
        }

        var elapsed = goal.Elapsed;
        if (elapsed != null)
        {
            line += elapsed.Value.TotalMinutes >= 1
                ? $" — {(int)elapsed.Value.TotalMinutes} min"
                : $" — {(int)elapsed.Value.TotalSeconds}s";
        }

        return line;
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "(empty)";
        }

        return value.Length <= 200 ? value : value[..200] + "…";
    }
}

/// <summary>Adds a goal to the back of the queue.</summary>
public sealed class QueueGoalTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;
    private readonly Func<string> _defaultWorkingDirectory;
    private readonly Func<DirectorConversationScope?> _scope;

    public QueueGoalTool(
        DirectorGoalService goals,
        Func<string> defaultWorkingDirectory,
        Func<DirectorConversationScope?>? scope = null)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _defaultWorkingDirectory = defaultWorkingDirectory ?? throw new ArgumentNullException(nameof(defaultWorkingDirectory));
        _scope = scope ?? (() => null);
    }

    public override string Id => "queue_goal";

    public override string Description =>
        "Add a goal to the work queue. Use this whenever the human asks for something to be done. " +
        "Does not start it - use start_goal for that.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["title"] = new() { Type = "string", Description = "Short name for the goal, in the human's own words." },
            ["detail"] = new() { Type = "string", Description = "Any further instruction the human gave. Optional." },
            ["workingDirectory"] = new() { Type = "string", Description = "Directory the worker should run in. Optional; defaults to the current workspace." }
        },
        Required = new List<string> { "title" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var title = GetString(args, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return "Error: a goal needs a title.";
        }

        var activeScope = _scope();
        var directory = GetString(args, "workingDirectory");
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = activeScope?.WorkingDirectory ?? _defaultWorkingDirectory();
        }

        var result = await _goals.QueueUniqueActiveAsync(new DirectorGoal
        {
            Title = title.Trim(),
            Detail = GetString(args, "detail"),
            WorkingDirectory = directory,
            ProjectId = activeScope?.ProjectId ?? context?.ProjectId,
            OriginatingThreadId = activeScope?.ThreadId,
            OriginatingSessionKey = activeScope?.SessionKey
        }).ConfigureAwait(false);

        var goal = result.Goal;

        if (!result.Created)
        {
            return $"Not queued again: [{goal.Id}] \"{goal.Title}\" is already {goal.Status}. Use that existing goal.";
        }

        var queuedCount = await _goals.CountAsync(DirectorGoalStatus.Queued).ConfigureAwait(false);
        return $"Queued [{goal.Id}] \"{goal.Title}\". {queuedCount} goal(s) now waiting.";
    }
}

/// <summary>Lists the queue and the roster.</summary>
public sealed class ListGoalsTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;

    public ListGoalsTool(DirectorGoalService goals)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "list_goals";

    public override string Description =>
        "List goals. With no status, lists everything still active (running, blocked, then queued in order). " +
        "Use this before answering any question about what is going on.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["status"] = new()
            {
                Type = "string",
                Description = "Filter to one status. Omit for everything still active.",
                Enum = Enum.GetNames<DirectorGoalStatus>().ToList()
            }
        }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var statusText = GetString(args, "status");

        List<DirectorGoal> goals;
        if (string.IsNullOrWhiteSpace(statusText))
        {
            goals = await _goals.ListActiveAsync().ConfigureAwait(false);
        }
        else if (Enum.TryParse<DirectorGoalStatus>(statusText, ignoreCase: true, out var status))
        {
            goals = await _goals.ListAsync(status).ConfigureAwait(false);
        }
        else
        {
            return $"Error: '{statusText}' is not a status. Use one of: {string.Join(", ", Enum.GetNames<DirectorGoalStatus>())}.";
        }

        if (goals.Count == 0)
        {
            return string.IsNullOrWhiteSpace(statusText) ? "Nothing active." : $"No {statusText} goals.";
        }

        return string.Join("\n", goals.Select(Describe));
    }
}

/// <summary>Dispatches a goal to a worker.</summary>
public sealed class StartGoalTool : DirectorToolBase
{
    private readonly VoiceDirectorService _director;
    private readonly DirectorGoalService _goals;

    public StartGoalTool(VoiceDirectorService director, DirectorGoalService goals)
    {
        _director = director ?? throw new ArgumentNullException(nameof(director));
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "start_goal";

    public override string Description =>
        "Put a worker on a goal. With no goalId, starts the next one in the queue. " +
        "Returns immediately - the worker runs in the background.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "Goal to start. Omit to start the next queued goal." }
        }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var goalId = GetString(args, "goalId");

        var started = string.IsNullOrWhiteSpace(goalId)
            ? await _director.DispatchNextAsync().ConfigureAwait(false)
            : await _director.StartGoalAsync(goalId).ConfigureAwait(false);

        if (started != null)
        {
            return $"Started [{started.Id}] \"{started.Title}\". {_director.RunningCount} worker(s) now running.";
        }

        // Say why, so the Director can explain rather than just report failure.
        if (!_director.HasFreeSlot)
        {
            return $"Not started: all {_director.MaxConcurrentWorkers} worker slot(s) are busy.";
        }

        if (string.IsNullOrWhiteSpace(goalId))
        {
            return "Not started: the queue is empty.";
        }

        var goal = await _goals.GetAsync(goalId).ConfigureAwait(false);
        if (goal == null)
        {
            return $"Not started: no goal with id {goalId}.";
        }

        return goal.IsTerminal
            ? $"Not started: \"{goal.Title}\" already finished ({goal.Status})."
            : $"Not started: \"{goal.Title}\" is already running.";
    }
}

/// <summary>Cancels a queued, blocked, or running goal.</summary>
public sealed class StopGoalTool : DirectorToolBase
{
    private readonly VoiceDirectorService _director;
    private readonly DirectorGoalService _goals;

    public StopGoalTool(VoiceDirectorService director, DirectorGoalService goals)
    {
        _director = director ?? throw new ArgumentNullException(nameof(director));
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "stop_goal";

    public override string Description =>
        "Cancel a goal. Running work is stopped; queued or blocked work is removed from the active queue. " +
        "The goal remains in history as cancelled.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "Goal whose worker should be stopped." }
        },
        Required = new List<string> { "goalId" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var goalId = GetString(args, "goalId");
        if (string.IsNullOrWhiteSpace(goalId))
        {
            return "Error: goalId is required.";
        }

        var goal = await _goals.GetAsync(goalId).ConfigureAwait(false);
        if (goal == null)
        {
            return $"Nothing to cancel: no goal with id {goalId}.";
        }

        if (goal.IsTerminal)
        {
            return $"Nothing to cancel: \"{goal.Title}\" already finished ({goal.Status}).";
        }

        if (goal.Status == DirectorGoalStatus.Running)
        {
            return _director.StopGoal(goalId)
                ? $"Stopping [{goalId}] \"{goal.Title}\"."
                : $"Nothing to stop: [{goalId}] is not currently running.";
        }

        await _goals.MarkFinishedAsync(
            goalId,
            DirectorGoalStatus.Cancelled,
            "Cancelled before dispatch.").ConfigureAwait(false);
        return $"Cancelled [{goalId}] \"{goal.Title}\" and removed it from the active queue.";
    }
}

/// <summary>Moves a goal within the queue.</summary>
public sealed class ReprioritiseGoalTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;

    public ReprioritiseGoalTool(DirectorGoalService goals)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "reprioritise";

    public override string Description =>
        "Move a queued goal to a new place in the queue. Position 0 means next to run.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "Goal to move." },
            ["position"] = new() { Type = "integer", Description = "New position. 0 is next to run. Out-of-range values move it to the end." }
        },
        Required = new List<string> { "goalId", "position" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var goalId = GetString(args, "goalId");
        if (string.IsNullOrWhiteSpace(goalId))
        {
            return "Error: goalId is required.";
        }

        var position = GetInt(args, "position");
        if (position == null)
        {
            return "Error: position is required and must be a number.";
        }

        var moved = await _goals.ReprioritiseAsync(goalId, position.Value).ConfigureAwait(false);
        if (moved == null)
        {
            return $"Error: no goal with id {goalId}.";
        }

        if (moved.Status != DirectorGoalStatus.Queued)
        {
            return $"\"{moved.Title}\" is {moved.Status}, not queued, so the queue order does not apply to it.";
        }

        var queue = await _goals.ListAsync(DirectorGoalStatus.Queued).ConfigureAwait(false);
        var index = queue.FindIndex(g => g.Id == moved.Id);
        return $"Moved \"{moved.Title}\" to position {index} of {queue.Count} in the queue.";
    }
}

/// <summary>Reports what a worker is doing right now.</summary>
public sealed class WorkerStatusTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;
    private readonly VoiceDirectorService _director;

    public WorkerStatusTool(DirectorGoalService goals, VoiceDirectorService director)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _director = director ?? throw new ArgumentNullException(nameof(director));
    }

    public override string Id => "worker_status";

    public override string Description =>
        "What a worker is doing right now. With no goalId, reports every running worker. " +
        "Use this for 'how's it going' questions.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "Goal to report on. Omit for all running workers." }
        }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var goalId = GetString(args, "goalId");

        if (!string.IsNullOrWhiteSpace(goalId))
        {
            var goal = await _goals.GetAsync(goalId).ConfigureAwait(false);
            return goal == null ? $"No goal with id {goalId}." : Describe(goal);
        }

        var runningIds = _director.RunningGoalIds;
        if (runningIds.Count == 0)
        {
            var queued = await _goals.CountAsync(DirectorGoalStatus.Queued).ConfigureAwait(false);
            return queued == 0
                ? "No workers running and nothing queued."
                : $"No workers running. {queued} goal(s) waiting to start.";
        }

        var lines = new List<string>();
        foreach (var id in runningIds)
        {
            var goal = await _goals.GetAsync(id).ConfigureAwait(false);
            if (goal != null)
            {
                lines.Add(Describe(goal));
            }
        }

        return string.Join("\n", lines);
    }
}

/// <summary>Reports what a finished worker actually did.</summary>
public sealed class WorkerOutcomeTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;

    public WorkerOutcomeTool(DirectorGoalService goals)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "worker_outcome";

    public override string Description =>
        "The closing summary a finished worker left. Use this for 'what did it do' questions.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "Goal to report on." }
        },
        Required = new List<string> { "goalId" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var goalId = GetString(args, "goalId");
        if (string.IsNullOrWhiteSpace(goalId))
        {
            return "Error: goalId is required.";
        }

        var goal = await _goals.GetAsync(goalId).ConfigureAwait(false);
        if (goal == null)
        {
            return $"No goal with id {goalId}.";
        }

        if (!goal.IsTerminal)
        {
            return $"\"{goal.Title}\" has not finished yet - it is {goal.Status}.";
        }

        var outcome = string.IsNullOrWhiteSpace(goal.Outcome) ? "(the worker left no summary)" : goal.Outcome;
        return $"\"{goal.Title}\" ({goal.Status}): {outcome}";
    }
}

/// <summary>Passes the human's answer back to a blocked worker.</summary>
public sealed class AnswerWorkerTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;

    public AnswerWorkerTool(DirectorGoalService goals)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "answer_worker";

    public override string Description =>
        "Give a blocked worker the answer it was waiting for. The goal goes back in the queue.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "The blocked goal." },
            ["answer"] = new() { Type = "string", Description = "The human's answer, in their words." }
        },
        Required = new List<string> { "goalId", "answer" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var goalId = GetString(args, "goalId");
        if (string.IsNullOrWhiteSpace(goalId))
        {
            return "Error: goalId is required.";
        }

        var answer = GetString(args, "answer");
        if (string.IsNullOrWhiteSpace(answer))
        {
            return "Error: answer is required.";
        }

        var goal = await _goals.GetAsync(goalId).ConfigureAwait(false);
        if (goal == null)
        {
            return $"No goal with id {goalId}.";
        }

        if (goal.Status != DirectorGoalStatus.Blocked)
        {
            return $"\"{goal.Title}\" is not blocked - it is {goal.Status}.";
        }

        await _goals.RecordAnswerAsync(goalId, answer).ConfigureAwait(false);
        return $"Answer recorded for \"{goal.Title}\". It is back in the queue and will pick that up when it restarts.";
    }
}

/// <summary>Speaks to the human mid-turn.</summary>
public sealed class SayTool : DirectorToolBase
{
    private readonly Action<string> _say;

    public SayTool(Action<string> say)
    {
        _say = say ?? throw new ArgumentNullException(nameof(say));
    }

    public override string Id => "say";

    public override string Description =>
        "Say something to the human immediately, before the rest of your turn finishes. " +
        "Only for when you are about to do something slow and they should not sit in silence. " +
        "Your final reply is spoken automatically - do not use this to deliver it.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["text"] = new() { Type = "string", Description = "What to say. One short spoken sentence." }
        },
        Required = new List<string> { "text" }
    };

    protected override Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var text = GetString(args, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult("Error: text is required.");
        }

        _say(text.Trim());
        return Task.FromResult("Said.");
    }
}
