using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Automaton.Tools.Services;

namespace Automaton.Tools.Tools;

public class ProcessWaitTool : BaseTool<ProcessWaitToolParameters>
{
    private const int DefaultTimeoutMs = 30000;
    private const int MaxTimeoutMs = 600000;
    private readonly BackgroundProcessManager _backgroundProcessManager;

    public ProcessWaitTool(BackgroundProcessManager backgroundProcessManager)
    {
        _backgroundProcessManager = backgroundProcessManager;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["jobId"] = Property("string", "The background job identifier returned by shell or powershell"),
                ["timeout"] = Property("integer", "How long to wait in milliseconds before returning status again. Defaults to 30000.")
            },
            new List<string> { "jobId" });
    }

    public override string Id => "process_wait";

    public override string Description => "Waits for a background process to make progress or finish, then returns updated status and recent output. Use this to monitor potentially blocking shell or powershell jobs without freezing the app.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(ProcessWaitToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.JobId))
        {
            throw new ArgumentException("jobId is required");
        }

        var timeout = Math.Clamp(parameters.Timeout ?? DefaultTimeoutMs, 1, MaxTimeoutMs);
        var snapshot = await _backgroundProcessManager.WaitAsync(parameters.JobId, timeout, context.CancellationToken);
        return ProcessStatusTool.CreateResult(snapshot, snapshot.IsRunning ? "Process still running" : "Process finished");
    }
}
