using System.Text.Json.Serialization;

namespace Automaton.Core.ModelStudio;

/// <summary>
/// Generation settings for one diffusion model.
///
/// Stored per model rather than globally because the good values differ by family by an
/// order of magnitude - FLUX.1-schnell wants 4 steps at CFG 1, SDXL wants 25-30 at CFG 7,
/// Wan2.2 A14B wants a split step count across two models - and a single shared set would
/// be wrong for everything but the last model used.
///
/// Numbers are stored as numbers here, unlike <see cref="ModelLaunchConfig"/>, because
/// this section is new: no other tool reads it, so there is no existing file shape to
/// stay compatible with.
/// </summary>
public sealed class DiffusionGenerationConfig
{
    [JsonPropertyName("negative_prompt")]
    public string NegativePrompt { get; set; } = string.Empty;

    [JsonPropertyName("steps")]
    public int Steps { get; set; } = 20;

    [JsonPropertyName("cfg_scale")]
    public double CfgScale { get; set; } = 7.0;

    /// <summary>Empty means let stable-diffusion.cpp pick its model-specific default.</summary>
    [JsonPropertyName("sampling_method")]
    public string SamplingMethod { get; set; } = string.Empty;

    [JsonPropertyName("scheduler")]
    public string Scheduler { get; set; } = string.Empty;

    [JsonPropertyName("width")]
    public int Width { get; set; } = 512;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 512;

    /// <summary>-1 asks stable-diffusion.cpp for a random seed.</summary>
    [JsonPropertyName("seed")]
    public long Seed { get; set; } = -1;

    [JsonPropertyName("batch_count")]
    public int BatchCount { get; set; } = 1;

    /// <summary>Flash attention on the diffusion model. Large VRAM saving where supported.</summary>
    [JsonPropertyName("diffusion_fa")]
    public bool DiffusionFlashAttention { get; set; } = true;

    /// <summary>
    /// Keeps weights in system RAM and moves them across as needed. The difference
    /// between running a 14B video model on a consumer card and not running it at all.
    /// </summary>
    [JsonPropertyName("offload_to_cpu")]
    public bool OffloadToCpu { get; set; }

    [JsonPropertyName("vae_tiling")]
    public bool VaeTiling { get; set; }

    [JsonPropertyName("threads")]
    public int Threads { get; set; }

    // ---- Video-only ----

    [JsonPropertyName("video_frames")]
    public int VideoFrames { get; set; } = 33;

    [JsonPropertyName("fps")]
    public int Fps { get; set; } = 16;

    /// <summary>Timestep shift. The Wan docs use 3.0 throughout.</summary>
    [JsonPropertyName("flow_shift")]
    public double FlowShift { get; set; } = 3.0;

    // ---- Wan2.2 A14B high-noise pass ----

    [JsonPropertyName("high_noise_steps")]
    public int HighNoiseSteps { get; set; } = 8;

    [JsonPropertyName("high_noise_cfg_scale")]
    public double HighNoiseCfgScale { get; set; } = 3.5;

    [JsonPropertyName("high_noise_sampling_method")]
    public string HighNoiseSamplingMethod { get; set; } = string.Empty;

    [JsonPropertyName("extra_args")]
    public string ExtraArgs { get; set; } = string.Empty;

    /// <summary>
    /// Defaults tuned to a family, used the first time a model is selected.
    ///
    /// Starting every model at SD1.5's 20 steps / CFG 7 / 512px would make FLUX produce
    /// slop and Wan produce nothing at all in a sensible time, and the user would have no
    /// way to know which of six numbers was the wrong one.
    /// </summary>
    public static DiffusionGenerationConfig ForFamily(DiffusionFamily family, string modelName = "")
    {
        var config = new DiffusionGenerationConfig();
        var lower = modelName.ToLowerInvariant();

        switch (family)
        {
            case DiffusionFamily.StableDiffusionXl:
                config.Steps = 25;
                config.CfgScale = 7.0;
                config.Width = 1024;
                config.Height = 1024;
                break;

            case DiffusionFamily.StableDiffusion3:
                config.Steps = 28;
                config.CfgScale = 4.5;
                config.Width = 1024;
                config.Height = 1024;
                break;

            case DiffusionFamily.Flux:
                // schnell is distilled to a handful of steps and ignores CFG; dev is not.
                var isSchnell = lower.Contains("schnell");
                config.Steps = isSchnell ? 4 : 20;
                config.CfgScale = 1.0;
                config.Width = 1024;
                config.Height = 1024;
                config.SamplingMethod = "euler";
                break;

            case DiffusionFamily.QwenImage:
            case DiffusionFamily.ZImage:
            case DiffusionFamily.Chroma:
                config.Steps = 20;
                config.CfgScale = 2.5;
                config.Width = 1024;
                config.Height = 1024;
                config.SamplingMethod = "euler";
                break;

            case DiffusionFamily.Wan:
                // Straight from the Wan examples in the stable-diffusion.cpp docs.
                config.Steps = 10;
                config.CfgScale = 3.5;
                config.SamplingMethod = "euler";
                config.Width = 832;
                config.Height = 480;
                config.FlowShift = 3.0;
                config.VideoFrames = 33;
                config.OffloadToCpu = true;
                break;

            case DiffusionFamily.Ltx:
            case DiffusionFamily.HunyuanVideo:
                config.Steps = 20;
                config.CfgScale = 3.0;
                config.SamplingMethod = "euler";
                config.Width = 768;
                config.Height = 512;
                config.VideoFrames = 49;
                config.OffloadToCpu = true;
                break;

            case DiffusionFamily.MiniMaxH3:
                // Distilled and CFG-free: 4-8 steps at CFG 1, and it aborts above 1. The
                // size is the small end of its range, which is what a 16 GB card manages;
                // frames sit on its 17k+5 grid, and 12 is its own flow shift.
                config.Steps = 8;
                config.CfgScale = 1.0;
                config.Width = 640;
                config.Height = 384;
                config.VideoFrames = 56;
                config.Fps = 24;
                config.FlowShift = 12.0;
                config.OffloadToCpu = true;
                break;

            case DiffusionFamily.StableDiffusion1:
            default:
                config.Steps = 20;
                config.CfgScale = 7.0;
                config.Width = 512;
                config.Height = 512;
                break;
        }

        return config;
    }

    public DiffusionGenerationConfig Clone() => (DiffusionGenerationConfig)MemberwiseClone();
}
