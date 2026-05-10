using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class ReadToolParameters
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("offset")]
    public int? Offset { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }
}