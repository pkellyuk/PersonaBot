using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class AnchorEditToolParameters
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("startAnchor")]
    public string StartAnchor { get; set; } = string.Empty;

    [JsonPropertyName("endAnchor")]
    public string EndAnchor { get; set; } = string.Empty;

    [JsonPropertyName("newText")]
    public string NewText { get; set; } = string.Empty;

    [JsonPropertyName("includeAnchors")]
    public bool IncludeAnchors { get; set; }
}
