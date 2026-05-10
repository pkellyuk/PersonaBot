using System.Text.Json.Serialization;

namespace Automaton.TestAgent.Models;

/// <summary>
/// Represents a command to be executed by the TestAgent.
/// </summary>
public class AgentCommand
{
    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("params")]
    public Dictionary<string, object?>? Params { get; set; }

    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }
}

/// <summary>
/// Represents the response from a command execution.
/// </summary>
public class AgentResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("result")]
    public object? Result { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("duration")]
    public long Duration { get; set; }

    public static AgentResponse Ok(object? result, long duration) => new()
    {
        Success = true,
        Result = result,
        Duration = duration
    };

    public static AgentResponse Fail(string error, long duration) => new()
    {
        Success = false,
        Error = error,
        Duration = duration
    };
}

/// <summary>
/// Result for launch_app command.
/// </summary>
public class LaunchAppResult
{
    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("windowHandle")]
    public IntPtr WindowHandle { get; set; }

    [JsonPropertyName("windowTitle")]
    public string? WindowTitle { get; set; }
}

/// <summary>
/// Result for find_window command.
/// </summary>
public class FindWindowResult
{
    [JsonPropertyName("windowHandle")]
    public IntPtr WindowHandle { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("className")]
    public string? ClassName { get; set; }

    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("bounds")]
    public ElementBounds? Bounds { get; set; }
}

/// <summary>
/// Result for find_element command.
/// </summary>
public class FindElementResult
{
    [JsonPropertyName("elementId")]
    public string ElementId { get; set; } = string.Empty;

    [JsonPropertyName("automationId")]
    public string? AutomationId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("controlType")]
    public string? ControlType { get; set; }

    [JsonPropertyName("className")]
    public string? ClassName { get; set; }

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; }

    [JsonPropertyName("isVisible")]
    public bool IsVisible { get; set; }

    [JsonPropertyName("bounds")]
    public ElementBounds? Bounds { get; set; }
}

/// <summary>
/// Result for find_elements command.
/// </summary>
public class FindElementsResult
{
    [JsonPropertyName("elements")]
    public List<FindElementResult> Elements { get; set; } = new();

    [JsonPropertyName("count")]
    public int Count => Elements.Count;
}

/// <summary>
/// Element bounds information.
/// </summary>
public class ElementBounds
{
    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

/// <summary>
/// Result for get_text command.
/// </summary>
public class GetTextResult
{
    [JsonPropertyName("text")]
    public string? Text { get; set; }
}

/// <summary>
/// Result for get_element_state command.
/// </summary>
public class ElementStateResult
{
    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; }

    [JsonPropertyName("isVisible")]
    public bool IsVisible { get; set; }

    [JsonPropertyName("isOffscreen")]
    public bool IsOffscreen { get; set; }

    [JsonPropertyName("isFocused")]
    public bool IsFocused { get; set; }

    [JsonPropertyName("isChecked")]
    public bool? IsChecked { get; set; }

    [JsonPropertyName("isExpanded")]
    public bool? IsExpanded { get; set; }

    [JsonPropertyName("value")]
    public object? Value { get; set; }
}

/// <summary>
/// Result for capture_screenshot command.
/// </summary>
public class ScreenshotResult
{
    [JsonPropertyName("saved")]
    public bool Saved { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("base64")]
    public string? Base64 { get; set; }
}

/// <summary>
/// Result for click_element command.
/// </summary>
public class ClickResult
{
    [JsonPropertyName("clicked")]
    public bool Clicked { get; set; }
}

/// <summary>
/// Result for type_text command.
/// </summary>
public class TypeTextResult
{
    [JsonPropertyName("typed")]
    public bool Typed { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }
}

/// <summary>
/// Result for batch execution.
/// </summary>
public class BatchResult
{
    [JsonPropertyName("results")]
    public List<AgentResponse> Results { get; set; } = new();

    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("failedIndex")]
    public int? FailedIndex { get; set; }
}
