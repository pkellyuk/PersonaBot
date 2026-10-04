using System.Diagnostics;
using System.Globalization;
using System.Text;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Images;

/// <summary>What a chat or the Images page asks for. Anything left null comes from the model's saved settings.</summary>
public sealed class ImageRequest
{
    public const int MaxCount = 4;
    public const int MinSide = 256;
    public const int MaxSide = 2048;

    public string Prompt { get; init; } = string.Empty;
    public string? NegativePrompt { get; init; }

    /// <summary>A model name, key, or family ("flux", "sdxl", "wan"); null for the default.</summary>
    public string? Model { get; init; }

    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? Steps { get; init; }
    public double? CfgScale { get; init; }
    public long? Seed { get; init; }

    /// <summary>How many images from one prompt, 1-<see cref="MaxCount"/>.</summary>
    public int Count { get; init; } = 1;

    /// <summary>A short video instead of an image (Wan models only).</summary>
    public bool Video { get; init; }

    /// <summary>
    /// How many frames of video, or null for the model's saved setting.
    ///
    /// Wan's frame count has to be one more than a multiple of four - its VAE compresses
    /// time by four - so a count that is not is rounded down to one that is rather than
    /// handed to sd-cli to reject.
    /// </summary>
    public int? VideoFrames { get; init; }

    /// <summary>An image to start from (image-to-image, or the first frame of a video).</summary>
    public string? SourceImagePath { get; init; }

    public string SourceChat { get; init; } = string.Empty;
}

public sealed class ImageGenerationResult
{
    public required IReadOnlyList<LibraryImage> Images { get; init; }
    public required string ModelName { get; init; }
    public TimeSpan Elapsed { get; init; }
}

