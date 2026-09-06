using System.Collections.Generic;
using System.Linq;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests.Diffusion;

/// <summary>
/// The command builder is where a wrong flag turns into a run that wastes minutes of GPU
/// time before failing. The cases here are the ones the stable-diffusion.cpp docs are
/// explicit about, checked against the example commands in those docs.
/// </summary>
public sealed class SdCliCommandBuilderTests
{
    private static DiffusionComponent File(string name, DiffusionComponentRole role) => new()
    {
        Path = "/models/" + name,
        Name = name,
        Role = role,
        Size = 1024
    };

    private static DiffusionModelEntry FluxEntry() => new()
    {
        Model = File("flux1-dev-Q4_K_S.gguf", DiffusionComponentRole.DiffusionModel),
        Family = DiffusionFamily.Flux,
        Dir = "/models",
        BaseName = "flux1-dev",
        Vae = File("ae.safetensors", DiffusionComponentRole.Vae),
        T5 = File("t5xxl_fp16.safetensors", DiffusionComponentRole.T5),
        ClipL = File("clip_l.safetensors", DiffusionComponentRole.ClipL)
    };

    private static DiffusionModelEntry WanPairEntry() => new()
    {
        Model = File("Wan2.2-T2V-A14B-LowNoise-Q8_0.gguf", DiffusionComponentRole.DiffusionModel),
        HighNoiseModel = File("Wan2.2-T2V-A14B-HighNoise-Q8_0.gguf", DiffusionComponentRole.HighNoiseDiffusionModel),
        Family = DiffusionFamily.Wan,
        Dir = "/models",
        BaseName = "Wan2.2-T2V-A14B",
        Vae = File("wan_2.1_vae.safetensors", DiffusionComponentRole.Vae),
        T5 = File("umt5-xxl-encoder-Q8_0.gguf", DiffusionComponentRole.T5),
        ClipVision = File("clip_vision_h.safetensors", DiffusionComponentRole.ClipVision)
    };

    /// <summary>The value following a flag, or null when the flag is absent.</summary>
    private static string? ValueOf(List<string> args, string flag)
    {
        var index = args.IndexOf(flag);
        return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
    }

