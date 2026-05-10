using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class GetSecondOpinionToolParameters
{
    [JsonPropertyName("query")]
    public string Query { get; set; } = string.Empty;

    [JsonPropertyName("currentAnswer")]
    public string? CurrentAnswer { get; set; }
}
