using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class WebFetchToolParameters
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }

    [JsonPropertyName("maxChars")]
    public int? MaxChars { get; set; }
}