/// <summary>
/// Makes images with stable-diffusion.cpp's sd-cli for chats (generate_image) and the Images page.
/// Everything about how is read from the Model Studio config the Images tab keeps: the sd-cli path,
/// the model folder, each model's saved settings (the starting point, which a request then
/// overrides), CUDA and ffmpeg. One generation at a time in this process: two on one GPU would both
/// crawl or run out of memory.
/// </summary>
public sealed class ImageGenerationService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly ModelStudioConfig _studio;
    private readonly ImagesConfig _images;
    private readonly DiffusionModelScanner _scanner = new();
    private readonly SdCliCommandBuilder _builder = new();

    public ImageGenerationService(ModelStudioConfig studio, ImagesConfig? images)
    {
        _studio = studio ?? throw new ArgumentNullException(nameof(studio));
        _images = images ?? new ImagesConfig();
        _studio.SdGenerationConfigs ??= [];
    }

    /// <summary>
    /// Whether chats are offered the image tools: turned on, and sd-cli there to run - a chat is never
    /// handed a tool that can only fail. Reads the Model Studio config, so it is cheap but not free.
    /// </summary>
    public static bool IsOffered(ImagesConfig? images)
    {
        if (images?.Enabled != true)
        {
            return false;
        }

        try
        {
            return Create(images).IsAvailable;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ImageGenerationService.IsOffered: could not read the Model Studio config - {ex.Message}");
            return false;
        }
    }

    /// <summary>Reads the Model Studio config from its usual place.</summary>
    public static ImageGenerationService Create(ImagesConfig? images, string? modelStudioConfigPath = null)
    {
        var studio = new ModelStudioConfigService(modelStudioConfigPath).Load();
        return new ImageGenerationService(studio, images);
    }

    public string SdCliPath => _studio.SdCli ?? string.Empty;

    /// <summary>sd-cli is there to run.</summary>
    public bool IsAvailable => !string.IsNullOrWhiteSpace(SdCliPath) && File.Exists(SdCliPath);

    /// <summary>Why generation cannot run, or empty when it can.</summary>
    public string Problem =>
        string.IsNullOrWhiteSpace(SdCliPath) ? "sd-cli is not set up. Set its path on the Models page, Images tab." :
        !File.Exists(SdCliPath) ? $"sd-cli is not at {SdCliPath}. Rebuild stable-diffusion.cpp or fix the path on the Models page, Images tab." :
        string.IsNullOrWhiteSpace(_studio.SdModelRoot) || !Directory.Exists(_studio.SdModelRoot) ? "No diffusion model folder is set. Choose one on the Models page, Images tab." :
        string.Empty;

    /// <summary>Where images are saved: the Images tab's output folder, else ~/Automaton/Generated.</summary>
    public string OutputFolder => !string.IsNullOrWhiteSpace(_studio.SdOutputDir)
        ? _studio.SdOutputDir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Automaton", "Generated");

    public ImageLibrary Library => new(OutputFolder);

    /// <summary>The models under the model folder, runnable ones first.</summary>
    public List<DiffusionModelEntry> Models() =>
        _scanner.ScanModels(_studio.SdModelRoot)
            .OrderByDescending(model => model.IsRunnable)
            .ToList();

    /// <summary>The key of the model used when none is named.</summary>
    public string DefaultModelKey => !string.IsNullOrWhiteSpace(_images.DefaultModel) ? _images.DefaultModel : _studio.SdLastModelKey ?? string.Empty;

    /// <summary>
    /// The model a reference names: empty for the default; else an exact key, words from its name,
    /// or a family ("flux", "sdxl", "sd3", "wan", "qwen", "chroma"). Only runnable models match.
    /// </summary>
    public DiffusionModelEntry ResolveModel(string? reference)
    {
        var models = Models().Where(model => model.IsRunnable).ToList();
        if (models.Count == 0)
        {
            throw new InvalidOperationException($"No usable diffusion model under {_studio.SdModelRoot}. Each needs its encoders and VAE beside it; the Images tab on the Models page says what is missing.");
        }

        var wanted = reference?.Trim() ?? string.Empty;
        if (wanted.Length == 0 || string.Equals(wanted, "default", StringComparison.OrdinalIgnoreCase))
        {
            return models.FirstOrDefault(model => model.Key == DefaultModelKey) ?? models[0];
        }

        var exact = models.FirstOrDefault(model => string.Equals(model.Key, wanted, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        var words = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var byName = models.FirstOrDefault(model => words.All(word =>
            model.Display.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            model.BaseName.Contains(word, StringComparison.OrdinalIgnoreCase)));
        if (byName != null)
        {
            return byName;
        }

        var byFamily = models.FirstOrDefault(model =>
            model.FamilyDisplay.Contains(wanted, StringComparison.OrdinalIgnoreCase) ||
            model.Family.ToString().Contains(wanted, StringComparison.OrdinalIgnoreCase));
        return byFamily ?? throw new ArgumentException(
            $"No usable model matches \"{wanted}\". Models: {string.Join(", ", models.Select(model => model.Display))}.");
    }

    /// <summary>
    /// Makes the images. The model's saved settings are the starting point; the request overrides
    /// size, steps, guidance, seed, count and the negative prompt. The seed is chosen here when not
    /// given, so every image can be made again from its sidecar.
    /// </summary>
    public async Task<ImageGenerationResult> GenerateAsync(ImageRequest request, Action<string>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AutomatonDebug.Log($"ImageGenerationService.GenerateAsync: Entry - model='{request.Model}', {request.Width}x{request.Height}, count={request.Count}, video={request.Video}, source={request.SourceImagePath ?? "none"}");
        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new ArgumentException("prompt is required: describe the picture.");
        }

        var problem = Problem;
        if (problem.Length > 0)
        {
            throw new InvalidOperationException(problem);
        }

        var entry = ResolveModel(request.Model);
        if (request.Video && !entry.SupportsVideo)
        {
            throw new ArgumentException($"{entry.Display} makes still images only; video needs a Wan model.");
        }

        if (!request.Video && entry.VideoOnly)
        {
            throw new ArgumentException($"{entry.Display} makes video only; ask for a video, or pick an image model for a still.");
        }

        var settings = BuildSettings(entry, request);
        Directory.CreateDirectory(OutputFolder);
        var stem = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Slug(request.Prompt)}";
        var outputPath = Path.Combine(OutputFolder, stem + (request.Video ? ".avi" : ".png"));
        var diffusion = new DiffusionRequest
        {
            Entry = entry,
            Settings = settings,
            Prompt = request.Prompt.Trim(),
            Kind = request.Video ? DiffusionOutputKind.Video : DiffusionOutputKind.Image,
            OutputPath = outputPath,
            InitImagePath = string.IsNullOrWhiteSpace(request.SourceImagePath) ? null : request.SourceImagePath,
            LoraDir = LoraFolder()
        };
        var args = _builder.BuildArguments(diffusion);

        progress?.Invoke(Gate.CurrentCount == 0 ? "Waiting for the image generation already running…" : $"Loading {entry.Display}…");
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var runner = new SdCliRunner();
            runner.ProgressChanged += step =>
            {
                if (step.TotalSteps > 0)
                {
                    progress?.Invoke($"{(string.IsNullOrWhiteSpace(step.Stage) ? "Step" : step.Stage)} {step.Step}/{step.TotalSteps}");
                }
            };

            var stopwatch = Stopwatch.StartNew();
            var result = await runner.RunAsync(SdCliPath, args, _studio.CudaBin, _studio.SdTranscodeVideo, _studio.SdFfmpeg, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            if (!result.Success)
            {
                AutomatonDebug.LogWarning($"ImageGenerationService.GenerateAsync: failed - {result.ErrorMessage}");
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException(result.ErrorMessage ?? "sd-cli failed.");
            }

            var files = request.Video && result.PlayableVideoPath != null ? [result.PlayableVideoPath] : result.OutputFiles;
            var images = new List<LibraryImage>();
            foreach (var file in files)
            {
                var info = new ImageInfo
                {
                    Prompt = request.Prompt.Trim(),
                    NegativePrompt = settings.NegativePrompt,
                    Model = entry.Key,
                    ModelName = entry.Display,
                    Width = settings.Width,
                    Height = settings.Height,
                    Steps = settings.Steps,
                    CfgScale = settings.CfgScale,
                    Seed = settings.Seed,
                    IsVideo = request.Video,
                    SourceImage = request.SourceImagePath ?? string.Empty,
                    SourceChat = request.SourceChat,
                    CreatedUtc = DateTimeOffset.UtcNow,
                    Seconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 1)
                };
                ImageLibrary.SaveInfo(file, info);
                images.Add(new LibraryImage { FilePath = file, Info = info, Created = info.CreatedUtc });
            }

            AutomatonDebug.Log($"ImageGenerationService.GenerateAsync: Exit - {images.Count} file(s) in {stopwatch.Elapsed.TotalSeconds:0.0}s with {entry.Display}");
            return new ImageGenerationResult { Images = images, ModelName = entry.Display, Elapsed = stopwatch.Elapsed };
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>The model's saved settings (or its family's defaults), with the request laid over them.</summary>
    internal DiffusionGenerationConfig BuildSettings(DiffusionModelEntry entry, ImageRequest request)
    {
        var settings = _studio.SdGenerationConfigs.TryGetValue(entry.Key, out var saved)
            ? saved.Clone()
            : DiffusionGenerationConfig.ForFamily(entry.Family, entry.Model.Name);

        if (request.NegativePrompt != null)
        {
            settings.NegativePrompt = request.NegativePrompt.Trim();
        }

        if (request.Width is > 0)
        {
            settings.Width = Side(request.Width.Value);
        }

        if (request.Height is > 0)
        {
            settings.Height = Side(request.Height.Value);
        }

        if (request.Steps is > 0)
        {
            settings.Steps = Math.Clamp(request.Steps.Value, 1, 150);
        }

        if (request.CfgScale is > 0)
        {
            settings.CfgScale = Math.Clamp(request.CfgScale.Value, 0.1, 30);
        }

        settings.Seed = request.Seed is >= 0 ? request.Seed.Value : Random.Shared.NextInt64(0, int.MaxValue);
        settings.BatchCount = request.Video ? 1 : Math.Clamp(request.Count, 1, ImageRequest.MaxCount);

        if (request.Video && request.VideoFrames is > 0)
        {
            settings.VideoFrames = VideoFrameCount(request.VideoFrames.Value);
        }

        return settings;
    }

    /// <summary>A frame count Wan accepts: 4n+1, within range.</summary>
    public static int VideoFrameCount(int value)
    {
        var clamped = Math.Clamp(value, 1, MaxVideoFrames);
        return clamped - (clamped - 1) % 4;
    }

    /// <summary>The most sd-cli will take; well past anything Wan was trained for.</summary>
    public const int MaxVideoFrames = 513;

    /// <summary>A side length sd-cli accepts: within range and a multiple of 64.</summary>
    internal static int Side(int value) => Math.Clamp((int)Math.Round(value / 64.0) * 64, ImageRequest.MinSide, ImageRequest.MaxSide);

    private string? LoraFolder()
    {
        if (string.IsNullOrWhiteSpace(_studio.SdModelRoot))
        {
            return null;
        }

        foreach (var name in (string[])["loras", "lora"])
        {
            var candidate = Path.Combine(_studio.SdModelRoot, name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>A few words of the prompt, safe as a file name.</summary>
    internal static string Slug(string prompt)
    {
        var builder = new StringBuilder();
        foreach (var c in prompt.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }

            if (builder.Length >= 40)
            {
                break;
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "image" : slug;
    }

    /// <summary>A line per model for a tool's answer.</summary>
    public string DescribeModels(IReadOnlyList<DiffusionModelEntry> models)
    {
        var builder = new StringBuilder();
        foreach (var model in models)
        {
            builder.Append("- ").Append(model.Display).Append(" (").Append(model.FamilyDisplay);
            if (model.SupportsVideo)
            {
                builder.Append(", video");
            }

            if (model.Key == DefaultModelKey)
            {
                builder.Append(", default");
            }

            builder.Append(')');
            if (!model.IsRunnable)
            {
                builder.Append(" - not usable: ").Append(string.Join("; ", model.MissingRequirements()));
            }

            builder.Append(" key: ").AppendLine(model.Key);
        }

        return builder.ToString().TrimEnd();
    }

    internal static string Invariant(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
