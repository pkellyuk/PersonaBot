using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public sealed class CSharpScriptToolParameters
{
    [JsonPropertyName("script")]
    public string Script { get; set; } = string.Empty;

    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }

    [JsonPropertyName("workdir")]
    public string? Workdir { get; set; }

    [JsonPropertyName("noTimeout")]
    public bool NoTimeout { get; set; }
}
