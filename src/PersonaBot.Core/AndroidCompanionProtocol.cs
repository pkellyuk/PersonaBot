using System.Text.Json;

namespace PersonaBot;

public sealed record CompanionChatKey(string MachineId, string PersonaId, string ChatId);
public sealed record CompanionChat(CompanionChatKey Key, string Machine, string Persona, string Title, string Colour,
    DateTimeOffset Updated, string? RunStatus, bool Pinned);
public sealed record CompanionMessage(string Role, string Text, DateTimeOffset Time, int? ImagePosition = null)
{
    public const int MaxImageBytes = 3_000_000;
}
public sealed record CompanionQueuedMessage(string Id, string Preview, bool HasAttachments);
public sealed record CompanionMachine(string Id, string Name, string State, int? Cpus, int? MemoryMb, string? Display);
public sealed record CompanionBot(string Id, string Name, string? Avatar = null, string? Colour = null, string? Tagline = null);
public sealed record CompanionRequest(string Action, CompanionChatKey? Chat = null, string? MachineId = null,
    string? Text = null, Guid? MessageId = null, string? DeviceName = null, int? Before = null,
    string? PersonaId = null, string? QueueId = null, int? ImagePosition = null, DateTimeOffset? MessageTime = null);
public sealed record CompanionReply(string? Error = null, string? Pc = null, string? DeviceCode = null,
    IReadOnlyList<CompanionChat>? Chats = null, IReadOnlyList<CompanionMessage>? Messages = null,
    IReadOnlyList<CompanionMachine>? Machines = null, string? RunStatus = null, int? Earlier = null,
    CompanionDirectoryAccess? Directory = null, IReadOnlyList<CompanionBot>? Bots = null,
    bool SupportsNewChat = false, CompanionChat? CreatedChat = null,
    IReadOnlyList<CompanionQueuedMessage>? Queue = null, byte[]? MessageImage = null);

// One request and reply per authenticated connection. A screen request then uses the preview frame format.
internal static class AndroidCompanionProtocol
{
    public const int MaxRequestBytes = 24 * 1024;
    public const int MaxReplyBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 12 };

    public static async Task<T> ReadAsync<T>(Stream stream, int maximum, CancellationToken token)
    {
        var bytes = await ScreenPreviewProtocol.ReadPayloadAsync(stream, maximum, token);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Empty companion message.");
    }

    public static Task WriteAsync<T>(Stream stream, T message, int maximum, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > maximum) throw new InvalidDataException("Companion message is too large.");
        return ScreenPreviewProtocol.WriteFrameAsync(stream, bytes, token);
    }
}
