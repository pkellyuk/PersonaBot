using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Android.Accessibility;

/// <summary>
/// Shared shape for the tools that act on the screen: resolve the service, run the action,
/// report what happened in the model's own terms.
/// </summary>
public abstract class UiActionToolBase<TParameters> : BaseTool<TParameters>
    where TParameters : class, new()
{
    protected static ToolResult ServiceOff() => new()
    {
        Title = "Screen control is off",
        Output =
            "Automaton's accessibility service is not enabled, so the screen cannot be touched. " +
            "The user must turn it on in Settings > Accessibility > Installed apps > " +
            "Automaton screen control. It cannot be enabled from here - ask them to do it."
    };

    /// <summary>
    /// Runs an action and turns its outcome into a result. A refusal is reported as output
    /// rather than thrown: the reason - usually that the screen moved - is exactly what the
    /// model needs in order to recover by reading the tree again.
    /// </summary>
    protected static Task<ToolResult> RunAsync(string toolName, Func<AutomatonAccessibilityService, UiActionOutcome> action)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {toolName}");

        var service = AutomatonAccessibilityService.Instance;
        if (service == null)
        {
            AutomatonDebug.LogWarning($"[ANDROIDUI] Exit {toolName} - service not enabled");
            return Task.FromResult(ServiceOff());
        }

        var outcome = action(service);
        AutomatonDebug.Log($"[ANDROIDUI] Exit {toolName} - success={outcome.Success}, message={outcome.Message}");

        return Task.FromResult(new ToolResult
        {
            Title = outcome.Success ? "Done" : "Not done",
            Output = outcome.Success
                ? $"{outcome.Message} Read the screen again with ui_tree to see the result - the node indices have changed."
                : outcome.Message
        });
    }
}

public class UiTapToolParameters
{
    /// <summary>The node index from the last ui_tree reading, without the leading '#'.</summary>
    [JsonPropertyName("index")]
    public int Index { get; set; } = -1;

    [JsonPropertyName("longPress")]
    public bool LongPress { get; set; }
}

public class UiTapTool : UiActionToolBase<UiTapToolParameters>
{
    public override string Id => "ui_tap";

    public override string Description =>
        "Tap a node on this phone's screen, by the index from the last ui_tree reading. " +
        "Set longPress for a press-and-hold. A node that is not itself tappable is acted on " +
        "through the nearest tappable thing containing it, so naming the label of a button works.";

    public override JsonSchema Parameters { get; }

    public UiTapTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["index"] = Property("integer", "Node index from the last ui_tree reading, e.g. 12 for #12."),
                ["longPress"] = Property("boolean", "Press and hold instead of a tap. Default false.")
            },
            new List<string> { "index" });
    }

    protected override Task<ToolResult> ExecuteInternalAsync(UiTapToolParameters parameters, ToolContext context)
    {
        return RunAsync(nameof(UiTapTool), service => service.Tap(parameters.Index, parameters.LongPress));
    }
}

public class UiTypeToolParameters
{
    [JsonPropertyName("index")]
    public int Index { get; set; } = -1;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

public class UiTypeTool : UiActionToolBase<UiTypeToolParameters>
{
    public override string Id => "ui_type";

    public override string Description =>
        "Type into a text field on this phone, by the index from the last ui_tree reading. " +
        "Only nodes marked [type] accept this. The field's existing contents are replaced, " +
        "not appended to.";

    public override JsonSchema Parameters { get; }

    public UiTypeTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["index"] = Property("integer", "Node index of the text field from the last ui_tree reading."),
                ["text"] = Property("string", "The text to put in the field. Replaces what is there.")
            },
            new List<string> { "index", "text" });
    }

    protected override Task<ToolResult> ExecuteInternalAsync(UiTypeToolParameters parameters, ToolContext context)
    {
        return RunAsync(nameof(UiTypeTool), service => service.TypeInto(parameters.Index, parameters.Text));
    }
}

public class UiScrollToolParameters
{
    [JsonPropertyName("index")]
    public int Index { get; set; } = -1;

    /// <summary>Down or right through the content. False goes back towards the start.</summary>
    [JsonPropertyName("forward")]
    public bool Forward { get; set; } = true;
}

public class UiScrollTool : UiActionToolBase<UiScrollToolParameters>
{
    public override string Id => "ui_scroll";

    public override string Description =>
        "Scroll a list on this phone by one screenful, naming any node inside it by the index " +
        "from the last ui_tree reading. forward=true moves down or onward, false moves back. " +
        "Reports when the list is already at its end.";

    public override JsonSchema Parameters { get; }

    public UiScrollTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["index"] = Property("integer", "Index of the list, or of any node inside it."),
                ["forward"] = Property("boolean", "True to scroll onward, false to scroll back. Default true.")
            },
            new List<string> { "index" });
    }

    protected override Task<ToolResult> ExecuteInternalAsync(UiScrollToolParameters parameters, ToolContext context)
    {
        return RunAsync(nameof(UiScrollTool), service => service.Scroll(parameters.Index, parameters.Forward));
    }
}

public class UiKeyToolParameters
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;
}

public class UiKeyTool : UiActionToolBase<UiKeyToolParameters>
{
    public override string Id => "ui_key";

    public override string Description =>
        "Press one of this phone's system buttons: back, home, recents, notifications, " +
        "quicksettings. These belong to no node, so they need no index. 'back' is how you " +
        "leave a screen you opened by mistake.";

    public override JsonSchema Parameters { get; }

    public UiKeyTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = Property("string", "One of: back, home, recents, notifications, quicksettings.")
            },
            new List<string> { "action" });
    }

    protected override Task<ToolResult> ExecuteInternalAsync(UiKeyToolParameters parameters, ToolContext context)
    {
        return RunAsync(nameof(UiKeyTool), service => service.Global(parameters.Action));
    }
}
