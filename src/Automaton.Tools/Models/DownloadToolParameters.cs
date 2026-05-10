using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class DownloadToolParameters
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("outputPath")]
    public string? OutputPath { get; set; }

    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }
}
