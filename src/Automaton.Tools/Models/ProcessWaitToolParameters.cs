using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class ProcessWaitToolParameters
{
    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = string.Empty;

    [JsonPropertyName("timeout")]
    public int? Timeout { get; set; }
}
