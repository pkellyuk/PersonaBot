using System.Text;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Director;

/// <summary>A device's chats, as its last tree_snapshot had them.</summary>
public sealed class DirectorChatDevice
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required ChatTree Tree { get; init; }
    public DateTime ReceivedUtc { get; init; }
}

/// <summary>A prompt the chat is waiting on: a permission (yes / no) or a question (an answer).</summary>
public sealed class DirectorChatPrompt
{
    public required string DeviceId { get; init; }
    public required string TurnRequestId { get; init; }
    public required string PromptRequestId { get; init; }
    public ChatPermissionRequest? Permission { get; init; }
    public ChatQuestion? Question { get; init; }
}

/// <summary>
/// Chat mode's side of the remote-chat protocol (XADVPS.md §2): the chats each Automaton device
/// publishes (tree_snapshot - RELAY, a CLI hub, replays the latest of each to a client as it
/// connects), a chat's messages (session_input conversation_get), and a turn - the reply streaming
/// in, what the agent is doing, prompts it asks, and the end of the turn - all through the same
/// session_input / session_event the desktop and the CLI use, so the chat behaves exactly as at
/// the desk.
///
/// Every message names its device explicitly: an untargeted one would be handled by the master
/// and broadcast to every device. Shared like DirectorSession - linked into AndroidHelper - and its
/// events are raised off the UI thread.
/// </summary>
public sealed class DirectorChatClient : IDisposable
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(30);

    private sealed class Turn
    {
        public required string DeviceId { get; init; }
        public required string StateId { get; init; }
        public readonly SortedDictionary<int, string> Pending = new();
        public int NextTextSeq = 1;
        public readonly StringBuilder Text = new();
    }

    private readonly IDirectorTransport _client;
    private readonly object _gate = new();
    private readonly Dictionary<string, DirectorChatDevice> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<ChatTranscript>> _loads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<DirectorChatCreatedBody>> _creates = new(StringComparer.Ordinal);

    // A director_chat_created that overtook its waiter (the send returns its id only once it is
    // sent), kept until the waiter registers.
    private readonly Dictionary<string, DirectorChatCreatedBody> _earlyCreated = new(StringComparer.Ordinal);

    public DirectorChatClient(IDirectorTransport client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _client.EnvelopeReceived += OnEnvelopeReceived;
        _client.TopologyChanged += OnTopologyChanged;
        _client.StatusChanged += OnStatusChanged;
    }

    /// <summary>A device's chats arrived or changed.</summary>
    public event Action? DevicesChanged;

    /// <summary>More of a reply: the turn's request id and the text so far (in order).</summary>
    public event Action<string, string>? ReplyText;

    /// <summary>What the agent is doing: the turn's request id and a line like "Running cu_click…".</summary>
    public event Action<string, string>? Activity;

    /// <summary>The chat asks something and waits for the answer.</summary>
    public event Action<DirectorChatPrompt>? PromptAsked;

    /// <summary>A turn ended: its request id, the transcript (null on failure) and the error (null on success).</summary>
    public event Action<string, ChatTranscript?, string?>? TurnFinished;

    /// <summary>The devices whose chats this client has seen, most recently heard first.</summary>
    public IReadOnlyList<DirectorChatDevice> Devices
    {
        get
        {
            lock (_gate)
            {
                return _devices.Values.OrderByDescending(d => d.ReceivedUtc).ToList();
            }
        }
    }

    /// <summary>A chat's latest messages. Throws on failure or after 30 s without an answer.</summary>
    public async Task<ChatTranscript> LoadAsync(string deviceId, string stateId, int maxMessages = 40, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"DirectorChatClient.LoadAsync: Entry - device={deviceId}, chat={stateId}, max={maxMessages}");
        RequireTarget(deviceId);
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("A chat is required.", nameof(stateId));
        }

        var body = new ChatSessionInputBody { Kind = DirectorChatKinds.ConversationGet, StateId = stateId, MaxMessages = maxMessages };
        var completion = new TaskCompletionSource<ChatTranscript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = await _client.SendAsync(ConnectionMessageTypes.SessionInput, body, deviceId, cancellationToken: cancellationToken)
                        ?? throw new InvalidOperationException("Not connected.");
        lock (_gate)
        {
            _loads[requestId] = completion;
        }

        try
        {
            var finished = await Task.WhenAny(completion.Task, Task.Delay(LoadTimeout, cancellationToken));
            if (finished != completion.Task)
            {
                throw new TimeoutException($"No answer from the device within {LoadTimeout.TotalSeconds:0} s.");
            }

            var transcript = await completion.Task;
            AutomatonDebug.LogInfo($"DirectorChatClient.LoadAsync: Exit - '{transcript.DisplayName}', {transcript.Messages.Count} message(s), processing={transcript.IsProcessing}");
            return transcript;
        }
        finally
        {
            lock (_gate)
            {
                _loads.Remove(requestId);
            }
        }
    }

    /// <summary>
    /// Makes a new chat on a device (director_chat_new, XADVPS.md §2.2): in this client's
    /// "Phone - &lt;name&gt;" project, made the first time, named from the first message. Returns
    /// what was made. Throws on failure or after 30 s without an answer.
    /// </summary>
    public async Task<DirectorChatCreatedBody> CreateChatAsync(string deviceId, string clientName, string firstMessage, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"DirectorChatClient.CreateChatAsync: Entry - device={deviceId}, client='{clientName}', {firstMessage?.Length ?? 0} chars");
        RequireTarget(deviceId);
        if (string.IsNullOrWhiteSpace(firstMessage))
        {
            throw new ArgumentException("A new chat starts with a message.", nameof(firstMessage));
        }

        var body = new DirectorChatNewBody { ClientName = clientName ?? string.Empty, FirstMessage = firstMessage };
        var completion = new TaskCompletionSource<DirectorChatCreatedBody>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = await _client.SendAsync(DirectorChatMessageTypes.NewChat, body, deviceId, cancellationToken: cancellationToken)
                        ?? throw new InvalidOperationException("Not connected.");
        lock (_gate)
        {
            if (_earlyCreated.Remove(requestId, out var early))
            {
                completion.TrySetResult(early);
            }
            else
            {
                _creates[requestId] = completion;
            }
        }

        try
        {
            var finished = await Task.WhenAny(completion.Task, Task.Delay(LoadTimeout, cancellationToken));
            if (finished != completion.Task)
            {
                throw new TimeoutException($"No answer from the device within {LoadTimeout.TotalSeconds:0} s.");
            }

            var created = await completion.Task;
            if (!created.Ok || string.IsNullOrWhiteSpace(created.ThreadId))
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(created.Error) ? "The device did not make the chat." : created.Error);
            }

            AutomatonDebug.LogInfo($"DirectorChatClient.CreateChatAsync: Exit - '{created.Name}' ({created.ThreadId}) in '{created.ProjectName}'");
            return created;
        }
        finally
        {
            lock (_gate)
            {
                _creates.Remove(requestId);
            }
        }
    }

    /// <summary>Sends a message to a chat. Returns the turn's request id, which the turn's events carry.</summary>
    /// <param name="attachments">Files sent with it, already prepared (AttachmentPreparer); a message may be attachments alone.</param>
    public async Task<string> SendAsync(string deviceId, string stateId, string displayName, string message, string? verbosity, IReadOnlyList<ChatAttachment>? attachments = null, CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"DirectorChatClient.SendAsync: Entry - device={deviceId}, chat={stateId}, verbosity={verbosity ?? "(unchanged)"}, {message?.Length ?? 0} chars, {attachments?.Count ?? 0} attachment(s)");
        RequireTarget(deviceId);
        if (string.IsNullOrWhiteSpace(stateId))
        {
            throw new ArgumentException("A chat is required.", nameof(stateId));
        }

        if (string.IsNullOrWhiteSpace(message) && (attachments == null || attachments.Count == 0))
        {
            throw new ArgumentException("A message or an attachment is required.", nameof(message));
        }

        var body = new ChatSessionInputBody
        {
            Kind = DirectorChatKinds.ConversationSendStreaming,
            StateId = stateId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName,
            UserMessage = message ?? string.Empty,
            Verbosity = string.IsNullOrWhiteSpace(verbosity) ? null : verbosity,
            Attachments = attachments == null || attachments.Count == 0 ? null : attachments.ToList()
        };

        // Filed under the envelope id the transport gives the message, which every reply names. The
        // first reply cannot beat this: it has to cross the master to the device and come back.
        var sent = await _client.SendAsync(ConnectionMessageTypes.SessionInput, body, deviceId, cancellationToken: cancellationToken)
                   ?? throw new InvalidOperationException("Not connected.");
        lock (_gate)
        {
            _turns[sent] = new Turn { DeviceId = deviceId, StateId = stateId };
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.SendAsync: Exit - turn {sent}");
        return sent;
    }

    /// <summary>
    /// Saves a chat's verbosity on its device now (conversation_configure), so the choice holds
    /// before the next message - every reload of the chat reads it back from there. Returns
    /// whether it was sent.
    /// </summary>
    public async Task<bool> ConfigureVerbosityAsync(string deviceId, string stateId, string verbosity)
    {
        AutomatonDebug.LogInfo($"DirectorChatClient.ConfigureVerbosityAsync: Entry - device={deviceId}, chat={stateId}, verbosity={verbosity}");
        if (string.IsNullOrWhiteSpace(stateId) || string.IsNullOrWhiteSpace(verbosity))
        {
            AutomatonDebug.LogWarning("DirectorChatClient.ConfigureVerbosityAsync: Exit - no chat or no verbosity");
            return false;
        }

        try
        {
            RequireTarget(deviceId);
            var body = new ChatSessionInputBody { Kind = DirectorChatKinds.ConversationConfigure, StateId = stateId, Verbosity = verbosity };
            var sent = await _client.SendAsync(ConnectionMessageTypes.SessionInput, body, deviceId);
            AutomatonDebug.LogInfo($"DirectorChatClient.ConfigureVerbosityAsync: Exit - sent={sent != null}");
            return sent != null;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.ConfigureVerbosityAsync: Exit - could not send: {ex.Message}");
            return false;
        }
    }

    /// <summary>Stops a running turn.</summary>
    public async Task CancelAsync(string turnRequestId)
    {
        string? deviceId;
        lock (_gate)
        {
            deviceId = _turns.TryGetValue(turnRequestId, out var turn) ? turn.DeviceId : null;
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.CancelAsync: turn {turnRequestId} on {deviceId ?? "(unknown)"}");
        if (deviceId == null)
        {
            return;
        }

        await _client.SendAsync(ConnectionMessageTypes.SessionCancel, new ChatSessionCancelBody { RequestId = turnRequestId }, deviceId);
    }

    /// <summary>Answers a permission prompt.</summary>
    public Task AnswerPermissionAsync(DirectorChatPrompt prompt, bool granted)
    {
        AutomatonDebug.LogInfo($"DirectorChatClient.AnswerPermissionAsync: {prompt.Permission?.Permission} -> {(granted ? "allowed" : "refused")}");
        var chunk = JsonSerializer.Serialize(new ChatPermissionResponseBody { RequestId = prompt.PromptRequestId, Granted = granted });
        return _client.SendAsync(ConnectionMessageTypes.SessionEvent,
            new ChatSessionEventBody { Kind = DirectorChatKinds.StreamPermissionResponse, Stream = DirectorChatKinds.StreamPermissionResponse, Chunk = chunk },
            prompt.DeviceId, prompt.PromptRequestId);
    }

    /// <summary>Answers a question prompt.</summary>
    public Task AnswerQuestionAsync(DirectorChatPrompt prompt, string answer, IReadOnlyList<string> selected)
    {
        AutomatonDebug.LogInfo($"DirectorChatClient.AnswerQuestionAsync: '{answer}' ({selected.Count} option(s))");
        var chunk = JsonSerializer.Serialize(new ChatQuestionResponseBody
        {
            RequestId = prompt.PromptRequestId,
            Response = new ChatQuestionAnswer { Answer = answer ?? string.Empty, SelectedOptions = selected.ToList() }
        });
        return _client.SendAsync(ConnectionMessageTypes.SessionEvent,
            new ChatSessionEventBody { Kind = DirectorChatKinds.StreamQuestionResponse, Stream = DirectorChatKinds.StreamQuestionResponse, Chunk = chunk },
            prompt.DeviceId, prompt.PromptRequestId);
    }

    private static void RequireTarget(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("A device is required: chat messages must name the device they are for.", nameof(deviceId));
        }
    }

    /// <summary>
    /// Asks every device that hosts a Director for its chats (director_chat_trees). Their trees also
    /// come by themselves when they change, but not to a phone connected since before that, or whose
    /// chat screen opened after the master's replay at connect time.
    /// </summary>
    public async Task RequestTreesAsync()
    {
        if (!_client.IsConnected)
        {
            AutomatonDebug.LogInfo("DirectorChatClient.RequestTreesAsync: not connected yet");
            return;
        }

        var hosts = _client.Devices
            .Where(d => d.Capabilities != null && d.Capabilities.Contains(DirectorProtocol.Capability, StringComparer.OrdinalIgnoreCase))
            .ToList();
        AutomatonDebug.LogInfo($"DirectorChatClient.RequestTreesAsync: asking {hosts.Count} device(s) for their chats");
        foreach (var host in hosts)
        {
            try
            {
                await _client.SendAsync(DirectorChatMessageTypes.TreesRequest, new { }, host.DeviceId);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogWarning($"DirectorChatClient.RequestTreesAsync: asking '{host.DeviceName}' failed: {ex.Message}");
            }
        }
    }

    private void OnStatusChanged(DirectorConnectionState state, string message)
    {
        if (state == DirectorConnectionState.Connected)
        {
            _ = RequestTreesAsync();
        }
    }

    private void OnTopologyChanged(IReadOnlyList<ConnectedDeviceInfo> devices)
    {
        // A device that hosts a Director and has not told us its chats yet is asked now.
        bool unknown;
        lock (_gate)
        {
            unknown = devices.Any(d => d.Capabilities != null &&
                                       d.Capabilities.Contains(DirectorProtocol.Capability, StringComparer.OrdinalIgnoreCase) &&
                                       !_devices.ContainsKey(d.DeviceId));
        }

        if (unknown)
        {
            _ = RequestTreesAsync();
        }

        // Names change with the topology (a device renamed, or first seen); the trees keep their ids.
        DevicesChanged?.Invoke();
    }

    private string DeviceName(string deviceId) =>
        _client.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal))?.DeviceName is { Length: > 0 } name
            ? name
            : deviceId;

    private void OnEnvelopeReceived(ConnectionEnvelope envelope)
    {
        if (envelope == null)
        {
            return;
        }

        try
        {
            if (envelope.Type == ConnectionMessageTypes.TreeSnapshot || envelope.Type == DirectorChatMessageTypes.Tree)
            {
                HandleTree(envelope);
            }
            else if (envelope.Type == ConnectionMessageTypes.SessionEvent)
            {
                HandleSessionEvent(envelope);
            }
            else if (envelope.Type == DirectorChatMessageTypes.Created)
            {
                HandleCreated(envelope);
            }
        }
        catch (Exception ex)
        {
            // Never into the connection's receive loop: one bad message must not stop the rest.
            AutomatonDebug.LogError($"DirectorChatClient.OnEnvelopeReceived: {envelope.Type} {envelope.Id} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void HandleTree(ConnectionEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            return;
        }

        var body = ConnectionMessageSerializer.DeserializeBody<ChatTreeSnapshotBody>(envelope);
        if (body?.Snapshot == null)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.HandleTree: a tree from {envelope.SourceDeviceId} with no snapshot");
            return;
        }

        var device = new DirectorChatDevice
        {
            DeviceId = envelope.SourceDeviceId,
            DeviceName = DeviceName(envelope.SourceDeviceId),
            Tree = body.Snapshot,
            ReceivedUtc = DateTime.UtcNow
        };

        lock (_gate)
        {
            _devices[envelope.SourceDeviceId] = device;
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.HandleTree: '{device.DeviceName}' has {body.Snapshot.Projects.Count} project(s), {body.Snapshot.Threads.Count} chat(s)");
        DevicesChanged?.Invoke();
    }

    private void HandleCreated(ConnectionEnvelope envelope)
    {
        var replyTo = envelope.ReplyTo;
        var body = ConnectionMessageSerializer.DeserializeBody<DirectorChatCreatedBody>(envelope);
        if (string.IsNullOrWhiteSpace(replyTo) || body == null)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.HandleCreated: an unreadable answer from {envelope.SourceDeviceId} (replyTo='{replyTo}'); dropped");
            return;
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.HandleCreated: ok={body.Ok}, '{body.Name}' ({body.ThreadId}) in '{body.ProjectName}', error='{body.Error}', reply to {replyTo}");
        lock (_gate)
        {
            if (_creates.TryGetValue(replyTo, out var waiting))
            {
                waiting.TrySetResult(body);
                return;
            }

            // Either it overtook its waiter, or the waiter gave up; a stale one is cleared by the next.
            if (_earlyCreated.Count > 8)
            {
                _earlyCreated.Clear();
            }

            _earlyCreated[replyTo] = body;
        }
    }

    private void HandleSessionEvent(ConnectionEnvelope envelope)
    {
        var replyTo = envelope.ReplyTo;
        if (string.IsNullOrWhiteSpace(replyTo))
        {
            return;
        }

        var body = ConnectionMessageSerializer.DeserializeBody<ChatSessionEventBody>(envelope);
        if (body == null)
        {
            return;
        }

        TaskCompletionSource<ChatTranscript>? load;
        Turn? turn;
        lock (_gate)
        {
            _loads.TryGetValue(replyTo, out load);
            _turns.TryGetValue(replyTo, out turn);
        }

        if (load != null || (body.Stream != DirectorChatKinds.StreamText && body.Stream != DirectorChatKinds.StreamRaw))
        {
            AutomatonDebug.LogInfo($"DirectorChatClient.HandleSessionEvent: kind={body.Kind}, stream={body.Stream}, {body.Chunk?.Length ?? 0} chars, reply to {replyTo} - {(load != null ? "a load" : turn != null ? "a turn" : "nothing waiting")}");
        }

        if (load != null)
        {
            HandleLoadAnswer(load, body);
            return;
        }

        if (turn == null)
        {
            // Not ours: another client's turn, or a reply to something long finished.
            return;
        }

        switch (body.Stream)
        {
            case DirectorChatKinds.StreamText when body.Kind == DirectorChatKinds.KindOutput:
                HandleText(replyTo, turn, body);
                break;
            case DirectorChatKinds.StreamRaw:
                break;
            case DirectorChatKinds.StreamPermissionRequest:
                HandlePermissionRequest(envelope, replyTo, body);
                break;
            case DirectorChatKinds.StreamQuestionRequest:
                HandleQuestionRequest(envelope, replyTo, body);
                break;
            case DirectorChatKinds.StreamSession:
                HandleTurnEnd(replyTo, body);
                break;
            default:
                if (body.Kind == DirectorChatKinds.KindError)
                {
                    HandleTurnEnd(replyTo, body);
                }
                else if (body.Kind == DirectorChatKinds.KindOutput)
                {
                    HandleActivity(replyTo, body);
                }

                break;
        }
    }

    private static void HandleLoadAnswer(TaskCompletionSource<ChatTranscript> load, ChatSessionEventBody body)
    {
        if (body.Kind == DirectorChatKinds.KindError)
        {
            load.TrySetException(new InvalidOperationException(body.Chunk ?? "The device could not open that chat."));
            return;
        }

        // A conversation_get answers through the plain command reply (RemoteSessionService
        // HandleSessionInputAsync): kind=output, stream=text, the transcript JSON as plain text -
        // not base64 like a streamed turn's text. A status on the session stream is accepted too.
        var isAnswer = (body.Kind == DirectorChatKinds.KindOutput && body.Stream == DirectorChatKinds.StreamText) ||
                       (body.Kind == DirectorChatKinds.KindStatus && body.Stream == DirectorChatKinds.StreamSession);
        if (!isAnswer)
        {
            AutomatonDebug.LogInfo($"DirectorChatClient.HandleLoadAnswer: kind={body.Kind}, stream={body.Stream} is not the transcript; still waiting");
            return;
        }

        try
        {
            var transcript = JsonSerializer.Deserialize<ChatTranscript>(body.Chunk ?? "{}", ReadOptions) ?? new ChatTranscript();
            load.TrySetResult(transcript);
        }
        catch (JsonException ex)
        {
            load.TrySetException(new InvalidOperationException($"The chat came back unreadable: {ex.Message}"));
        }
    }

    /// <summary>Text pieces carry their own order (textSeq); pieces that overtook one another wait for the gap to fill.</summary>
    private void HandleText(string turnId, Turn turn, ChatSessionEventBody body)
    {
        string piece;
        try
        {
            piece = Encoding.UTF8.GetString(Convert.FromBase64String(body.Chunk ?? string.Empty));
        }
        catch (FormatException)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.HandleText: a piece of turn {turnId} was not base64; skipped");
            return;
        }

        string text;
        lock (_gate)
        {
            if (body.TextSeq < 0)
            {
                turn.Text.Append(piece);
            }
            else
            {
                turn.Pending[body.TextSeq] = piece;
                while (turn.Pending.Remove(turn.NextTextSeq, out var next))
                {
                    turn.Text.Append(next);
                    turn.NextTextSeq++;
                }
            }

            text = turn.Text.ToString();
        }

        ReplyText?.Invoke(turnId, text);
    }

    private void HandleActivity(string turnId, ChatSessionEventBody body)
    {
        ChatStreamEvent? streamEvent = null;
        try
        {
            streamEvent = JsonSerializer.Deserialize<ChatStreamEvent>(body.Chunk ?? "{}", ReadOptions);
        }
        catch (JsonException)
        {
            // Not every output stream carries a stream event; the stream's name still says what happened.
        }

        var line = StreamActivityText.Describe(streamEvent?.Kind ?? body.Stream, streamEvent?.ToolName, streamEvent?.RoleName, streamEvent?.ErrorMessage);
        Activity?.Invoke(turnId, line);
    }

    private void HandlePermissionRequest(ConnectionEnvelope envelope, string turnId, ChatSessionEventBody body)
    {
        ChatPermissionRequestBody? request;
        try
        {
            request = JsonSerializer.Deserialize<ChatPermissionRequestBody>(body.Chunk ?? "{}", ReadOptions);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.HandlePermissionRequest: unreadable: {ex.Message}");
            return;
        }

        if (request == null || string.IsNullOrWhiteSpace(request.RequestId))
        {
            return;
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.HandlePermissionRequest: '{request.Request.Permission}' for turn {turnId}");
        PromptAsked?.Invoke(new DirectorChatPrompt
        {
            DeviceId = envelope.SourceDeviceId,
            TurnRequestId = turnId,
            PromptRequestId = request.RequestId,
            Permission = request.Request
        });
    }

    private void HandleQuestionRequest(ConnectionEnvelope envelope, string turnId, ChatSessionEventBody body)
    {
        ChatQuestionRequestBody? request;
        try
        {
            request = JsonSerializer.Deserialize<ChatQuestionRequestBody>(body.Chunk ?? "{}", ReadOptions);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.HandleQuestionRequest: unreadable: {ex.Message}");
            return;
        }

        if (request == null || string.IsNullOrWhiteSpace(request.RequestId))
        {
            return;
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.HandleQuestionRequest: '{request.Request.Question}' for turn {turnId}");
        PromptAsked?.Invoke(new DirectorChatPrompt
        {
            DeviceId = envelope.SourceDeviceId,
            TurnRequestId = turnId,
            PromptRequestId = request.RequestId,
            Question = request.Request
        });
    }

    private void HandleTurnEnd(string turnId, ChatSessionEventBody body)
    {
        lock (_gate)
        {
            _turns.Remove(turnId);
        }

        if (body.Kind == DirectorChatKinds.KindError)
        {
            AutomatonDebug.LogInfo($"DirectorChatClient.HandleTurnEnd: turn {turnId} failed: {body.Chunk}");
            TurnFinished?.Invoke(turnId, null, body.Chunk ?? "The turn failed.");
            return;
        }

        ChatTranscript? transcript = null;
        try
        {
            transcript = JsonSerializer.Deserialize<ChatTranscript>(body.Chunk ?? "{}", ReadOptions);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"DirectorChatClient.HandleTurnEnd: the transcript was unreadable: {ex.Message}");
        }

        AutomatonDebug.LogInfo($"DirectorChatClient.HandleTurnEnd: turn {turnId} finished, {transcript?.Messages.Count ?? 0} message(s)");
        TurnFinished?.Invoke(turnId, transcript, null);
    }

    public void Dispose()
    {
        _client.EnvelopeReceived -= OnEnvelopeReceived;
        _client.TopologyChanged -= OnTopologyChanged;
        _client.StatusChanged -= OnStatusChanged;
        lock (_gate)
        {
            foreach (var load in _loads.Values)
            {
                load.TrySetCanceled();
            }

            _loads.Clear();
            _turns.Clear();
        }
    }
}
