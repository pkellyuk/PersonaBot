using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class GenerateMusicToolParameters
{
    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("lyrics")]
    public string? Lyrics { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("durationSeconds")]
    public double? DurationSeconds { get; set; }

    [JsonPropertyName("bpm")]
    public int? Bpm { get; set; }

    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("timeSignature")]
    public string? TimeSignature { get; set; }

    [JsonPropertyName("vocalLanguage")]
    public string? VocalLanguage { get; set; }

    [JsonPropertyName("seed")]
    public long? Seed { get; set; }

    [JsonPropertyName("variations")]
    public int? Variations { get; set; }

    /// <summary>new (default), cover or remix.</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>cover / remix: a library song ("latest", a number, title words) or an audio file's full path.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary>cover / remix: 0..1, how closely to follow the source.</summary>
    [JsonPropertyName("strength")]
    public double? Strength { get; set; }
}
