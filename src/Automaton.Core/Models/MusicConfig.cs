using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Models;

/// <summary>
/// Settings for song generation through a local ACE-Step server (MUSIC.md). Lives in AppConfig, so
/// the headless chat hosts read the same live values as the desktop that owns the server.
/// </summary>
public class MusicConfig
{
    public const string DefaultServerUrl = "http://127.0.0.1:8001";
    public const int DefaultInferenceSteps = 8;
    public const string DefaultAudioFormat = "flac";

    /// <summary>
    /// The formats offered. ACE-Step writes flac and wav itself (soundfile); mp3 goes through the
    /// ffmpeg on the server's PATH, which must be a build with libmp3lame - an old one fails the
    /// save after the whole song has been made (seen 25 Sep 2026 with a 2013 build).
    /// </summary>
    public static readonly IReadOnlyList<string> AudioFormats = ["flac", "mp3", "wav"];

    /// <summary>Offer the generate_music tool to chats.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("serverUrl")]
    public string ServerUrl { get; set; } = DefaultServerUrl;

    /// <summary>Sent as a bearer token when the server was started with --api-key.</summary>
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The ACE-Step checkout. Empty means %USERPROFILE%\dev\ACE-Step-1.5 when that exists.</summary>
    [JsonPropertyName("repoFolder")]
    public string RepoFolder { get; set; } = string.Empty;

    /// <summary>CUDA_VISIBLE_DEVICES for the server; empty lets it see every card.</summary>
    [JsonPropertyName("gpu")]
    public string Gpu { get; set; } = string.Empty;

    /// <summary>The desktop starts the server when Automaton opens.</summary>
    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; }

    /// <summary>
    /// False starts the server with ACESTEP_NO_INIT=true: it is up in seconds and takes no VRAM
    /// until the first song, which suits cards that llama-server usually fills.
    /// </summary>
    [JsonPropertyName("loadModelsAtStart")]
    public bool LoadModelsAtStart { get; set; }

    /// <summary>Where songs are saved; empty means ~/.automaton/music.</summary>
    [JsonPropertyName("outputFolder")]
    public string OutputFolder { get; set; } = string.Empty;

    /// <summary>Let ACE-Step's 5Hz language model plan the song (better songs, a little slower).</summary>
    [JsonPropertyName("thinking")]
    public bool Thinking { get; set; } = true;

    [JsonPropertyName("inferenceSteps")]
    public int InferenceSteps { get; set; } = DefaultInferenceSteps;

    /// <summary>DiT model name; empty uses the server's default.</summary>
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    /// <summary>flac (default, needs nothing), mp3 (needs an ffmpeg with MP3 support) or wav.</summary>
    [JsonPropertyName("audioFormat")]
    public string AudioFormat { get; set; } = DefaultAudioFormat;

    /// <summary>The format to ask for; anything unknown falls back to flac.</summary>
    public string ResolveAudioFormat() => NormaliseAudioFormat(AudioFormat);

    public static string NormaliseAudioFormat(string? format)
    {
        var value = (format ?? string.Empty).Trim().ToLowerInvariant();
        return AudioFormats.Contains(value) ? value : DefaultAudioFormat;
    }

    /// <summary>The folder songs are written to, created on demand by the caller.</summary>
    public string ResolveOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(OutputFolder))
        {
            return Environment.ExpandEnvironmentVariables(OutputFolder.Trim());
        }

        return Path.Combine(AutomatonPaths.HomeDirectory, "music");
    }

    /// <summary>The ACE-Step checkout, or null when none is set and the usual place has none.</summary>
    public string? ResolveRepoFolder()
    {
        if (!string.IsNullOrWhiteSpace(RepoFolder))
        {
            return Environment.ExpandEnvironmentVariables(RepoFolder.Trim());
        }

        var usual = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "dev",
            "ACE-Step-1.5");
        return Directory.Exists(usual) ? usual : null;
    }

    /// <summary>The server's base address; a malformed setting falls back to the default.</summary>
    public Uri ResolveServerUri()
    {
        var text = string.IsNullOrWhiteSpace(ServerUrl) ? DefaultServerUrl : ServerUrl.Trim();
        if (!text.EndsWith('/'))
        {
            text += "/";
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri;
        }

        AutomatonDebug.LogWarning($"MusicConfig.ResolveServerUri: '{ServerUrl}' is not an http(s) address; using {DefaultServerUrl}");
        return new Uri(DefaultServerUrl + "/");
    }
}
