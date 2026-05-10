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

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("requestParameters")]
    public Dictionary<string, JsonElement> RequestParameters { get; set; } = new();
}
