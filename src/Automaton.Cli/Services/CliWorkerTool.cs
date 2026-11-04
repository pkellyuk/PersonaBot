using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Services.Workers;
using Automaton.Tools.Tools;

namespace Automaton.Cli.Services;

internal sealed class CliWorkerTool(Func<CliWorkers> workers, Func<ToolContext, CliWorkerOwner> owner,
    Func<ToolContext, CliWorkerParent> capture) : BaseTool<BackgroundWorkerToolParameters>
{
    public override string Id => BackgroundWorkerInfo.ToolId;
    public override string Description => "Delegate an independent job to a saved background worker with this chat's model, instructions and working folder. " +
        "Workers must use different files from concurrent work. Start at most three per chat. Continue independent work or end your turn; " +
        "never sleep, poll files or wait for a worker. Reports continue their exact parent automatically, including while another chat is displayed; unavailable or interrupted parents require review. " +
        "Workers cannot use terminal UI, the shared browser, chat management, automaton controls or nested workers. " +
        "List/stop/clear affect only this exact parent chat. retry_report retries failed delivery without re-running the job.";
    public override JsonSchema Parameters { get; } = new()
    {
        Properties = new()
        {
            ["action"] = new() { Type = "string", Enum = ["start", "list", "stop", "clear", "retry_report"], Description = "Worker operation." },
            ["title"] = new() { Description = "Start: a short job title (up to 128 characters)." },
            ["brief"] = new() { Description = "Start: the self-contained task, constraints, files and completion criteria (up to 32768 characters)." },
            ["worker_id"] = new() { Description = "Stop/retry_report: exact worker id returned by start/list." }
        }, Required = ["action"]
    };
    protected override async Task<ToolResult> ExecuteInternalAsync(BackgroundWorkerToolParameters args, ToolContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested(); var scope = owner(context); var service = workers();
        switch (args.Action?.Trim().ToLowerInvariant())
        {
            case "start":
                var worker = await service.StartAsync(capture(context), args.Title ?? "", args.Brief ?? "", context.CancellationToken).ConfigureAwait(false);
                return new() { Title = "Worker started: " + worker.Title,
                    Output = $"Worker {worker.Id} is running independently. Do not wait, sleep, poll or watch its files. Continue independent work or end this turn. Its report is queued for this exact parent.",
                    Metadata = new() { ["workerId"] = worker.Id, ["workerStateId"] = worker.StateId } };
            case "list":
                var list = service.ForOwner(scope);
                return new() { Title = $"{list.Count} workers", Output = JsonSerializer.Serialize(list.Select(item => new
                { item.Id, item.StateId, item.Title, status = item.Status.ToString(), item.Activity, item.Summary, item.Reported, item.ReportError, item.Recovered, item.Reviewed })) };
            case "stop":
                if (!service.ForOwner(scope).Any(item => item.Id == args.WorkerId)) throw new ArgumentException("This parent has no such worker. Use list for its exact id.");
                var stopped = service.Stop(scope, args.WorkerId!);
                return new() { Title = stopped ? "Stopping worker" : "Worker already finished", Output = stopped ? "Cancellation requested. Its managed work will drain before the closing report." : "The worker has already finished." };
            case "clear":
                var cleared = service.ClearFinished(scope);
                return new() { Title = $"Cleared {cleared} workers", Output = "Removed acknowledged finished records; saved worker chats and queued reports were preserved." };
            case "retry_report":
                await service.RetryReportAsync(scope, args.WorkerId ?? "", context.CancellationToken).ConfigureAwait(false);
                return new() { Title = "Report delivery checked", Output = "The original report was retried or already acknowledged. The job was not re-run. Use list to inspect delivery status." };
            default: throw new ArgumentException("action must be start, list, stop, clear or retry_report.");
        }
    }
}
