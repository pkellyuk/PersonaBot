using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Automaton.Core.Services;

namespace Automaton.Core.Images;

/// <summary>What was asked for, saved beside each generated image as <c>&lt;image&gt;.json</c>.</summary>
public sealed class ImageInfo
{
    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("negativePrompt")]
    public string NegativePrompt { get; set; } = string.Empty;

    /// <summary>The Model Studio model key (folder|name).</summary>
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    /// <summary>The model's name as shown.</summary>
    [JsonPropertyName("modelName")]
    public string ModelName { get; set; } = string.Empty;

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("steps")]
    public int Steps { get; set; }

    [JsonPropertyName("cfgScale")]
    public double CfgScale { get; set; }

    [JsonPropertyName("seed")]
    public long Seed { get; set; }

    [JsonPropertyName("isVideo")]
    public bool IsVideo { get; set; }

    /// <summary>For an image made from another: that image.</summary>
    [JsonPropertyName("sourceImage")]
    public string SourceImage { get; set; } = string.Empty;

    [JsonPropertyName("sourceChat")]
    public string SourceChat { get; set; } = string.Empty;

    [JsonPropertyName("createdUtc")]
    public DateTimeOffset CreatedUtc { get; set; }

    [JsonPropertyName("seconds")]
    public double Seconds { get; set; }
}

/// <summary>An image or video in the library, with its sidecar when it has one.</summary>
public sealed class LibraryImage
{
    public required string FilePath { get; init; }
    public required ImageInfo Info { get; init; }
    public DateTimeOffset Created { get; init; }

    public string FileName => Path.GetFileName(FilePath);
    public bool IsVideo => ImageLibrary.IsVideoFile(FilePath);

    /// <summary>The prompt when known, else the file name.</summary>
    public string DisplayTitle => string.IsNullOrWhiteSpace(Info.Prompt)
        ? Path.GetFileNameWithoutExtension(FilePath)
        : Info.Prompt.Length <= 80 ? Info.Prompt : Info.Prompt[..80] + "…";
}

/// <summary>
/// The images generated into the Model Studio output folder - by the Images tab, the Images page or
/// a chat - newest first, with their sidecars. Anything else the folder holds that is a picture or
/// a video is listed too: the folder is the library.
/// </summary>
public sealed class ImageLibrary
{
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp"];
    public static readonly string[] VideoExtensions = [".mp4", ".webm", ".avi"];

    /// <summary>
    /// What a video's first frame is saved as, beside it: "clip.mp4.poster.png".
    ///
    /// Appended rather than substituted, like the .json sidecar, so the poster belongs to
    /// exactly one video and an .avi and an .mp4 of the same name cannot collide.
    /// </summary>
    public const string PosterSuffix = ".poster.png";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ImageLibrary(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ArgumentException("The image folder is required.", nameof(folder));
        }

