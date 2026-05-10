using System.Text.Json;
using Automaton.TestAgent.Models;

namespace Automaton.TestAgent.Commands;

/// <summary>
/// Command handler implementation - command methods.
/// </summary>
public partial class CommandHandler
{
    private async Task<object?> HandleLaunchApp(Dictionary<string, object?> p)
    {
        return await _automation.LaunchAppAsync(
            path: GetParam<string>(p, "path") ?? throw new ArgumentException("path is required"),
            arguments: GetParam<string>(p, "arguments"),
            workingDirectory: GetParam<string>(p, "workingDirectory"),
            waitForWindow: GetParam(p, "waitForWindow", true)
        );
    }

    private async Task<object?> HandleAttachApp(Dictionary<string, object?> p)
    {
        return await _automation.AttachAppAsync(
            processId: GetParam<int?>(p, "processId"),
            processName: GetParam<string>(p, "processName"),
            waitForWindow: GetParam(p, "waitForWindow", true)
        );
    }

    private async Task<object?> HandleCloseApp(Dictionary<string, object?> p)
    {
        await _automation.CloseAppAsync(
            processId: GetParam<int?>(p, "processId"),
            force: GetParam(p, "force", false)
        );
        return new { closed = true };
    }

    private async Task<object?> HandleFindWindow(Dictionary<string, object?> p)
    {
        return await _automation.FindWindowAsync(
            title: GetParam<string>(p, "title"),
            titleContains: GetParam<string>(p, "titleContains"),
            className: GetParam<string>(p, "className"),
            processId: GetParam<int?>(p, "processId"),
            timeout: GetParam(p, "timeout", 5000)
        );
    }

    private async Task<object?> HandleFindElement(Dictionary<string, object?> p)
    {
        return await _automation.FindElementAsync(
            windowHandle: GetParam<IntPtr?>(p, "windowHandle"),
            automationId: GetParam<string>(p, "automationId"),
            name: GetParam<string>(p, "name"),
            text: GetParam<string>(p, "text"),
            className: GetParam<string>(p, "className"),
            controlType: GetParam<string>(p, "controlType"),
            xpath: GetParam<string>(p, "xpath"),
            index: GetParam(p, "index", 0),
            timeout: GetParam(p, "timeout", 5000),
            scope: GetParam(p, "scope", "descendants")
        );
    }

    private async Task<object?> HandleFindElements(Dictionary<string, object?> p)
    {
        return await _automation.FindElementsAsync(
            windowHandle: GetParam<IntPtr?>(p, "windowHandle"),
            automationId: GetParam<string>(p, "automationId"),
            name: GetParam<string>(p, "name"),
            text: GetParam<string>(p, "text"),
            className: GetParam<string>(p, "className"),
            controlType: GetParam<string>(p, "controlType"),
            scope: GetParam(p, "scope", "descendants")
        );
    }

    private async Task<object?> HandleClickElement(Dictionary<string, object?> p)
    {
        return await _automation.ClickElementAsync(
            elementId: GetParam<string>(p, "elementId") ?? throw new ArgumentException("elementId is required"),
            button: GetParam(p, "button", "left"),
            clickCount: GetParam(p, "clickCount", 1)
        );
    }

    private async Task<object?> HandleInvokeElement(Dictionary<string, object?> p)
    {
        return await _automation.InvokeElementAsync(
            elementId: GetParam<string>(p, "elementId") ?? throw new ArgumentException("elementId is required")
        );
    }

    private async Task<object?> HandleTypeText(Dictionary<string, object?> p)
    {
        return await _automation.TypeTextAsync(
            elementId: GetParam<string>(p, "elementId") ?? throw new ArgumentException("elementId is required"),
            text: GetParam<string>(p, "text") ?? throw new ArgumentException("text is required"),
            clearFirst: GetParam(p, "clearFirst", true),
            typingDelay: GetParam(p, "typingDelay", 50)
        );
    }

    private async Task<object?> HandleGetText(Dictionary<string, object?> p)
    {
        return await _automation.GetTextAsync(
            elementId: GetParam<string>(p, "elementId") ?? throw new ArgumentException("elementId is required")
        );
    }

    private async Task<object?> HandleGetElementState(Dictionary<string, object?> p)
    {
        return await _automation.GetElementStateAsync(
            elementId: GetParam<string>(p, "elementId") ?? throw new ArgumentException("elementId is required")
        );
    }

    private async Task<object?> HandleWaitForElement(Dictionary<string, object?> p)
    {
        return await _automation.WaitForElementAsync(
            automationId: GetParam<string>(p, "automationId"),
            name: GetParam<string>(p, "name"),
            text: GetParam<string>(p, "text"),
            className: GetParam<string>(p, "className"),
            controlType: GetParam<string>(p, "controlType"),
            condition: GetParam(p, "condition", "appear"),
            timeout: GetParam(p, "timeout", 10000)
        );
    }

    private async Task<object?> HandleCaptureScreenshot(Dictionary<string, object?> p)
    {
        return await _automation.CaptureScreenshotAsync(
            windowHandle: GetParam<IntPtr?>(p, "windowHandle"),
            elementId: GetParam<string>(p, "elementId"),
            savePath: GetParam<string>(p, "savePath"),
            format: GetParam(p, "format", "png")
        );
    }

    private async Task<object?> HandleKeyboardShortcut(Dictionary<string, object?> p)
    {
        return await _automation.KeyboardShortcutAsync(
            keys: GetParam<string>(p, "keys") ?? throw new ArgumentException("keys is required")
        );
    }

    private async Task<object?> HandleExecuteBatch(Dictionary<string, object?> p)
    {
        var commandsJson = GetParam<JsonElement?>(p, "commands");
        if (commandsJson == null)
            throw new ArgumentException("commands is required");

        var commands = JsonSerializer.Deserialize<List<AgentCommand>>(commandsJson.Value, _jsonOptions)
            ?? throw new ArgumentException("Invalid commands format");

        var stopOnError = GetParam(p, "stopOnError", true);
        var result = new BatchResult { Success = true };

        for (int i = 0; i < commands.Count; i++)
        {
            var response = await ExecuteAsync(commands[i]);
            result.Results.Add(response);

            if (!response.Success && stopOnError)
            {
                result.Success = false;
                result.FailedIndex = i;
                break;
            }
        }

        if (result.Results.All(r => r.Success))
            result.Success = true;

        return result;
    }
}
