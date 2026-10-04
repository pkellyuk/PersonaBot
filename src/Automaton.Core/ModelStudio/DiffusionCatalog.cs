namespace Automaton.Core.ModelStudio;

/// <summary>
/// What a weight file is for, which is what decides the flag it goes behind.
///
/// stable-diffusion.cpp does not take one model file the way llama-server does. Outside
/// the old single-file SD1.x/SDXL checkpoints, a generation needs a diffusion model plus
/// its VAE and text encoders, each passed separately, and each easy to point at the wrong
/// file. Naming the role is what lets the scanner assemble a bundle instead of asking the
/// user to fill in four paths by hand.
/// </summary>
public enum DiffusionComponentRole
{
    /// <summary>An all-in-one checkpoint, passed behind <c>-m</c>.</summary>
    Checkpoint,

    /// <summary>A bare diffusion model, passed behind <c>--diffusion-model</c>.</summary>
    DiffusionModel,

    /// <summary>The high-noise half of a Wan2.2 A14B pair.</summary>
    HighNoiseDiffusionModel,

    Vae,

    /// <summary>A T5 or umT5 text encoder, passed behind <c>--t5xxl</c>.</summary>
    T5,

    ClipL,
    ClipG,

    /// <summary>Required by Wan2.1 image-to-video and first-last-frame-to-video.</summary>
    ClipVision,

    /// <summary>A tiny autoencoder standing in for a VAE that will not fit in VRAM.</summary>
    Taesd,

    /// <summary>A language model used as the text encoder, passed behind <c>--llm</c>.</summary>
    Llm,

    /// <summary>The VAE that decodes a video model's soundtrack, passed behind <c>--audio-vae</c>.</summary>
    AudioVae,

    Lora,
    Upscaler,
    Unknown
}

/// <summary>Which model family a diffusion model belongs to.</summary>
public enum DiffusionFamily
{
    Unknown,
    StableDiffusion1,
    StableDiffusionXl,
    StableDiffusion3,
    Flux,
    QwenImage,
    Chroma,
    ZImage,
    Wan,
    Ltx,
    HunyuanVideo,

    /// <summary>MiniMax H3: video with a jointly generated stereo soundtrack.</summary>
    MiniMaxH3
}

/// <summary>One weight file on disk, with the role the scanner assigned it.</summary>
public sealed class DiffusionComponent
{
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long Size { get; init; }
    public DiffusionComponentRole Role { get; init; } = DiffusionComponentRole.Unknown;

    /// <summary>True for <c>.gguf</c>, as opposed to safetensors or a torch checkpoint.</summary>
    public bool IsGguf => Name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    public string SizeDisplay => ModelSizeFormatter.HumanSize(Size);
}

/// <summary>
/// A diffusion model together with the companions picked out for it: what a single
/// generation actually runs on.
///
/// The companions are resolved rather than stored, so dropping a better VAE into the
/// model root is picked up by the next scan without the user re-choosing anything.
/// </summary>
public sealed class DiffusionModelEntry
{
    public DiffusionComponent Model { get; init; } = new();
    public DiffusionFamily Family { get; init; } = DiffusionFamily.Unknown;
    public string Dir { get; init; } = string.Empty;
    public string BaseName { get; init; } = string.Empty;
    public string Quant { get; init; } = string.Empty;

    /// <summary>The high-noise half, for the Wan2.2 A14B pairs that need two models.</summary>
    public DiffusionComponent? HighNoiseModel { get; init; }

    public DiffusionComponent? Vae { get; init; }
    public DiffusionComponent? T5 { get; init; }
    public DiffusionComponent? ClipL { get; init; }
    public DiffusionComponent? ClipG { get; init; }
    public DiffusionComponent? ClipVision { get; init; }

    /// <summary>The language-model text encoder, for the families conditioned by one.</summary>
    public DiffusionComponent? Llm { get; init; }

    /// <summary>Decodes the soundtrack. Without it the video is still made, silent.</summary>
    public DiffusionComponent? AudioVae { get; init; }

    /// <summary>True when this is a single-file checkpoint that needs no companions.</summary>
    public bool IsCheckpoint => Model.Role == DiffusionComponentRole.Checkpoint;

