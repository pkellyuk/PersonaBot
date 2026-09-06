using System.Collections.Generic;
using System.IO;
using System.Linq;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests.Diffusion;

/// <summary>
/// The scanner's job is to turn a folder of loose weight files into runnable bundles.
/// Nearly all the risk is in role classification: the names in this ecosystem overlap
/// badly - "clip_vision_h" contains "clip", "taesd" is a VAE, a Wan high-noise model is a
/// diffusion model - and picking the wrong role sends a file to the wrong flag, where it
/// fails deep inside the loader with a message that says nothing about the real cause.
/// </summary>
public sealed class DiffusionModelScannerTests
{
    [Theory]
    // The overlapping-name cases, which are the ones that actually go wrong.
    [InlineData("clip_vision_h.safetensors", DiffusionComponentRole.ClipVision)]
    [InlineData("taesd.safetensors", DiffusionComponentRole.Taesd)]
    [InlineData("umt5-xxl-encoder-Q8_0.gguf", DiffusionComponentRole.T5)]
    [InlineData("t5xxl_fp16.safetensors", DiffusionComponentRole.T5)]
    [InlineData("clip_l.safetensors", DiffusionComponentRole.ClipL)]
    [InlineData("clip_g.safetensors", DiffusionComponentRole.ClipG)]
    [InlineData("wan_2.1_vae.safetensors", DiffusionComponentRole.Vae)]
    [InlineData("Wan2.2-T2V-A14B-HighNoise-Q8_0.gguf", DiffusionComponentRole.HighNoiseDiffusionModel)]
    public void ClassifyRole_ReadsTheRoleOffTheName(string fileName, DiffusionComponentRole expected)
    {
        Assert.Equal(expected, DiffusionModelScanner.ClassifyRole(fileName, [], 1024));
    }

    [Fact]
    public void ClassifyRole_PrefersTheDirectoryOverTheName()
    {
        // Nothing in "wan2.2_ti2v_5B_fp16" says "diffusion model". The folder does, and
        // that is the whole reason the Comfy-Org layout is the one we expect.
        var role = DiffusionModelScanner.ClassifyRole(
            "wan2.2_ti2v_5B_fp16.safetensors",
            ["diffusion_models"],
            5_000_000_000);

        Assert.Equal(DiffusionComponentRole.DiffusionModel, role);
    }

    [Fact]
    public void ClassifyRole_TreatsAHighNoiseModelAsSuchEvenInDiffusionModels()
    {
        // It lives in diffusion_models/ like its partner, so the directory rule would
        // call it a plain diffusion model and it would be listed as a model of its own.
        var role = DiffusionModelScanner.ClassifyRole(
            "Wan2.2-T2V-A14B-HighNoise-Q8_0.gguf",
            ["diffusion_models"],
            8_000_000_000);

        Assert.Equal(DiffusionComponentRole.HighNoiseDiffusionModel, role);
    }

    [Fact]
    public void ClassifyRole_DoesNotGuessDiffusionModelForASmallUnnamedFile()
    {
        // Guessing here would put a row in the list that cannot load. Better to leave it
        // unclassified than to offer the user something that fails on Generate.
        var role = DiffusionModelScanner.ClassifyRole("something.safetensors", [], 200 * 1024 * 1024);

        Assert.Equal(DiffusionComponentRole.Unknown, role);
    }

    [Fact]
    public void ScanModels_AssemblesABundleFromTheComfyLayout()
    {
        using var root = new TempTree();
        root.Write("diffusion_models/flux1-dev-Q4_K_S.gguf", 12_000_000_000);
        root.Write("vae/ae.safetensors", 300_000_000);
        root.Write("text_encoders/t5xxl_fp16.safetensors", 9_000_000_000);
        root.Write("text_encoders/clip_l.safetensors", 250_000_000);

        var entry = Assert.Single(new DiffusionModelScanner().ScanModels(root.Path));

        Assert.Equal(DiffusionFamily.Flux, entry.Family);
        Assert.Equal("flux1-dev", entry.BaseName);
        Assert.Equal("Q4_K_S", entry.Quant);
        Assert.Equal("ae.safetensors", entry.Vae?.Name);
        Assert.Equal("t5xxl_fp16.safetensors", entry.T5?.Name);
        Assert.Equal("clip_l.safetensors", entry.ClipL?.Name);
        Assert.True(entry.IsRunnable);
        Assert.False(entry.SupportsVideo);
    }

