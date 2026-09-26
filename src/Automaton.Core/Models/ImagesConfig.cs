using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

/// <summary>
/// Image generation offered to chats (the generate_image and image_control tools) and the Images
/// page. How images are made - sd-cli, the model folder, each model's settings, the output folder -
/// stays in the Model Studio config, where the Images tab keeps it, so the two never disagree.
/// </summary>
public class ImagesConfig
{
    /// <summary>Offer generate_image and image_control to chats. Off until turned on, as Music is.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>
    /// The model chats use unless they ask for another, as a Model Studio model key
    /// (<c>folder|name</c>). Empty uses the model last chosen on the Images tab.
    /// </summary>
    [JsonPropertyName("defaultModel")]
    public string DefaultModel { get; set; } = string.Empty;
}
