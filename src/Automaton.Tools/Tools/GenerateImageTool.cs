using System.Globalization;
using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Images;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Makes images (or a short video) with the local stable-diffusion.cpp and saves them to the image
/// library. The output ends with one <c>image: &lt;path&gt;</c> line per file, which is how the chat
/// shows the pictures - live, after a restart, and from a headless host alike, as songs are shown.
/// </summary>
public class GenerateImageTool : BaseTool<GenerateImageToolParameters>
{
    private readonly IConfigService _configService;
    private readonly Func<ImagesConfig?, ImageGenerationService> _serviceFactory;

    public GenerateImageTool(IConfigService configService)
        : this(configService, images => ImageGenerationService.Create(images))
    {
    }

    /// <param name="serviceFactory">Builds the service from the images settings; tests point it at their own folders.</param>
    public GenerateImageTool(IConfigService configService, Func<ImagesConfig?, ImageGenerationService> serviceFactory)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _serviceFactory = serviceFactory ?? throw new ArgumentNullException(nameof(serviceFactory));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["prompt"] = Property("string", "What to draw: the subject, setting, style, lighting and composition, in plain descriptive words (e.g. \"a lighthouse on a cliff at dusk, stormy sea, oil painting, warm light in the window\")."),
                ["negativePrompt"] = Property("string", "What to keep out of it (e.g. \"blurry, text, watermark\"). Omit to use the model's saved one."),
                ["model"] = Property("string", "Which model: a name or key from image_control list_models, or a family (flux, sdxl, sd3, qwen, chroma, wan). Omit for the default."),
                ["width"] = Property("integer", $"Width in pixels, {ImageRequest.MinSide}-{ImageRequest.MaxSide}, rounded to a multiple of 64. Omit for the model's usual size."),
                ["height"] = Property("integer", $"Height in pixels, {ImageRequest.MinSide}-{ImageRequest.MaxSide}, rounded to a multiple of 64. Omit for the model's usual size."),
                ["steps"] = Property("integer", "Sampling steps, 1-150. Omit for the model's saved value; more is slower and not always better."),
                ["cfgScale"] = Property("number", "How strictly to follow the prompt. Omit for the model's saved value (Flux works at 1)."),
                ["seed"] = Property("integer", "A fixed seed to reproduce an image; omit for a new one each time."),
                ["count"] = Property("integer", $"How many images from this prompt, 1-{ImageRequest.MaxCount}. Default 1."),
                ["video"] = Property("boolean", "Make a short video clip instead of a still (Wan models only)."),
                ["source"] = Property("string", "An image to start from, for a variation of it or a video from it: \"latest\", a number from image_control list_images, words from its prompt, or the full path of an image on this PC.")
            },
            new List<string> { "prompt" });
    }

    public override string Id => ImageToolOutput.ToolId;

    public override string Description =>
        "Draws an image from a text description with the local image model, and saves it; the user sees it in the chat. It takes from a few seconds to a few minutes depending on the model and size. " +
        "Write a rich visual description yourself when the user gives only an idea. With source it makes a variation of an existing image; with video (Wan models) a short clip.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(GenerateImageToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        AutomatonDebug.Log($"GenerateImageTool.ExecuteInternalAsync: Entry - session={context.SessionId}, model='{parameters.Model}', {parameters.Width}x{parameters.Height}, count={parameters.Count}, video={parameters.Video}, source='{parameters.Source}'");
        if (string.IsNullOrWhiteSpace(parameters.Prompt))
        {
            throw new ArgumentException("prompt is required: describe the picture.");
        }

        var images = _configService.LoadOrCreateConfig().Images ?? new ImagesConfig();
        if (!images.Enabled)
        {
            // Offered only when enabled, but a chat created before it was turned off still has it.
            throw new InvalidOperationException("Image generation is turned off. The user can turn it on with \"Offer to chats\" on the Images page.");
        }

        var service = _serviceFactory(images);
        string? source = null;
        if (!string.IsNullOrWhiteSpace(parameters.Source))
        {
            source = service.Library.ResolveSource(parameters.Source);
            if (!IsInside(source, service.OutputFolder) && context.AskPermissionCallback != null)
            {
                // An image from elsewhere on the PC is read by the image model.
                await context.AskPermissionCallback(new PermissionRequest
                {
                    Permission = "read",
                    Patterns = new List<string> { source },
                    Always = new List<string> { Path.Combine(Path.GetDirectoryName(source) ?? source, "*") },
                    Metadata = new Dictionary<string, object> { ["path"] = source, ["purpose"] = "start an image from it" }
                }).ConfigureAwait(false);
            }
        }

        var request = new ImageRequest
        {
            Prompt = parameters.Prompt.Trim(),
            NegativePrompt = parameters.NegativePrompt,
            Model = parameters.Model,
            Width = parameters.Width,
            Height = parameters.Height,
            Steps = parameters.Steps,
            CfgScale = parameters.CfgScale,
            Seed = parameters.Seed,
            Count = Math.Clamp(parameters.Count ?? 1, 1, ImageRequest.MaxCount),
            Video = parameters.Video == true,
            SourceImagePath = source,
            SourceChat = string.IsNullOrWhiteSpace(context.ProjectName) ? context.SessionId : $"{context.ProjectName} ({context.SessionId})"
        };

        var result = await service.GenerateAsync(request, text => context.ProgressCallback?.Invoke(text), context.CancellationToken).ConfigureAwait(false);
        var output = DescribeResult(result, service.OutputFolder);
        AutomatonDebug.Log($"GenerateImageTool.ExecuteInternalAsync: Exit - {result.Images.Count} file(s) in {result.Elapsed.TotalSeconds:0}s");
        return new ToolResult
        {
            Title = result.Images.Count == 1 ? (request.Video ? "Video" : "Image") + $": {Clip(request.Prompt)}" : $"{result.Images.Count} images",
            Output = output,
            Metadata = new Dictionary<string, object>
            {
                ["images"] = result.Images.Select(image => image.FilePath).ToList(),
                ["folder"] = service.OutputFolder,
                ["model"] = result.ModelName,
                ["elapsedSeconds"] = Math.Round(result.Elapsed.TotalSeconds)
            }
        };
    }

    /// <summary>A short summary for the model, then the image lines the chat reads.</summary>
    internal static string DescribeResult(ImageGenerationResult result, string folder)
    {
        var first = result.Images.FirstOrDefault()?.Info;
        var builder = new StringBuilder();
        builder.Append(result.Images.Count == 1 ? $"Made 1 {(first?.IsVideo == true ? "video" : "image")}" : $"Made {result.Images.Count} images")
            .Append(" with ").Append(result.ModelName)
            .Append(" in ").Append(result.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)).Append(" s");
        if (first != null)
        {
            builder.Append($" ({first.Width}x{first.Height}, {first.Steps} steps, seed {first.Seed})");
        }

        builder.AppendLine(".");
        builder.AppendLine($"Saved in {folder}. The user can see it in this chat and on the Images page.");
        foreach (var image in result.Images)
        {
            builder.AppendLine(ImageToolOutput.ImageLine(image.FilePath));
        }

        return builder.ToString().TrimEnd();
    }

    private static bool IsInside(string path, string folder)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static string Clip(string text)
    {
        var flat = text.Replace('\n', ' ');
        return flat.Length <= 60 ? flat : flat[..60] + "…";
    }
}