    [Fact]
    public void ScanModels_PairsWanHighAndLowNoiseIntoOneEntry()
    {
        using var root = new TempTree();
        root.Write("diffusion_models/Wan2.2-T2V-A14B-LowNoise-Q8_0.gguf", 15_000_000_000);
        root.Write("diffusion_models/Wan2.2-T2V-A14B-HighNoise-Q8_0.gguf", 15_000_000_000);
        root.Write("vae/wan_2.1_vae.safetensors", 250_000_000);
        root.Write("text_encoders/umt5-xxl-encoder-Q8_0.gguf", 6_000_000_000);

        // One row, not two: the pair is a single model that happens to ship in halves.
        var entry = Assert.Single(new DiffusionModelScanner().ScanModels(root.Path));

        Assert.Equal(DiffusionFamily.Wan, entry.Family);
        Assert.Equal("Wan2.2-T2V-A14B-HighNoise-Q8_0.gguf", entry.HighNoiseModel?.Name);
        Assert.True(entry.SupportsVideo);
        Assert.True(entry.IsRunnable);
    }

    [Fact]
    public void ScanModels_PicksTheVaeMatchingTheModelsVersion()
    {
        // Both Wan VAEs present. TI2V 5B is the one model that wants the 2.2 VAE, and
        // handing it the 2.1 one fails inside the decoder rather than here.
        using var root = new TempTree();
        root.Write("diffusion_models/wan2.2_ti2v_5B_fp16.safetensors", 10_000_000_000);
        root.Write("vae/wan_2.1_vae.safetensors", 250_000_000);
        root.Write("vae/wan2.2_vae.safetensors", 250_000_000);
        root.Write("text_encoders/umt5-xxl-encoder-Q8_0.gguf", 6_000_000_000);

        var entry = Assert.Single(new DiffusionModelScanner().ScanModels(root.Path));

        Assert.Equal("wan2.2_vae.safetensors", entry.Vae?.Name);
    }

    [Fact]
    public void ScanModels_ReportsAnIncompleteBundleRatherThanHidingIt()
    {
        using var root = new TempTree();
        root.Write("diffusion_models/flux1-dev-Q4_K_S.gguf", 12_000_000_000);

        var entry = Assert.Single(new DiffusionModelScanner().ScanModels(root.Path));

        Assert.False(entry.IsRunnable);
        Assert.Contains("VAE", entry.MissingRequirements());
        Assert.Contains("T5 text encoder", entry.MissingRequirements());
    }

    [Fact]
    public void ScanModels_TreatsACheckpointAsCompleteOnItsOwn()
    {
        using var root = new TempTree();
        root.Write("checkpoints/v1-5-pruned-emaonly.safetensors", 4_000_000_000);

        var entry = Assert.Single(new DiffusionModelScanner().ScanModels(root.Path));

        Assert.True(entry.IsCheckpoint);
        Assert.True(entry.IsRunnable);
        Assert.Null(entry.Vae);
    }

    [Fact]
    public void ScanModels_ListsOnlyTheFirstPartOfASplitModel()
    {
        using var root = new TempTree();
        root.Write("diffusion_models/big-model-Q8_0-00001-of-00003.gguf", 10_000_000_000);
        root.Write("diffusion_models/big-model-Q8_0-00002-of-00003.gguf", 10_000_000_000);
        root.Write("diffusion_models/big-model-Q8_0-00003-of-00003.gguf", 10_000_000_000);
        root.Write("vae/ae.safetensors", 300_000_000);
        root.Write("text_encoders/t5xxl_fp16.safetensors", 9_000_000_000);

        var entry = Assert.Single(new DiffusionModelScanner().ScanModels(root.Path));

        Assert.EndsWith("-00001-of-00003.gguf", entry.Model.Name);
    }

    /// <summary>A throwaway directory tree of zero-filled files with the right names.</summary>
    private sealed class TempTree : IDisposable
    {
        public TempTree()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "automaton-diffusion-tests-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        /// <summary>
        /// Writes a file of the given logical size. Only the first and last byte are
        /// really written - the tests care about the length the scanner reads, and
        /// allocating twelve real gigabytes to check a name would be absurd.
        /// </summary>
        public void Write(string relativePath, long size)
        {
            var full = System.IO.Path.Combine(Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);

            using var stream = new FileStream(full, FileMode.Create, FileAccess.Write);
            stream.SetLength(size);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // A temp directory that outlives the test run is not worth failing over.
            }
        }
    }
}
