using System.Text.Json;
using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

public class UiTreeGetTool : BaseTool<UiTreeGetToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IRuntimeUiService _runtimeUiService;

    public UiTreeGetTool(IRuntimeUiService runtimeUiService)
    {
        _runtimeUiService = runtimeUiService;
        Parameters = CreateSchema(new Dictionary<string, JsonSchemaProperty>());
    }

    public override string Id => "ui_tree_get";

    public override string Description => "Lists the runtime widgets currently available in the terminal UI, including their ids, types, positions, text, and recent interaction state.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(UiTreeGetToolParameters parameters, ToolContext context)
    {
        var widgets = await _runtimeUiService.ListWidgetsAsync(context.CancellationToken);
        var output = JsonSerializer.Serialize(new { widgets }, JsonOptions);

        return new ToolResult
        {
            Title = "Runtime UI Tree",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                ["widgetCount"] = widgets.Count
            }
        };
    }
}

public class UiWidgetCreateTool : BaseTool<UiWidgetCreateToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IRuntimeUiService _runtimeUiService;

    public UiWidgetCreateTool(IRuntimeUiService runtimeUiService)
    {
        _runtimeUiService = runtimeUiService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["id"] = Property("string", "Stable widget id used for later updates and removal."),
                ["type"] = Property("string", "Widget type to create.", new List<string> { "label", "button", "checkbox", "textfield", "textarea", "frame" }),
                ["text"] = Property("string", "Visible text or initial value for the widget."),
                ["title"] = Property("string", "Optional frame title."),
                ["x"] = Property("integer", "Left position within the runtime widget area."),
                ["y"] = Property("integer", "Top position within the runtime widget area."),
                ["width"] = Property("integer", "Widget width in terminal cells."),
                ["height"] = Property("integer", "Widget height in terminal rows."),
                ["isChecked"] = Property("boolean", "Initial checked state for checkbox widgets."),
                ["isReadOnly"] = Property("boolean", "Read-only mode for textfield and textarea widgets.")
            },
            new List<string> { "id", "type" });
    }

    public override string Id => "ui_widget_create";

    public override string Description => "Creates a runtime widget in the terminal UI. Supported widget types are label, button, checkbox, textfield, textarea, and frame.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(UiWidgetCreateToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Id))
        {
            throw new ArgumentException("id is required");
        }

        if (string.IsNullOrWhiteSpace(parameters.Type))
        {
            throw new ArgumentException("type is required");
        }

        var widget = await _runtimeUiService.CreateWidgetAsync(
            new UiWidgetCreateRequest
            {
                Id = parameters.Id,
                Type = parameters.Type,
                Text = parameters.Text,
                Title = parameters.Title,
                X = parameters.X,
                Y = parameters.Y,
                Width = parameters.Width,
                Height = parameters.Height,
                IsChecked = parameters.IsChecked,
                IsReadOnly = parameters.IsReadOnly
            },
            context.CancellationToken);

        var output = JsonSerializer.Serialize(widget, JsonOptions);
        return new ToolResult
        {
            Title = $"Widget created: {widget.Id}",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                ["widgetId"] = widget.Id,
                ["widgetType"] = widget.Type
            }
        };
    }
}

public class UiWidgetUpdateTool : BaseTool<UiWidgetUpdateToolParameters>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IRuntimeUiService _runtimeUiService;

    public UiWidgetUpdateTool(IRuntimeUiService runtimeUiService)
    {
        _runtimeUiService = runtimeUiService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["id"] = Property("string", "Widget id to update."),
                ["text"] = Property("string", "Updated widget text or value."),
                ["title"] = Property("string", "Updated frame title."),
                ["x"] = Property("integer", "Updated left position."),
                ["y"] = Property("integer", "Updated top position."),
                ["width"] = Property("integer", "Updated width."),
                ["height"] = Property("integer", "Updated height."),
                ["isChecked"] = Property("boolean", "Updated checked state for checkbox widgets."),
                ["isReadOnly"] = Property("boolean", "Updated read-only mode for textfield and textarea widgets.")
            },
            new List<string> { "id" });
    }

    public override string Id => "ui_widget_update";

    public override string Description => "Updates an existing runtime widget's position, size, text, or simple state.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(UiWidgetUpdateToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Id))
        {
            throw new ArgumentException("id is required");
        }

        var widget = await _runtimeUiService.UpdateWidgetAsync(
            parameters.Id,
            new UiWidgetUpdateRequest
            {
                Text = parameters.Text,
                Title = parameters.Title,
                X = parameters.X,
                Y = parameters.Y,
                Width = parameters.Width,
                Height = parameters.Height,
                IsChecked = parameters.IsChecked,
                IsReadOnly = parameters.IsReadOnly
            },
            context.CancellationToken);

        var output = JsonSerializer.Serialize(widget, JsonOptions);
        return new ToolResult
        {
            Title = $"Widget updated: {widget.Id}",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                ["widgetId"] = widget.Id,
                ["widgetType"] = widget.Type
            }
        };
    }
}

public class UiWidgetRemoveTool : BaseTool<UiWidgetRemoveToolParameters>
{
    private readonly IRuntimeUiService _runtimeUiService;

    public UiWidgetRemoveTool(IRuntimeUiService runtimeUiService)
    {
        _runtimeUiService = runtimeUiService;
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["id"] = Property("string", "Widget id to remove.")
            },
            new List<string> { "id" });
    }

    public override string Id => "ui_widget_remove";

    public override string Description => "Removes a runtime widget from the terminal UI.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(UiWidgetRemoveToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.Id))
        {
            throw new ArgumentException("id is required");
        }

        var removed = await _runtimeUiService.RemoveWidgetAsync(parameters.Id, context.CancellationToken);
        return new ToolResult
        {
            Title = removed ? $"Widget removed: {parameters.Id}" : $"Widget not found: {parameters.Id}",
            Output = removed
                ? $"Removed widget '{parameters.Id}'."
                : $"Widget '{parameters.Id}' does not exist.",
            Metadata = new Dictionary<string, object>
            {
                ["widgetId"] = parameters.Id,
                ["removed"] = removed
            }
        };
    }
}
