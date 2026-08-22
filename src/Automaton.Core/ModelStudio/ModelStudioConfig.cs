using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Launch settings remembered for one discovered model.
///
/// Stored as strings rather than numbers because that is what the file already contains -
/// these come straight from text boxes in the Python and WinUI tools - and rewriting them
/// as numbers would change a file those tools still read.
/// </summary>
public sealed class ModelLaunchConfig
{
    [JsonPropertyName("llama_server")]
    public string LlamaServer { get; set; } = string.Empty;

    [JsonPropertyName("cuda_bin")]
    public string CudaBin { get; set; } = string.Empty;

    [JsonPropertyName("host")]
    public string Host { get; set; } = "0.0.0.0";

    [JsonPropertyName("port")]
    public string Port { get; set; } = "8080";

    [JsonPropertyName("context")]
    public string Context { get; set; } = "4096";

    [JsonPropertyName("flash_attention")]
    public string FlashAttention { get; set; } = "on";

    [JsonPropertyName("cache_type_k")]
    public string CacheTypeK { get; set; } = "q8_0";

    [JsonPropertyName("cache_type_v")]
    public string CacheTypeV { get; set; } = "q8_0";

    [JsonPropertyName("threads")]
    public string Threads { get; set; } = "0";

    [JsonPropertyName("threads_batch")]
    public string ThreadsBatch { get; set; } = "0";

    [JsonPropertyName("mmproj_path")]
    public string MmprojPath { get; set; } = string.Empty;

    [JsonPropertyName("extra_args")]
    public string ExtraArgs { get; set; } = string.Empty;

    [JsonPropertyName("model_positional")]
    public bool ModelPositional { get; set; }
}

/// <summary>
/// The <c>config.json</c> shared by the Python launcher, the WinUI Model Studio, and now
/// Automaton.
///
/// The property names are the file's existing snake_case keys, and defaults match the
/// Python <c>DEFAULT_CONFIG</c>, so a key missing from the file falls back the same way
/// there as here. Keys this type does not model - Tkinter pane weights and the like - are
/// captured by <see cref="Extra"/> and written back untouched, so saving from Automaton
/// never drops state another tool relies on.
/// </summary>
public sealed class ModelStudioConfig
{
    [JsonPropertyName("model_root")]
    public string ModelRoot { get; set; } = ".";

    [JsonPropertyName("llama_server")]
    public string LlamaServer { get; set; } = string.Empty;

    [JsonPropertyName("cuda_bin")]
    public string CudaBin { get; set; } = string.Empty;

    [JsonPropertyName("host")]
    public string Host { get; set; } = "0.0.0.0";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 8080;

    [JsonPropertyName("context")]
    public int Context { get; set; } = 64000;

    [JsonPropertyName("flash_attention")]
    public string FlashAttention { get; set; } = "on";

    [JsonPropertyName("cache_type_k")]
    public string CacheTypeK { get; set; } = "q8_0";

    [JsonPropertyName("cache_type_v")]
    public string CacheTypeV { get; set; } = "q8_0";

    [JsonPropertyName("threads")]
    public int Threads { get; set; } = 8;

    [JsonPropertyName("threads_batch")]
    public int ThreadsBatch { get; set; } = 8;

    [JsonPropertyName("extra_args")]
    public string ExtraArgs { get; set; } = string.Empty;

    /// <summary>
    /// Empty means auto-discover an mmproj beside the selected model. A relative path is
    /// resolved from that same model directory at launch.
    /// </summary>
    [JsonPropertyName("mmproj_path")]
    public string MmprojPath { get; set; } = string.Empty;

    [JsonPropertyName("last_model_key")]
    public string LastModelKey { get; set; } = string.Empty;

    [JsonPropertyName("window_geometry")]
    public string WindowGeometry { get; set; } = "1080x720+100+100";

    [JsonPropertyName("window_is_maximized")]
    public bool WindowIsMaximized { get; set; }

    [JsonPropertyName("download_dir")]
    public string DownloadDir { get; set; } = @"D:\AI Models";

    /// <summary>
    /// When true the model path is passed as the first positional argument instead of
    /// behind <c>-m</c>, for non-standard servers that do not parse <c>-m</c>.
    /// </summary>
    [JsonPropertyName("model_positional")]
    public bool ModelPositional { get; set; }

    /// <summary>Per-model launch settings, keyed by <see cref="ModelEntry.Key"/>.</summary>
    [JsonPropertyName("model_launch_configs")]
    public Dictionary<string, ModelLaunchConfig> ModelLaunchConfigs { get; set; } = [];

    [JsonPropertyName("whisper_server")]
    public string WhisperServer { get; set; } = string.Empty;

    [JsonPropertyName("whisper_model")]
    public string WhisperModel { get; set; } = string.Empty;

    [JsonPropertyName("whisper_vad_model")]
    public string WhisperVadModel { get; set; } = string.Empty;

    [JsonPropertyName("whisper_port")]
    public int WhisperPort { get; set; } = 8081;

    [JsonPropertyName("director_model")]
    public string DirectorModel { get; set; } = string.Empty;

    [JsonPropertyName("director_port")]
    public int DirectorPort { get; set; } = 8082;

    [JsonPropertyName("director_context")]
    public int DirectorContext { get; set; } = 65536;

    /// <summary>Keys this type does not model, so they round-trip untouched.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// Takes on another config's values in place.
    ///
    /// Used when the config file is switched for a different one: the view models hold
    /// this instance, and replacing their reference would mean tearing them down - which
    /// for the Launch tab means killing the servers it started.
    /// </summary>
    public void CopyFrom(ModelStudioConfig other)
    {
        ArgumentNullException.ThrowIfNull(other);

        ModelRoot = other.ModelRoot;
        LlamaServer = other.LlamaServer;
        CudaBin = other.CudaBin;
        Host = other.Host;
        Port = other.Port;
        Context = other.Context;
        FlashAttention = other.FlashAttention;
        CacheTypeK = other.CacheTypeK;
        CacheTypeV = other.CacheTypeV;
        Threads = other.Threads;
        ThreadsBatch = other.ThreadsBatch;
        ExtraArgs = other.ExtraArgs;
        MmprojPath = other.MmprojPath;
        LastModelKey = other.LastModelKey;
        WindowGeometry = other.WindowGeometry;
        WindowIsMaximized = other.WindowIsMaximized;
        DownloadDir = other.DownloadDir;
        ModelPositional = other.ModelPositional;
        ModelLaunchConfigs = other.ModelLaunchConfigs ?? [];
        WhisperServer = other.WhisperServer;
        WhisperModel = other.WhisperModel;
        WhisperVadModel = other.WhisperVadModel;
        WhisperPort = other.WhisperPort;
        DirectorModel = other.DirectorModel;
        DirectorPort = other.DirectorPort;
        DirectorContext = other.DirectorContext;
        Extra = other.Extra;
    }
}