    /// <summary>
    /// True when the family produces video, and so belongs behind <c>-M vid_gen</c>.
    ///
    /// Wan is deliberately included even though it can emit a single frame: that is the
    /// same model in the same mode, just with the frame count left at one.
    /// </summary>
    public bool SupportsVideo => Family is DiffusionFamily.Wan
        or DiffusionFamily.Ltx
        or DiffusionFamily.HunyuanVideo
        or DiffusionFamily.MiniMaxH3;

    /// <summary>True when the family has no still-image mode at all, so only <c>vid_gen</c> will run.</summary>
    public bool VideoOnly => Family == DiffusionFamily.MiniMaxH3;

    /// <summary>
    /// True for the MiniMax H3 reference denoiser (ref2va), which takes its picture as a
    /// reference behind <c>-r</c>; the other one (fl2va) takes it as the first frame.
    /// </summary>
    public bool TakesReferenceImage => Family == DiffusionFamily.MiniMaxH3
        && Model.Name.Contains("ref2va", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stable identity, used to remember the selection and key per-model settings.
    /// Shaped like <see cref="ModelEntry.Key"/> so the two read alike in the config file.
    /// </summary>
    public string Key => $"{Dir}|{BaseName}";

    public string Display => string.IsNullOrEmpty(Quant) || Quant == BaseName
        ? BaseName
        : $"{BaseName} · {Quant}";

    public string FamilyDisplay => Family switch
    {
        DiffusionFamily.StableDiffusion1 => "SD 1.x",
        DiffusionFamily.StableDiffusionXl => "SDXL",
        DiffusionFamily.StableDiffusion3 => "SD3",
        DiffusionFamily.Flux => "FLUX",
        DiffusionFamily.QwenImage => "Qwen-Image",
        DiffusionFamily.Chroma => "Chroma",
        DiffusionFamily.ZImage => "Z-Image",
        DiffusionFamily.Wan => "Wan (video)",
        DiffusionFamily.Ltx => "LTX (video)",
        DiffusionFamily.HunyuanVideo => "HunyuanVideo (video)",
        DiffusionFamily.MiniMaxH3 => "MiniMax H3 (video with sound)",
        _ => "Unknown"
    };

    public string SizeDisplay => ModelSizeFormatter.HumanSize(
        Model.Size + (HighNoiseModel?.Size ?? 0));

    /// <summary>
    /// What is still missing before this can run, in words meant for the user.
    ///
    /// Reported rather than thrown because a half-downloaded bundle is a normal state to
    /// be in: the row stays listed and says what to fetch next, which is more use than
    /// hiding it or failing at launch.
    /// </summary>
    public IReadOnlyList<string> MissingRequirements()
    {
        var missing = new List<string>();

        if (IsCheckpoint)
        {
            return missing;
        }

        if (Family == DiffusionFamily.MiniMaxH3)
        {
            // H3 is conditioned by its own cut of Qwen3-VL, not a T5, and nothing else in a
            // model tree loads in place of its VAE - so the file to fetch is named outright.
            if (Vae is null)
            {
                missing.Add("MiniMax H3 video VAE (minimax_h3_video_vae)");
            }

            if (Llm is null)
            {
                missing.Add("MiniMax H3 text encoder (qwen3vl_32b_minimax_h3)");
            }

            return missing;
        }

        if (Vae is null)
        {
            missing.Add("VAE");
        }

        // Every component-style family sd.cpp supports drives its conditioning from a T5
        // or umT5 encoder; the SD-era CLIP encoders are an addition to it, not a
        // substitute, so a missing T5 is fatal where a missing clip_l may not be.
        if (T5 is null)
        {
            missing.Add("T5 text encoder");
        }

        if (Family == DiffusionFamily.StableDiffusion3 && ClipL is null)
        {
            missing.Add("clip_l");
        }

        if (Family == DiffusionFamily.Flux && ClipL is null)
        {
            missing.Add("clip_l");
        }

        return missing;
    }

    public bool IsRunnable => MissingRequirements().Count == 0;
}
