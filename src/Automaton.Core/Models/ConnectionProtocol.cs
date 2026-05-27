using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

public enum GoalStatus
{
    Backlog = 0,
    Active = 1,
    Completed = 2,
    Blocked = 3,
    Cancelled = 4
}

public static class ConnectionMessageTypes
{
    public const string RegisterHello = "register_hello";
    public const string AuthChallenge = "auth_challenge";
    public const string AuthResponse = "auth_response";
    public const string RegisterAck = "register_ack";
    public const string TopologySnapshot = "topology_snapshot";
    public const string TreeSnapshot = "tree_snapshot";
    public const string ConversationUpdated = "conversation_updated";
    public const string SessionOpen = "session_open";
    public const string SessionOpened = "session_opened";
    public const string SessionInput = "session_input";
    public const string SessionEvent = "session_event";
    public const string SessionCancel = "session_cancel";
    public const string SessionClose = "session_close";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Error = "error";

    // Tree operation commands
    public const string ProjectAdd = "project_add";
    public const string ProjectRemove = "project_remove";
    public const string ProjectRename = "project_rename";
    public const string ProjectClone = "project_clone";
    public const string ThreadAdd = "thread_add";
    public const string ThreadRemove = "thread_remove";
    public const string ThreadRename = "thread_rename";
    public const string ThreadClone = "thread_clone";
    public const string ThreadSetAutomation = "thread_set_automation";
    public const string ConversationCompact = "conversation_compact";
    public const string ConversationSetPermissionMode = "conversation_set_permission_mode";
    public const string ConversationStop = "conversation_stop";

    // Goal operation commands
    public const string GoalAdd = "goal_add";
    public const string GoalUpdate = "goal_update";
    public const string GoalDelete = "goal_delete";
    public const string GoalMove = "goal_move";
    public const string GoalSnapshot = "goal_snapshot";

    // Screen viewing commands
    public const string ScreenViewRequest = "screen_view_request";
    public const string ScreenViewAccept = "screen_view_accept";
    public const string ScreenViewReject = "screen_view_reject";
    public const string ScreenViewStop = "screen_view_stop";
    public const string ScreenViewFrame = "screen_view_frame";
    public const string ScreenViewInput = "screen_view_input";

    // Provider share commands
    public const string ProviderShare = "provider_share";
    public const string ProviderShareResult = "provider_share_result";

    // Inbox alert broadcast commands
    public const string InboxAlert = "inbox_alert";

    // Request/Response style (no fire-and-forget)
    public const string GetTree = "get_tree";
    public const string TreeResponse = "tree_response";
    public const string GetConversation = "get_conversation";
    public const string ConversationResponse = "conversation_response";

    // Remote memory (remember tool) search — RPC against another device's local FTS index.
    public const string RememberSearch = "remember_search";
    public const string RememberSearchResponse = "remember_search_response";

    // Remote conversation fetch (get_conversation tool) — RPC for a single conversation's messages.
    public const string RememberGet = "remember_get";
    public const string RememberGetResponse = "remember_get_response";

    // Generic remote tool invocation — run any [IRemoteInvokable] tool on another device.
    public const string ToolInvoke = "tool_invoke";
    public const string ToolInvokeResponse = "tool_invoke_response";
}

public sealed class ConnectionEnvelope
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("sourceDeviceId")]
    public string SourceDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("targetDeviceId")]
    public string? TargetDeviceId { get; set; }

    [JsonPropertyName("sessionId")]
    public string? SessionId { get; set; }

    [JsonPropertyName("replyTo")]
    public string? ReplyTo { get; set; }

    [JsonPropertyName("tsUtc")]
    public DateTime TsUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("body")]
    public JsonElement Body { get; set; }

    /// <summary>
    /// CRC32 checksum of the body JSON for integrity verification.
    /// Computed on send, verified on receive.
    /// </summary>
    [JsonPropertyName("crc")]
    public uint Checksum { get; set; }
}

public sealed class RegisterHelloBody
{
    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;

