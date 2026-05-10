using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class EditToolParameters
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("oldString")]
    public string OldString { get; set; } = string.Empty;

    [JsonPropertyName("newString")]
    public string NewString { get; set; } = string.Empty;

    [JsonPropertyName("replaceAll")]
    public bool ReplaceAll { get; set; } = false;
}