using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class ShellToolParameters
{
    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }

    [JsonPropertyName("workdir")]
    public string? Workdir { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("shell")]
    public string? Shell { get; set; }

    [JsonPropertyName("background")]
    public bool? Background { get; set; }
}
