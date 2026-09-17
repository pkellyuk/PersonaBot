using Automaton.Core.Services.Goals;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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

        if (!string.IsNullOrWhiteSpace(goal.ProjectGoalId))
        {
            line += $" (task of project goal {goal.ProjectGoalId}{(goal.ChainProjectGoal ? ", carrying on down its plan" : string.Empty)})";
        }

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

    private readonly Func<GoalTrackingService> _goalTracking;

    public QueueGoalTool(
        DirectorGoalService goals,
        Func<string> defaultWorkingDirectory,
        Func<DirectorConversationScope?>? scope = null,
        Func<GoalTrackingService>? goalTracking = null)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _defaultWorkingDirectory = defaultWorkingDirectory ?? throw new ArgumentNullException(nameof(defaultWorkingDirectory));
        _scope = scope ?? (() => null);
        _goalTracking = goalTracking ?? (() => new GoalTrackingService());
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
            ["workingDirectory"] = new() { Type = "string", Description = "Directory the worker should run in. Optional; defaults to the current workspace." },
            ["projectId"] = new() { Type = "string", Description = "Only with projectGoalId: the project that goal belongs to." },
            ["projectGoalId"] = new() { Type = "string", Description = "Optional. Queue one task of this tracked project goal, so the worker's result is recorded against it. Needs projectId." },
            ["task"] = new() { Type = "string", Description = "Only with projectGoalId: the task to work on, e.g. T3. Omit for the goal's next runnable task." }
        },
        Required = new List<string> { "title" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var projectGoalId = GetString(args, "projectGoalId");
        if (!string.IsNullOrWhiteSpace(projectGoalId))
        {
            return await QueueProjectGoalTool.QueueTaskAsync(_goals, _goalTracking, _scope(), _defaultWorkingDirectory(),
                GetString(args, "projectId"), projectGoalId!, GetString(args, "task"), chain: false, GetString(args, "detail")).ConfigureAwait(false);
        }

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

/// <summary>
/// Puts a tracked project goal to work: queues its next runnable task, and when that is done
/// the one after, until none is left or one blocks. The Director's equivalent of the automaton
/// loop (GOALSUPDATE.md 8.1).
/// </summary>
public sealed class QueueProjectGoalTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;
    private readonly Func<string> _defaultWorkingDirectory;
    private readonly Func<DirectorConversationScope?> _scope;
    private readonly Func<GoalTrackingService> _goalTracking;

    public QueueProjectGoalTool(
        DirectorGoalService goals,
        Func<string> defaultWorkingDirectory,
        Func<DirectorConversationScope?>? scope = null,
        Func<GoalTrackingService>? goalTracking = null)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _defaultWorkingDirectory = defaultWorkingDirectory ?? throw new ArgumentNullException(nameof(defaultWorkingDirectory));
        _scope = scope ?? (() => null);
        _goalTracking = goalTracking ?? (() => new GoalTrackingService());
    }

    public override string Id => "queue_project_goal";

    public override string Description =>
        "Put workers on a tracked project goal. Queues its next runnable task, and each time a task is finished queues the one after, " +
        "until the plan is done or a task blocks. Does not start anything - use start_goal for that.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["projectId"] = new() { Type = "string", Description = "The project the goal belongs to." },
            ["projectGoalId"] = new() { Type = "string", Description = "The tracked project goal to work through." }
        },
        Required = new List<string> { "projectId", "projectGoalId" }
    };

    protected override Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        return QueueTaskAsync(_goals, _goalTracking, _scope(), _defaultWorkingDirectory(),
            GetString(args, "projectId"), GetString(args, "projectGoalId") ?? string.Empty, null, chain: true, null);
    }

    /// <summary>
    /// The Director is not confined to a project, so it names one, and the goal is validated
    /// against it: a goal id from another project is "not found", here as everywhere.
    /// </summary>
    internal static async Task<string> QueueTaskAsync(
        DirectorGoalService goals,
        Func<GoalTrackingService> goalTracking,
        DirectorConversationScope? scope,
        string defaultWorkingDirectory,
        string? projectId,
        string projectGoalId,
        string? taskRef,
        bool chain,
        string? extraDetail)
    {
        var project = string.IsNullOrWhiteSpace(projectId) ? scope?.ProjectId : projectId;
        if (string.IsNullOrWhiteSpace(project))
        {
            return "Error: projectId is required to queue a project goal.";
        }

        if (string.IsNullOrWhiteSpace(projectGoalId))
        {
            return "Error: projectGoalId is required.";
        }

        try
        {
            var (goal, task) = await Task.Run(() => goalTracking().ResolveTaskForQueue(project!, projectGoalId.Trim(), taskRef)).ConfigureAwait(false);
            var directorGoal = VoiceDirectorService.ForTask(goal, task, scope?.WorkingDirectory ?? defaultWorkingDirectory, chain);
            directorGoal.OriginatingThreadId = scope?.ThreadId;
            directorGoal.OriginatingSessionKey = scope?.SessionKey;
            if (!string.IsNullOrWhiteSpace(extraDetail))
            {
                directorGoal.Detail = $"{directorGoal.Detail}\n\n{extraDetail!.Trim()}";
            }

            var result = await goals.QueueUniqueActiveAsync(directorGoal).ConfigureAwait(false);
            if (!result.Created)
            {
                return $"Not queued again: [{result.Goal.Id}] \"{result.Goal.Title}\" is already {result.Goal.Status}. Use that existing goal.";
            }

            var waiting = await goals.CountAsync(DirectorGoalStatus.Queued).ConfigureAwait(false);
            return $"Queued [{result.Goal.Id}] \"{result.Goal.Title}\" - task {task.ShortId} of \"{goal.Title}\"" +
                   (chain ? ", and the tasks after it as each is finished" : string.Empty) +
                   $". {waiting} goal(s) now waiting.";
        }
        catch (GoalNotFoundException)
        {
            return $"Error: there is no goal {projectGoalId} in project {project}.";
        }
        catch (GoalRuleException ex)
        {
            return $"Not queued: {ex.Message}";
        }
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

/// <summary>Provides a concise operational snapshot of one worker.</summary>
public sealed class MonitorWorkerTool : DirectorToolBase
{
    private readonly DirectorGoalService _goals;

    public MonitorWorkerTool(DirectorGoalService goals)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
    }

    public override string Id => "monitor_worker";

    public override string Description =>
        "Monitor one worker in detail: current activity, recent visible progress and tool activity, " +
        "last activity, errors, and completion state. Never returns private reasoning.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["goalId"] = new() { Type = "string", Description = "Goal whose worker should be monitored." }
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

        ConversationState? workerState = null;
        if (!string.IsNullOrWhiteSpace(goal.WorkerStateId))
        {
            workerState = await new ConversationPersistenceService(goal.WorkerStateId)
                .LoadStateAsync()
                .ConfigureAwait(false);
        }

        return WorkerMonitorSummaryBuilder.Build(goal, workerState, DateTimeOffset.UtcNow);
    }
}

