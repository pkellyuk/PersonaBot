using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Automaton.Tools.Services;

namespace Automaton.Tools.Tools;

public class ProcessCancelTool : BaseTool<ProcessCancelToolParameters>
{
    private readonly BackgroundProcessManager _backgroundProcessManager;

    public ProcessCancelTool(BackgroundProcessManager backgroundProcessManager)
    {
        _backgroundProcessManager = backgroundProcessManager;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["jobId"] = Property("string", "The background job identifier returned by shell or powershell")
            },
            new List<string> { "jobId" });
    }

    public override string Id => "process_cancel";

    public override string Description => "Cancels a running background process started by shell or powershell with background=true.";

    public override JsonSchema Parameters { get; }

    protected override Task<ToolResult> ExecuteInternalAsync(ProcessCancelToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.JobId))
        {
            throw new ArgumentException("jobId is required");
        }

        var snapshot = _backgroundProcessManager.Cancel(parameters.JobId);
        return Task.FromResult(ProcessStatusTool.CreateResult(snapshot, "Process cancelled"));
    }
}
