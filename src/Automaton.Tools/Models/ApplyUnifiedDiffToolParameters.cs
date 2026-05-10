using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class ApplyUnifiedDiffToolParameters
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("diff")]
    public string Diff { get; set; } = string.Empty;
}
