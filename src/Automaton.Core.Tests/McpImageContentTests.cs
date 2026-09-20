using System;
using System.Linq;
using System.Text.Json.Nodes;
using Automaton.Core.Services;
using Automaton.Mcp.Client;
using Xunit;

namespace Automaton.Core.Tests;

/// <summary>
/// An MCP tool that returns a picture must reach the model as a picture.
///
/// The content blocks used to be flattened to text, so an image became the string
/// "[image: image/jpeg]" and the pixels were dropped. These prove the image now arrives
/// as an attachment - the same road Automaton's own screenshot tools take, so
/// <see cref="ToolImageMessages"/> turns it into the message that follows the tool result -
/// and that everything which was already text still reads exactly as it did.
/// </summary>
public sealed class McpImageContentTests
{
    private const string Pixel =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private static JsonObject Result(params JsonObject[] blocks)
    {
        return new JsonObject { ["content"] = new JsonArray(blocks.Cast<JsonNode?>().ToArray()) };
    }

    private static JsonObject Text(string text)
    {
        return new JsonObject { ["type"] = "text", ["text"] = text };
    }

    private static JsonObject Image(string mimeType, string data)
    {
        return new JsonObject { ["type"] = "image", ["mimeType"] = mimeType, ["data"] = data };
    }

    [Fact]
    public void An_image_block_survives_as_an_attachment()
    {
        var (text, images) = McpContent.Read(Result(Text("Here is the screen."), Image("image/jpeg", Pixel)));

        Assert.Contains("Here is the screen.", text, StringComparison.Ordinal);
        Assert.Contains("[image: image/jpeg, attached]", text, StringComparison.Ordinal);

        var image = Assert.Single(images);
        Assert.Equal("image/jpeg", image.MimeType);
        Assert.Equal(Pixel, image.Base64);
        Assert.True(image.IsUsable);
    }

    [Fact]
    public void Attachments_are_what_the_tool_pipeline_expects()
    {
        var (_, images) = McpContent.Read(Result(Image("image/jpeg", Pixel), Image("image/png", Pixel)));
        var attachments = McpContent.ToAttachments(images, "look");

        Assert.Equal(2, attachments.Count);
        Assert.Equal("look.jpg", attachments[0].Filename);
        Assert.Equal("image/jpeg", attachments[0].ContentType);
        Assert.Equal(Pixel, attachments[0].Content);
        Assert.Equal("look-2.png", attachments[1].Filename);

        // The whole point: this is the shape ToolImageMessages picks up.
        var result = new Automaton.Core.Interfaces.ToolResult { Output = "…", Attachments = attachments };
        Assert.True(ToolImageMessages.CarriesImages(result));
        var message = ToolImageMessages.Create("look", "call-1", result);
        Assert.NotNull(message);
        Assert.Equal(2, message!.Attachments.Count);
        Assert.Equal(Pixel, message.Attachments[0].Base64Data);
    }

    [Fact]
    public void A_data_uri_is_accepted_and_the_prefix_dropped()
    {
        var (_, images) = McpContent.Read(Result(Image("image/png", "data:image/png;base64," + Pixel)));

        Assert.Equal(Pixel, Assert.Single(images).Base64);
    }

    [Fact]
    public void An_image_hidden_in_an_embedded_resource_is_found_too()
    {
        var block = new JsonObject
        {
            ["type"] = "resource",
            ["resource"] = new JsonObject
            {
                ["uri"] = "screen://frame.png",
                ["mimeType"] = "image/png",
                ["blob"] = Pixel
            }
        };

        var (_, images) = McpContent.Read(Result(block));

        var image = Assert.Single(images);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal("screen://frame.png", image.Name);
    }

    [Fact]
    public void Text_resources_and_links_read_exactly_as_they_did()
    {
        var blocks = new[]
        {
            Text("first"),
            new JsonObject { ["type"] = "audio", ["mimeType"] = "audio/wav" },
            new JsonObject { ["type"] = "resource_link", ["uri"] = "https://example/doc" },
            new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject { ["uri"] = "file://x", ["text"] = "resource text" } },
            new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject { ["uri"] = "file://y", ["mimeType"] = "application/zip", ["blob"] = Pixel } },
            new JsonObject { ["type"] = "something_new" }
        };

        var (text, images) = McpContent.Read(Result(blocks));

        Assert.Empty(images);
        Assert.Equal(
            "first\n[audio: audio/wav]\n[resource link: https://example/doc]\nresource text\n[resource: file://y]\n[something_new content]",
            text);
    }

    [Fact]
    public void A_result_with_nothing_readable_still_falls_back_to_structured_content()
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(),
            ["structuredContent"] = new JsonObject { ["ok"] = true }
        };

        var (text, images) = McpContent.Read(result);

        Assert.Contains("\"ok\": true", text, StringComparison.Ordinal);
        Assert.Empty(images);
    }

    [Fact]
    public void An_image_with_no_data_is_reported_not_attached()
    {
        var (text, images) = McpContent.Read(Result(Image("image/png", "")));

        Assert.Empty(images);
        Assert.Contains("[image: image/png, empty]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_absurdly_large_image_is_refused_rather_than_forwarded()
    {
        var huge = new string('A', McpContent.MaxBase64Chars + 1);

        var (text, images) = McpContent.Read(Result(Image("image/png", huge)));

        Assert.Empty(images);
        Assert.Contains("too large to attach", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_in_gives_nothing_out()
    {
        var (text, images) = McpContent.Read(null);

        Assert.Equal("", text);
        Assert.Empty(images);
        Assert.Empty(McpContent.ToAttachments(null, "look"));
        Assert.Throws<ArgumentException>(() => McpContent.ToAttachments(Array.Empty<McpImageContent>(), " "));
    }
}
