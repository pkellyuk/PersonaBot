using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Automaton.Core.ModelStudio;
using Xunit;

namespace Automaton.Core.Tests.Diffusion;

/// <summary>
/// MiniMax H3 is the family that fits none of the scanner's earlier assumptions: its GGUF
/// repo is flat (denoisers and text encoder loose in one folder, only the VAEs in vae/), it
/// is conditioned by a language model rather than a T5, it has a second VAE for the
/// soundtrack, and sd-cli aborts it for any CFG but 1.
///
/// The file names are the ones in unsloth/MiniMax-H3-GGUF, and the flags are checked against
/// docs/minimax_h3.md in stable-diffusion.cpp.
/// </summary>
public sealed class MiniMaxH3SetupTests
{
    private const string Denoiser = "minimax_h3_fl2va_pruned-UD-Q2_K_XL.gguf";
    private const string ReferenceDenoiser = "minimax_h3_ref2va_pruned-Q4_K.gguf";
    private const string TextEncoder = "qwen3vl_32b_minimax_h3-Q2_K_M.gguf";
    private const string VideoVae = "minimax_h3_video_vae_fp16.safetensors";
    private const string AudioVae = "minimax_h3_audio_vae_fp32.safetensors";

    private const string WanModel = "Wan2.2-TI2V-5B-Q8_0.gguf";
    private const string WanVae = "wan2.2_vae.safetensors";
    private const string WanEncoder = "umt5-xxl-encoder-Q5_K_M.gguf";

    /// <summary>The repo as it downloads, beside the Wan stack already on this PC.</summary>
    private static TempTree InstalledTree()
    {
        var root = new TempTree();
        root.Write($"unsloth_MiniMax-H3-GGUF/{Denoiser}");
        root.Write($"unsloth_MiniMax-H3-GGUF/{ReferenceDenoiser}");
        root.Write($"unsloth_MiniMax-H3-GGUF/{TextEncoder}");
        root.Write($"unsloth_MiniMax-H3-GGUF/vae/{VideoVae}");
        root.Write($"unsloth_MiniMax-H3-GGUF/vae/{AudioVae}");
        root.Write($"diffusion_models/{WanModel}");
        root.Write($"vae/{WanVae}");
        root.Write($"text_encoders/{WanEncoder}");
        return root;
    }

    private static DiffusionModelEntry EntryFor(TempTree root, string modelFile) =>
        new DiffusionModelScanner()
            .ScanModels(root.Path)
            .Single(entry => entry.Model.Name == modelFile);

    private static string? ValueOf(List<string> args, string flag)
    {
        var index = args.IndexOf(flag);
        return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
    }