    [Fact]
    public void BuildArguments_PassesComponentsBehindTheirOwnFlags()
    {
        var args = new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
        {
            Entry = FluxEntry(),
            Settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.Flux, "flux1-dev"),
            Prompt = "a lovely cat",
            OutputPath = "/out/cat.png"
        });

        Assert.Equal("img_gen", ValueOf(args, "-M"));
        Assert.Equal("/models/flux1-dev-Q4_K_S.gguf", ValueOf(args, "--diffusion-model"));
        Assert.Equal("/models/ae.safetensors", ValueOf(args, "--vae"));
        Assert.Equal("/models/t5xxl_fp16.safetensors", ValueOf(args, "--t5xxl"));
        Assert.Equal("/models/clip_l.safetensors", ValueOf(args, "--clip_l"));
        Assert.Equal("a lovely cat", ValueOf(args, "-p"));
        Assert.Equal("/out/cat.png", ValueOf(args, "-o"));

        // A component-style model must never be passed behind -m, which is for
        // all-in-one checkpoints and would be read as a completely different model.
        Assert.DoesNotContain("-m", args);
    }

    [Fact]
    public void BuildArguments_PassesACheckpointBehindDashM_AndNoCompanions()
    {
        var entry = new DiffusionModelEntry
        {
            Model = File("v1-5-pruned-emaonly.safetensors", DiffusionComponentRole.Checkpoint),
            Family = DiffusionFamily.StableDiffusion1,
            BaseName = "v1-5-pruned-emaonly"
        };

        var args = new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
        {
            Entry = entry,
            Settings = new DiffusionGenerationConfig(),
            Prompt = "a lovely cat",
            OutputPath = "/out/cat.png"
        });

        Assert.Equal("/models/v1-5-pruned-emaonly.safetensors", ValueOf(args, "-m"));
        Assert.DoesNotContain("--diffusion-model", args);

        // The checkpoint carries its own VAE and encoders; passing them would override
        // what is baked in.
        Assert.DoesNotContain("--vae", args);
        Assert.DoesNotContain("--t5xxl", args);
    }

    [Fact]
    public void BuildArguments_AddsTheHighNoisePassForAWanPair()
    {
        var settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.Wan);

        var args = new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
        {
            Entry = WanPairEntry(),
            Settings = settings,
            Prompt = "a lovely cat",
            Kind = DiffusionOutputKind.Video,
            OutputPath = "/out/cat.avi"
        });

        Assert.Equal("vid_gen", ValueOf(args, "-M"));
        Assert.Equal("/models/Wan2.2-T2V-A14B-HighNoise-Q8_0.gguf", ValueOf(args, "--high-noise-diffusion-model"));
        Assert.Equal(settings.HighNoiseSteps.ToString(), ValueOf(args, "--high-noise-steps"));
        Assert.Equal("33", ValueOf(args, "--video-frames"));
        Assert.Equal("3", ValueOf(args, "--flow-shift"));
    }

    [Fact]
    public void BuildArguments_OnlySendsClipVisionWhenThereIsAnInitImage()
    {
        var builder = new SdCliCommandBuilder();
        var settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.Wan);

        // Text-to-video: clip_vision conditions on a frame there isn't one of, and
        // sd-cli rejects it.
        var textToVideo = builder.BuildArguments(new DiffusionRequest
        {
            Entry = WanPairEntry(),
            Settings = settings,
            Prompt = "a lovely cat",
            Kind = DiffusionOutputKind.Video,
            OutputPath = "/out/cat.avi"
        });

        Assert.DoesNotContain("--clip_vision", textToVideo);

        var imageToVideo = builder.BuildArguments(new DiffusionRequest
        {
            Entry = WanPairEntry(),
            Settings = settings,
            Prompt = "a lovely cat",
            Kind = DiffusionOutputKind.Video,
            OutputPath = "/out/cat.avi",
            InitImagePath = "/in/first-frame.png"
        });

        Assert.Equal("/models/clip_vision_h.safetensors", ValueOf(imageToVideo, "--clip_vision"));
        Assert.Equal("/in/first-frame.png", ValueOf(imageToVideo, "-i"));
    }

    [Fact]
    public void BuildArguments_RefusesVideoFromAnImageOnlyModel()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
            {
                Entry = FluxEntry(),
                Settings = new DiffusionGenerationConfig(),
                Prompt = "a lovely cat",
                Kind = DiffusionOutputKind.Video,
                OutputPath = "/out/cat.avi"
            }));

        Assert.Contains("cannot generate video", exception.Message);
    }

    [Fact]
    public void BuildArguments_OmitsSamplerAndSchedulerWhenNotChosen()
    {
        // Empty means "use the model-specific default", which sd-cli knows and we do not.
        var args = new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
        {
            Entry = FluxEntry(),
            Settings = new DiffusionGenerationConfig { SamplingMethod = "", Scheduler = "" },
            Prompt = "a lovely cat",
            OutputPath = "/out/cat.png"
        });

        Assert.DoesNotContain("--sampling-method", args);
        Assert.DoesNotContain("--scheduler", args);
    }

    [Fact]
    public void BuildArguments_DoesNotBatchAVideoRun()
    {
        // In vid_gen the result count is the frame count; a batch on top means something
        // other than what the user asked for.
        var args = new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
        {
            Entry = WanPairEntry(),
            Settings = new DiffusionGenerationConfig { BatchCount = 4 },
            Prompt = "a lovely cat",
            Kind = DiffusionOutputKind.Video,
            OutputPath = "/out/cat.avi"
        });

        Assert.DoesNotContain("--batch-count", args);
    }

    [Fact]
    public void BuildArguments_FormatsDecimalsInvariantly()
    {
        // On a machine with a comma decimal separator, "3,5" reaches the parser as 3.
        var previous = System.Threading.Thread.CurrentThread.CurrentCulture;
        System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

        try
        {
            var args = new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
            {
                Entry = FluxEntry(),
                Settings = new DiffusionGenerationConfig { CfgScale = 3.5 },
                Prompt = "a lovely cat",
                OutputPath = "/out/cat.png"
            });

            Assert.Equal("3.5", ValueOf(args, "--cfg-scale"));
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = previous;
        }
    }
}
