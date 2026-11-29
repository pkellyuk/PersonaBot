using System.Text.Json;

namespace PersonaBot;

public sealed record CompanionChatKey(string MachineId, string PersonaId, string ChatId);
public sealed record CompanionChat(CompanionChatKey Key, string Machine, string Persona, string Title, string Colour,
    DateTimeOffset Updated, string? RunStatus, bool Pinned);
public sealed record CompanionMessage(string Role, string Text, DateTimeOffset Time, int? ImagePosition = null)
{
    public const int MaxTextLength = 12_000;
    public const int MaxImageBytes = 3_000_000;
}
public sealed record CompanionQueuedMessage(string Id, string Preview, bool HasAttachments);
public enum BookingRepeat { None, Daily, Weekdays, Weekly, Interval }
public sealed record CompanionBooking(string Title, string? Persona, string? Colour, DateTime Start, DateTime End,
    bool NeedsDesktop, BookingRepeat Repeat, int RepeatMinutes, string Instructions);
public sealed record CompanionCalendarWeek(DateOnly Start, IReadOnlyList<CompanionBooking> Bookings, int? NextOffset);
public sealed record CompanionRecording(string Id, bool IsVideo, bool IsLive, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, string MadeBy, string Reason, string? Summary, RecordingCategory Category = RecordingCategory.Uncategorized,
    int Priority = 0, RecordingIssueStatus? IssueStatus = null, int MatchFrame = 0, byte[]? Thumbnail = null);
public sealed record CompanionRecordingQuery(string Search = "", RecordingCategory? Category = null, int? Priority = null,
    RecordingKind? Kind = null, RecordingIssueFilter Status = RecordingIssueFilter.Any, RecordingSort Sort = RecordingSort.Newest);
public sealed record CompanionRecordingReview(bool Running, int Reviewed, int Total, int Classified, int Skipped,
    bool Cancelled = false, string? Error = null);
public sealed record CompanionRecordingDetails(RecordingCategory Category, int Priority, RecordingIssueStatus? Status, string Notes);
public sealed record CompanionRecordingEdit(RecordingCategory? Category, int? Priority,
    bool ChangeStatus, RecordingIssueStatus? Status, string? Notes);
public sealed record CompanionInput(string Kind, double X = 0, double Y = 0, int Buttons = 0, int Scroll = 0,
    string? Text = null);
public sealed record CompanionSuggestion(string Say, string? Question, IReadOnlyList<string> Options);
public sealed record CompanionGuideStep(Guid Id, string Kind, string Text, IReadOnlyList<string> Options,
    double? X = null, double? Y = null, bool Multiple = false, bool CanDelegate = false);
public sealed record CompanionGuideState(Guid Id, CompanionChatKey Chat, bool Working, string? Reply, CompanionGuideStep? Step);
public sealed record CompanionWorkItem(string Title, string Status, string? Details = null);
public sealed record CompanionGoal(string Id, string Title, string Status, string Progress,
    IReadOnlyList<CompanionWorkItem> Tasks, string? Blocker = null, string? Outcome = null,
    IReadOnlyList<CompanionWorkItem>? Criteria = null);
public sealed record CompanionChatPreferences(string Model, string Verbosity, string? Effort,
    IReadOnlyList<string> VerbosityOptions, IReadOnlyList<string> EffortLevels);
public sealed record CompanionUpload(string Name, byte[] Data)
{
    public const int MaximumBytes = 3_000_000;
}
public sealed record CompanionMachine(string Id, string Name, string State, int? Cpus, int? MemoryMb, string? Display);
public sealed record CompanionScreenIdentity(string Owner, bool IsChatScreen);
public sealed record CompanionBot(string Id, string Name, string? Avatar = null, string? Colour = null, string? Tagline = null);
public sealed record CompanionRequest(string Action, CompanionChatKey? Chat = null, string? MachineId = null,
    string? Text = null, Guid? MessageId = null, string? DeviceName = null, int? Before = null,
    string? PersonaId = null, string? QueueId = null, int? ImagePosition = null, DateTimeOffset? MessageTime = null,
    string? GoalId = null, string? Value = null, CompanionUpload? Upload = null,
    Guid? GuideSession = null, Guid? GuideStep = null, IReadOnlyList<string>? Choices = null, bool FromVoice = false,
    DateOnly? CalendarWeek = null, int CalendarOffset = 0, string? RecordingId = null, int RecordingOffset = 0,
    DateTimeOffset? RecordingStartedAt = null, CompanionRecordingEdit? RecordingEdit = null,
    CompanionRecordingQuery? RecordingQuery = null, bool StreamReplies = false);
public sealed record CompanionReply(string? Error = null, string? Pc = null, string? DeviceCode = null,
    IReadOnlyList<CompanionChat>? Chats = null, IReadOnlyList<CompanionMessage>? Messages = null,
    IReadOnlyList<CompanionMachine>? Machines = null, string? RunStatus = null, int? Earlier = null,
    CompanionDirectoryAccess? Directory = null, IReadOnlyList<CompanionBot>? Bots = null,
    bool SupportsNewChat = false, CompanionChat? CreatedChat = null,
    IReadOnlyList<CompanionQueuedMessage>? Queue = null, byte[]? MessageImage = null,
    bool SupportsScreenControl = false, bool SupportsChatCommands = false, string? Activity = null,
    IReadOnlyList<CompanionGoal>? Goals = null, IReadOnlyList<CompanionWorkItem>? Tasks = null, string? Notice = null,
    CompanionChatPreferences? ChatPreferences = null, bool SupportsHelper = false,
    CompanionSuggestion? Suggestion = null, CompanionGuideState? Guide = null,
    bool HumanSpeech = false, string? SpokenReply = null, bool SupportsQueueImmediate = false,
    CompanionCalendarWeek? Calendar = null, bool SupportsCalendar = false,
    IReadOnlyList<CompanionRecording>? Recordings = null, bool HasMoreRecordings = false,
    IReadOnlyList<long>? RecordingTimesMs = null, IReadOnlyList<byte[]?>? RecordingFrames = null,
    CompanionRecordingDetails? RecordingDetails = null, int? RecordingCount = null,
    int? RecordingStartPosition = null, IReadOnlyList<string?>? RecordingFrameLabels = null,
    CompanionRecordingReview? RecordingReview = null, CompanionScreenIdentity? ScreenIdentity = null,
    string? PartialReply = null);

// One request and reply per authenticated connection. A screen request then uses the preview frame format.
internal static class AndroidCompanionProtocol
{
    public const int MaxRequestBytes = 24 * 1024;
    public const int MaxUploadRequestBytes = 4 * 1024 * 1024;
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
