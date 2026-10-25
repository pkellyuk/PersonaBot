using Automaton.Core.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;

namespace Automaton.Core.Services;

/// <summary>
/// Turns a file the user picked into a <see cref="ChatAttachment"/> that is ready to
/// travel over the device protocol.
///
/// This runs on the attaching device, not the receiving one, because the payload has
/// to be small before it goes on the wire - a phone screenshot is several megabytes of
/// base64 otherwise, and every turn afterwards re-sends it.
/// </summary>
public static class AttachmentPreparer
{
    /// <summary>Longest edge an image is downscaled to before sending.</summary>
    public const int MaxImageEdge = 1536;

    /// <summary>Above this, a text file is staged to disk instead of inlined.</summary>
    public const int MaxInlineTextBytes = 256 * 1024;

    /// <summary>Files larger than this are rejected outright rather than base64'd.</summary>
    public const long MaxAttachmentBytes = 32L * 1024 * 1024;

    /// <summary>JPEG quality used when re-encoding a photo.</summary>
    private const int JpegQuality = 85;

    /// <summary>
    /// Encoded size an image is squeezed under before being sent.
    ///
    /// Chosen against nginx's default <c>client_max_body_size</c> of 1 MB, which sits in
    /// front of a lot of self-hosted inference endpoints and rejects the whole request
    /// with a 413. Base64 adds a third on top, and the conversation history shares the
    /// same body, so the budget has to leave real headroom - and it has to hold for two
    /// or three attachments at once, not just one.
    /// </summary>
    private const int MaxEncodedImageBytes = 260 * 1024;

