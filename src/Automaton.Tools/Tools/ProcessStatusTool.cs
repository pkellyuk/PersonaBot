using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Automaton.Tools.Services;

namespace Automaton.Tools.Tools;

public class ProcessStatusTool : BaseTool<ProcessStatusToolParameters>
{
    private readonly BackgroundProcessManager _backgroundProcessManager;

    public ProcessStatusTool(BackgroundProcessManager backgroundProcessManager)
    {
        _backgroundProcessManager = backgroundProcessManager;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["jobId"] = Property("string", "The background job identifier returned by shell or powershell")
            },
            new List<string> { "jobId" });
    }

    public override string Id => "process_status";

    public override string Description => "Checks the current status of a background command started by shell or powershell with background=true. Returns whether it is still running, recent stdout/stderr, and exit code if finished.";

    public override JsonSchema Parameters { get; }

    protected override Task<ToolResult> ExecuteInternalAsync(ProcessStatusToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.JobId))
        {
            throw new ArgumentException("jobId is required");
        }

        return Task.FromResult(CreateResult(_backgroundProcessManager.GetSnapshot(parameters.JobId), "Process status"));
    }

    internal static ToolResult CreateResult(BackgroundProcessManager.BackgroundProcessSnapshot snapshot, string title)
    {
        var output = new StringBuilder();
        output.AppendLine($"Job ID: {snapshot.JobId}");
        output.AppendLine($"Status: {(snapshot.IsRunning ? "running" : "completed")}");
        output.AppendLine($"Description: {snapshot.Description}");
        output.AppendLine($"Command: {snapshot.Command}");
        output.AppendLine($"Working directory: {snapshot.WorkingDirectory}");
        output.AppendLine($"PID: {snapshot.ProcessId?.ToString() ?? "unknown"}");
        output.AppendLine($"Started: {snapshot.StartedAt:O}");
        if (!snapshot.IsRunning)
        {
            output.AppendLine($"Ended: {snapshot.EndedAt:O}");
            output.AppendLine($"Exit code: {snapshot.ExitCode?.ToString() ?? "unknown"}");
        }

        output.AppendLine($"Stdout lines: {snapshot.StdoutLineCount}");
        output.AppendLine($"Stderr lines: {snapshot.StderrLineCount}");

        if (!string.IsNullOrWhiteSpace(snapshot.RecentStdout))
        {
            output.AppendLine();
            output.AppendLine("Recent stdout:");
            output.AppendLine(snapshot.RecentStdout);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.RecentStderr))
        {
            output.AppendLine();
            output.AppendLine("Recent stderr:");
            output.AppendLine(snapshot.RecentStderr);
        }

        return new ToolResult
        {
            Title = title,
            Output = output.ToString(),
            Metadata = new Dictionary<string, object>
            {
                ["jobId"] = snapshot.JobId,
                ["isRunning"] = snapshot.IsRunning,
                ["exitCode"] = snapshot.ExitCode ?? -1,
                ["stdoutLines"] = snapshot.StdoutLineCount,
                ["stderrLines"] = snapshot.StderrLineCount
            }
        };
    }
}