    private static List<string> Build(DiffusionModelEntry entry, DiffusionGenerationConfig settings, string? initImage = null) =>
        new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
        {
            Entry = entry,
            Settings = settings,
            Prompt = "a red fox trotting through falling snow",
            Kind = DiffusionOutputKind.Video,
            OutputPath = "/out/fox.avi",
            InitImagePath = initImage
        });

    // ---- the scanner ----

    [Theory]
    [InlineData(Denoiser, DiffusionComponentRole.DiffusionModel)]
    [InlineData(ReferenceDenoiser, DiffusionComponentRole.DiffusionModel)]
    [InlineData(TextEncoder, DiffusionComponentRole.Llm)]
    [InlineData(AudioVae, DiffusionComponentRole.AudioVae)]
    [InlineData(VideoVae, DiffusionComponentRole.Vae)]
    public void ClassifyRole_NamesEachFileOfTheFlatRepo(string fileName, DiffusionComponentRole expected)
    {
        // No folder to go on, and at 8-13 GB each the size fallback would call the
        // denoisers and the encoder all-in-one checkpoints.
        Assert.Equal(expected, DiffusionModelScanner.ClassifyRole(fileName, [], 8_000_000_000));
    }

    [Fact]
    public void ClassifyRole_KeepsTheAudioVaeOutOfTheVideoVaeSlot_EvenInsideTheVaeFolder()
    {
        Assert.Equal(
            DiffusionComponentRole.AudioVae,
            DiffusionModelScanner.ClassifyRole(AudioVae, ["vae"], 605_254_808));
    }

    [Fact]
    public void ScanModels_ListsTheDenoisers_AndNotTheTextEncoder()
    {
        using var root = InstalledTree();

        var names = new DiffusionModelScanner().ScanModels(root.Path).Select(m => m.Model.Name).ToList();

        Assert.Contains(Denoiser, names);
        Assert.Contains(ReferenceDenoiser, names);
        Assert.DoesNotContain(TextEncoder, names);
    }

    [Fact]
    public void ScanModels_ResolvesH3ToItsOwnCompanions()
    {
        using var root = InstalledTree();

        var h3 = EntryFor(root, Denoiser);

        Assert.Equal(DiffusionFamily.MiniMaxH3, h3.Family);
        Assert.False(h3.IsCheckpoint);
        Assert.Equal(VideoVae, h3.Vae?.Name);
        Assert.Equal(AudioVae, h3.AudioVae?.Name);
        Assert.Equal(TextEncoder, h3.Llm?.Name);
        Assert.Null(h3.T5);
        Assert.True(h3.SupportsVideo);
        Assert.True(h3.VideoOnly);
        Assert.True(h3.IsRunnable, string.Join(", ", h3.MissingRequirements()));
    }

    [Fact]
    public void ScanModels_ReportsTheH3FilesAsMissing_RatherThanBorrowingWans()
    {
        // Only the denoiser has been downloaded so far. The Wan VAE is right there and is
        // the only VAE in the tree - and passing it would fail inside the loader.
        using var root = new TempTree();
        root.Write($"unsloth_MiniMax-H3-GGUF/{Denoiser}");
        root.Write($"diffusion_models/{WanModel}");
        root.Write($"vae/{WanVae}");
        root.Write($"text_encoders/{WanEncoder}");

        var h3 = EntryFor(root, Denoiser);

        Assert.Null(h3.Vae);
        Assert.Null(h3.Llm);
        Assert.False(h3.IsRunnable);
        Assert.Equal(2, h3.MissingRequirements().Count);
        Assert.DoesNotContain(h3.MissingRequirements(), m => m.Contains("T5", StringComparison.Ordinal));
    }

    [Fact]
    public void ScanModels_LeavesWanWithItsOwnCompanions_WhenH3SitsBesideIt()
    {
        using var root = InstalledTree();

        var wan = EntryFor(root, WanModel);

        Assert.Equal(DiffusionFamily.Wan, wan.Family);
        Assert.Equal(WanVae, wan.Vae?.Name);
        Assert.Equal(WanEncoder, wan.T5?.Name);
        Assert.Null(wan.Llm);
        Assert.Null(wan.AudioVae);
        Assert.False(wan.VideoOnly);
    }

    // ---- the command ----

    [Fact]
    public void BuildArguments_PassesTheFourH3ComponentsBehindTheirOwnFlags()
    {
        using var root = InstalledTree();
        var h3 = EntryFor(root, Denoiser);

        var args = Build(h3, DiffusionGenerationConfig.ForFamily(DiffusionFamily.MiniMaxH3, Denoiser));

        Assert.Equal("vid_gen", ValueOf(args, "-M"));
        Assert.EndsWith(Denoiser, ValueOf(args, "--diffusion-model"));
        Assert.EndsWith(TextEncoder, ValueOf(args, "--llm"));
        Assert.EndsWith(VideoVae, ValueOf(args, "--vae"));
        Assert.EndsWith(AudioVae, ValueOf(args, "--audio-vae"));
        Assert.DoesNotContain("--t5xxl", args);
        Assert.DoesNotContain("-m", args);
        Assert.Equal("12", ValueOf(args, "--flow-shift"));
        Assert.Equal("24", ValueOf(args, "--fps"));
        Assert.Contains("--offload-to-cpu", args);
    }

    [Fact]
    public void BuildArguments_ForcesCfgOne_WhateverTheSettingsSay()
    {
        using var root = InstalledTree();
        var settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.MiniMaxH3);
        settings.CfgScale = 3.5;

        var args = Build(EntryFor(root, Denoiser), settings);

        Assert.Equal("1", ValueOf(args, "--cfg-scale"));
    }

    [Fact]
    public void BuildArguments_KeepsTheTextEncoderOffTheCard_UnlessTheUserPlacesBackends()
    {
        using var root = InstalledTree();
        var h3 = EntryFor(root, Denoiser);
        var settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.MiniMaxH3);

        Assert.Equal("te=cpu", ValueOf(Build(h3, settings), "--backend"));

        settings.ExtraArgs = "--backend te=cuda0";
        var placed = Build(h3, settings);

        Assert.Single(placed, arg => arg == "--backend");
        Assert.Equal("te=cuda0", ValueOf(placed, "--backend"));
    }

    [Fact]
    public void BuildArguments_GivesThePictureAsFirstFrameOrReference_ByDenoiser()
    {
        using var root = InstalledTree();
        var settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.MiniMaxH3);

        var firstFrame = Build(EntryFor(root, Denoiser), settings, "/in/cat.png");
        var reference = Build(EntryFor(root, ReferenceDenoiser), settings, "/in/cat.png");

        Assert.Equal("/in/cat.png", ValueOf(firstFrame, "-i"));
        Assert.DoesNotContain("-r", firstFrame);
        Assert.Equal("/in/cat.png", ValueOf(reference, "-r"));
        Assert.DoesNotContain("-i", reference);
    }

    [Fact]
    public void BuildArguments_RefusesAStill_BecauseH3HasNoImageMode()
    {
        using var root = InstalledTree();
        var h3 = EntryFor(root, Denoiser);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new SdCliCommandBuilder().BuildArguments(new DiffusionRequest
            {
                Entry = h3,
                Settings = DiffusionGenerationConfig.ForFamily(DiffusionFamily.MiniMaxH3),
                Prompt = "a red fox",
                Kind = DiffusionOutputKind.Image,
                OutputPath = "/out/fox.png"
            }));

        Assert.Contains("only generates video", exception.Message);
    }

    [Fact]
    public void BuildArguments_AddsNoH3FlagsToAWanRun()
    {
        using var root = InstalledTree();
        var wan = EntryFor(root, WanModel);

        var args = Build(wan, DiffusionGenerationConfig.ForFamily(DiffusionFamily.Wan));

        Assert.DoesNotContain("--llm", args);
        Assert.DoesNotContain("--audio-vae", args);
        Assert.DoesNotContain("--backend", args);
        Assert.Equal("3.5", ValueOf(args, "--cfg-scale"));
    }

    /// <summary>A throwaway directory tree of correctly named files.</summary>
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
        /// Writes an empty file. Every H3 role is read off the name, so no size is needed -
        /// and a set length is really allocated on NTFS, 50 GB of it for this tree.
        /// </summary>
        public void Write(string relativePath)
        {
            var full = System.IO.Path.Combine(
                Path,
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);

            File.WriteAllBytes(full, []);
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
            }
        }
    }
}
