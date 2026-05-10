using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public class StartAutomatonTool : BaseTool<StartAutomatonToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly IAutomatonControlService _automatonControlService;

    public StartAutomatonTool(IAutomatonControlService automatonControlService)
    {
        _automatonControlService = automatonControlService;
        Parameters = CreateSchema(new Dictionary<string, JsonSchemaProperty>());
    }

    public override string Id => "start_automaton";

    public override string Description => "Enable automaton mode so the normal chat loop injects a continuation prompt every 5 seconds when idle, asking the LLM to keep implementing and updating goals.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(StartAutomatonToolParameters parameters, ToolContext context)
    {
        var result = await _automatonControlService.StartAsync(context, context.CancellationToken);
        return new ToolResult
        {
            Title = result.Success ? "Automaton started" : "Automaton already running",
            Output = $"{result.Message}{Environment.NewLine}{JsonSerializer.Serialize(result.Status, JsonOptions)}",
            Metadata = new Dictionary<string, object>
            {
                ["isRunning"] = result.Status.IsRunning,
                ["directory"] = result.Status.Directory
            }
        };
    }
}

public class StopAutomatonTool : BaseTool<StopAutomatonToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly IAutomatonControlService _automatonControlService;

    public StopAutomatonTool(IAutomatonControlService automatonControlService)
    {
        _automatonControlService = automatonControlService;
        Parameters = CreateSchema(new Dictionary<string, JsonSchemaProperty>());
    }

    public override string Id => "stop_automaton";

    public override string Description => "Disable automaton mode so no more injected continuation prompts are scheduled.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(StopAutomatonToolParameters parameters, ToolContext context)
    {
        var result = await _automatonControlService.StopAsync(context.CancellationToken);
        return new ToolResult
        {
            Title = result.Success ? "Automaton stopped" : "Automaton already stopped",
            Output = $"{result.Message}{Environment.NewLine}{JsonSerializer.Serialize(result.Status, JsonOptions)}",
            Metadata = new Dictionary<string, object>
            {
                ["isRunning"] = result.Status.IsRunning,
                ["directory"] = result.Status.Directory
            }
        };
    }
}