/// <summary>
/// Builds the monitor response from persisted operational data. Reasoning parts and
/// inline thinking spans are deliberately excluded from every reported field.
/// </summary>
internal static partial class WorkerMonitorSummaryBuilder
{
    private const int MaxRecentReports = 3;
    private const int MaxRecentTools = 4;
    private const int MaxErrors = 3;
    private const int MaxLineLength = 180;

    [GeneratedRegex(@"<think\b[^>]*>.*?</think\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CompleteThinkSpanRegex();

    [GeneratedRegex(@"<think\b[^>]*>.*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UnterminatedThinkSpanRegex();

    [GeneratedRegex(@"</?think\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    internal static string Build(DirectorGoal goal, ConversationState? state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(goal);

        var messages = state?.Messages ?? [];
        var reports = messages
            .Where(message => string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            .Select(message => VisibleText(message.Content))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .TakeLast(MaxRecentReports)
            .ToList();

        var toolParts = messages
            .SelectMany(message => message.Parts ?? [])
            .Where(part => string.Equals(part.Type, "tool", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // A call normally appears once as pending on the assistant message and once
        // as completed/error on the tool message. Keep the latest record per call.
        var tools = toolParts
            .Select((part, index) => new
            {
                Part = part,
                Key = !string.IsNullOrWhiteSpace(part.CallId)
                    ? $"call:{part.CallId}"
                    : !string.IsNullOrWhiteSpace(part.Id)
                        ? $"part:{part.Id}"
                        : $"index:{index}"
            })
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(group => group.Last().Part)
            .TakeLast(MaxRecentTools)
            .Select(DescribeTool)
            .ToList();

        var errors = toolParts
            .Where(part => string.Equals(part.State?.Status, "error", StringComparison.OrdinalIgnoreCase))
            .Select(part => VisibleText(part.State?.Error))
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .TakeLast(MaxErrors)
            .ToList();

        if (goal.Status == DirectorGoalStatus.Failed && !string.IsNullOrWhiteSpace(goal.Outcome))
        {
            var failure = VisibleText(goal.Outcome);
            if (!string.IsNullOrWhiteSpace(failure) && !errors.Contains(failure, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add(failure);
            }
        }

        var lastActivity = FindLastActivity(state, toolParts, goal);
        var activity = string.IsNullOrWhiteSpace(goal.LastStatus) ? "No current activity reported" : VisibleText(goal.LastStatus);
        var completion = goal.IsTerminal
            ? $"{goal.Status} at {FormatTimestamp(goal.FinishedAt == null ? null : new DateTimeOffset(DateTime.SpecifyKind(goal.FinishedAt.Value, DateTimeKind.Utc)), now)}"
            : goal.Status == DirectorGoalStatus.Blocked
                ? $"Blocked — {VisibleText(goal.BlockedQuestion)}"
                : goal.Status == DirectorGoalStatus.Queued
                    ? "Not started"
                    : "In progress";

        var lines = new List<string>
        {
            $"Worker: [{goal.Id}] {VisibleText(goal.Title)}",
            $"Status/activity: {goal.Status} — {activity}",
            $"Recent progress: {(reports.Count == 0 ? "none reported" : string.Join(" | ", reports))}",
            $"Recent tool activity: {(tools.Count == 0 ? "none recorded" : string.Join(" | ", tools))}",
            $"Last activity: {FormatTimestamp(lastActivity, now)}",
            $"Errors: {(errors.Count == 0 ? "none" : string.Join(" | ", errors))}",
            $"Completion: {completion}"
        };

        if (goal.IsTerminal && !string.IsNullOrWhiteSpace(goal.Outcome))
        {
            lines.Add($"Outcome: {VisibleText(goal.Outcome)}");
        }

        return string.Join("\n", lines);
    }

    private static string DescribeTool(MessagePart part)
    {
        var name = string.IsNullOrWhiteSpace(part.Tool) ? "unknown tool" : VisibleText(part.Tool);
        var status = string.IsNullOrWhiteSpace(part.State?.Status) ? "recorded" : VisibleText(part.State.Status);
        var title = VisibleText(part.State?.Title);
        return string.IsNullOrWhiteSpace(title) ? $"{name} ({status})" : $"{name} ({status}: {title})";
    }

    private static DateTimeOffset? FindLastActivity(
        ConversationState? state,
        IEnumerable<MessagePart> toolParts,
        DirectorGoal goal)
    {
        var candidates = new List<DateTimeOffset>();
        if (state is { LastSavedAt: var lastSavedAt } && lastSavedAt != default)
        {
            candidates.Add(lastSavedAt);
        }

        foreach (var part in toolParts)
        {
            var milliseconds = part.State?.Time?.End ?? part.State?.Time?.Start;
            if (milliseconds is > 0)
            {
                try
                {
                    candidates.Add(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // Ignore malformed optional timing metadata.
                }
            }
        }

        if (goal.FinishedAt != null)
        {
            candidates.Add(new DateTimeOffset(DateTime.SpecifyKind(goal.FinishedAt.Value, DateTimeKind.Utc)));
        }
        else if (goal.StartedAt != null)
        {
            candidates.Add(new DateTimeOffset(DateTime.SpecifyKind(goal.StartedAt.Value, DateTimeKind.Utc)));
        }

        return candidates.Count == 0 ? null : candidates.Max();
    }

    private static string FormatTimestamp(DateTimeOffset? timestamp, DateTimeOffset now)
    {
        if (timestamp == null)
        {
            return "unknown";
        }

        var age = now - timestamp.Value;
        var relative = age.TotalSeconds < 0
            ? "just now"
            : age.TotalMinutes < 1
                ? $"{Math.Max(0, (int)age.TotalSeconds)}s ago"
                : age.TotalHours < 1
                    ? $"{(int)age.TotalMinutes}m ago"
                    : age.TotalDays < 1
                        ? $"{(int)age.TotalHours}h ago"
                        : $"{(int)age.TotalDays}d ago";

        return $"{timestamp.Value:O} ({relative})";
    }

    private static string VisibleText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var visible = CompleteThinkSpanRegex().Replace(value, " ");
        visible = UnterminatedThinkSpanRegex().Replace(visible, " ");
        visible = ThinkTagRegex().Replace(visible, " ");
        visible = WhitespaceRegex().Replace(visible, " ").Trim();
        return visible.Length <= MaxLineLength ? visible : visible[..(MaxLineLength - 1)] + "…";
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
    private readonly VoiceDirectorService _director;

    public AnswerWorkerTool(DirectorGoalService goals, VoiceDirectorService director)
    {
        _goals = goals ?? throw new ArgumentNullException(nameof(goals));
        _director = director ?? throw new ArgumentNullException(nameof(director));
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
        var restarted = await _director.StartGoalAsync(goalId).ConfigureAwait(false);
        return restarted != null
            ? $"Answer recorded for \"{goal.Title}\" and its worker restarted."
            : $"Answer recorded for \"{goal.Title}\". It is queued and will restart when a worker slot is free.";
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

/// <summary>
/// Answers "what can you see in the room?" from what the room watch currently believes.
///
/// Reads a memory rather than taking a picture. The camera is on the client's machine
/// and the Director is not, so there is no shutter for this to press - what it can offer
/// is the last thing a frame taught it, and how long ago that was. Saying the age is the
/// point: a description of the room from forty minutes ago is worth having and worth
/// being honest about.
/// </summary>
public sealed class RoomStateTool : DirectorToolBase
{
    private readonly RoomWatchService _watch;

    public RoomStateTool(RoomWatchService watch)
    {
        _watch = watch ?? throw new ArgumentNullException(nameof(watch));
    }

    public override string Id => "room_state";

    public override string Description =>
        "Describe the room you are watching through the camera, as you last saw it, and say " +
        "who is in it. The camera recognises faces it has met before, so this can name people. " +
        "Use it when the human asks what you can see, what is in the room, who is there, or " +
        "WHETHER YOU CAN RECOGNISE THEM - do not answer that from memory, because you can, and " +
        "this is how you find out. It reads what you already know; it cannot take a new picture.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>(),
        Required = new List<string>()
    };

    protected override Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        // Both, always. "What can you see?" is as often about who is there as about what
        // is there, and two short paragraphs cost nothing next to a second tool call.
        return Task.FromResult(_watch.DescribeRoom() + Environment.NewLine + Environment.NewLine + _watch.DescribePeople());
    }
}

/// <summary>
/// Attaches a name to somebody the camera keeps seeing.
///
/// The camera gives people stable but meaningless ids - p1, p2 - because it can tell that
/// the same person keeps appearing without having any idea who they are. This is how a
/// human tells it: "the one in the chair is Operator". The name travels back to the machine
/// holding the roster and sticks across restarts.
/// </summary>
public sealed class NamePersonTool : DirectorToolBase
{
    private readonly RoomWatchService _watch;

    public NamePersonTool(RoomWatchService watch)
    {
        _watch = watch ?? throw new ArgumentNullException(nameof(watch));
    }

    public override string Id => "name_person";

    public override string Description =>
        "Remember what somebody the camera sees is called. Use it when the human tells you " +
        "who a person is - \"the one in the armchair is Operator\". Call room_state first if you " +
        "do not know which id they mean.";

    public override JsonSchema Parameters => new()
    {
        Type = "object",
        Properties = new Dictionary<string, JsonSchemaProperty>
        {
            ["id"] = new() { Type = "string", Description = "The camera's id for them, such as \"p1\"." },
            ["name"] = new() { Type = "string", Description = "What to call them." }
        },
        Required = new List<string> { "id", "name" }
    };

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        var id = GetString(args, "id");
        var name = GetString(args, "name");

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            return "Error: both id and name are required.";
        }

        return await _watch.NameAsync(id, name).ConfigureAwait(false);
    }
}
