using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class MusicControlToolParameters
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    /// <summary>play / delete_song: "latest", a number from list_songs, a file name, or words from the title.</summary>
    [JsonPropertyName("song")]
    public string? Song { get; set; }

    /// <summary>list_songs: words to search titles, styles and lyrics for.</summary>
    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    // configure

    [JsonPropertyName("audioFormat")]
    public string? AudioFormat { get; set; }

    [JsonPropertyName("gpu")]
    public string? Gpu { get; set; }

    [JsonPropertyName("autoStart")]
    public bool? AutoStart { get; set; }

    [JsonPropertyName("loadModelsAtStart")]
    public bool? LoadModelsAtStart { get; set; }

    [JsonPropertyName("thinking")]
    public bool? Thinking { get; set; }
}
