using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class ProcessStatusToolParameters
{
    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = string.Empty;
}
