using System.Text;
using System.Text.Json.Nodes;
using Automaton.Core.Interfaces;
using Automaton.Core.Services;

namespace Automaton.Mcp.Client;

/// <summary>
/// One image an MCP tool returned, as the protocol carries it: base64 with a mime type.
/// Delivered either as an <c>image</c> content block or as an embedded <c>resource</c>
/// whose blob is an image.
/// </summary>
public sealed class McpImageContent
{
    /// <summary>Mime type the server declared, e.g. "image/png".</summary>
    public string MimeType { get; init; } = "image/png";

    /// <summary>Raw base64 payload, with no <c>data:</c> prefix (what <see cref="ToolAttachment"/> wants).</summary>
    public string Base64 { get; init; } = string.Empty;

    /// <summary>A name for the file, when the server gave one (a resource uri, say).</summary>
    public string? Name { get; init; }

    /// <summary>True when there is something worth sending to the model.</summary>
    public bool IsUsable => Base64.Length > 0 && MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Reads an MCP tools/call result into the shape Automaton's tool pipeline expects: text
/// for the tool output, and images as attachments.
///
/// Images cannot ride on a tool result in the chat format, so they travel as attachments
/// and <see cref="ToolImageMessages"/> turns them into the synthetic user message that
/// follows the tool result. That path already exists for Automaton's own screenshot tools;
/// this simply stops MCP images being thrown away on the way in.
/// </summary>
public static class McpContent
{
    /// <summary>Longest base64 payload accepted from one block (~12 MB decoded).</summary>
    public const int MaxBase64Chars = 16 * 1024 * 1024;

    /// <summary>
    /// The text and images in a tools/call result. Unknown block types keep their old
    /// placeholder text, so nothing that worked before reads differently now.
    /// </summary>
    public static (string Text, IReadOnlyList<McpImageContent> Images) Read(JsonObject? result)
    {
        var parts = new List<string>();
        var images = new List<McpImageContent>();
        if (result is null)
        {
            return ("", images);
        }

        if (result["content"] is JsonArray contentArray)
        {
            foreach (var node in contentArray)
            {
                if (node is not JsonObject block)
                {
                    continue;
                }

                ReadBlock(block, parts, images);
            }
        }

        var flattened = string.Join("\n", parts.Where(part => !string.IsNullOrEmpty(part)));
        if (string.IsNullOrWhiteSpace(flattened) && images.Count == 0 && result["structuredContent"] is JsonObject structured)
        {
            // Nothing readable in content: fall back to the structured result, as before.
            flattened = structured.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }

        var blocks = (result["content"] as JsonArray)?.Count ?? 0;
        AutomatonDebug.Log($"[MCP][McpContent.Read] {blocks} block(s) -> {flattened.Length} chars of text, {images.Count} image(s)");
        return (flattened, images);
    }

    /// <summary>Images as tool attachments, ready for <see cref="ToolResult.Attachments"/>.</summary>
    public static List<ToolAttachment> ToAttachments(IReadOnlyList<McpImageContent>? images, string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        var attachments = new List<ToolAttachment>();
        if (images is null)
        {
            return attachments;
        }

        var index = 0;
        foreach (var image in images)
        {
            if (!image.IsUsable)
            {
                continue;
            }

            index++;
            attachments.Add(new ToolAttachment
            {
                Filename = FileNameFor(image, toolName, index),
                Content = image.Base64,
                ContentType = image.MimeType
            });
        }

        return attachments;
    }

    private static void ReadBlock(JsonObject block, List<string> parts, List<McpImageContent> images)
    {
        var type = Str(block["type"]) ?? "text";
        switch (type)
        {
            case "text":
                parts.Add(Str(block["text"]) ?? string.Empty);
                break;

            case "image":
                AddImage(Str(block["mimeType"]), Str(block["data"]), name: null, parts, images);
                break;

            case "audio":
                parts.Add($"[audio: {Str(block["mimeType"]) ?? "unknown type"}]");
                break;

            case "resource_link":
                parts.Add($"[resource link: {Str(block["uri"]) ?? "unknown"}]");
                break;

            case "resource":
                ReadResource(block["resource"] as JsonObject, parts, images);
                break;

            default:
                parts.Add($"[{type} content]");
                break;
        }
    }

    /// <summary>An embedded resource: text if it has text, an image if its blob is one.</summary>
    private static void ReadResource(JsonObject? resource, List<string> parts, List<McpImageContent> images)
    {
        if (resource is null)
        {
            parts.Add("[resource: unknown]");
            return;
        }

        var text = Str(resource["text"]);
        if (!string.IsNullOrEmpty(text))
        {
            parts.Add(text);
            return;
        }

        var mimeType = Str(resource["mimeType"]);
        var blob = Str(resource["blob"]);
        if (blob != null && mimeType != null && mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            AddImage(mimeType, blob, Str(resource["uri"]), parts, images);
            return;
        }

        parts.Add($"[resource: {Str(resource["uri"]) ?? "unknown"}]");
    }

    private static void AddImage(string? mimeType, string? data, string? name, List<string> parts, List<McpImageContent> images)
    {
        var type = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType.Trim();
        var payload = Strip(data);
        if (payload.Length == 0)
        {
            AutomatonDebug.LogWarning($"[MCP][McpContent.AddImage] An image block of type '{type}' carried no data");
            parts.Add($"[image: {type}, empty]");
            return;
        }

        if (payload.Length > MaxBase64Chars)
        {
            AutomatonDebug.LogWarning($"[MCP][McpContent.AddImage] Dropped an image of {payload.Length} base64 chars (limit {MaxBase64Chars})");
            parts.Add($"[image: {type}, too large to attach]");
            return;
        }

        images.Add(new McpImageContent { MimeType = type, Base64 = payload, Name = name });

        // The placeholder stays so the tool's own output still mentions the picture; the
        // pixels themselves travel as an attachment.
        parts.Add($"[image: {type}, attached]");
    }

    /// <summary>Accepts a bare base64 payload or a data URI, and returns the payload.</summary>
    private static string Strip(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return "";
        }

        var trimmed = data.Trim();
        if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var comma = trimmed.IndexOf(',');
        return comma >= 0 ? trimmed[(comma + 1)..].Trim() : "";
    }

    private static string FileNameFor(McpImageContent image, string toolName, int index)
    {
        var extension = image.MimeType.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => "jpg",
            "image/gif" => "gif",
            "image/webp" => "webp",
            "image/bmp" => "bmp",
            _ => "png"
        };

        var stem = new string(toolName.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (stem.Length == 0)
        {
            stem = "tool";
        }

        return index <= 1 ? $"{stem}.{extension}" : $"{stem}-{index}.{extension}";
    }

    private static string? Str(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }
}