    [JsonPropertyName("capabilities")]
    public string[] Capabilities { get; set; } = [];
}

public sealed class AuthChallengeBody
{
    [JsonPropertyName("nonce")]
    public string Nonce { get; set; } = string.Empty;

    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = "HMACSHA256";
}

public sealed class AuthResponseBody
{
    [JsonPropertyName("timestampUtc")]
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

public sealed class RegisterAckBody
{
    [JsonPropertyName("masterDeviceId")]
    public string MasterDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class TopologySnapshotBody
{
    [JsonPropertyName("masterDeviceId")]
    public string MasterDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("devices")]
    public List<ConnectedDeviceInfo> Devices { get; set; } = [];
}

public sealed class ErrorBody
{
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class SessionOpenBody
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "interactive";

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class SessionOpenedBody
{
    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; } = true;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class SessionInputBody
{
    public const string KindText = "text";
    public const string KindConversationGet = "conversation_get";
    public const string KindConversationSend = "conversation_send";
    public const string KindConversationSendStreaming = "conversation_send_streaming";
    public const string KindConversationConfigure = "conversation_configure";
    public const string KindConversationClear = "conversation_clear";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = KindText;

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("stateId")]
    public string? StateId { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("fallbackWorkingDirectory")]
    public string? FallbackWorkingDirectory { get; set; }

    [JsonPropertyName("userMessage")]
    public string? UserMessage { get; set; }

    [JsonPropertyName("systemPrompt")]
    public string? SystemPrompt { get; set; }

    [JsonPropertyName("useRolesEnabled")]
    public bool? UseRolesEnabled { get; set; }

    [JsonPropertyName("showThinkingEnabled")]
    public bool? ShowThinkingEnabled { get; set; }

    [JsonPropertyName("showToolCallsEnabled")]
    public bool? ShowToolCallsEnabled { get; set; }

    [JsonPropertyName("collapseThinkingEnabled")]
    public bool? CollapseThinkingEnabled { get; set; }

    [JsonPropertyName("collapseToolCallsEnabled")]
    public bool? CollapseToolCallsEnabled { get; set; }

    [JsonPropertyName("selectedProviderKey")]
    public string? SelectedProviderKey { get; set; }

    [JsonPropertyName("selectedModelId")]
    public string? SelectedModelId { get; set; }

    /// <summary>
    /// When set for <c>KindConversationGet</c>, the server returns only the latest <c>MaxMessages</c> messages
    /// and signals via <see cref="RemoteConversationTranscript.HasMore"/> whether older messages exist.
    /// </summary>
    [JsonPropertyName("maxMessages")]
    public int? MaxMessages { get; set; }
}

public sealed class SessionEventBody
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "output";

    [JsonPropertyName("stream")]
    public string? Stream { get; set; }

    [JsonPropertyName("chunk")]
    public string? Chunk { get; set; }

    [JsonPropertyName("seq")]
    public int Seq { get; set; }

    /// Per-stream monotonic counter for text deltas only. Independent of the
    /// global per-device Seq so that interleaved non-text envelopes (permission
    /// requests, status, structured stream events) do not introduce phantom
    /// gaps in the receiver's text reorder buffer. Defaults to -1 ("absent")
    /// for non-text envelopes and for legacy senders that don't emit it.
    [JsonPropertyName("textSeq")]
    public int TextSeq { get; set; } = -1;
}

public sealed class SessionCancelBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;
}

public sealed class TreeSnapshotBody
{
    [JsonPropertyName("sequence")]
    public long Sequence { get; set; }

    [JsonPropertyName("snapshot")]
    public RemoteTreeSnapshot Snapshot { get; set; } = new();
}

public sealed class ConversationUpdatedBody
{
    [JsonPropertyName("revision")]
    public long Revision { get; set; }

