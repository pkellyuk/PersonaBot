using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal static class CliAttachments
{
    internal const int MaxFiles = 8;
    internal const long MaxTotalBytes = 32L * 1024 * 1024;

    internal static async Task<List<ChatAttachment>> PrepareAsync(IReadOnlyList<string> paths, string folder, CancellationToken token)
    {
        if (paths.Count > MaxFiles) throw new ArgumentException($"Attach at most {MaxFiles} files per turn.");
        var attachments = new List<ChatAttachment>(); long total = 0;
        foreach (var value in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("An attachment path cannot be empty.");
            var path = Path.GetFullPath(value, folder);
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                throw new ArgumentException($"Attach an existing regular file: {value}");
            if (file.Length > AttachmentPreparer.MaxAttachmentBytes || file.Length > MaxTotalBytes - total)
                throw new ArgumentException("Attachments exceed the 32 MiB total input limit.");
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var bytes = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > MaxTotalBytes) throw new ArgumentException("Attachments grew beyond the 32 MiB total input limit.");
                bytes.Write(buffer, 0, read);
            }
            var payload = bytes.ToArray();
            CheckImageDimensions(payload);
            token.ThrowIfCancellationRequested();
            var attachment = AttachmentPreparer.Prepare(file.Name, payload);
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(attachment.Error)) throw new ArgumentException($"Could not attach '{file.Name}': {attachment.Error}");
            if (attachment.Kind == ChatAttachmentKind.Staged && string.IsNullOrEmpty(attachment.Base64Data))
                throw new ArgumentException($"The binary attachment '{file.Name}' is empty.");
            attachments.Add(attachment);
        }
        return attachments;
    }

    private static void CheckImageDimensions(byte[] payload)
    {
        AttachmentImageCodec.ValidateHeaders(payload);
    }

    internal static void ValidateProvider(IReadOnlyList<ChatAttachment> attachments, string providerType)
    {
        if (attachments.Any(item => item.IsImage && (!string.IsNullOrEmpty(item.Error) || string.IsNullOrEmpty(item.Base64Data))))
            throw new InvalidOperationException("A saved image payload is unavailable. Restore the profile's attachment cache before continuing this chat.");
        if (attachments.Any(item => item.IsImage) && providerType.ToLowerInvariant() is not ("llamacpp" or "openai-compatible" or "openai_compatible"))
            throw new InvalidOperationException("The selected provider transport cannot send image attachments. Choose an image-capable endpoint.");
    }
}

/// <summary>Stores image bytes once while journals and canonical blobs retain only attachment metadata.</summary>
internal static class CliAttachmentPersistence
{
    private sealed class Cached { internal string? Id, Payload; }
    private static readonly ConditionalWeakTable<ChatAttachment, Cached> CachedImages = new();
    private static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,128}$");
    private static readonly JsonSerializerOptions Plain = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions DurableJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new MetadataConverter() } };

    internal static ConversationState Durable(ConversationState state)
    {
        foreach (var attachment in state.Messages.SelectMany(message => message.Attachments ?? []))
        {
            if (!attachment.IsImage || string.IsNullOrEmpty(attachment.Base64Data)) continue;
            if (!SafeId.IsMatch(attachment.Id)) throw new IOException("An image attachment has an invalid storage id.");
            if (attachment.Base64Data.Length > (CliAttachments.MaxTotalBytes + 2) / 3 * 4) throw new IOException("Image payload exceeds the CLI attachment limit.");
            var cached = CachedImages.GetOrCreateValue(attachment);
            lock (cached)
            {
                var path = Path.Combine(AttachmentStore.Directory, attachment.Id);
                if (cached.Id == attachment.Id && ReferenceEquals(cached.Payload, attachment.Base64Data) && File.Exists(path)) continue;
                var bytes = Convert.FromBase64String(attachment.Base64Data);
                if (bytes.LongLength > CliAttachments.MaxTotalBytes) throw new IOException("Image payload exceeds the CLI attachment limit.");
                if (File.Exists(path))
                {
                    if (new FileInfo(path).Length > CliAttachments.MaxTotalBytes) throw new IOException("Stored image exceeds the CLI attachment limit.");
                    if (!bytes.AsSpan().SequenceEqual(AttachmentStore.TryLoad(attachment.Id))) throw new IOException("An attachment id already names different stored bytes.");
                }
                else if (!AttachmentStore.Save(attachment.Id, bytes)) throw new IOException("Image attachment could not be stored. The turn was not committed.");
                cached.Id = attachment.Id; cached.Payload = attachment.Base64Data;
            }
        }
        return JsonSerializer.Deserialize<ConversationState>(JsonSerializer.Serialize(state, DurableJson), Plain)!;
    }

    internal static void Hydrate(ConversationState state)
    {
        foreach (var message in state.Messages)
        foreach (var attachment in message.Attachments ?? [])
        {
            if (!attachment.IsImage)
            {
                if (attachment.Error == "The stored file is no longer available." &&
                    (attachment.Kind == ChatAttachmentKind.Text && message.Content.Contains("<attachment name=", StringComparison.Ordinal) ||
                        attachment.Kind == ChatAttachmentKind.Staged && !string.IsNullOrWhiteSpace(attachment.StagedPath) && File.Exists(attachment.StagedPath)))
                    attachment.Error = null;
                continue;
            }
            if (!attachment.IsImage || !string.IsNullOrEmpty(attachment.Base64Data) || attachment.Error != null) continue;
            if (!SafeId.IsMatch(attachment.Id) || new FileInfo(Path.Combine(AttachmentStore.Directory, attachment.Id)) is { Exists: true, Length: > CliAttachments.MaxTotalBytes })
            { attachment.Error = "The stored image has an invalid id or exceeds the CLI limit."; continue; }
            var bytes = AttachmentStore.TryLoad(attachment.Id);
            if (bytes == null) attachment.Error = "The stored image is no longer available.";
            else attachment.Base64Data = Convert.ToBase64String(bytes);
        }
    }

    private sealed class MetadataConverter : JsonConverter<ChatAttachment>
    {
        public override ChatAttachment? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => JsonSerializer.Deserialize<ChatAttachment>(ref reader, Plain);
        public override void Write(Utf8JsonWriter writer, ChatAttachment value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, new ChatAttachment { Id = value.Id, FileName = value.FileName, MediaType = value.MediaType,
                Kind = value.Kind, ByteSize = value.ByteSize, TextContent = value.TextContent, StagedPath = value.StagedPath,
                Error = value.Error, Base64Data = value.IsImage ? null : value.Base64Data }, Plain);
    }
}
