using System.Text.Json;
using System.Text.Json.Nodes;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.AI.Director;

/// <summary>
/// The Director's full control of the calendar: every operation of the workers'
/// <c>calendar_control</c> tool, which does the work - so validation, next-run times and the
/// result format stay one implementation. What this adds is the choice of chat a task runs
/// in. A worker's calendar call defaults to its own chat; the Director's own conversation
/// must never be a target (the scheduler would run the task there on the main model and
/// tools), so here the default is the chat the Director is scoped to, an explicit target is
/// checked, and the Director's and its workers' conversations are refused.
/// </summary>
public sealed class DirectorCalendarTool : DirectorToolBase
{
    /// <summary>The workers' calendar tool, looked up in the shared registry on each call.</summary>
    public const string SharedToolId = "calendar_control";

    private readonly IToolRegistry _sharedRegistry;
    private readonly CalendarService? _calendar;
    private readonly Func<DirectorConversationScope?> _scope;

    public DirectorCalendarTool(IToolRegistry sharedRegistry, CalendarService? calendar, Func<DirectorConversationScope?> scope)
    {
        _sharedRegistry = sharedRegistry ?? throw new ArgumentNullException(nameof(sharedRegistry));
        _calendar = calendar;
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
    }

    public override string Id => "calendar";

    public override string Description =>
        "Full control of Automaton's calendar: schedule tasks and manage them. Same operations and fields as the workers' " +
        "calendar_control: create, list, get, update, delete, complete, cancel, pause, resume, skip_next, run_now, stop_run, " +
        "history, threads. A scheduled task runs in an existing chat: call operation=threads to see them, and pass that chat's " +
        "StateId as targetSessionId. When you are working inside a chat, that chat is the default. Your own conversation " +
        "cannot be a target. Create needs title, description (the instructions the chat will carry out), dueDate yyyy-MM-dd " +
        "and dueTime HH:mm - work them out from the Now line at the start of the message. Repeating: taskType=recurring with " +
        "recurrence and recurrenceInterval. Periodic checks: isWatch=true, objective, intervalMinutes. " +
        "Update changes only the fields given.";

    /// <summary>The workers' schema, so the two can never drift; a bare one until that tool is registered.</summary>
    public override JsonSchema Parameters =>
        SharedTool()?.Parameters ?? new JsonSchema
        {
            Type = "object",
            Properties = new Dictionary<string, JsonSchemaProperty>
            {
                ["operation"] = new() { Type = "string", Description = "create, list, get, update, delete, complete, cancel, pause, resume, skip_next, run_now, stop_run, history or threads." }
            },
            Required = new List<string> { "operation" }
        };

    private ITool? SharedTool() =>
        // Registration is a dictionary; the lookup completes synchronously.
        _sharedRegistry.GetToolAsync(SharedToolId).GetAwaiter().GetResult();

    protected override async Task<string> RunAsync(JsonElement args, ToolContext context)
    {
        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var tool = await _sharedRegistry.GetToolAsync(SharedToolId).ConfigureAwait(false);
        if (tool == null)
        {
            AutomatonDebug.LogWarning("[DirectorTool.calendar] RunAsync: calendar_control is not registered in this app");
            return "Error: the calendar is not available in this app session.";
        }

        var request = args.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(args.GetRawText()) as JsonObject ?? new JsonObject()
            : new JsonObject();
        var operation = Text(request, "operation")?.ToLowerInvariant();
        if (string.IsNullOrEmpty(operation))
        {
            return "Error: operation is required (create, list, get, update, delete, complete, cancel, pause, resume, skip_next, run_now, stop_run, history or threads).";
        }

        var explicitTarget = Text(request, "targetSessionId") ?? Text(request, "sourceSessionId");
        if (operation == "create" || (operation == "update" && explicitTarget != null))
        {
            var (target, problem) = ChooseTarget(explicitTarget);
            if (target == null)
            {
                AutomatonDebug.Log($"[DirectorTool.calendar] RunAsync: {operation} refused - {problem}");
                return $"Error: {problem}";
            }

            request["targetSessionId"] = target;
            request.Remove("sourceSessionId");
            AutomatonDebug.Log($"[DirectorTool.calendar] RunAsync: {operation} targets {target}");
        }

        var result = await tool.ExecuteAsync(request.ToJsonString(), context).ConfigureAwait(false);
        AutomatonDebug.Log($"[DirectorTool.calendar] RunAsync: {operation} -> {result.Title}");
        return string.IsNullOrWhiteSpace(result.Title) ? result.Output : $"{result.Title}\n{result.Output}";
    }

    /// <summary>
    /// The chat a task will run in: the one asked for, or the chat the Director is working in.
    /// Null with the reason when there is none, it does not exist, or it is the Director's own.
    /// </summary>
    private (string? Target, string Problem) ChooseTarget(string? requested)
    {
        if (_calendar == null)
        {
            return (null, "the calendar cannot look up chats in this app session.");
        }

        string? stateId;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            stateId = _calendar.ResolveStateId(requested.Trim());
            if (stateId == null)
            {
                return (null, $"no chat has the id '{requested}'. Call operation=threads and use a StateId from it.");
            }
        }
        else
        {
            stateId = ScopedChat();
            if (stateId == null)
            {
                return (null, "say which chat the task runs in: call operation=threads, then pass that chat's StateId as targetSessionId.");
            }
        }

        if (IsDirectorConversation(stateId))
        {
            return (null, "a task cannot run in your own conversation or a worker's. Pick a chat from operation=threads.");
        }

        return (stateId, string.Empty);
    }

    /// <summary>The saved conversation of the chat the Director is scoped to, if it has one here.</summary>
    private string? ScopedChat()
    {
        var scope = _scope();
        if (scope == null)
        {
            return null;
        }

        if (string.Equals(scope.SessionKey, "workspace", StringComparison.Ordinal))
        {
            return _calendar!.ResolveStateId("desktop_default");
        }

        return string.IsNullOrWhiteSpace(scope.ThreadId) ? null : _calendar!.ResolveThreadStateId(scope.ThreadId);
    }

    /// <summary>The Director's conversation (director/main) and its workers' (director/{goal}).</summary>
    public static bool IsDirectorConversation(string stateId) =>
        stateId.StartsWith("director/", StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonObject request, string name) =>
        request.TryGetPropertyValue(name, out var value) && value is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;
}