    [JsonPropertyName("stateId")]
    public string StateId { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("lastSavedAt")]
    public string LastSavedAt { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<Core.Interfaces.Message> Messages { get; set; } = new();

    [JsonPropertyName("isProcessing")]
    public bool? IsProcessing { get; set; }

    [JsonPropertyName("statusText")]
    public string? StatusText { get; set; }

    [JsonPropertyName("contextUsage")]
    public string? ContextUsage { get; set; }

    [JsonPropertyName("streamingMessageId")]
    public string? StreamingMessageId { get; set; }

    [JsonPropertyName("streamingRole")]
    public string? StreamingRole { get; set; }

    [JsonPropertyName("streamingContent")]
    public string? StreamingContent { get; set; }

    [JsonPropertyName("streamingDelta")]
    public string? StreamingDelta { get; set; }

    [JsonPropertyName("isStreamingFinal")]
    public bool? IsStreamingFinal { get; set; }

    [JsonPropertyName("userMessage")]
    public string? UserMessage { get; set; }

    [JsonPropertyName("streamEvent")]
    public RemoteConversationStreamEvent? StreamEvent { get; set; }
}

// Tree operation body classes

public sealed class ProjectAddBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class ProjectRemoveBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;
}

public sealed class ProjectRenameBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("newName")]
    public string NewName { get; set; } = string.Empty;
}

public sealed class ProjectCloneBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("newName")]
    public string NewName { get; set; } = string.Empty;
}

public sealed class ThreadAddBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class ThreadRemoveBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("threadId")]
    public string ThreadId { get; set; } = string.Empty;
}

public sealed class ThreadRenameBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("threadId")]
    public string ThreadId { get; set; } = string.Empty;

    [JsonPropertyName("newName")]
    public string NewName { get; set; } = string.Empty;
}

public sealed class ThreadCloneBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("threadId")]
    public string ThreadId { get; set; } = string.Empty;

    [JsonPropertyName("newName")]
    public string NewName { get; set; } = string.Empty;
}

public sealed class ThreadSetAutomationBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("threadId")]
    public string ThreadId { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

public sealed class ConversationCompactBody
{
    [JsonPropertyName("stateId")]
    public string StateId { get; set; } = string.Empty;
}

public sealed class ConversationStopBody
{
    [JsonPropertyName("stateId")]
    public string StateId { get; set; } = string.Empty;
}

public sealed class ConversationSetPermissionModeBody
{
    [JsonPropertyName("stateId")]
    public string StateId { get; set; } = string.Empty;

    [JsonPropertyName("fullPermissionMode")]
    public bool FullPermissionMode { get; set; }
}

public sealed class RemotePermissionRequestBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("request")]
    public Automaton.Core.Interfaces.PermissionRequest Request { get; set; } = new();
}

public sealed class RemotePermissionResponseBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("granted")]
    public bool Granted { get; set; }
}

public sealed class OperationResultBody
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("data")]
    public string? Data { get; set; }
}

public sealed class GoalAddBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("workingFolder")]
    public string? WorkingFolder { get; set; }

    [JsonPropertyName("successCriteria")]
    public List<string> SuccessCriteria { get; set; } = new();

    [JsonPropertyName("milestones")]
    public List<GoalMilestoneBody> Milestones { get; set; } = new();

    [JsonPropertyName("plan")]
    public List<string> Plan { get; set; } = new();

    [JsonPropertyName("downloadedDocs")]
    public List<GoalDownloadedDocBody> DownloadedDocs { get; set; } = new();
}

public sealed class GoalDownloadedDocBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("sourceUrl")]
    public string SourceUrl { get; set; } = string.Empty;

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("fetchedAt")]
    public string FetchedAt { get; set; } = string.Empty;
}

public sealed class GoalMilestoneBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("criteria")]
    public List<string> Criteria { get; set; } = new();

    [JsonPropertyName("dependsOn")]
    public List<string> DependsOn { get; set; } = new();
}