        Folder = folder;
    }

    public string Folder { get; }

    public static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsVideoFile(string path) => VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Where <paramref name="videoPath"/>'s poster frame goes, whether or not one was made.</summary>
    public static string PosterFor(string videoPath) => videoPath + PosterSuffix;

    /// <summary>A poster is a sidecar, not a library item: it is never listed in its own right.</summary>
    public static bool IsPosterFile(string path) => path.EndsWith(PosterSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The poster frame for a video, or null when ffmpeg was not there to make one.</summary>
    public static string? FindPoster(string videoPath)
    {
        var poster = PosterFor(videoPath);
        return File.Exists(poster) ? poster : null;
    }

    /// <summary>
    /// Everything in the library, newest first. A video's .avi is left out when an .mp4 of the same
    /// name sits beside it (the .mp4 is the one that plays).
    /// </summary>
    public List<LibraryImage> List()
    {
        if (!Directory.Exists(Folder))
        {
            AutomatonDebug.Log($"ImageLibrary.List: {Folder} does not exist yet");
            return [];
        }

        var files = Directory.EnumerateFiles(Folder)
            .Where(path => (IsImageFile(path) || IsVideoFile(path)) && !IsPosterFile(path))
            .ToList();
        var mp4Stems = files
            .Where(path => string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var images = files
            .Where(path => !(string.Equals(Path.GetExtension(path), ".avi", StringComparison.OrdinalIgnoreCase) &&
                             mp4Stems.Contains(Path.GetFileNameWithoutExtension(path))))
            .Select(Load)
            .OrderByDescending(image => image.Created)
            .ToList();
        AutomatonDebug.Log($"ImageLibrary.List: {images.Count} item(s) in {Folder}");
        return images;
    }

    /// <summary>One file, with its sidecar (or a blank one).</summary>
    public LibraryImage Load(string path)
    {
        var info = ReadInfo(path) ?? new ImageInfo();
        var created = info.CreatedUtc != default ? info.CreatedUtc : FileTime(path);
        return new LibraryImage { FilePath = path, Info = info, Created = created };
    }

    /// <summary>Writes the sidecar for <paramref name="imagePath"/>.</summary>
    public static void SaveInfo(string imagePath, ImageInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        try
        {
            File.WriteAllText(SidecarFor(imagePath), JsonSerializer.Serialize(info, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutomatonDebug.LogWarning($"ImageLibrary.SaveInfo: could not write the sidecar for {imagePath} - {ex.Message}");
        }
    }

    /// <summary>
    /// Finds an image to start from: "latest", a number from <see cref="List"/> (1 = newest), words
    /// from its prompt or file name, or the full path of an image anywhere on this PC.
    /// </summary>
    public string ResolveSource(string? reference)
    {
        var wanted = reference?.Trim() ?? string.Empty;
        if (wanted.Length == 0)
        {
            throw new ArgumentException("Say which image to start from: \"latest\", a number from image_control list_images, words from its prompt, or a full path.");
        }

        if (Path.IsPathRooted(wanted))
        {
            if (!File.Exists(wanted) || !IsImageFile(wanted))
            {
                throw new ArgumentException($"There is no image at {wanted}.");
            }

            return wanted;
        }

        var images = List().Where(image => !image.IsVideo).ToList();
        if (images.Count == 0)
        {
            throw new ArgumentException("The image library is empty, so there is nothing to start from. Give a full path instead.");
        }

        if (string.Equals(wanted, "latest", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(wanted, "last", StringComparison.OrdinalIgnoreCase))
        {
            return images[0].FilePath;
        }

        if (int.TryParse(wanted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            if (number < 1 || number > images.Count)
            {
                throw new ArgumentException($"There is no image {number}; the library has {images.Count}.");
            }

            return images[number - 1].FilePath;
        }

        var words = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var match = images.FirstOrDefault(image =>
            words.All(word => image.Info.Prompt.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                              image.FileName.Contains(word, StringComparison.OrdinalIgnoreCase)));
        return match?.FilePath ?? throw new ArgumentException($"No image in the library matches \"{wanted}\".");
    }

    /// <summary>Deletes a library file and its sidecar (and a video's other container). Refuses anything outside the library.</summary>
    public void Delete(string path)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetFullPath(Folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{path} is not in the image library ({Folder}).");
        }

        var containers = IsVideoFile(full)
            ? VideoExtensions.Select(extension => Path.ChangeExtension(full, extension)).ToList()
            : [];

        foreach (var file in new[] { full, SidecarFor(full) }
                     .Concat(containers)
                     .Concat(containers.Select(PosterFor)))
        {
            if (File.Exists(file))
            {
                File.Delete(file);
                AutomatonDebug.Log($"ImageLibrary.Delete: deleted {file}");
            }
        }
    }

    private static string SidecarFor(string imagePath) => imagePath + ".json";

    private static ImageInfo? ReadInfo(string imagePath)
    {
        var sidecar = SidecarFor(imagePath);
        if (!File.Exists(sidecar))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ImageInfo>(File.ReadAllText(sidecar));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AutomatonDebug.LogWarning($"ImageLibrary.ReadInfo: {sidecar} could not be read - {ex.Message}");
            return null;
        }
    }

    private static DateTimeOffset FileTime(string path)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}

/// <summary>
/// The <c>image: &lt;path&gt;</c> lines at the end of generate_image's (and image_control's) output.
/// The one place that writes and reads them, so the chat shows the pictures from a live result, a
/// reopened chat, or a chat that ran in another process - as the song lines do for music.
/// </summary>
public static class ImageToolOutput
{
    public const string ToolId = "generate_image";
    public const string ControlToolId = "image_control";
    public const string ImageLinePrefix = "image: ";

    /// <summary>The tools whose results can name images to show.</summary>
    public static bool IsImageTool(string? toolName) =>
        string.Equals(toolName, ToolId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(toolName, ControlToolId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Both are offered only while image generation is turned on and sd-cli is there.</summary>
    public static bool IsGatedTool(string? toolId) => IsImageTool(toolId);

    public static string ImageLine(string path) => ImageLinePrefix + path;

    /// <summary>The image paths named in a tool's output, in order, without repeats.</summary>
    public static IReadOnlyList<string> ReadImagePaths(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return [];
        }

        return output.Replace("\r\n", "\n").Split('\n')
            .Where(line => line.StartsWith(ImageLinePrefix, StringComparison.Ordinal))
            .Select(line => line[ImageLinePrefix.Length..].Trim())
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
