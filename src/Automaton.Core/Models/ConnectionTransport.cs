using System.Text.Json;
using System.Text.Json.Serialization;

namespace Automaton.Core.Models;

// The transport level of the connection protocol: the message-type vocabulary, the
// envelope every message travels in, and the handshake/topology/error bodies.
//
// Split out of ConnectionProtocol.cs so a client can speak the protocol without
// dragging in the application-level bodies, which reference RemoteTreeSnapshot,
// Message and PermissionRequest and therefore most of the Core dependency graph.
// AndroidHelper links these sources directly (see AndroidHelper/AndroidHelper.csproj).
// Types are moved verbatim; nothing here changed on the way across.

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

    // Remote Director: a device with no speech stack of its own (a phone) drives the
    // Director on a device that has one. Dictation and sending are separate paths -
    // an utterance is only ever transcribed, and only director_text creates a turn.
    public const string DirectorAttach = "director_attach";
    public const string DirectorAttached = "director_attached";
    public const string DirectorDetach = "director_detach";
    public const string DirectorUtterance = "director_utterance";
    public const string DirectorTranscript = "director_transcript";
    public const string DirectorText = "director_text";
    public const string DirectorSay = "director_say";
    public const string DirectorEvent = "director_event";
}

/// <summary>
/// Shared knowledge about the director message family, so the master, the slave and the
/// host all agree on what counts as one.
/// </summary>
public static class DirectorProtocol
{
    /// <summary>Advertised by a device that can host a remote Director: model, speech in, speech out.</summary>
    public const string Capability = "director";

    /// <summary>Advertised by a device that drives someone else's Director but hosts none.</summary>
    public const string ClientCapability = "director_client";

    /// <summary>True for every message in the director family, text or binary.</summary>
    public static bool IsDirectorMessage(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return false;
        }

        return type is ConnectionMessageTypes.DirectorAttach
            or ConnectionMessageTypes.DirectorAttached
            or ConnectionMessageTypes.DirectorDetach
            or ConnectionMessageTypes.DirectorUtterance
            or ConnectionMessageTypes.DirectorTranscript
            or ConnectionMessageTypes.DirectorText
            or ConnectionMessageTypes.DirectorSay
            or ConnectionMessageTypes.DirectorEvent;
    }
}

/// <summary>Audio carried by director_utterance and director_say.</summary>
public static class DirectorAudioFormats
{
    /// <summary>A RIFF/WAVE container holding 16-bit signed PCM.</summary>
    public const string Wav = "wav";

    public const int SampleRate = 16000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
}

/// <summary>Kinds carried by <see cref="DirectorEventBody"/>.</summary>
public static class DirectorEventKinds
{
    /// <summary>A one-line status from the Director itself.</summary>
    public const string Status = "status";

    /// <summary>A worker's live status line.</summary>
    public const string Worker = "worker";
}

public sealed class DirectorAttachBody
{
    [JsonPropertyName("clientName")]
    public string ClientName { get; set; } = string.Empty;
}

public sealed class DirectorAttachedBody
{
    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; } = true;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    /// <summary>True when the host device's own voice loop is running.</summary>
    [JsonPropertyName("directorActive")]
    public bool DirectorActive { get; set; }

    /// <summary>False when the host can transcribe but cannot render speech to audio.</summary>
    [JsonPropertyName("canSpeak")]
    public bool CanSpeak { get; set; } = true;

    /// <summary>False when no speech-to-text service is reachable, so dictation will fail.</summary>
    [JsonPropertyName("canTranscribe")]
    public bool CanTranscribe { get; set; } = true;
}

public sealed class DirectorDetachBody
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// The header of a director_utterance binary frame. The payload that follows it is the
/// audio itself.
/// </summary>
public sealed class DirectorUtteranceBody
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = DirectorAudioFormats.Wav;

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; set; } = DirectorAudioFormats.SampleRate;

    [JsonPropertyName("channels")]
    public int Channels { get; set; } = DirectorAudioFormats.Channels;

    [JsonPropertyName("bits")]
    public int Bits { get; set; } = DirectorAudioFormats.BitsPerSample;

    /// <summary>Length of the clip, for logging and for spotting a truncated frame.</summary>
    [JsonPropertyName("durationMs")]
    public int DurationMs { get; set; }
}

/// <summary>
/// What a clip turned into. Carries replyTo of the originating utterance so a client
/// composing across several presses can keep them in the order they were spoken.
/// </summary>
public sealed class DirectorTranscriptBody
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>Set when transcription failed; <see cref="Text"/> is then empty.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>The composed message. This, and only this, starts a Director turn.</summary>
public sealed class DirectorTextBody
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// The header of a director_say binary frame. The text is here as well as the audio, so
/// a client still shows the reply when playback fails or no audio was rendered.
/// </summary>
public sealed class DirectorSayBody
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("hasAudio")]
    public bool HasAudio { get; set; }

    [JsonPropertyName("format")]
    public string Format { get; set; } = DirectorAudioFormats.Wav;

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; set; } = DirectorAudioFormats.SampleRate;

    [JsonPropertyName("channels")]
    public int Channels { get; set; } = DirectorAudioFormats.Channels;

    [JsonPropertyName("bits")]
    public int Bits { get; set; } = DirectorAudioFormats.BitsPerSample;
}

public sealed class DirectorEventBody
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = DirectorEventKinds.Status;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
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