    /// <summary>
    /// Fallback encodings, tried in order once the preferred one busts the budget.
    /// Quality drops before size does: a slightly soft 1280px screenshot stays readable,
    /// whereas one downscaled to 640px does not.
    /// </summary>
    private static readonly (int Edge, int Quality)[] BudgetSteps =
    [
        (1536, 75),
        (1280, 70),
        (1024, 65),
        (800, 55),
        (640, 45)
    ];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff"
    };

    /// <summary>
    /// Extensions we are confident decode to useful plain text. Anything not listed
    /// falls through to staging, which is why the list can stay conservative: a miss
    /// costs the model one Read tool call, a false positive feeds it binary noise.
    /// </summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".rst", ".log", ".csv", ".tsv", ".json", ".jsonl",
        ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".env", ".properties",
        ".html", ".htm", ".css", ".scss", ".less", ".svg",
        ".cs", ".fs", ".vb", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".py", ".rb",
        ".go", ".rs", ".java", ".kt", ".kts", ".swift", ".c", ".h", ".cpp", ".hpp", ".cc",
        ".m", ".mm", ".php", ".pl", ".lua", ".r", ".sql", ".sh", ".bash", ".zsh", ".ps1",
        ".psm1", ".psd1", ".bat", ".cmd", ".dockerfile", ".gradle", ".make", ".cmake",
        ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".props", ".targets", ".axaml",
        ".xaml", ".razor", ".vue", ".svelte", ".patch", ".diff", ".gitignore"
    };

    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".webp"] = "image/webp",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".pdf"] = "application/pdf",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".rtf"] = "application/rtf",
        [".zip"] = "application/zip",
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".html"] = "text/html",
        [".htm"] = "text/html"
    };

    /// <summary>
    /// Reads a file from disk and prepares it. Never throws: a file that cannot be
    /// read comes back as an attachment carrying <see cref="ChatAttachment.Error"/>,
    /// so the user still sees the chip and the model still learns it was meant to
    /// receive something.
    /// </summary>
    public static async Task<ChatAttachment> PrepareFromFileAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var fileName = Path.GetFileName(path);
        AutomatonDebug.LogInfo($"AttachmentPreparer.PrepareFromFileAsync: Entry - '{path}'");

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return Failed(fileName, $"File not found: {path}");
            }

            if (info.Length > MaxAttachmentBytes)
            {
                return Failed(
                    fileName,
                    $"File is {FormatSize(info.Length)}, over the {FormatSize(MaxAttachmentBytes)} attachment limit.",
                    info.Length);
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return Prepare(fileName, bytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AttachmentPreparer.PrepareFromFileAsync: {ex.GetType().Name}: {ex.Message}");
            return Failed(fileName, $"Could not read the file: {ex.Message}");
        }
    }

    /// <summary>
    /// Prepares raw bytes that never had a file on disk - a clipboard image, most
    /// commonly. <paramref name="fileName"/> is what the user and the model will see.
    /// </summary>
    public static ChatAttachment Prepare(string fileName, byte[] bytes)
    {
        var extension = Path.GetExtension(fileName);
        var originalSize = bytes.LongLength;

        if (originalSize > MaxAttachmentBytes)
        {
            return Failed(
                fileName,
                $"Attachment is {FormatSize(originalSize)}, over the {FormatSize(MaxAttachmentBytes)} limit.",
                originalSize);
        }

        if (ImageExtensions.Contains(extension) || LooksLikeImage(bytes))
        {
            return PrepareImage(fileName, bytes, originalSize);
        }

        if (TextExtensions.Contains(extension) && originalSize <= MaxInlineTextBytes)
        {
            var text = TryDecodeText(bytes);
            if (text != null)
            {
                AutomatonDebug.LogInfo($"AttachmentPreparer: '{fileName}' inlined as text ({text.Length} chars)");
                return new ChatAttachment
                {
                    FileName = fileName,
                    MediaType = ResolveMediaType(extension, "text/plain"),
                    Kind = ChatAttachmentKind.Text,
                    ByteSize = originalSize,
                    TextContent = text
                };
            }
        }

        // Everything else - PDFs, Office documents, archives, oversized text, anything
        // we have no decoder for. The bytes ride along and get written out on the
        // receiving device so the agent's own file tools can open them.
        AutomatonDebug.LogInfo($"AttachmentPreparer: '{fileName}' staged as a file ({FormatSize(originalSize)})");
        return new ChatAttachment
        {
            FileName = fileName,
            MediaType = ResolveMediaType(extension, "application/octet-stream"),
            Kind = ChatAttachmentKind.Staged,
            ByteSize = originalSize,
            Base64Data = Convert.ToBase64String(bytes)
        };
    }

    /// <summary>
    /// Downscales to <see cref="MaxImageEdge"/> and re-encodes.
    ///
    /// PNG is kept for images that already are PNG - they are usually screenshots, where
    /// JPEG artefacts land exactly on the small text the model is being asked to read.
    /// Everything else becomes JPEG, which is far smaller for photographic content.
    /// </summary>
    private static ChatAttachment PrepareImage(string fileName, byte[] bytes, long originalSize)
    {
        try
        {
            using var image = Image.Load(bytes);

            // A phone's camera stores a portrait photo on its side with an EXIF "rotate me";
            // re-encoding drops that tag, so the turn is applied to the pixels first.
            image.Mutate(x => x.AutoOrient());
            ResizeToFit(image, MaxImageEdge);

            var wantsPng = string.Equals(Path.GetExtension(fileName), ".png", StringComparison.OrdinalIgnoreCase);
            var encoded = Encode(image, wantsPng, JpegQuality);
            var isPng = wantsPng;

            // A 1536px PNG screenshot is routinely over a megabyte, and base64 makes it
            // worse. Squeeze it down rather than let the endpoint reject the whole turn.
            if (encoded.Length > MaxEncodedImageBytes)
            {
                foreach (var (edge, quality) in BudgetSteps)
                {
                    using var candidate = image.Clone(_ => { });
                    ResizeToFit(candidate, edge);
                    var attempt = Encode(candidate, usePng: false, quality);

                    AutomatonDebug.LogInfo(
                        $"AttachmentPreparer: '{fileName}' over budget, trying {edge}px q{quality} -> {FormatSize(attempt.LongLength)}");

                    encoded = attempt;
                    isPng = false;
                    if (attempt.Length <= MaxEncodedImageBytes)
                    {
                        break;
                    }
                }
            }

            AutomatonDebug.LogInfo(
                $"AttachmentPreparer: '{fileName}' encoded {FormatSize(originalSize)} -> {FormatSize(encoded.LongLength)} ({(isPng ? "png" : "jpeg")})");

            return new ChatAttachment
            {
                FileName = fileName,
                MediaType = isPng ? "image/png" : "image/jpeg",
                Kind = ChatAttachmentKind.Image,
                ByteSize = originalSize,
                Base64Data = Convert.ToBase64String(encoded)
            };
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"AttachmentPreparer.PrepareImage: {ex.GetType().Name}: {ex.Message}");
            return Failed(fileName, $"Could not decode the image: {ex.Message}", originalSize);
        }
    }

    /// <summary>Scales down so the longest edge is at most <paramref name="maxEdge"/>. Never scales up.</summary>
    private static void ResizeToFit(Image image, int maxEdge)
    {
        var longestEdge = Math.Max(image.Width, image.Height);
        if (longestEdge <= maxEdge)
        {
            return;
        }

        var scale = (double)maxEdge / longestEdge;
        var width = Math.Max(1, (int)Math.Round(image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(image.Height * scale));
        image.Mutate(x => x.Resize(width, height));
    }

    private static byte[] Encode(Image image, bool usePng, int quality)
    {
        using var output = new MemoryStream();
        if (usePng)
        {
            image.Save(output, new PngEncoder());
        }
        else
        {
            image.Save(output, new JpegEncoder { Quality = quality });
        }
        return output.ToArray();
    }

    /// <summary>
    /// Rejects bytes that are not valid UTF-8 or contain NUL, which is the cheap and
    /// reliable way to tell a mislabelled binary from real text.
    /// </summary>
    private static string? TryDecodeText(byte[] bytes)
    {
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return null;
        }

        try
        {
            var strict = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strict.GetString(bytes);
        }
        catch (ArgumentException)
        {
            // Not UTF-8. Latin-1 never fails, and for a .csv or .log exported from an
            // older tool it is very likely the right answer.
            return System.Text.Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>Magic-number sniff, for clipboard bytes that arrive without a name.</summary>
    private static bool LooksLikeImage(byte[] bytes)
    {
        if (bytes.Length < 4)
        {
            return false;
        }

        // PNG
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
        // JPEG
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;
        // GIF
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return true;
        // BMP
        if (bytes[0] == 0x42 && bytes[1] == 0x4D) return true;

        return false;
    }

    private static string ResolveMediaType(string extension, string fallback) =>
        MediaTypes.TryGetValue(extension ?? string.Empty, out var mediaType) ? mediaType : fallback;

    private static ChatAttachment Failed(string fileName, string error, long byteSize = 0)
    {
        AutomatonDebug.LogWarning($"AttachmentPreparer: '{fileName}' failed - {error}");
        return new ChatAttachment
        {
            FileName = fileName,
            Kind = ChatAttachmentKind.Staged,
            ByteSize = byteSize,
            Error = error
        };
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
