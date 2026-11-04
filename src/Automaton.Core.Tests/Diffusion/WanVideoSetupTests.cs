using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests.Diffusion;

/// <summary>
/// Pins the companion resolution for the video stack installed on this PC: Wan2.2 TI2V-5B
/// plus its wan2.2 VAE and a umT5 text encoder, living in the same ComfyUI tree as the Flux
/// image model.
///
/// The risk this covers is specific and easy to get wrong. <c>DiffusionModelScanner.PickBest</c>
/// scores candidates on whether their filename carries the family token, then falls back to
/// "GGUF beats safetensors", then to plain alphabetical order. A umT5 encoder named the
/// canonical way carries no family token, so it ties with the Flux T5-v1.1 encoder and loses
/// the alphabetical tie-break to "t5-v1_1-...". Wan then conditions on T5-v1.1 and produces
/// noise - a failure that surfaces deep inside the text encoder with nothing pointing back
/// at the filename. Equally, handing Wan the Flux VAE fails inside the decoder.
///
/// So these tests assert both halves: Wan gets the umT5 encoder and the 2.2 VAE, and Flux is
/// left exactly as it was.
/// </summary>
public sealed class WanVideoSetupTests
{
    // The exact file names installed under D:\AI\Diffusion.
    private const string WanModel = "Wan2.2-TI2V-5B-Q8_0.gguf";
    private const string WanVae = "wan2.2_vae.safetensors";
    private const string FluxVae = "flux-vae-bf16.safetensors";
    private const string WanEncoder = "umt5-xxl-encoder-Q5_K_M.gguf";
    private const string FluxT5 = "t5-v1_1-xxl-encoder-Q4_K_M.gguf";
    private const string FluxT5Fp8 = "t5xxl_fp8_e4m3fn.safetensors";
    private const string FluxClipL = "clip_l.safetensors";
    private const string FluxModel = "flux1-dev-Q4_K_S.gguf";

    /// <summary>The whole installed tree, exactly as it is on disk.</summary>
    private static TempTree InstalledTree()
    {
        var root = new TempTree();
        root.Write($"diffusion_models/{WanModel}", 5_400_179_040);
        root.Write($"diffusion_models/{FluxModel}", 6_805_988_640);
        root.Write($"vae/{WanVae}", 1_409_400_960);
        root.Write($"vae/{FluxVae}", 167_664_710);
        root.Write($"text_encoders/{WanEncoder}", 4_145_878_880);
        root.Write($"text_encoders/{FluxT5}", 2_896_123_072);
        root.Write($"text_encoders/{FluxT5Fp8}", 4_893_934_904);
        root.Write($"text_encoders/{FluxClipL}", 246_144_152);
        return root;
    }

    private static DiffusionModelEntry EntryFor(TempTree root, string baseName) =>
        new DiffusionModelScanner()
            .ScanModels(root.Path)
            .Single(entry => entry.BaseName.Equals(baseName, StringComparison.OrdinalIgnoreCase));

    // ---- the Wan entry ----

    [Fact]
    public void ScanModels_ResolvesTheInstalledWanStackToItsOwnCompanions()
    {
        using var root = InstalledTree();

        var wan = EntryFor(root, "Wan2.2-TI2V-5B");

        Assert.Equal(DiffusionFamily.Wan, wan.Family);
        Assert.Equal(WanVae, wan.Vae?.Name);
        Assert.Equal(WanEncoder, wan.T5?.Name);
        Assert.True(wan.IsRunnable, "Wan2.2 TI2V-5B should be runnable: " +
            string.Join(", ", wan.MissingRequirements()));
    }