public sealed class GoalUpdateBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("workingFolder")]
    public string? WorkingFolder { get; set; }

    [JsonPropertyName("successCriteria")]
    public List<string>? SuccessCriteria { get; set; }

    [JsonPropertyName("milestones")]
    public List<GoalMilestoneBody>? Milestones { get; set; }

    [JsonPropertyName("plan")]
    public List<string>? Plan { get; set; }

    [JsonPropertyName("downloadedDocs")]
    public List<GoalDownloadedDocBody>? DownloadedDocs { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

public sealed class GoalDeleteBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;
}

public sealed class GoalMoveBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goalId")]
    public string GoalId { get; set; } = string.Empty;

    [JsonPropertyName("newStatus")]
    public string NewStatus { get; set; } = string.Empty;
}

public sealed class GoalSnapshotBody
{
    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("goals")]
    public List<ProjectGoalBody> Goals { get; set; } = new();
}

public sealed class ProjectGoalBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("workingFolder")]
    public string? WorkingFolder { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("successCriteria")]
    public List<string> SuccessCriteria { get; set; } = new();

    [JsonPropertyName("milestones")]
    public List<GoalMilestoneBody> Milestones { get; set; } = new();

    [JsonPropertyName("plan")]
    public List<string> Plan { get; set; } = new();

    [JsonPropertyName("downloadedDocs")]
    public List<GoalDownloadedDocBody> DownloadedDocs { get; set; } = new();

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = string.Empty;
}

// Screen viewing body classes

public sealed class ScreenViewRequestBody
{
    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("compressQuality")]
    public int CompressQuality { get; set; } = 75;
}

public sealed class ScreenViewAcceptBody
{
    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("pixelFormat")]
    public string PixelFormat { get; set; } = "RGB32";
}

public sealed class ScreenViewRejectBody
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

public sealed class ScreenViewFrameBody
{
    [JsonPropertyName("seq")]
    public int Sequence { get; set; }

    [JsonPropertyName("timestampUtc")]
    public long TimestampUtc { get; set; }

    [JsonPropertyName("jpegLength")]
    public int JpegLength { get; set; }
}

public sealed class ScreenViewInputBody
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("buttons")]
    public int Buttons { get; set; }

    [JsonPropertyName("keysym")]
    public uint Keysym { get; set; }

    [JsonPropertyName("pressed")]
    public bool Pressed { get; set; }
}

public sealed class ProviderShareBody
{
    [JsonPropertyName("providerKey")]
    public string ProviderKey { get; set; } = string.Empty;

    [JsonPropertyName("providerConfig")]
    public ProviderConfig ProviderConfig { get; set; } = new();
}

public sealed class ProviderShareResultBody
{
    [JsonPropertyName("providerKey")]
    public string ProviderKey { get; set; } = string.Empty;

    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;
}

public sealed class InboxAlertBody
{
    [JsonPropertyName("item")]
    public InboxItem Item { get; set; } = new();
}

// Event argument classes for provider sharing
// Request/Response body classes
public sealed class GetTreeBody
{
    [JsonPropertyName("ifRevisionGreaterThan")]
    public long IfRevisionGreaterThan { get; set; }
}

public sealed class TreeResponseBody
{
    [JsonPropertyName("revision")]
    public long Revision { get; set; }

    [JsonPropertyName("snapshot")]
    public RemoteTreeSnapshot Snapshot { get; set; } = new();

    [JsonPropertyName("isEmpty")]
    public bool IsEmpty { get; set; }  // True when revision hasn't changed

    // Per-process identifier for the sending device's tree state. Changes whenever
    // the sender restarts so the receiver can detect a stale revision counter and
    // re-fetch a full snapshot.
    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = string.Empty;
}

public sealed class GetConversationBody
{
    [JsonPropertyName("stateId")]
    public string StateId { get; set; } = string.Empty;

    [JsonPropertyName("ifRevisionGreaterThan")]
    public long IfRevisionGreaterThan { get; set; }
}

public sealed class ConversationResponseBody
{
    [JsonPropertyName("revision")]
    public long Revision { get; set; }

