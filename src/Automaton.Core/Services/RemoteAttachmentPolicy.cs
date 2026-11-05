using System.Text;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>Bounds apply only to explicitly versioned sends. Existing callers retain their contract.</summary>
public static class RemoteAttachmentPolicy
{
    public static RemoteAttachmentCapabilities Capabilities(string? providerType) => new()
    {
        Images = providerType?.ToLowerInvariant() is "llamacpp" or "openai-compatible" or "openai_compatible"
    };

    public static void Validate(IReadOnlyList<ChatAttachment>? attachments, RemoteAttachmentCapabilities? capabilities)
    {
        if (capabilities is not { Version: 1, MaxFiles: >= 1 and <= 8, MaxTotalBytes: > 0 and <= 33554432 })
            throw new InvalidOperationException("The peer has not advertised compatible bounded attachment support. Update the owning host first.");
        if (attachments == null || attachments.Count == 0 || attachments.Count > capabilities.MaxFiles)
            throw new ArgumentException("Attachment count exceeds the peer's limit or is empty.");
        var ids = new HashSet<Guid>();
        long originalBytes = 0, payloadBytes = 0;
        foreach (var attachment in attachments)
        {
            if (attachment == null || !(Guid.TryParseExact(attachment.Id, "D", out var attachmentId) || Guid.TryParseExact(attachment.Id, "N", out attachmentId)) || !ids.Add(attachmentId) ||
                string.IsNullOrWhiteSpace(attachment.FileName) || attachment.FileName.Length > 255 ||
                attachment.FileName.IndexOfAny(['/', '\\', '\0']) >= 0 || attachment.MediaType?.Length > 160 ||
                attachment.ByteSize < 0 || attachment.ByteSize > capabilities.MaxTotalBytes - originalBytes ||
                attachment.Error != null || attachment.StagedPath != null)
                throw new ArgumentException("An attachment has invalid metadata, duplicate identity, or exceeds the peer's size limit.");
            originalBytes += attachment.ByteSize;
            if (attachment.Kind == ChatAttachmentKind.Text)
            {
                if (attachment.TextContent == null || attachment.Base64Data != null || attachment.TextContent.Length > AttachmentPreparer.MaxInlineTextBytes)
                    throw new ArgumentException("A text attachment has an invalid or oversized payload.");
                var size = Encoding.UTF8.GetByteCount(attachment.TextContent);
                if (size > AttachmentPreparer.MaxInlineTextBytes) throw new ArgumentException("A text attachment exceeds the inline byte limit.");
                payloadBytes += size;
            }
            else if (attachment.Kind is ChatAttachmentKind.Image or ChatAttachmentKind.Staged)
            {
                if (attachment.Kind == ChatAttachmentKind.Image && !capabilities.Images)
                    throw new InvalidOperationException("The owning peer's provider transport cannot send images. Select an image-capable endpoint there.");
                if (attachment.TextContent != null || string.IsNullOrEmpty(attachment.Base64Data) ||
                    attachment.Base64Data.Length > (capabilities.MaxTotalBytes + 2) / 3 * 4)
                    throw new ArgumentException("An attachment has an invalid or oversized binary payload.");
                try
                {
                    var bytes = Convert.FromBase64String(attachment.Base64Data);
                    if (bytes.Length == 0) throw new ArgumentException("A binary attachment has no payload.");
                    payloadBytes += bytes.LongLength;
                }
                catch (FormatException ex) { throw new ArgumentException("An attachment payload is not base64.", ex); }
            }
            else throw new ArgumentException("The peer does not support this attachment kind.");
            if (payloadBytes > capabilities.MaxTotalBytes) throw new ArgumentException("Attachment payloads exceed the peer's byte limit.");
        }
    }
}
