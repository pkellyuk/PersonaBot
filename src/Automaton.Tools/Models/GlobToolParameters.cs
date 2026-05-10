using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class GlobToolParameters
{
    [JsonPropertyName("pattern")]
    public string Pattern { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string? Path { get; set; }
}