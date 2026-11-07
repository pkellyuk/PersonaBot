using System.Text.Json;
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

    /// <summary>
    /// Global permission override: "none" (each chat's Perm setting decides), "ask" or "all".
    /// See <see cref="PermissionOverride"/>. Read live by every process, so a change in Settings
    /// reaches the chat hosts on their next permission request.
    /// </summary>
    [JsonPropertyName("permissionOverride")]
    public string PermissionOverride { get; set; } = Models.PermissionOverride.None;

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

    /// <summary>
    /// CLI-only: the persisted width (columns) of the left tree pane, adjusted at
    /// runtime with - / + (range 20-48, default 28). Ignored by the desktop.
    /// </summary>
    [JsonPropertyName("treePaneWidth")]
    public int TreePaneWidth { get; set; } = 28;

    [JsonPropertyName("mcpServers")]
    public List<McpServerConfig> McpServers { get; set; } = new();

    [JsonPropertyName("director")]
    public DirectorConfig Director { get; set; } = new();

    /// <summary>Song generation through a local ACE-Step server (MUSIC.md).</summary>
    [JsonPropertyName("music")]
    public MusicConfig Music { get; set; } = new();

    /// <summary>Image generation through stable-diffusion.cpp's sd-cli, offered to chats.</summary>
    [JsonPropertyName("images")]
    public ImagesConfig Images { get; set; } = new();

    /// <summary>Person detection and face identification through the local face server (the FaceDetect pipeline).</summary>
    [JsonPropertyName("faceDetect")]
    public FaceDetectConfig FaceDetect { get; set; } = new();

    /// <summary>The model's own computer, a VirtualBox VPS (XVPS.md).</summary>
    [JsonPropertyName("vps")]
    public VpsConfig Vps { get; set; } = new();

    /// <summary>Full-duplex voice conversation (LIVEVOICE.md).</summary>
    [JsonPropertyName("liveVoice")]
    public Voice.LiveVoiceConfig LiveVoice { get; set; } = new();

    /// <summary>Group chats and the local MCP endpoint external agents join them through (MULTICHAT.md).</summary>
    [JsonPropertyName("groupChat")]
    public GroupChatConfig GroupChat { get; set; } = new();
}

/// <summary>Settings for group chats' MCP endpoint (MULTICHAT.md §6).</summary>
public class GroupChatConfig
{
    public const int DefaultMcpPort = 8766;

    /// <summary>Serve the MCP endpoint that agent members (Claude Code, Codex) connect to. Only ever on 127.0.0.1.</summary>
    [JsonPropertyName("mcpEnabled")]
    public bool McpEnabled { get; set; } = true;

    [JsonPropertyName("mcpPort")]
    public int McpPort { get; set; } = DefaultMcpPort;

    /// <summary>The port to use: the configured one when it is a valid port, else the default.</summary>
    public int EffectivePort => McpPort is > 0 and < 65536 ? McpPort : DefaultMcpPort;
}

public class DirectorConfig
{
    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = "http://127.0.0.1:8082/v1";

    /// <summary>
    /// Sent as the bearer token to <see cref="BaseUrl"/>. Empty for the Director's own
    /// llama-server, which is started without <c>--api-key</c>; filled in when the Director
    /// is pointed at a server that was started with one.
    /// </summary>
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Extra fields merged into every Director chat request.
    ///
    /// The defaults turn thinking off per request, which is what its own llama-server does
    /// with command-line flags, and what a server started for ordinary chat does not: the
    /// Director speaks its replies aloud, where a reasoning trace is neither useful nor
    /// short. llama-server reads <c>reasoning_effort: "none"</c> as "no thinking, and
    /// discard the reasoning_effort the server was started with", so sharing a chat server
    /// does not leave the Director thinking.
    /// </summary>
    [JsonPropertyName("requestParameters")]
    public Dictionary<string, JsonElement> RequestParameters { get; set; } = DefaultRequestParameters();

    /// <summary>
    /// The thinking-off request fields, built fresh so no two configs share one instance.
    /// </summary>
    public static Dictionary<string, JsonElement> DefaultRequestParameters() => new()
    {
        ["reasoning_effort"] = JsonSerializer.SerializeToElement("none"),
        ["chat_template_kwargs"] = JsonSerializer.SerializeToElement(
            new Dictionary<string, bool> { ["enable_thinking"] = false }),
        ["reasoning_budget_tokens"] = JsonSerializer.SerializeToElement(0)
    };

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

    /// <summary>The fewest and most workers the Director can be set to run at once.</summary>
    public const int MinWorkers = 1;
    public const int MaxWorkersLimit = 10;

    /// <summary>
    /// How many workers the Director runs at once; more goals wait in the queue until a slot
    /// frees. Chosen on the Director page (1 to 10). Two by default, which keeps the spoken
    /// status report followable.
    /// </summary>
    [JsonPropertyName("maxWorkers")]
    public int MaxWorkers { get; set; } = 2;

    /// <summary><see cref="MaxWorkers"/> held to 1..10, whatever the file says.</summary>
    public static int ClampWorkers(int value) => Math.Clamp(value, MinWorkers, MaxWorkersLimit);

    /// <summary>
    /// Which model the Director's conversation runs on: empty for its own local server
    /// (<see cref="BaseUrl"/> and <see cref="Model"/> above), or the key of one of the app's
    /// providers - a hosted model such as DeepSeek V4 Flash, whose URL and key are reused
    /// from that provider rather than copied here. The room watch and the voice filter stay on
    /// the local server whichever is chosen: they need a vision model and a quick one.
    /// </summary>
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    /// <summary>The model id at <see cref="Provider"/>; empty uses that provider's default model.</summary>
    [JsonPropertyName("providerModel")]
    public string ProviderModel { get; set; } = string.Empty;

    /// <summary>
    /// Thinking for the provider's model: none, low, medium, high, xhigh or max, as its ladder
    /// allows. Empty leaves the provider's own request parameters alone. None by default: the
    /// Director's replies are spoken, and a thinking pause before each one is felt.
    /// </summary>
    [JsonPropertyName("providerReasoningEffort")]
    public string ProviderReasoningEffort { get; set; } = "none";

    /// <summary>
    /// The reply cap on a provider's model. <see cref="MaxTokens"/> (256) is sized for the small
    /// local model; a hosted one planning several tool calls needs room to write them.
    /// </summary>
    [JsonPropertyName("providerMaxTokens")]
    public int ProviderMaxTokens { get; set; } = 4096;

    /// <summary>How much of its conversation the Director keeps before compacting, on a provider's model.</summary>
    [JsonPropertyName("providerContextLimitTokens")]
    public int ProviderContextLimitTokens { get; set; } = 65536;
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

    /// <summary>
    /// The provider this role runs on, or null to run on the chat's own provider and model.
    /// A critic on a cloud model reviewing a chat that runs locally is the reason for it.
    /// </summary>
    [JsonPropertyName("provider")]
    public string? Provider { get; set; }

    /// <summary>
    /// The model id on <see cref="Provider"/>, or null for that provider's default. Only read
    /// when <see cref="Provider"/> is set: on its own it named no endpoint, and before roles
    /// had a provider it was never read at all.
    /// </summary>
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

    /// <summary>
    /// After a turn that marked a goal task done or completed the goal: a review at the points
    /// where a claim of progress is made, rather than on every turn.
    /// </summary>
    public const string WhenGoalWorkIsMarkedDone = "when_goal_work_marked_done";
}
