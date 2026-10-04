using Automaton.Core.Services;

namespace Automaton.Core.ModelStudio;

/// <summary>What a run should produce.</summary>
public enum DiffusionOutputKind
{
    Image,
    Video
}

/// <summary>One generation request, as the UI describes it.</summary>
public sealed class DiffusionRequest
{
    public required DiffusionModelEntry Entry { get; init; }
    public required DiffusionGenerationConfig Settings { get; init; }
    public string Prompt { get; init; } = string.Empty;
    public DiffusionOutputKind Kind { get; init; } = DiffusionOutputKind.Image;

    /// <summary>Output file path, extension included. The runner decides the extension.</summary>
    public required string OutputPath { get; init; }

    /// <summary>An init or reference image: img2img, or the first frame for image-to-video.</summary>
    public string? InitImagePath { get; init; }

    /// <summary>Passed to <c>--lora-model-dir</c>; LoRAs are then named inline in the prompt.</summary>
    public string? LoraDir { get; init; }
}

/// <summary>
/// Builds the <c>sd-cli</c> argument list.
///
/// The counterpart to <see cref="LlamaCommandBuilder"/>, and the same contract: the
/// rendered command is shown to the user, so it has to be something they could paste
/// into a shell and get the same result. That is worth more here than it is for
/// llama-server, because a diffusion command is a dozen paths long and "why did it pick
/// that VAE" is the question the user will actually have.
///
/// Flag spellings follow the stable-diffusion.cpp docs. Long forms are preferred over the
/// short ones even where both exist, because the rendered line is read far more often
/// than it is typed.
/// </summary>
public sealed class SdCliCommandBuilder
{
    /// <summary>
    /// Containers stable-diffusion.cpp will mux a video into. Anything else is silently
    /// rewritten to .avi by the tool, so offering mp4 here would produce a file whose
    /// name did not match its contents.
    /// </summary>
    public static readonly string[] VideoExtensions = [".avi", ".webm", ".webp"];

