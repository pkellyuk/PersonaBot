using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class GenerateImageToolParameters
{
    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("negativePrompt")]
    public string? NegativePrompt { get; set; }

    /// <summary>A model name, key or family; empty for the default.</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("steps")]
    public int? Steps { get; set; }

    [JsonPropertyName("cfgScale")]
    public double? CfgScale { get; set; }

    [JsonPropertyName("seed")]
    public long? Seed { get; set; }

    [JsonPropertyName("count")]
    public int? Count { get; set; }

    [JsonPropertyName("video")]
    public bool? Video { get; set; }

    /// <summary>An image to start from: "latest", a number from list_images, words from its prompt, or a path.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }
}

public class ImageControlToolParameters
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    /// <summary>show / delete_image: "latest", a number from list_images, words from its prompt, or a file name.</summary>
    [JsonPropertyName("image")]
    public string? Image { get; set; }

    /// <summary>list_images: words to look for in prompts.</summary>
    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    /// <summary>set_default_model: a model name, key or family.</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }
}