    [Fact]
    public void ScanModels_RecognisesTheWanEntryAsAVideoModel()
    {
        using var root = InstalledTree();

        var wan = EntryFor(root, "Wan2.2-TI2V-5B");

        // SupportsVideo is what lets Automaton put this model behind -M vid_gen at all.
        Assert.True(wan.SupportsVideo);
        Assert.Contains("video", wan.FamilyDisplay, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScanModels_NeverHandsWanTheFluxVae()
    {
        using var root = InstalledTree();

        var wan = EntryFor(root, "Wan2.2-TI2V-5B");

        Assert.NotNull(wan.Vae);
        Assert.Contains("wan", wan.Vae!.Name, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(FluxVae, wan.Vae.Name);
    }

    [Fact]
    public void ScanModels_NeverHandsWanAT5V11Encoder()
    {
        using var root = InstalledTree();

        var wan = EntryFor(root, "Wan2.2-TI2V-5B");

        Assert.NotNull(wan.T5);
        // Wan conditions on umT5. A T5-v1.1 encoder here produces noise, not video.
        Assert.Contains("umt5", wan.T5!.Name, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(FluxT5, wan.T5.Name);
    }

    [Fact]
    public void ScanModels_PrefersUmT5ForWanEvenWhenItIsNamedCanonically()
    {
        // The same stack, but with the encoder named the way the model card names it, with
        // no family token to win the score. Wan must still get umT5: relying on the
        // "wan-" prefix to break the tie would make correctness depend on a file name.
        using var root = new TempTree();
        root.Write($"diffusion_models/{WanModel}", 5_400_179_040);
        root.Write($"vae/{WanVae}", 1_409_400_960);
        root.Write("text_encoders/umt5-xxl-encoder-Q5_K_M.gguf", 4_145_878_880);
        root.Write($"text_encoders/{FluxT5}", 2_896_123_072);

        var wan = EntryFor(root, "Wan2.2-TI2V-5B");

        Assert.NotNull(wan.T5);
        Assert.Contains("umt5", wan.T5!.Name, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScanModels_TakesThe22VaeForTi2vAndNotThe21One()
    {
        // Wan2.2 TI2V 5B is the one Wan that wants the 2.2 VAE; every other Wan wants 2.1.
        // Both are commonly installed at once.
        using var root = new TempTree();
        root.Write($"diffusion_models/{WanModel}", 5_400_179_040);
        root.Write($"vae/{WanVae}", 1_409_400_960);
        root.Write("vae/wan_2.1_vae.safetensors", 253_815_318);
        root.Write($"text_encoders/{WanEncoder}", 4_145_878_880);

        var wan = EntryFor(root, "Wan2.2-TI2V-5B");

        Assert.Equal(WanVae, wan.Vae?.Name);
    }

    [Fact]
    public void ScanModels_KeepsTheTwoFamiliesApartInOneTree()
    {
        // Both models runnable at once, each with its own VAE and encoder. This is the
        // state that has to hold for "video needs a Wan model" to be a real choice.
        using var root = InstalledTree();

        var models = new DiffusionModelScanner().ScanModels(root.Path);

        Assert.Equal(2, models.Count);
        Assert.All(models, model => Assert.True(model.IsRunnable));
        Assert.Single(models, model => model.SupportsVideo);
    }

    // ---- the Flux entry must not regress ----

    [Fact]
    public void ScanModels_LeavesTheFluxStackExactlyAsItWas()
    {
        using var root = InstalledTree();

        var flux = EntryFor(root, "flux1-dev");

        Assert.Equal(DiffusionFamily.Flux, flux.Family);
        Assert.Equal(FluxVae, flux.Vae?.Name);
        Assert.Equal(FluxT5, flux.T5?.Name);
        Assert.Equal(FluxClipL, flux.ClipL?.Name);
        Assert.True(flux.IsRunnable, "Flux should still be runnable: " +
            string.Join(", ", flux.MissingRequirements()));
    }

    [Fact]
    public void ScanModels_StillRefusesVideoForTheFluxModel()
    {
        using var root = InstalledTree();

        var flux = EntryFor(root, "flux1-dev");

        Assert.False(flux.SupportsVideo);
    }

    // ---- the settings the tool will actually send ----

    [Fact]
    public void ForFamily_GivesWanSettingsThatCanProduceVideo()
    {
        // The Images page seeds a new model from ForFamily. If these came back at the
        // SD1.5 defaults the tool would ask for one frame at 512px and quietly make a
        // still image instead of a clip.
        var config = DiffusionGenerationConfig.ForFamily(DiffusionFamily.Wan, WanModel);

        Assert.True(config.VideoFrames > 1, $"video frames was {config.VideoFrames}");
        Assert.True(config.Fps > 0, $"fps was {config.Fps}");
        Assert.Equal(3.0, config.FlowShift);
        Assert.Equal("euler", config.SamplingMethod);
        Assert.True(config.OffloadToCpu);
        Assert.True(config.DiffusionFlashAttention);
    }

    [Fact]
    public void ForFamily_GivesWanWideLandscapeAndASaneStepCount()
    {
        var config = DiffusionGenerationConfig.ForFamily(DiffusionFamily.Wan, WanModel);

        // sd.cpp requires multiples of 16 for Wan. 832x480 is the documented fast size,
        // and 480 is a multiple of 16 but not of 64 - so 16 is the rule that matters.
        Assert.Equal(0, config.Width % 16);
        Assert.Equal(0, config.Height % 16);
        Assert.InRange(config.Steps, 4, 30);
        Assert.InRange(config.CfgScale, 1.0, 10.0);
    }

    // ---- family detection must not read the user's own folder names ----

    [Fact]
    public void ScanModels_DoesNotReadTheFamilyFromTheAbsoluteRootPath()
    {
        // The family comes from the model's name and its folder *inside* the root. The
        // absolute path carries whatever the user happened to call their folders, so a
        // root named after one family used to classify every model in it as that family -
        // which offers video generation for a model that cannot do it, and hands it the
        // wrong VAE.
        using var root = new TempTree("wan-model-root-");
        root.Write($"diffusion_models/{FluxModel}", 6_805_988_640);
        root.Write($"vae/{FluxVae}", 167_664_710);
        root.Write($"text_encoders/{FluxT5}", 2_896_123_072);
        root.Write($"text_encoders/{FluxClipL}", 246_144_152);

        var flux = EntryFor(root, "flux1-dev");

        Assert.Equal(DiffusionFamily.Flux, flux.Family);
        Assert.False(flux.SupportsVideo);
        Assert.Equal(FluxVae, flux.Vae?.Name);
        Assert.Equal(FluxT5, flux.T5?.Name);
    }

    /// <summary>A throwaway directory tree of correctly named files.</summary>
    private sealed class TempTree : IDisposable
    {
        /// <summary>
        /// The prefix is a parameter only so a test can deliberately put a family token in
        /// the root's own path. The default carries none.
        /// </summary>
        public TempTree(string prefix = "automaton-diffusion-tests-")
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                prefix + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        /// <summary>
        /// Writes a file of the given logical size. Only the length is set - the scanner
        /// reads that and the name, and allocating five real gigabytes to check a name
        /// would be absurd.
        /// </summary>
        public void Write(string relativePath, long size)
        {
            var full = System.IO.Path.Combine(
                Path,
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);

            using var stream = new FileStream(full, FileMode.Create, FileAccess.Write);
            SparseTestFile.SetLength(stream, size);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
                // A leftover temp directory is not worth failing a test over.
            }
        }
    }
}
