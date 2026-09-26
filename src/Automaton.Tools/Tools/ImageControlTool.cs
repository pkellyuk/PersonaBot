using System.Text;
using Automaton.Core.Abstracts;
using Automaton.Core.Images;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Tools.Models;

namespace Automaton.Tools.Tools;

/// <summary>
/// Runs the local image setup for a chat: the models there are, the image library (list, show,
/// delete), and which model is the default. generate_image makes new ones.
/// </summary>
public class ImageControlTool : BaseTool<ImageControlToolParameters>
{
    public const int DefaultListLimit = 10;
    public const int MaxListLimit = 50;

    private static readonly string[] Actions = ["status", "list_models", "list_images", "show", "delete_image", "set_default_model"];

    private readonly IConfigService _configService;
    private readonly Func<ImagesConfig?, ImageGenerationService> _serviceFactory;

    public ImageControlTool(IConfigService configService)
        : this(configService, images => ImageGenerationService.Create(images))
    {
    }

    /// <param name="serviceFactory">Builds the service from the images settings; tests point it at their own folders.</param>
    public ImageControlTool(IConfigService configService, Func<ImagesConfig?, ImageGenerationService> serviceFactory)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _serviceFactory = serviceFactory ?? throw new ArgumentNullException(nameof(serviceFactory));

        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["action"] = Property("string",
                    "status: is image generation ready, and where images are saved. list_models: the image models, with the default marked. " +
                    "list_images: the image library, newest first, numbered. show: show an image from the library in this chat. " +
                    "delete_image: delete an image (asks the user). set_default_model: the model generate_image uses when none is named.",
                    Actions.ToList()),
                ["image"] = Property("string", "For show and delete_image: \"latest\", a number from list_images (1 = newest), words from its prompt, or its file name."),
                ["query"] = Property("string", "For list_images: words to look for in the prompts."),
                ["limit"] = Property("integer", $"For list_images: how many to list, default {DefaultListLimit}, at most {MaxListLimit}."),
                ["model"] = Property("string", "For set_default_model: a model name or key from list_models, or a family (flux, sdxl...).")
            },
            new List<string> { "action" });
    }

    public override string Id => ImageToolOutput.ControlToolId;

    public override string Description =>
        "Runs the local image setup: whether image generation is ready, the image models there are, the library of images made so far (list, show one in the chat, delete one), and the default model. Use generate_image to make new images.";

    public override JsonSchema Parameters { get; }

    protected override async Task<ToolResult> ExecuteInternalAsync(ImageControlToolParameters parameters, ToolContext context)
    {
        if (parameters == null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        if (context == null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        var action = parameters.Action?.Trim().ToLowerInvariant() ?? string.Empty;
        AutomatonDebug.Log($"ImageControlTool.ExecuteInternalAsync: Entry - {action}, image='{parameters.Image}', model='{parameters.Model}'");
        var config = _configService.LoadOrCreateConfig();
        var service = _serviceFactory(config.Images);

        var result = action switch
        {
            "status" => Status(service, config.Images ?? new ImagesConfig()),
            "list_models" => ListModels(service),
            "list_images" => ListImages(service, parameters),
            "show" => Show(service, parameters),
            "delete_image" => await DeleteAsync(service, parameters, context).ConfigureAwait(false),
            "set_default_model" => SetDefaultModel(service, parameters),
            _ => throw new ArgumentException($"Unknown action '{parameters.Action}'. Use one of: {string.Join(", ", Actions)}.")
        };

        AutomatonDebug.Log($"ImageControlTool.ExecuteInternalAsync: Exit - {action}: {result.Title}");
        return result;
    }

    private static ToolResult Status(ImageGenerationService service, ImagesConfig images)
    {
        var problem = service.Problem;
        var builder = new StringBuilder();
        builder.AppendLine(problem.Length == 0 ? "Image generation is ready." : $"Image generation is not ready: {problem}");
        builder.AppendLine($"Offered to chats: {(images.Enabled ? "yes" : "no")}.");
        builder.AppendLine($"sd-cli: {(string.IsNullOrWhiteSpace(service.SdCliPath) ? "not set" : service.SdCliPath)}.");
        builder.AppendLine($"Images are saved in {service.OutputFolder} ({service.Library.List().Count} there now).");
        if (!string.IsNullOrWhiteSpace(service.DefaultModelKey))
        {
            builder.AppendLine($"Default model: {service.DefaultModelKey}.");
        }

        return new ToolResult { Title = problem.Length == 0 ? "Images ready" : "Images not ready", Output = builder.ToString().TrimEnd() };
    }

    private static ToolResult ListModels(ImageGenerationService service)
    {
        var models = service.Models();
        if (models.Count == 0)
        {
            return new ToolResult { Title = "No image models", Output = "No image models were found. They are set up on the Models page, Images tab." };
        }

        return new ToolResult
        {
            Title = $"{models.Count} image model(s)",
            Output = $"{models.Count} model(s); pass a name or key as generate_image's model.\n{service.DescribeModels(models)}"
        };
    }

    private static ToolResult ListImages(ImageGenerationService service, ImageControlToolParameters parameters)
    {
        var all = service.Library.List();
        var limit = Math.Clamp(parameters.Limit ?? DefaultListLimit, 1, MaxListLimit);
        var words = (parameters.Query ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = all.Where(image => words.All(word =>
            image.Info.Prompt.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            image.FileName.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
        if (matches.Count == 0)
        {
            return new ToolResult { Title = "No images", Output = all.Count == 0 ? "The image library is empty." : $"No image matches \"{parameters.Query}\" among {all.Count}." };
        }

        var builder = new StringBuilder();
        builder.AppendLine(words.Length == 0
            ? $"{all.Count} image(s), newest first. The numbers work with show, delete_image and generate_image's source."
            : $"{matches.Count} of {all.Count} image(s) match \"{parameters.Query}\". The numbers are their place in the whole library.");
        foreach (var image in matches.Take(limit))
        {
            var number = all.IndexOf(image) + 1;
            var info = image.Info;
            var details = info.Width > 0 ? $" ({info.Width}x{info.Height}, {info.ModelName}, seed {info.Seed})" : string.Empty;
            builder.AppendLine($"{number}. {(image.IsVideo ? "[video] " : string.Empty)}{image.DisplayTitle}{details} - {image.Created.LocalDateTime:d MMM HH:mm} - {image.FileName}");
        }

        if (matches.Count > limit)
        {
            builder.AppendLine($"...and {matches.Count - limit} more.");
        }

        return new ToolResult { Title = $"{matches.Count} image(s)", Output = builder.ToString().TrimEnd() };
    }

    private static ToolResult Show(ImageGenerationService service, ImageControlToolParameters parameters)
    {
        var path = service.Library.ResolveSource(parameters.Image);
        var image = service.Library.Load(path);
        return new ToolResult
        {
            Title = $"Image: {image.DisplayTitle}",
            Output = $"Showing {image.FileName}{(string.IsNullOrWhiteSpace(image.Info.Prompt) ? string.Empty : $" (\"{image.Info.Prompt}\")")}.\n{ImageToolOutput.ImageLine(path)}"
        };
    }

    private static async Task<ToolResult> DeleteAsync(ImageGenerationService service, ImageControlToolParameters parameters, ToolContext context)
    {
        var path = service.Library.ResolveSource(parameters.Image);
        var image = service.Library.Load(path);
        if (context.AskPermissionCallback != null)
        {
            await context.AskPermissionCallback(new PermissionRequest
            {
                Permission = "image_delete",
                Patterns = new List<string> { path },
                Always = new List<string> { Path.Combine(service.OutputFolder, "*") },
                Metadata = new Dictionary<string, object> { ["title"] = image.DisplayTitle, ["path"] = path }
            }).ConfigureAwait(false);
        }

        service.Library.Delete(path);
        return new ToolResult { Title = $"Deleted {image.FileName}", Output = $"Deleted {image.FileName} and its details file." };
    }

    private ToolResult SetDefaultModel(ImageGenerationService service, ImageControlToolParameters parameters)
    {
        if (string.IsNullOrWhiteSpace(parameters.Model))
        {
            throw new ArgumentException("model is required: a name or key from list_models.");
        }

        var model = service.ResolveModel(parameters.Model);
        var config = _configService.LoadOrCreateConfig();
        config.Images ??= new ImagesConfig();
        config.Images.DefaultModel = model.Key;
        _configService.SaveConfig(config);
        AutomatonDebug.Log($"ImageControlTool.SetDefaultModel: {model.Key}");
        return new ToolResult { Title = $"Default model: {model.Display}", Output = $"generate_image now uses {model.Display} unless another model is named." };
    }
}
