using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Core.Tests;

public sealed class RemoteAttachmentPolicyTests
{
    private static ChatAttachment Text() => new() { FileName = "notes.md", Kind = ChatAttachmentKind.Text, TextContent = "α😀", ByteSize = 6 };

    [Fact]
    public void Capabilities_require_an_explicit_version_and_transport_images_are_conservative()
    {
        Assert.False(RemoteAttachmentPolicy.Capabilities("mock").Images); Assert.True(RemoteAttachmentPolicy.Capabilities("llamacpp").Images);
        Assert.Throws<InvalidOperationException>(() => RemoteAttachmentPolicy.Validate([Text()], null));
        Assert.Throws<InvalidOperationException>(() => RemoteAttachmentPolicy.Validate([Text()], new() { Version = 2 }));
        RemoteAttachmentPolicy.Validate([Text()], new());
    }

    [Theory]
    [InlineData("id")]
    [InlineData("path")]
    [InlineData("error")]
    [InlineData("kind")]
    [InlineData("name")]
    [InlineData("size")]
    [InlineData("text-payload")]
    public void Invalid_metadata_is_rejected_before_materialization(string mutation)
    {
        var item = Text();
        switch (mutation)
        {
            case "id": item.Id = "../outside"; break;
            case "path": item.StagedPath = "/sender/file"; break;
            case "error": item.Error = "missing"; break;
            case "kind": item.Kind = "unknown"; break;
            case "name": item.FileName = "../notes.md"; break;
            case "size": item.ByteSize = 33554433; break;
            case "text-payload": item.Base64Data = "AA=="; break;
        }
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([item], new()));
    }

    [Fact]
    public void Counts_duplicate_ids_and_aggregate_original_and_payload_sizes_are_bounded()
    {
        var item = Text(); Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([item, item], new()));
        var duplicate = Text(); duplicate.Id = item.Id.ToUpperInvariant();
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([item, duplicate], new()));
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate(Enumerable.Range(0, 9).Select(_ => Text()).ToList(), new()));
        var other = Text(); item.ByteSize = other.ByteSize = 17000000;
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([item, other], new()));
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([Text()], new() { MaxTotalBytes = 5 }));
    }

    [Fact]
    public void Native_images_require_advertised_support_and_binary_payloads_are_validated()
    {
        var image = new ChatAttachment { FileName = "image.png", Kind = ChatAttachmentKind.Image, ByteSize = 3, Base64Data = "AQID" };
        Assert.Throws<InvalidOperationException>(() => RemoteAttachmentPolicy.Validate([image], new()));
        RemoteAttachmentPolicy.Validate([image], new() { Images = true });
        image.Base64Data = "bad!"; Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([image], new() { Images = true }));
        image.Kind = ChatAttachmentKind.Staged; image.Base64Data = "AQID";
        RemoteAttachmentPolicy.Validate([image], new());
        image.Base64Data = new string('A', 100);
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([image], new() { MaxTotalBytes = 3 }));
    }

    [Fact]
    public void Inline_text_limit_counts_UTF8_bytes_rather_than_only_characters()
    {
        var text = Text(); text.TextContent = new string('α', 200000);
        Assert.Throws<ArgumentException>(() => RemoteAttachmentPolicy.Validate([text], new()));
    }
}
