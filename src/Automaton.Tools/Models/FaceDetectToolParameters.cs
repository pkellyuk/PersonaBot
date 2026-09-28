using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class FaceDetectToolParameters
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    /// <summary>register / remove / rename: the person's name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>rename: what to call them now.</summary>
    [JsonPropertyName("new_name")]
    public string? NewName { get; set; }

    /// <summary>look: also attach the annotated camera frame so the model can see it.</summary>
    [JsonPropertyName("include_image")]
    public bool? IncludeImage { get; set; }
}