    [JsonPropertyName("stateId")]
    public string StateId { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("lastSavedAt")]
    public string LastSavedAt { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<Core.Interfaces.Message> Messages { get; set; } = new();

    [JsonPropertyName("isProcessing")]
    public bool? IsProcessing { get; set; }

    [JsonPropertyName("statusText")]
    public string? StatusText { get; set; }

    [JsonPropertyName("contextUsage")]
    public string? ContextUsage { get; set; }

    [JsonPropertyName("isEmpty")]
    public bool IsEmpty { get; set; }  // True when revision hasn't changed
}

public sealed class RememberSearchBody
{
    [JsonPropertyName("query")]
    public string Query { get; set; } = string.Empty;

    [JsonPropertyName("maxResults")]
    public int MaxResults { get; set; } = 10;

    [JsonPropertyName("source")]
    public string Source { get; set; } = "chats";

    /// <summary>Optional project path filter. Null/empty = no project filter (search whole index on the remote device).</summary>
    [JsonPropertyName("projectFilter")]
    public string? ProjectFilter { get; set; }

    /// <summary>True if the originator called <c>remember_global</c> (no project filter, ever).</summary>
    [JsonPropertyName("global")]
    public bool Global { get; set; }
}

public sealed class RememberSearchHitBody
{
    [JsonPropertyName("conversationId")]
    public string ConversationId { get; set; } = string.Empty;

    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("snippet")]
    public string Snippet { get; set; } = string.Empty;

    [JsonPropertyName("rank")]
    public double Rank { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = "chat";

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;
}

public sealed class RememberSearchResponseBody
{
    [JsonPropertyName("hits")]
    public List<RememberSearchHitBody> Hits { get; set; } = new();

    [JsonPropertyName("totalMessagesIndexed")]
    public int TotalMessagesIndexed { get; set; }

    [JsonPropertyName("indexedConversations")]
    public int IndexedConversations { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class RememberGetBody
{
    [JsonPropertyName("conversationId")]
    public string ConversationId { get; set; } = string.Empty;

    [JsonPropertyName("maxMessages")]
    public int MaxMessages { get; set; } = 100;
}

public sealed class RememberGetMessageBody
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public sealed class RememberGetResponseBody
{
    [JsonPropertyName("found")]
    public bool Found { get; set; }

    [JsonPropertyName("conversationId")]
    public string ConversationId { get; set; } = string.Empty;

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("projectId")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("totalMessages")]
    public int TotalMessages { get; set; }

    [JsonPropertyName("lastSavedAt")]
    public string? LastSavedAt { get; set; }

    [JsonPropertyName("messages")]
    public List<RememberGetMessageBody> Messages { get; set; } = new();

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class ToolInvokeBody
{
    [JsonPropertyName("toolId")]
    public string ToolId { get; set; } = string.Empty;

    /// <summary>The tool's parameters as a raw JSON object string, exactly as the local tool would receive them (minus the deviceId routing field).</summary>
    [JsonPropertyName("argsJson")]
    public string ArgsJson { get; set; } = "{}";
}

public sealed class ToolInvokeResponseBody
{
    /// <summary>The remote <see cref="Automaton.Core.Interfaces.ToolResult"/> serialized as JSON. Null when <see cref="Error"/> is set.</summary>
    [JsonPropertyName("resultJson")]
    public string? ResultJson { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class ProviderShareEventArgs : EventArgs
{
    public string ProviderKey { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public int RecipientCount { get; init; }
}

public sealed class ProviderShareReceivedEventArgs : EventArgs
{
    public string SourceDeviceId { get; init; } = string.Empty;
    public string SourceDeviceName { get; init; } = string.Empty;
    public string ProviderKey { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public bool WasImported { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Raised when a remote device requests tool permission during a remote conversation.
/// The handler should show a permission dialog and call
/// RemoteSessionService.SendRemotePermissionResponse with the result.
/// </summary>
public sealed class RemotePermissionRequestEventArgs : EventArgs
{
    public string SourceDeviceId { get; init; } = string.Empty;
    public SessionEventBody Body { get; init; } = new();
}
