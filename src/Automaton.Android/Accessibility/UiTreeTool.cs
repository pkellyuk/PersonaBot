using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Android.Accessibility;

public class UiTreeToolParameters
{
    /// <summary>
    /// Include layout containers that have no text and cannot be acted on, and nodes that
    /// are off screen. Off by default: on a scrolling page the two together are most of the
    /// tree, and none of it can be acted on until it has been scrolled into view.
    /// </summary>
    [JsonPropertyName("includeAll")]
    public bool IncludeAll { get; set; }
}

/// <summary>
/// Reads what is on the phone's screen as a node tree.
///
/// This is the phone's whole answer to computer use - there is no screenshot and no grid
/// descent, because the tree already carries the text, the ids and the exact bounds that
/// the desktop path has to recover from pixels.
/// </summary>
public class UiTreeTool : BaseTool<UiTreeToolParameters>
{
    public override string Id => "ui_tree";

    public override string Description =>
        "Read what is currently on this phone's screen as a list of UI nodes: class, text, " +
        "content description, resource id, bounds, and what can be done to each one - [tap], " +
        "[scroll], [type], [disabled]. Every line starts with an index like #12, which is how " +
        "you refer to a node when acting on it. Call this before acting, and again after any " +
        "action, because the indices describe the screen as it was when the tree was read. " +
        "Only what is visible is listed; a trailing '...' line says what was left off. " +
        "Reading twice without acting in between returns the same tree, so if what you want " +
        "is not here, scroll or tap to change the screen first - do not just read again.";

    public override JsonSchema Parameters { get; }

    public UiTreeTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["includeAll"] = Property(
                    "boolean",
                    "Include layout containers with no text and no available action. Default false.")
            },
            new List<string>());
    }

    protected override Task<ToolResult> ExecuteInternalAsync(UiTreeToolParameters parameters, ToolContext context)
    {
        AutomatonDebug.Log($"[ANDROIDUI] Enter {nameof(UiTreeTool)}.{nameof(ExecuteInternalAsync)} - includeAll={parameters?.IncludeAll}");

        var service = AutomatonAccessibilityService.Instance;
        if (service == null)
        {
            AutomatonDebug.LogWarning($"[ANDROIDUI] Exit {nameof(UiTreeTool)}.{nameof(ExecuteInternalAsync)} - service not enabled");
            return Task.FromResult(new ToolResult
            {
                Title = "Screen control is off",
                Output =
                    "Automaton's accessibility service is not enabled, so the screen cannot be read. " +
                    "The user must turn it on in Settings > Accessibility > Installed apps > " +
                    "Automaton screen control. It cannot be enabled from here - ask them to do it."
            });
        }

        var tree = service.DumpTree(parameters?.IncludeAll ?? false);

        AutomatonDebug.Log($"[ANDROIDUI] Exit {nameof(UiTreeTool)}.{nameof(ExecuteInternalAsync)} - chars={tree.Length}");
        return Task.FromResult(new ToolResult
        {
            Title = "Screen",
            Output = tree
        });
    }
}
