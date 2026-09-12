using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

public class ProviderConfig
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "openai";

    [JsonPropertyName("apiKey")]
    public string? ApiKey { get; set; }

    [JsonPropertyName("baseUrl")]
    public string? BaseUrl { get; set; }

    [JsonPropertyName("defaultModel")]
    public string? DefaultModel { get; set; }

    [JsonPropertyName("maxContextTokens")]
    public int? MaxContextTokens { get; set; }

    /// <summary>
    /// Cap on the tokens the model may generate in one reply, per provider.
    ///
    /// Separate from <see cref="MaxContextTokens"/>, which is how much it can read. It
    /// belongs to the model rather than the app: the ceilings differ wildly between them
    /// and a single global value is either too small for the roomy ones or a hard error on
    /// the strict ones. Null falls back to the global <c>Llm.MaxTokens</c>.
    /// </summary>
    [JsonPropertyName("maxOutputTokens")]
    public int? MaxOutputTokens { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("requestParameters")]
    public Dictionary<string, JsonElement> RequestParameters { get; set; } = new();
}
