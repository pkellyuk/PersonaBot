using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class WriteToolParameters
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}