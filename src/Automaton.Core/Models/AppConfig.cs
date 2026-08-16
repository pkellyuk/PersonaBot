using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

public class AppConfig
{
    /// <summary>
    /// Explicit compatibility opt-in for the Director to see the application's shared
    /// execution tools. False keeps the Director responsive by limiting it to its
    /// worker-orchestration tools; workers themselves are unaffected.
    /// </summary>
    [JsonPropertyName("enableDirectorFullToolAccess")]
    public bool EnableDirectorFullToolAccess { get; set; }

    [JsonPropertyName("defaultProvider")]
    public string DefaultProvider { get; set; } = "local-openai";

    [JsonPropertyName("llm")]
    public LlmConfig Llm { get; set; } = new();

    [JsonPropertyName("defaultAgent")]
    public string DefaultAgent { get; set; } = "build";

    [JsonPropertyName("agents")]
    public Dictionary<string, AgentConfig> Agents { get; set; } = new();

    [JsonPropertyName("providers")]
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new();

    [JsonPropertyName("permissions")]
    public Dictionary<string, object> Permissions { get; set; } = new();

    [JsonPropertyName("experimental")]
    public ExperimentalConfig? Experimental { get; set; }

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "Light"; // Default, Light, Dark

    [JsonPropertyName("mcpServers")]
    public List<McpServerConfig> McpServers { get; set; } = new();

    [JsonPropertyName("director")]
    public DirectorConfig Director { get; set; } = new();
}

public class DirectorConfig
{
    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = "http://127.0.0.1:8082/v1";

    [JsonPropertyName("model")]
    public string Model { get; set; } = "Qwen3.5-4B-UD-Q4_K_XL.gguf";

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.2;

    [JsonPropertyName("maxTokens")]
    public int MaxTokens { get; set; } = 256;

    [JsonPropertyName("contextLimitTokens")]
    public int ContextLimitTokens { get; set; } = 8192;

    /// <summary>
    /// Custom Director instructions. An empty value uses the application's maintained
    /// default prompt so existing configurations automatically receive prompt updates.
    /// </summary>
    [JsonPropertyName("systemPrompt")]
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>
    /// Optional LLM classification for always-listening/background audio. Explicit Director
    /// voice mode defaults this off so a spoken turn requires only one model request.
    /// </summary>
    [JsonPropertyName("voiceFilterEnabled")]
    public bool VoiceFilterEnabled { get; set; }
}

public class LlmConfig
{
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "local-openai";

    [JsonPropertyName("model")]
    public string Model { get; set; } = "llama2";

    [JsonPropertyName("temperature")]
    public double? Temperature { get; set; } = 0.7;

    [JsonPropertyName("maxTokens")]
    public int? MaxTokens { get; set; } = 8192;

    [JsonPropertyName("contextLimitTokens")]
    public int ContextLimitTokens { get; set; } = 90000;

    [JsonPropertyName("recentMessagesToKeep")]
    public int RecentMessagesToKeep { get; set; } = 12;

    [JsonPropertyName("summaryMaxCharacters")]
    public int SummaryMaxCharacters { get; set; } = 6000;
}

public class AgentConfig
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("temperature")]
    public double? Temperature { get; set; }

    [JsonPropertyName("systemPrompt")]
    public string? SystemPrompt { get; set; }

    [JsonPropertyName("invokeWhen")]
    public string InvokeWhen { get; set; } = AgentInvocationMode.Manual;

    [JsonPropertyName("permission")]
    public Dictionary<string, object>? Permission { get; set; }

    [JsonPropertyName("disable")]
    public bool Disable { get; set; } = false;
}

public class ExperimentalConfig
{
    [JsonPropertyName("batchTool")]
    public bool BatchTool { get; set; } = false;

    [JsonPropertyName("continueLoopOnDeny")]
    public bool ContinueLoopOnDeny { get; set; } = false;
}

public static class AgentInvocationMode
{
    public const string Manual = "manual";
    public const string AfterEachTurn = "after_each_turn";
    public const string WhenPendingChangesExist = "when_pending_changes_exist";
}
