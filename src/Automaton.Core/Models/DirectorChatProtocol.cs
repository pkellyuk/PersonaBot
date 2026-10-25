using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

// Chat mode on a Director client (XADVPS.md §2): the phone talks straight to one chat on an
// Automaton device through the same remote-chat protocol the desktop and the CLI use - session_input,
// session_event, session_cancel, and the tree_snapshot every device publishes. These are slim copies
// of the bodies in ConnectionProtocol.cs and RemoteTreeModels.cs, with the same JSON names: those
// files reach into the desktop's message and tool types, which a phone app does without.
// Dependency-free, so AndroidHelper can link it.

/// <summary>
/// Chat mode's own two messages. A device's chats come with tree_snapshot, but only when they change
/// or as a client connects; a phone that was connected all along, or whose chat screen opened late,
/// asks for them. In the director_ family, so the master relays them whatever it is (RELAY's CLI hub
/// relays neither get_tree nor tree_response).
/// </summary>
public static class DirectorChatMessageTypes
{
    public const string TypePrefix = "director_chat_";

    /// <summary>Client to a device: send me your chats.</summary>
    public const string TreesRequest = "director_chat_trees";

    /// <summary>Device to client: my chats (a <see cref="ChatTreeSnapshotBody"/>).</summary>
    public const string Tree = "director_chat_tree";

    /// <summary>
    /// Client to a device: make me a new chat (a <see cref="DirectorChatNewBody"/>), in the
    /// "Phone - &lt;name&gt;" project, made the first time (XADVPS.md §2.2). project_add and
    /// thread_add are not relayed by RELAY, and neither says what it made.
    /// </summary>
    public const string NewChat = "director_chat_new";

    /// <summary>Device to client, in reply to <see cref="NewChat"/>: the chat it made (a <see cref="DirectorChatCreatedBody"/>).</summary>
    public const string Created = "director_chat_created";
}

/// <summary>A new chat asked for from a Director client.</summary>
public sealed class DirectorChatNewBody
{
    /// <summary>The client's own name ("Galaxy S24"); its project is "Phone - " and this.</summary>
    [JsonPropertyName("clientName")]
    public string ClientName { get; set; } = string.Empty;

    /// <summary>The message the chat starts with; the chat is named from it, as the desk names a new chat.</summary>
    [JsonPropertyName("firstMessage")]
    public string FirstMessage { get; set; } = string.Empty;
}

/// <summary>The chat a device made for a client, or why it could not.</summary>
public sealed class DirectorChatCreatedBody
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("projectName")]
    public string ProjectName { get; set; } = string.Empty;

    /// <summary>The thread's id: what the tree lists, and what conversation_get / _send take as the chat.</summary>
    [JsonPropertyName("threadId")]
    public string ThreadId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

/// <summary>Names shared by the client and the device for a client's own chats.</summary>
public static class DirectorChatNaming
{
    /// <summary>As the desk cuts a first message into a chat name (MainWindowViewModel.Session).</summary>
    public const int MaxThreadNameLength = 48;

    /// <summary>The project a client's chats go in: "Phone - Galaxy S24".</summary>
    public static string ProjectName(string? clientName) =>
        $"Phone - {(string.IsNullOrWhiteSpace(clientName) ? "Director" : clientName.Trim())}";

    /// <summary>A chat named from the message it starts with, as the desk names one.</summary>
    public static string ThreadName(string? firstMessage)
    {
        var text = string.Join(' ', (firstMessage ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return "New Chat";
        }

        return text.Length > MaxThreadNameLength ? text[..MaxThreadNameLength] + "..." : text;
    }
}

/// <summary>The remote-chat message types Chat mode uses (defined in ConnectionTransport.cs).</summary>
public static class DirectorChatKinds
{
    /// <summary>session_input kinds.</summary>
    public const string ConversationGet = "conversation_get";
    public const string ConversationSendStreaming = "conversation_send_streaming";

    /// <summary>Saves a chat's settings (its verbosity) at once, without sending a message.</summary>
    public const string ConversationConfigure = "conversation_configure";

    /// <summary>session_event streams.</summary>
    public const string StreamText = "text";
    public const string StreamSession = "session";
    public const string StreamRaw = "raw";
    public const string StreamPermissionRequest = "permission_request";
    public const string StreamPermissionResponse = "permission_response";
    public const string StreamQuestionRequest = "question_request";
    public const string StreamQuestionResponse = "question_response";

    /// <summary>session_event kinds.</summary>
    public const string KindOutput = "output";
    public const string KindStatus = "status";
    public const string KindError = "error";
}

/// <summary>A chat's reply length, as the desktop's verbosity dropdown sets it.</summary>
public static class DirectorChatVerbosity
{
    public const string Terse = "terse";
    public const string Normal = "normal";
    public const string Verbose = "verbose";
}

/// <summary>session_input, the fields Chat mode sets. Every other setting is left null so the chat's own stay as they are.</summary>
public sealed class ChatSessionInputBody
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = DirectorChatKinds.ConversationGet;

    [JsonPropertyName("stateId")]
    public string? StateId { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("fallbackWorkingDirectory")]
    public string? FallbackWorkingDirectory { get; set; }

    [JsonPropertyName("userMessage")]
    public string? UserMessage { get; set; }

    /// <summary>terse / normal / verbose; null leaves the chat's setting alone.</summary>
    [JsonPropertyName("verbosity")]
    public string? Verbosity { get; set; }

