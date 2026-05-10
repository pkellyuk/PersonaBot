using System.Text.Json.Serialization;
using Automaton.Core.Enums;

namespace Automaton.Core.Models;

/// <summary>
/// Configuration information for an agent.
/// </summary>
public class AgentInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("mode")]
    public AgentMode Mode { get; set; } = AgentMode.All;

    [JsonPropertyName("native")]
    public bool Native { get; set; } = false;

    [JsonPropertyName("hidden")]
    public bool Hidden { get; set; } = false;

    [JsonPropertyName("topP")]
    public double? TopP { get; set; }

    [JsonPropertyName("temperature")]
    public double? Temperature { get; set; }

    [JsonPropertyName("color")]
    public string? Color { get; set; }

    [JsonPropertyName("permission")]
    public PermissionRuleset Permission { get; set; } = new();

    [JsonPropertyName("model")]
    public AgentModel? Model { get; set; }

    [JsonPropertyName("variant")]
    public string? Variant { get; set; }

    [JsonPropertyName("prompt")]
    public string? Prompt { get; set; }

    [JsonPropertyName("options")]
    public Dictionary<string, object> Options { get; set; } = new();

    [JsonPropertyName("steps")]
    public int? Steps { get; set; }
}

/// <summary>
/// AI model configuration for an agent.
/// </summary>
public class AgentModel
{
    [JsonPropertyName("modelId")]
    public string ModelId { get; set; } = string.Empty;

    [JsonPropertyName("providerId")]
    public string ProviderId { get; set; } = string.Empty;
}

/// <summary>
/// Ruleset defining permissions for an agent.
/// </summary>
public class PermissionRuleset
{
    [JsonPropertyName("rules")]
    public List<PermissionRule> Rules { get; set; } = new();
}

/// <summary>
/// Individual permission rule.
/// </summary>
public class PermissionRule
{
    [JsonPropertyName("permission")]
    public string Permission { get; set; } = string.Empty;

    [JsonPropertyName("pattern")]
    public string Pattern { get; set; } = string.Empty;

    [JsonPropertyName("action")]
    public PermissionAction Action { get; set; } = PermissionAction.Ask;
}

/// <summary>
/// Action to take for a permission request.
/// </summary>
public enum PermissionAction
{
    Allow,
    Deny,
    Ask
}