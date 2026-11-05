using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Automaton.Core.Images;
using Automaton.Core.Interfaces;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Tests.Music;
using Automaton.Tools.Tools;
using Xunit;

namespace Automaton.Core.Tests.Images;

/// <summary>Image generation for chats and the Images page: the library, the settings, the model choice, and the tools.</summary>
public sealed class ImageGenerationTests : IDisposable
{
    private readonly TempFolder _root = new();
    private readonly string _models;
    private readonly string _output;
    private readonly string _sdCli;

    public ImageGenerationTests()
    {
        _models = Path.Combine(_root.Path, "Diffusion");
        _output = Path.Combine(_root.Path, "output");
        _sdCli = Path.Combine(_root.Path, "sd-cli.exe");
        File.WriteAllText(_sdCli, string.Empty);
        Write("diffusion_models/flux1-dev-Q8_0.gguf", 12_000_000_000);
        Write("vae/ae.safetensors", 300_000_000);
        Write("text_encoders/t5xxl_fp16.safetensors", 9_000_000_000);
        Write("text_encoders/clip_l.safetensors", 250_000_000);
        Write("diffusion_models/sd_xl_base_1.0.safetensors", 7_000_000_000);
    }

    public void Dispose() => _root.Dispose();

    private void Write(string relative, long size)
    {
        var full = Path.Combine(_models, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using var stream = new FileStream(full, FileMode.Create, FileAccess.Write);
        SparseTestFile.SetLength(stream, size);
    }

    private ImageGenerationService Service(ImagesConfig? images = null, Dictionary<string, DiffusionGenerationConfig>? saved = null) =>
        new(new ModelStudioConfig
        {
            SdCli = _sdCli,
            SdModelRoot = _models,
            SdOutputDir = _output,
            SdGenerationConfigs = saved ?? []
        }, images ?? new ImagesConfig { Enabled = true });

    private string MakeImage(string name, string prompt, int minutesAgo)
    {
        Directory.CreateDirectory(_output);
        var path = Path.Combine(_output, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        ImageLibrary.SaveInfo(path, new ImageInfo { Prompt = prompt, Seed = 42, CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo) });
        return path;
    }

    [Fact]
    public void ImageLines_AreWrittenAndReadBack_InOrder_WithoutRepeats()
    {
        var output = $"Made 2 images.\n{ImageToolOutput.ImageLine(@"C:\a.png")}\r\n{ImageToolOutput.ImageLine(@"C:\b.png")}\n{ImageToolOutput.ImageLine(@"C:\A.png")}";

        Assert.Equal([@"C:\a.png", @"C:\b.png"], ImageToolOutput.ReadImagePaths(output));
        Assert.Empty(ImageToolOutput.ReadImagePaths("no images here"));
        Assert.True(ImageToolOutput.IsImageTool("generate_image") && ImageToolOutput.IsImageTool("IMAGE_CONTROL"));
        Assert.False(ImageToolOutput.IsImageTool("generate_music"));
    }

    [Fact]
    public void TheLibrary_ListsNewestFirst_ReadsSidecars_AndFindsASource()
    {
        var older = MakeImage("old.png", "a red fox in snow", 10);
        var newer = MakeImage("new.png", "a lighthouse at dusk", 1);
        File.WriteAllText(Path.Combine(_output, "notes.txt"), "not an image");
        var library = new ImageLibrary(_output);

        var list = library.List();

        Assert.Equal([newer, older], list.Select(image => image.FilePath));
        Assert.Equal("a lighthouse at dusk", list[0].Info.Prompt);
        Assert.Equal(newer, library.ResolveSource("latest"));
        Assert.Equal(older, library.ResolveSource("2"));
        Assert.Equal(older, library.ResolveSource("red fox"));
        Assert.Throws<ArgumentException>(() => library.ResolveSource("5"));
        Assert.Throws<ArgumentException>(() => library.ResolveSource("zebra"));
    }

    [Fact]
    public void Deleting_TakesTheSidecar_AndRefusesAnythingOutsideTheLibrary()
    {
        var image = MakeImage("gone.png", "x", 1);
        var outside = Path.Combine(_root.Path, "keep.png");
        File.WriteAllBytes(outside, [1]);
        var library = new ImageLibrary(_output);

        library.Delete(image);

        Assert.False(File.Exists(image));
        Assert.False(File.Exists(image + ".json"));
        Assert.Throws<ArgumentException>(() => library.Delete(outside));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Settings_StartFromTheModelsSavedOnes_AndTheRequestOverridesThem()
    {
        var service = Service(saved: new Dictionary<string, DiffusionGenerationConfig>());
        var flux = service.ResolveModel("flux");
        var saved = new DiffusionGenerationConfig { Steps = 20, CfgScale = 1, Width = 1024, Height = 1024, NegativePrompt = "blurry", SamplingMethod = "euler" };
        service = Service(saved: new Dictionary<string, DiffusionGenerationConfig> { [flux.Key] = saved });

        var settings = service.BuildSettings(flux, new ImageRequest { Prompt = "p", Width = 700, Height = 5000, Steps = 500, Count = 9 });

        Assert.Equal(704, settings.Width);
        Assert.Equal(ImageRequest.MaxSide, settings.Height);
        Assert.Equal(150, settings.Steps);
        Assert.Equal(ImageRequest.MaxCount, settings.BatchCount);
        Assert.Equal("blurry", settings.NegativePrompt);
        Assert.Equal("euler", settings.SamplingMethod);
        Assert.True(settings.Seed >= 0, "a seed is chosen so the image can be made again");
        Assert.Equal(20, saved.Steps);
    }

    [Fact]
    public void AGivenSeed_IsKept_AndVideoMakesOne()
    {
        var service = Service();
        var flux = service.ResolveModel(null);

        var settings = service.BuildSettings(flux, new ImageRequest { Prompt = "p", Seed = 1234, Count = 3, Video = true });

        Assert.Equal(1234, settings.Seed);
        Assert.Equal(1, settings.BatchCount);
    }

    [Fact]
    public void Models_AreFoundByDefault_Name_Family_OrKey()
    {
        var service = Service();
        var flux = service.ResolveModel("flux");
        var byDefault = Service(new ImagesConfig { Enabled = true, DefaultModel = flux.Key }).ResolveModel(null);

        Assert.Equal(DiffusionFamily.Flux, flux.Family);
        Assert.Equal(flux.Key, byDefault.Key);
        Assert.Equal(flux.Key, service.ResolveModel(flux.Key).Key);
        Assert.Equal(flux.Key, service.ResolveModel("flux1 dev").Key);
        Assert.Throws<ArgumentException>(() => service.ResolveModel("midjourney"));
    }

    [Fact]
    public void Problems_AreSaidPlainly()
    {
        Assert.Equal(string.Empty, Service().Problem);
        var missing = new ImageGenerationService(new ModelStudioConfig { SdCli = Path.Combine(_root.Path, "nope.exe"), SdModelRoot = _models }, null);
        Assert.Contains("is not at", missing.Problem);
        Assert.False(missing.IsAvailable);
        Assert.False(ImageGenerationService.IsOffered(new ImagesConfig { Enabled = false }));
    }

    [Fact]
    public async Task GenerateImage_WhenTurnedOff_SaysHowToTurnItOn()
    {
        var tool = new GenerateImageTool(new FixedConfig(new ImagesConfig { Enabled = false }), images => Service(images));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.ExecuteAsync("{\"prompt\":\"a cat\"}", new ToolContext { SessionId = "s" }));

        Assert.Contains("turned off", error.Message);
    }

    [Fact]
    public async Task ImageControl_ListsModelsAndImages_ShowsOne_AndSetsTheDefault()
    {
        var config = new FixedConfig(new ImagesConfig { Enabled = true });
        var tool = new ImageControlTool(config, images => Service(images));
        MakeImage("a.png", "a red fox in snow", 5);
        var newest = MakeImage("b.png", "a lighthouse at dusk", 1);

        var models = await tool.ExecuteAsync("{\"action\":\"list_models\"}", new ToolContext());
        var images = await tool.ExecuteAsync("{\"action\":\"list_images\",\"query\":\"fox\"}", new ToolContext());
        var shown = await tool.ExecuteAsync("{\"action\":\"show\",\"image\":\"latest\"}", new ToolContext());
        var set = await tool.ExecuteAsync("{\"action\":\"set_default_model\",\"model\":\"sdxl\"}", new ToolContext());

        Assert.Contains("flux1-dev", models.Output);
        Assert.Contains("2. a red fox in snow", images.Output);
        Assert.Equal([newest], ImageToolOutput.ReadImagePaths(shown.Output));
        Assert.Contains("sd_xl_base", config.Saved?.Images.DefaultModel ?? string.Empty);
        Assert.Contains("Default model", set.Title);
    }

    /// <summary>A service whose model root also holds a Wan bundle, for the video settings.</summary>
    private ImageGenerationService WanService()
    {
        Write("diffusion_models/wan2.1-t2v-1.3b-Q8_0.gguf", 1_500_000_000);
        Write("vae/wan_2.1_vae.safetensors", 250_000_000);
        Write("text_encoders/umt5-xxl-encoder-Q5_K_M.gguf", 4_000_000_000);
        return Service();
    }

    [Fact]
    public void Video_frames_are_rounded_to_what_Wan_accepts()
    {
        // 4n+1, because the VAE compresses time by four.
        Assert.Equal(81, ImageGenerationService.VideoFrameCount(81));
        Assert.Equal(81, ImageGenerationService.VideoFrameCount(84));
        Assert.Equal(33, ImageGenerationService.VideoFrameCount(35));
        Assert.Equal(1, ImageGenerationService.VideoFrameCount(1));
        Assert.Equal(1, ImageGenerationService.VideoFrameCount(0));
        Assert.Equal(513, ImageGenerationService.VideoFrameCount(100_000));
    }

    [Fact]
    public void A_request_can_ask_for_more_frames_than_the_model_has_saved()
    {
        var service = WanService();
        var wan = service.Models().First(model => model.SupportsVideo);

        var asked = service.BuildSettings(wan, new ImageRequest { Prompt = "p", Video = true, VideoFrames = 81 });
        Assert.Equal(81, asked.VideoFrames);

        // Left alone, the model's own setting stands.
        var saved = service.BuildSettings(wan, new ImageRequest { Prompt = "p", Video = true });
        Assert.Equal(33, saved.VideoFrames);
    }

    [Fact]
    public void Frames_are_ignored_for_a_still()
    {
        var service = WanService();
        var wan = service.Models().First(model => model.SupportsVideo);

        var settings = service.BuildSettings(wan, new ImageRequest { Prompt = "p", VideoFrames = 81 });

        Assert.Equal(33, settings.VideoFrames);
    }

    [Fact]
    public void List_leaves_a_poster_frame_out_of_the_library()
    {
        Directory.CreateDirectory(_output);
        var video = Path.Combine(_output, "clip.mp4");
        File.WriteAllText(video, "video");
        File.WriteAllText(ImageLibrary.PosterFor(video), "poster");

        var items = new ImageLibrary(_output).List();

        Assert.Equal([video], items.Select(item => item.FilePath));
    }

    [Fact]
    public void Poster_sits_beside_its_own_container()
    {
        // Appended, not substituted: an .avi and an .mp4 of the same name each keep their own.
        Assert.Equal(@"C:\out\clip.mp4.poster.png", ImageLibrary.PosterFor(@"C:\out\clip.mp4"));
        Assert.NotEqual(ImageLibrary.PosterFor(@"C:\out\clip.avi"), ImageLibrary.PosterFor(@"C:\out\clip.mp4"));
        Assert.True(ImageLibrary.IsPosterFile(ImageLibrary.PosterFor(@"C:\out\clip.mp4")));
        Assert.False(ImageLibrary.IsPosterFile(@"C:\out\clip.png"));
    }

    [Fact]
    public void FindPoster_returns_null_when_ffmpeg_made_none()
    {
        Directory.CreateDirectory(_output);
        var video = Path.Combine(_output, "silent.mp4");
        File.WriteAllText(video, "video");

        Assert.Null(ImageLibrary.FindPoster(video));

        File.WriteAllText(ImageLibrary.PosterFor(video), "poster");
        Assert.Equal(ImageLibrary.PosterFor(video), ImageLibrary.FindPoster(video));
    }

    [Fact]
    public void Delete_takes_the_poster_with_the_video()
    {
        Directory.CreateDirectory(_output);
        var avi = Path.Combine(_output, "clip.avi");
        var mp4 = Path.Combine(_output, "clip.mp4");
        File.WriteAllText(avi, "video");
        File.WriteAllText(mp4, "video");
        File.WriteAllText(ImageLibrary.PosterFor(mp4), "poster");
        File.WriteAllText(ImageLibrary.PosterFor(avi), "poster");

        new ImageLibrary(_output).Delete(mp4);

        Assert.False(File.Exists(mp4));
        Assert.False(File.Exists(avi));
        Assert.False(File.Exists(ImageLibrary.PosterFor(mp4)));
        Assert.False(File.Exists(ImageLibrary.PosterFor(avi)));
    }

    private sealed class FixedConfig(ImagesConfig images) : IConfigService
    {
        public AppConfig? Saved { get; private set; }

        public AppConfig LoadConfig(string? directory = null) => LoadOrCreateConfig(directory);

        public AppConfig LoadOrCreateConfig(string? directory = null) =>
            Saved ?? new AppConfig { Images = JsonSerializer.Deserialize<ImagesConfig>(JsonSerializer.Serialize(images))! };

        public void SaveConfig(AppConfig config, string? directory = null) => Saved = config;

        public string GetConfigPath() => string.Empty;

        public string GetCachedConfigPath() => string.Empty;
    }
}