    [JsonPropertyName("maxMessages")]
    public int? MaxMessages { get; set; }

    /// <summary>
    /// Files sent with the message (photos, documents), prepared by AttachmentPreparer as the
    /// desktop does: images inline, text inlined, anything else written to the receiving device's
    /// disk for the model's file tools.
    /// </summary>
    [JsonPropertyName("attachments")]
    public List<ChatAttachment>? Attachments { get; set; }
}

public sealed class ChatSessionEventBody
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = DirectorChatKinds.KindOutput;

    [JsonPropertyName("stream")]
    public string? Stream { get; set; }

    [JsonPropertyName("chunk")]
    public string? Chunk { get; set; }

    [JsonPropertyName("seq")]
    public int Seq { get; set; }

    [JsonPropertyName("textSeq")]
    public int TextSeq { get; set; } = -1;
}

public sealed class ChatSessionCancelBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;
}

/// <summary>tree_snapshot: one device's projects and chats.</summary>
public sealed class ChatTreeSnapshotBody
{
    [JsonPropertyName("sequence")]
    public long Sequence { get; set; }

    [JsonPropertyName("snapshot")]
    public ChatTree Snapshot { get; set; } = new();
}

public sealed class ChatTree
{
    [JsonPropertyName("projects")]
    public List<ChatTreeProject> Projects { get; set; } = [];

    [JsonPropertyName("threads")]
    public List<ChatTreeThread> Threads { get; set; } = [];
}

public sealed class ChatTreeProject
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("threadCount")]
    public int ThreadCount { get; set; }
}

public sealed class ChatTreeThread
{
    /// <summary>The chat's state id: what session_input's stateId names.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("projectId")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("projectName")]
    public string ProjectName { get; set; } = string.Empty;

    [JsonPropertyName("projectPath")]
    public string ProjectPath { get; set; } = string.Empty;

    [JsonPropertyName("lastModifiedAt")]
    public string LastModifiedAt { get; set; } = string.Empty;
}

/// <summary>
/// The transcript the host returns for conversation_get and at the end of a turn
/// (RemoteConversationTranscript, written with .NET's default names - read it case-insensitively).
/// </summary>
public sealed class ChatTranscript
{
    public string DisplayName { get; set; } = string.Empty;
    public string StateId { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public bool IsProcessing { get; set; }
    public string? StatusText { get; set; }
    public string? Verbosity { get; set; }
    public List<ChatTranscriptMessage> Messages { get; set; } = [];

    [JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }
}

public sealed class ChatTranscriptMessage
{
    public string Id { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public List<ChatTranscriptPart> Parts { get; set; } = [];

    /// <summary>What was attached, as names and types only - the bytes stay on the device.</summary>
    public List<ChatAttachment> Attachments { get; set; } = [];
}

public sealed class ChatTranscriptPart
{
    /// <summary>"text", "tool", "reasoning" ...</summary>
    public string Type { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Tool { get; set; }

    /// <summary>Ties a tool call to its result, which comes in a later "tool" message.</summary>
    public string? CallId { get; set; }

    /// <summary>A tool call's state (MessagePart.State): how it went and what it was.</summary>
    public ChatToolState? State { get; set; }
}

/// <summary>A tool call's state, as the phone shows it (ToolCallState's naming fields).</summary>
public sealed class ChatToolState
{
    /// <summary>"pending", "running", "completed", "error".</summary>
    public string? Status { get; set; }
    public string? Title { get; set; }
    public string? Error { get; set; }
}

/// <summary>A tool or role event in a turn (RemoteConversationStreamEvent's naming fields).</summary>
public sealed class ChatStreamEvent
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("toolName")]
    public string? ToolName { get; set; }

    [JsonPropertyName("roleName")]
    public string? RoleName { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }
}

/// <summary>A permission the chat asks for while it works.</summary>
public sealed class ChatPermissionRequestBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("request")]
    public ChatPermissionRequest Request { get; set; } = new();
}

public sealed class ChatPermissionRequest
{
    /// <summary>"bash", "edit", "read", "external_directory" ...</summary>
    [JsonPropertyName("permission")]
    public string Permission { get; set; } = string.Empty;

    [JsonPropertyName("patterns")]
    public List<string> Patterns { get; set; } = [];
}

public sealed class ChatPermissionResponseBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("granted")]
    public bool Granted { get; set; }
}

/// <summary>A question the chat asks while it works.</summary>
public sealed class ChatQuestionRequestBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("request")]
    public ChatQuestion Request { get; set; } = new();
}

public sealed class ChatQuestion
{
    [JsonPropertyName("question")]
    public string Question { get; set; } = string.Empty;

    [JsonPropertyName("options")]
    public List<ChatQuestionChoice> Options { get; set; } = [];

    [JsonPropertyName("multiSelect")]
    public bool MultiSelect { get; set; }
}

public sealed class ChatQuestionChoice
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;
}

public sealed class ChatQuestionResponseBody
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("response")]
    public ChatQuestionAnswer Response { get; set; } = new();
}

public sealed class ChatQuestionAnswer
{
    [JsonPropertyName("answer")]
    public string Answer { get; set; } = string.Empty;

    [JsonPropertyName("selectedOptions")]
    public List<string> SelectedOptions { get; set; } = [];

    [JsonPropertyName("timedOut")]
    public bool TimedOut { get; set; }
}