    public List<string> BuildArguments(DiffusionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entry = request.Entry;
        var settings = request.Settings;

        AutomatonDebug.LogInfo(
            $"SdCliCommandBuilder.BuildArguments: Entry - model='{entry.Model.Name}', kind={request.Kind}");

        if (string.IsNullOrWhiteSpace(request.OutputPath))
        {
            throw new ArgumentException("An output path is required.", nameof(request));
        }

        var isVideo = request.Kind == DiffusionOutputKind.Video;

        if (isVideo && !entry.SupportsVideo)
        {
            throw new InvalidOperationException(
                $"{entry.Display} is a {entry.FamilyDisplay} model and cannot generate video.");
        }

        if (!isVideo && entry.VideoOnly)
        {
            throw new InvalidOperationException(
                $"{entry.Display} is a {entry.FamilyDisplay} model and only generates video.");
        }

        var isMiniMax = entry.Family == DiffusionFamily.MiniMaxH3;

        var args = new List<string>
        {
            "-M",
            isVideo ? "vid_gen" : "img_gen"
        };

        // ---- the weights ----

        if (entry.IsCheckpoint)
        {
            // An all-in-one checkpoint carries its own VAE and encoders; passing them
            // separately would override what is baked in.
            args.Add("-m");
            args.Add(entry.Model.Path);
        }
        else
        {
            args.Add("--diffusion-model");
            args.Add(entry.Model.Path);

            if (entry.HighNoiseModel is not null)
            {
                args.Add("--high-noise-diffusion-model");
                args.Add(entry.HighNoiseModel.Path);
            }

            AddPath(args, "--vae", entry.Vae?.Path);
            AddPath(args, "--t5xxl", entry.T5?.Path);
            AddPath(args, "--clip_l", entry.ClipL?.Path);
            AddPath(args, "--clip_g", entry.ClipG?.Path);
            AddPath(args, "--llm", entry.Llm?.Path);
            AddPath(args, "--audio-vae", entry.AudioVae?.Path);

            // clip_vision conditions on the init frame, so it is only meaningful when
            // there is one. Wan2.1 image-to-video needs it; text-to-video rejects it.
            if (!string.IsNullOrWhiteSpace(request.InitImagePath))
            {
                AddPath(args, "--clip_vision", entry.ClipVision?.Path);
            }
        }

        // ---- the prompt ----

        args.Add("-p");
        args.Add(request.Prompt ?? string.Empty);

        if (!string.IsNullOrWhiteSpace(settings.NegativePrompt))
        {
            args.Add("-n");
            args.Add(settings.NegativePrompt);
        }

        if (!string.IsNullOrWhiteSpace(request.InitImagePath))
        {
            // The H3 reference denoiser rejects a first frame; its picture is a reference.
            args.Add(entry.TakesReferenceImage ? "-r" : "-i");
            args.Add(request.InitImagePath);
        }

        // ---- sampling ----

        args.Add("--steps");
        args.Add(settings.Steps.ToString());
        args.Add("--cfg-scale");

        // H3 is distilled and CFG-free, and sd-cli aborts the run for any other value - so a
        // setting carried over from another model must not be what costs the user the run.
        args.Add(Format(isMiniMax ? 1.0 : settings.CfgScale));

        // Empty means "let the tool use its model-specific default", which is a better
        // answer than anything this builder could pick - sd.cpp knows the model, we only
        // know its filename.
        if (!string.IsNullOrWhiteSpace(settings.SamplingMethod))
        {
            args.Add("--sampling-method");
            args.Add(settings.SamplingMethod);
        }

        if (!string.IsNullOrWhiteSpace(settings.Scheduler))
        {
            args.Add("--scheduler");
            args.Add(settings.Scheduler);
        }

        args.Add("-W");
        args.Add(settings.Width.ToString());
        args.Add("-H");
        args.Add(settings.Height.ToString());

        args.Add("--seed");
        args.Add(settings.Seed.ToString());

        // ---- video ----

        if (isVideo)
        {
            args.Add("--video-frames");
            args.Add(Math.Max(1, settings.VideoFrames).ToString());
            args.Add("--fps");
            args.Add(Math.Max(1, settings.Fps).ToString());
            args.Add("--flow-shift");
            args.Add(Format(settings.FlowShift));

            if (entry.HighNoiseModel is not null)
            {
                args.Add("--high-noise-steps");
                args.Add(settings.HighNoiseSteps.ToString());
                args.Add("--high-noise-cfg-scale");
                args.Add(Format(settings.HighNoiseCfgScale));

                if (!string.IsNullOrWhiteSpace(settings.HighNoiseSamplingMethod))
                {
                    args.Add("--high-noise-sampling-method");
                    args.Add(settings.HighNoiseSamplingMethod);
                }
            }
        }
        else if (settings.BatchCount > 1)
        {
            // Batching is image-only: in vid_gen the result count is the frame count, and
            // a batch on top of that means something different from what the user asked.
            args.Add("--batch-count");
            args.Add(settings.BatchCount.ToString());
        }

        // ---- memory and speed ----

        if (settings.DiffusionFlashAttention)
        {
            args.Add("--diffusion-fa");
        }

        if (settings.OffloadToCpu)
        {
            args.Add("--offload-to-cpu");
        }

        // H3's text encoder is 12-17 GB on its own. On the card it leaves no room for the
        // denoiser, so it runs from system RAM unless the user has placed things themselves.
        if (isMiniMax && !PlacesBackends(settings.ExtraArgs))
        {
            args.Add("--backend");
            args.Add("te=cpu");
        }

        if (settings.VaeTiling)
        {
            args.Add("--vae-tiling");
        }

        if (settings.Threads > 0)
        {
            args.Add("-t");
            args.Add(settings.Threads.ToString());
        }

        if (!string.IsNullOrWhiteSpace(request.LoraDir))
        {
            args.Add("--lora-model-dir");
            args.Add(request.LoraDir);
        }

        args.Add("-o");
        args.Add(request.OutputPath);

        // Progress is parsed out of the log, and the default level does not print the
        // per-step lines the progress bar needs.
        args.Add("--log-level");
        args.Add("info");

        if (!string.IsNullOrWhiteSpace(settings.ExtraArgs))
        {
            args.AddRange(LlamaCommandBuilder.SplitArgs(settings.ExtraArgs));
        }

        AutomatonDebug.LogInfo($"SdCliCommandBuilder.BuildArguments: Exit - {args.Count} argument(s)");
        return args;
    }

    /// <summary>Whether the user's extra arguments already say which device runs what.</summary>
    private static bool PlacesBackends(string? extraArgs) =>
        !string.IsNullOrWhiteSpace(extraArgs)
        && LlamaCommandBuilder.SplitArgs(extraArgs).Any(arg => arg is "--backend" or "--clip-on-cpu");

    private static void AddPath(List<string> args, string flag, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        args.Add(flag);
        args.Add(path);
    }

    /// <summary>
    /// Invariant formatting, so a machine with a comma decimal separator does not send
    /// "--cfg-scale 3,5" and get an argument the parser reads as 3.
    /// </summary>
    private static string Format(double value) =>
        value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Renders a command for display, quoting what needs it.</summary>
    public static string Render(string exePath, IReadOnlyList<string> args) =>
        LlamaCommandBuilder.Render(exePath, args);
}
