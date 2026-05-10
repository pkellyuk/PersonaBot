using System.Text.Json;
using Automaton.TestAgent.Models;
using Automaton.TestAgent.Services;
using Microsoft.Extensions.Logging;

namespace Automaton.TestAgent.Commands;

/// <summary>
/// Handles command dispatching and execution.
/// </summary>
public partial class CommandHandler
{
    private readonly AutomationService _automation;
    private readonly ILogger<CommandHandler> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    public CommandHandler(AutomationService automation, ILogger<CommandHandler> logger)
    {
        _automation = automation;
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    public async Task<AgentResponse> ExecuteAsync(AgentCommand command)
    {
        var startTime = DateTime.UtcNow;
        
        try
        {
            var result = await ExecuteCommandAsync(command);
            var duration = (long)(DateTime.UtcNow - startTime).TotalMilliseconds;
            return AgentResponse.Ok(result, duration);
        }
        catch (Exception ex)
        {
            var duration = (long)(DateTime.UtcNow - startTime).TotalMilliseconds;
            _logger.LogError(ex, "Command failed: {Command}", command.Command);
            return AgentResponse.Fail(ex.Message, duration);
        }
    }

    private async Task<object?> ExecuteCommandAsync(AgentCommand command)
    {
        var p = command.Params ?? new Dictionary<string, object?>();
        
        return command.Command.ToLowerInvariant() switch
        {
            "launch_app" => await HandleLaunchApp(p),
            "attach_app" => await HandleAttachApp(p),
            "close_app" => await HandleCloseApp(p),
            "find_window" => await HandleFindWindow(p),
            "find_element" => await HandleFindElement(p),
            "find_elements" => await HandleFindElements(p),
            "click_element" => await HandleClickElement(p),
            "invoke_element" => await HandleInvokeElement(p),
            "type_text" => await HandleTypeText(p),
            "get_text" => await HandleGetText(p),
            "get_element_state" => await HandleGetElementState(p),
            "wait_for_element" => await HandleWaitForElement(p),
            "capture_screenshot" => await HandleCaptureScreenshot(p),
            "keyboard_shortcut" => await HandleKeyboardShortcut(p),
            "execute_batch" => await HandleExecuteBatch(p),
            _ => throw new NotSupportedException($"Unknown command: {command.Command}")
        };
    }

    private T? GetParam<T>(Dictionary<string, object?> p, string key, T? defaultValue = default)
    {
        if (!p.TryGetValue(key, out var value) || value == null)
            return defaultValue;
        
        if (value is T typed)
            return typed;
        
        var json = JsonSerializer.Serialize(value);
        return JsonSerializer.Deserialize<T>(json, _jsonOptions);
    }
}
