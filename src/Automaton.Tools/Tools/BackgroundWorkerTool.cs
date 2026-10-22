using System.Text;
using System.Text.Json.Serialization;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;
using Automaton.Core.Services.Workers;

namespace Automaton.Tools.Tools;

public class BackgroundWorkerToolParameters
{
    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("brief")]
    public string? Brief { get; set; }

    [JsonPropertyName("worker_id")]
    public string? WorkerId { get; set; }
}

/// <summary>
/// Lets a chat hand a self-contained piece of its work to a background worker - a separate chat
/// that runs in parallel and reports back. Only offered to chats on a cloud model; see
/// <see cref="BackgroundWorkerService"/>.
/// </summary>
public class BackgroundWorkerTool : BaseTool<BackgroundWorkerToolParameters>
{
    private readonly BackgroundWorkerService _workers;

    public BackgroundWorkerTool(BackgroundWorkerService workers)
    {
        _workers = workers ?? throw new ArgumentNullException(nameof(workers));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = new JsonSchemaProperty
                {
                    Type = "string",
                    Description = "start (a new worker), list (this chat's workers), stop (a running worker) or clear " +
                                  "(remove finished workers from the list shown to the user, once their reports are dealt with).",
                    Enum = new List<string> { "start", "list", "stop", "clear" }
                },
                ["title"] = Property("string", "For start: a few words naming the job, e.g. \"Fix the failing smoke tests\"."),
                ["brief"] = Property("string",
                    "For start: everything the worker needs, written for someone who has seen none of this chat - the goal, " +
                    "the files or area, decisions already made, constraints, and what done looks like."),
                ["worker_id"] = Property("string", "For stop: the worker's id, as start or list returned it.")
            },
            new List<string> { "action" });
    }

    public override string Id => BackgroundWorkerInfo.ToolId;

    public override string Description =>
        "Starts a background worker: a separate chat that does one self-contained piece of this chat's work in parallel, " +
        "with the same tools, folder and model, and reports back here when it finishes - its report arrives as a " +
        "message and you carry on from it. Use it for work that can proceed on its own while you continue with " +
        $"something else, such as reworking tests or a side investigation. At most {BackgroundWorkerInfo.MaxRunningPerChat} " +
        "at once. Do not start one for something quick, or for something you need the answer to before you can go on. " +
        "Workers must not touch the same files at the same time as you or each other. " +
        "Never wait for a worker: no sleeping, polling, checking for its files or waiting on processes. Its report " +
        "is delivered to this chat automatically as a new message, which starts a new turn for you - so after " +
        "starting workers, carry on with other independent work or end your turn straight away.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(BackgroundWorkerToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var action = (parameters.Action ?? string.Empty).Trim().ToLowerInvariant();
        AutomatonDebug.Log($"BackgroundWorkerTool.ExecuteInternalAsync: Entry - action={action}, chat={context.ConversationStateId}");

        switch (action)
        {
            case "start":
            {
                var worker = await _workers.StartAsync(context, parameters.Title ?? string.Empty, parameters.Brief ?? string.Empty).ConfigureAwait(false);
                AutomatonDebug.Log($"BackgroundWorkerTool.ExecuteInternalAsync: Exit - started {worker.Id}");
                return new ToolResult
                {
                    Title = $"Worker started: {worker.Title}",
                    // 22 Oct 2026: told only "do not wait", DeepSeek started a shell job to watch for the
                    // worker's output file and blocked on process_wait, holding the chat for the whole run.
                    Output = $"Background worker {worker.Id} \"{worker.Title}\" has started and is running in parallel. " +
                             "Do NOT wait for it in any way - no sleep, no polling, no checking for its files, no " +
                             "process_wait. Its report will be delivered to this chat automatically as a new message when " +
                             "it finishes, and that starts a new turn for you. Now either continue with other work that " +
                             "does not depend on this worker, or end your turn with a short note that the worker is running.",
                    Metadata = new Dictionary<string, object> { ["workerId"] = worker.Id, ["workerStateId"] = worker.WorkerStateId }
                };
            }

            case "list":
            {
                var workers = _workers.ForChat(context.ConversationStateId);
                var output = new StringBuilder();
                if (workers.Count == 0)
                {
                    output.Append("This chat has started no background workers.");
                }

                foreach (var worker in workers)
                {
                    output.AppendLine(worker.Describe());
                }

                AutomatonDebug.Log($"BackgroundWorkerTool.ExecuteInternalAsync: Exit - listed {workers.Count}");
                return new ToolResult { Title = $"{workers.Count} background worker(s)", Output = output.ToString().TrimEnd() };
            }

            case "stop":
            {
                var worker = _workers.Find(parameters.WorkerId);
                if (worker == null || BackgroundWorkerInfo.ChatKey(worker.ParentStateId) != BackgroundWorkerInfo.ChatKey(context.ConversationStateId))
                {
                    throw new ArgumentException($"This chat has no worker '{parameters.WorkerId}'. Use action=list to see its workers.");
                }

                var stopped = _workers.Stop(worker.Id);
                AutomatonDebug.Log($"BackgroundWorkerTool.ExecuteInternalAsync: Exit - stop {worker.Id} -> {stopped}");
                return new ToolResult
                {
                    Title = stopped ? $"Stopping worker {worker.Id}" : $"Worker {worker.Id} has already finished",
                    Output = stopped
                        ? $"Worker {worker.Id} \"{worker.Title}\" is being stopped. Its report (saying it was stopped) will arrive as a message."
                        : $"Worker {worker.Id} \"{worker.Title}\" has already finished ({worker.Status})."
                };
            }

            case "clear":
            {
                var removed = _workers.ClearFinished(context.ConversationStateId);
                var stillRunning = _workers.ForChat(context.ConversationStateId).Count(worker => worker.IsRunning);
                AutomatonDebug.Log($"BackgroundWorkerTool.ExecuteInternalAsync: Exit - cleared {removed}, {stillRunning} still running");
                return new ToolResult
                {
                    Title = $"Cleared {removed} finished worker(s)",
                    Output = removed == 0
                        ? "There were no finished workers to clear."
                        : $"Removed {removed} finished worker(s) from the list.{(stillRunning > 0 ? $" {stillRunning} still running." : string.Empty)}"
                };
            }

            default:
                throw new ArgumentException("action must be start, list, stop or clear.");
        }
    }
}
