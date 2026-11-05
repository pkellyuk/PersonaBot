using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using Automaton.AI.Interfaces;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Streaming;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService : IDisposable
{
    private sealed class PendingRemoteQuery
    {
        public required string RemoteDeviceId { get; init; }
        public required TaskCompletionSource<RemoteCommandResult> Completion { get; init; }
        public bool RecordInSession { get; init; }
        public Action<string>? OnChunk { get; init; }
        public Action<RemoteConversationStreamEvent>? OnStreamEvent { get; init; }
        public bool IsStreaming { get; init; }
        public List<string> StreamingChunks { get; init; } = [];
        public bool StreamingCompleted { get; set; }
        public QueryResponseLease? ResponseLease { get; set; }

        // Sequence tracking for deduplication and ordering
        public int LastReceivedSeq { get; set; } = -1;
        public HashSet<int> ProcessedSequences { get; } = [];

        // Out-of-order chunks waiting for the gap before them to be filled.
        // Keyed by sequence number; value is the decoded chunk text.
        public SortedDictionary<int, string> PendingOutOfOrderChunks { get; } = [];

        // M4 (XCHAT): raw-stream replay state. Lazily initialised when the
        // first Stream = "raw" line arrives for this query, so streams that
        // only get decoded text don't pay the allocation cost. Used by the
        // DeliverRawLineChunk -> OpenAIStreamDecoder -> LlmStreamApplier
        // pipeline that mirrors the owner's IO loop on the remote side.
        public StringBuilder? RawContentBuilder { get; set; }
        public StringBuilder? RawReasoningBuilder { get; set; }
        public Dictionary<int, StreamingToolCallBuilder>? RawToolCalls { get; set; }
        public AIResponse? RawAiResponse { get; set; }
        public LiveThinkBlockState? RawLiveThinkState { get; set; }
        public bool RawReplayFlushed { get; set; }

        // M4 (XCHAT): per-query capture of text the raw replay PATH would
        // have emitted, used only for diagnostics. The live `text` stream
        // remains the sole driver of the UI; the raw replay reconstructs
        // state but routes its deltas here so we can confirm convergence
        // without double-rendering the assistant message.
        public StringBuilder RawEmitted { get; } = new();

        // M4: raw stream uses its own TextSeq space (XCHAT §9.4) so a
        // raw line and a text chunk can never collide in the reorder
        // buffer. Same dedup / out-of-order shape as the text path.
        public int LastReceivedRawSeq { get; set; } = -1;
        public HashSet<int> RawProcessedSequences { get; } = [];
        public SortedDictionary<int, string> PendingRawOutOfOrderChunks { get; } = [];
    }

    private readonly object _lock = new();
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly IRemoteCommandHandler _remoteCommandHandler;
    private readonly IRemoteConversationService? _remoteConversationService;
    private readonly DeviceTopologyService? _deviceTopologyService;
    private readonly InboxService? _inboxService;
    private readonly Dictionary<string, RemoteDeviceSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sessionSequences = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRemoteQuery> _pendingQueries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRpc<RememberSearchResponseBody>> _pendingRememberSearches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRpc<RememberGetResponseBody>> _pendingRememberGets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRpc<ToolInvokeResponseBody>> _pendingToolInvokes = new(StringComparer.Ordinal);
    private sealed record PendingPrompt<T>(string Peer, bool Versioned, TaskCompletionSource<T> Completion)
    {
        internal bool Accepts(ConnectionEnvelope envelope, string requestId, string localId) => envelope.SourceDeviceId == Peer
            && (string.IsNullOrEmpty(envelope.TargetDeviceId) || envelope.TargetDeviceId == localId)
            && (!Versioned || envelope.TargetDeviceId == localId && envelope.ReplyTo == requestId);
    }
    private readonly Dictionary<string, PendingPrompt<bool>> _pendingPermissionResponses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingPrompt<QuestionResponse>> _pendingQuestionResponses = new(StringComparer.Ordinal);
    private sealed record ActiveInput(string Peer, CancellationTokenSource Cancellation);
    private readonly Dictionary<(string Peer, string Id), ActiveInput> _activeSessionInputCancellations = [];
    private readonly Dictionary<string, byte> _activeGenerationStateIds = new(StringComparer.Ordinal);

    /// <summary>
    /// Generations this service learned of only from the status event - a scheduled run,
    /// which does not come through its own send path. Tracked so the event's Ready removes
    /// exactly what the event added, and never a send of its own on the same chat.
    /// </summary>
    private readonly HashSet<string> _eventTrackedGenerationStateIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<InboundStateUpdate> _inboundStateUpdates = new();
    private readonly object _stateUpdateHistoryLock = new();
    private readonly List<RemoteSessionQueueSnapshotItem> _stateUpdateHistory = [];
    private int _stateUpdateProcessorActive;
    private long _treeSnapshotSequence;

    // Per-process tree session identifier. Regenerated every time this service is
    // constructed (i.e. process start) so peers can detect when our revision counter
    // has restarted from zero and force a full re-fetch.
    private readonly string _treeSessionId = Guid.NewGuid().ToString();

    // Periodic re-broadcaster as a safety net. Streaming chunks already act as an
    // implicit busy signal on the master, so this fires infrequently and only matters
    // for the case where the LLM is in a long non-streaming phase (e.g. a tool call
    // that takes minutes) and the master reconnects during that window.
    private System.Threading.Timer? _busyRebroadcastTimer;
    private static readonly TimeSpan BusyRebroadcastInterval = TimeSpan.FromSeconds(15);

    public RemoteSessionService(
        DeviceIdentityService deviceIdentityService,
        IRemoteCommandHandler remoteCommandHandler,
        IRemoteConversationService? remoteConversationService = null,
        DeviceTopologyService? deviceTopologyService = null,
        InboxService? inboxService = null)
        : this(deviceIdentityService, remoteCommandHandler, remoteConversationService, deviceTopologyService, inboxService, null)
    {
    }

    public RemoteSessionService(
        DeviceIdentityService deviceIdentityService,
        IRemoteCommandHandler remoteCommandHandler,
        IRemoteConversationService? remoteConversationService,
        DeviceTopologyService? deviceTopologyService,
        InboxService? inboxService,
        IHostedWork? workHost)
    {
        AutomatonDebug.Log("RemoteSessionService: Constructor entry");
        _deviceIdentityService = deviceIdentityService;
        Assertions.AssertNotNull(_deviceIdentityService, "deviceIdentityService");
        _remoteCommandHandler = remoteCommandHandler;
        _remoteConversationService = remoteConversationService;
        _deviceTopologyService = deviceTopologyService;
        _inboxService = inboxService;
        _workHost = workHost;
        _retention = workHost?.RemoteRetention;
        _retention?.Validate();
        _queryResponseLimits = workHost?.RemoteQueryResponses;
        _queryResponseLimits?.Validate();
        SystemEvents.OnProjectTreeChanged += OnHostedProjectTreeChanged;
        SystemEvents.OnConversationSavedDetailed += OnHostedConversationSaved;
        SystemEvents.OnConversationStreamingUpdated += OnHostedConversationStreaming;
        SystemEvents.OnConversationContextUsage += OnHostedContextUsage;
        SystemEvents.OnConversationStreamEvent += OnHostedStreamEvent;
        SystemEvents.OnConversationGenerationStatusChanged += OnHostedGenerationStatus;

        _busyRebroadcastTimer = new System.Threading.Timer(
            OnHostedBusyTick,
            state: null,
            dueTime: BusyRebroadcastInterval,
            period: BusyRebroadcastInterval);
        AutomatonDebug.Log($"[REMOTE_BUSY] Busy re-broadcast timer started: interval={BusyRebroadcastInterval.TotalSeconds}s");

        Current = this;
        AutomatonDebug.Log("RemoteSessionService: Constructor exit");
    }

    public RemoteSessionService(
        DeviceIdentityService deviceIdentityService,
        IRemoteCommandHandler remoteCommandHandler,
        IRemoteConversationService? remoteConversationService,
        DeviceTopologyService? deviceTopologyService)
        : this(
            deviceIdentityService,
            remoteCommandHandler,
            remoteConversationService,
            deviceTopologyService,
            inboxService: null)
    {
    }

    /// <summary>
    /// Process-wide accessor for the singleton RemoteSessionService. Set in the constructor
    /// so tools without DI access (e.g. RememberTool) can issue cross-device RPC.
    /// </summary>
    public static RemoteSessionService? Current { get; private set; }

    private void OnBusyRebroadcastTimerTick(object? state)
    {
        try
        {
            string[] activeIds;
            int activeCount;
            lock (_lock)
            {
                activeCount = _activeGenerationStateIds.Count;
                activeIds = _activeGenerationStateIds.Keys.ToArray();
            }

            // Always log so we can confirm the timer is alive even when idle.
            AutomatonDebug.Log($"[REMOTE_BUSY] BusyRebroadcastTick: timer fired, _activeGenerationStateIds.Count={activeCount}");

            if (activeCount == 0)
            {
                return;
            }

            var identity = _deviceIdentityService.LoadOrCreate();
            foreach (var stateId in activeIds)
            {
                var broadcastKey = ResolveConversationBroadcastKey(stateId);
                AutomatonDebug.Log($"[REMOTE_BUSY] BusyRebroadcastTick: emitting conversation_updated isProcessing=True for stateId='{stateId}' broadcastKey='{broadcastKey}'");
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.ConversationUpdated,
                    identity.DeviceId,
                    new ConversationUpdatedBody
                    {
                        StateId = broadcastKey,
                        DisplayName = ResolveConversationDisplayName(stateId),
                        LastSavedAt = DateTimeOffset.UtcNow.ToString("O"),
                        IsProcessing = true,
                        StatusText = "LLM busy"
                    }));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTE_BUSY] BusyRebroadcastTick failed: {ex.Message}\n{ex.StackTrace}");
        }
    }

    public event EventHandler? SessionsChanged;
    public event EventHandler<string>? SessionChanged;
    public event EventHandler<string>? OutboundMessageCreated;
    public event EventHandler<RemoteTreeSnapshotEnvelope>? TreeSnapshotReceived;
    public event EventHandler<RemoteConversationUpdatedEnvelope>? ConversationUpdatedReceived;
    public event EventHandler<string>? ConversationStopRequested;
    
    // Provider share events
    public event EventHandler<ProviderShareEventArgs>? ProviderShareSent;
    public event EventHandler<ProviderShareReceivedEventArgs>? ProviderShareReceived;

    // Request/Response events for GET_TREE and GET_CONVERSATION
    public event EventHandler<TreeResponseEnvelope>? TreeResponseReceived;
    public event EventHandler<ConversationResponseEnvelope>? ConversationResponseReceived;

    /// <summary>
    /// Raised when a remote device requests tool permission. The handler should
    /// show a permission dialog and call SendRemotePermissionResponse with the result.
    /// </summary>
    public event EventHandler<RemotePermissionRequestEventArgs>? RemotePermissionRequestReceived;

    /// <summary>
    /// Raised when a remote turn needs a question answered here. Without a
    /// handler the question is dropped and the far side waits out its timeout.
    /// </summary>
    public event EventHandler<RemoteQuestionRequestEventArgs>? RemoteQuestionRequestReceived;

    public IReadOnlyList<RemoteDeviceSession> Sessions
    {
        get
        {
            AutomatonDebug.Log("RemoteSessionService.Sessions: Get entry");
            lock (_lock)
            {
                var result = _sessions.Values
                    .OrderByDescending(session => session.Messages.LastOrDefault()?.TimestampUtc ?? DateTime.MinValue)
                    .Select(session => _retention == null ? session : Clone(session))
                    .ToList();
                AutomatonDebug.Log($"RemoteSessionService.Sessions: Get exit - count={result.Count}");
                return result;
            }
        }
    }

    public RemoteDeviceSession GetOrCreateSession(string remoteDeviceId, string remoteDeviceName)
    {
        AutomatonDebug.Log($"RemoteSessionService.GetOrCreateSession: Entry - remoteDeviceId={remoteDeviceId}");
        lock (_lock)
        {
            if (_sessions.TryGetValue(remoteDeviceId, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(remoteDeviceName))
                {
                    SetSessionName(existing, remoteDeviceName);
                }

                TouchSession(existing);
                var result = Clone(existing);
                AutomatonDebug.Log($"RemoteSessionService.GetOrCreateSession: Exiting - reused existing session");
                return result;
            }

            var created = EnsureSession(remoteDeviceId);
            SetSessionName(created, remoteDeviceName);
            RaiseChanged(created.SessionId);
            var result2 = Clone(created);
            AutomatonDebug.Log($"RemoteSessionService.GetOrCreateSession: Exiting - created new session");
            return result2;
        }
    }

    public RemoteDeviceSession? GetSessionByRemoteDeviceId(string remoteDeviceId)
    {
        AutomatonDebug.Log($"RemoteSessionService.GetSessionByRemoteDeviceId: Entry - remoteDeviceId={remoteDeviceId}");
        lock (_lock)
        {
            var result = _sessions.TryGetValue(remoteDeviceId, out var session) ? Clone(session) : null;
            AutomatonDebug.Log($"RemoteSessionService.GetSessionByRemoteDeviceId: Exiting - found={result != null}");
            return result;
        }
    }

    public void OpenSession(string remoteDeviceId, string remoteDeviceName)
    {
        AutomatonDebug.Log($"RemoteSessionService.OpenSession: Entry - remoteDeviceId={remoteDeviceId}, remoteDeviceName={remoteDeviceName}");
        Assertions.AssertNotNullOrEmpty(remoteDeviceId, "remoteDeviceId");
        var identity = _deviceIdentityService.LoadOrCreate();
        RemoteDeviceSession session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(remoteDeviceId, out session!))
            {
                session = EnsureSession(remoteDeviceId);
                SetSessionName(session, remoteDeviceName);
            }

            AddMessage(session, "system", $"Opening session with {remoteDeviceName}...");
        }

        RaiseChanged(session.SessionId);
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionOpen,
            identity.DeviceId,
            new SessionOpenBody { Title = $"Remote session with {remoteDeviceName}" },
            targetDeviceId: remoteDeviceId));
        AutomatonDebug.Log("RemoteSessionService.OpenSession: Exiting");
    }

    public void SendInput(string remoteDeviceId, string text)
    {
        AutomatonDebug.Log($"RemoteSessionService.SendInput: Entry - remoteDeviceId={remoteDeviceId}");
        Assertions.AssertNotNullOrEmpty(remoteDeviceId, "remoteDeviceId");
        if (string.IsNullOrWhiteSpace(text))
        {
            AutomatonDebug.Log("RemoteSessionService.SendInput: Exiting - empty text, no-op");
            return;
        }

        Assertions.AssertNotNullOrEmpty(remoteDeviceId, "remoteDeviceId");
        var identity = _deviceIdentityService.LoadOrCreate();
        RemoteDeviceSession session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(remoteDeviceId, out session!))
            {
                session = EnsureSession(remoteDeviceId);
            }

            AddMessage(session, "outgoing", text.Trim());
        }

        RaiseChanged(session.SessionId);
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionInput,
            identity.DeviceId,
            new SessionInputBody { Text = text.Trim() },
            targetDeviceId: remoteDeviceId));
        AutomatonDebug.Log("RemoteSessionService.SendInput: Exiting");
    }

    public async Task<RemoteCommandResult> QueryAsync(
        string remoteDeviceId,
        string remoteDeviceName,
        string text,
        bool recordInSession = false,
        CancellationToken cancellationToken = default)
    {
        return await QueryAsync(
            remoteDeviceId,
            remoteDeviceName,
            new SessionInputBody
            {
                Kind = SessionInputBody.KindText,
                Text = text
            },
            recordInSession,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteCommandResult> QueryAsync(
        string remoteDeviceId,
        string remoteDeviceName,
        SessionInputBody input,
        bool recordInSession = false,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"RemoteSessionService.QueryAsync: Entry - remoteDeviceId={remoteDeviceId}, recordInSession={recordInSession}");
        if (string.IsNullOrWhiteSpace(remoteDeviceId))
        {
            throw new ArgumentException("Remote device id is required.", nameof(remoteDeviceId));
        }

        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var displayText = GetDisplayText(input);
        if (string.IsNullOrWhiteSpace(displayText))
        {
            throw new ArgumentException("Query input is required.", nameof(input));
        }

        var identity = _deviceIdentityService.LoadOrCreate();

        // Local loopback: when the target is this device, handle the query directly
        // without going through the network transport.  This matches the shortcut
        // that QueryStreamingAsync already takes, and ensures that local chat
        // loading (LoadConversationTranscriptAsync) works even when no master is
        // connected (e.g. on Android in slave mode).
        if (string.Equals(remoteDeviceId, identity.DeviceId, StringComparison.Ordinal))
        {
            var loopbackResult = await HandleSessionInputAsync(input, cancellationToken).ConfigureAwait(false);
            AutomatonDebug.Log($"RemoteSessionService.QueryAsync: Exiting (loopback) - success={loopbackResult.Success}");
            return loopbackResult;
        }

        var requestId = Guid.NewGuid().ToString();
        var completion = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            CheckQueryResponseAdmission(remoteDeviceId);
            if (!_sessions.TryGetValue(remoteDeviceId, out var session))
            {
                session = EnsureSession(remoteDeviceId);
                SetSessionName(session, remoteDeviceName);
            }
            else if (!string.IsNullOrWhiteSpace(remoteDeviceName))
            {
                SetSessionName(session, remoteDeviceName);
            }

            if (recordInSession)
            {
                AddMessage(session, "outgoing", displayText);
            }

            RegisterPendingQuery(requestId, new PendingRemoteQuery
            {
                RemoteDeviceId = remoteDeviceId,
                Completion = completion,
                RecordInSession = recordInSession
            });
        }

        if (recordInSession)
        {
            if (GetSessionByRemoteDeviceId(remoteDeviceId) is { } session)
            {
                RaiseChanged(session.SessionId);
            }
            else
            {
                SessionsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        using var registration = cancellationToken.Register(() =>
        {
            PendingRemoteQuery? pending;
            lock (_lock)
            {
                if (!_pendingQueries.TryGetValue(requestId, out pending))
                {
                    return;
                }

                _pendingQueries.Remove(requestId);
                CloseQueryResponse(pending);
            }

            SendCancellationControl(identity.DeviceId, remoteDeviceId, requestId);
            pending.Completion.TrySetCanceled(cancellationToken);
        });

        var result = await SendQueryAndAwaitAsync(requestId, identity.DeviceId, remoteDeviceId, input, completion, cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"RemoteSessionService.QueryAsync: Exiting - success={result.Success}");
        return result;
    }

    /// <summary>
    /// Query with incremental text delta callbacks for streaming support.
    /// For local (loopback) queries, emits streaming events via the protocol.
    /// For remote queries, receives SessionEvent chunks via the pending query callback.
    /// </summary>
    public async Task<RemoteCommandResult> QueryStreamingAsync(
        string remoteDeviceId,
        string remoteDeviceName,
        SessionInputBody input,
        Action<string>? onTextDelta,
        Action<RemoteConversationStreamEvent>? onStreamEvent = null,
        bool recordInSession = false,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"RemoteSessionService.QueryStreamingAsync: Entry - remoteDeviceId={remoteDeviceId}");
        if (string.IsNullOrWhiteSpace(remoteDeviceId))
        {
            throw new ArgumentException("Remote device id is required.", nameof(remoteDeviceId));
        }

        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var displayText = GetDisplayText(input);
        if (string.IsNullOrWhiteSpace(displayText))
        {
            throw new ArgumentException("Query input is required.", nameof(input));
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        if (string.Equals(remoteDeviceId, identity.DeviceId, StringComparison.Ordinal))
        {
            // Local loopback - use streaming
            return await ExecuteConversationSendStreamingAsync(input, onTextDelta, onStreamEvent, null, null, null, cancellationToken).ConfigureAwait(false);
        }

        // For remote devices, use streaming via SessionEvent chunks
        return await QueryWithStreamingAsync(remoteDeviceId, remoteDeviceName, input, onTextDelta, onStreamEvent, recordInSession, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RemoteCommandResult> QueryWithStreamingAsync(
        string remoteDeviceId,
        string remoteDeviceName,
        SessionInputBody input,
        Action<string>? onTextDelta,
        Action<RemoteConversationStreamEvent>? onStreamEvent,
        bool recordInSession = false,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"RemoteSessionService.QueryWithStreamingAsync: Entry - remoteDeviceId={remoteDeviceId}");
        if (string.IsNullOrWhiteSpace(remoteDeviceId))
        {
            throw new ArgumentException("Remote device id is required.", nameof(remoteDeviceId));
        }

        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var displayText = GetDisplayText(input);
        if (string.IsNullOrWhiteSpace(displayText))
        {
            throw new ArgumentException("Query input is required.", nameof(input));
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        var requestId = Guid.NewGuid().ToString();
        var completion = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            CheckQueryResponseAdmission(remoteDeviceId);
            if (!_sessions.TryGetValue(remoteDeviceId, out var session))
            {
                session = EnsureSession(remoteDeviceId);
                SetSessionName(session, remoteDeviceName);
            }
            else if (!string.IsNullOrWhiteSpace(remoteDeviceName))
            {
                SetSessionName(session, remoteDeviceName);
            }

            if (recordInSession)
            {
                AddMessage(session, "outgoing", displayText);
            }

            RegisterPendingQuery(requestId, new PendingRemoteQuery
            {
                RemoteDeviceId = remoteDeviceId,
                Completion = completion,
                RecordInSession = recordInSession,
                OnChunk = onTextDelta,
                OnStreamEvent = onStreamEvent,
                IsStreaming = true
            });
        }

        if (recordInSession)
        {
            if (GetSessionByRemoteDeviceId(remoteDeviceId) is { } session)
            {
                RaiseChanged(session.SessionId);
            }
            else
            {
                SessionsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        using var registration = cancellationToken.Register(() =>
        {
            AutomatonDebug.LogWarning($"[SESSION_CANCEL] QueryWithStreamingAsync: local cancellation token fired - preparing session_cancel, requestId={requestId}, remoteDeviceId={remoteDeviceId}");
            PendingRemoteQuery? pending;
            lock (_lock)
            {
                if (!_pendingQueries.TryGetValue(requestId, out pending))
                {
                    AutomatonDebug.LogWarning($"[SESSION_CANCEL] QueryWithStreamingAsync: no pending query for requestId={requestId}; nothing to cancel locally (turn may have already completed)");
                    return;
                }

                _pendingQueries.Remove(requestId);
                CloseQueryResponse(pending);
            }

            AutomatonDebug.LogWarning($"[SESSION_CANCEL] QueryWithStreamingAsync: emitting session_cancel envelope, requestId={requestId}, remoteDeviceId={remoteDeviceId}");
            SendCancellationControl(identity.DeviceId, remoteDeviceId, requestId);

            AutomatonDebug.LogWarning($"[SESSION_CANCEL] QueryWithStreamingAsync: session_cancel emitted; cancelling local completion, requestId={requestId}");
            pending.Completion.TrySetCanceled(cancellationToken);
        });

        var result = await SendQueryAndAwaitAsync(requestId, identity.DeviceId, remoteDeviceId, input, completion, cancellationToken).ConfigureAwait(false);
        AutomatonDebug.Log($"RemoteSessionService.QueryWithStreamingAsync: Exiting - success={result.Success}");
        return result;
    }

    public void PublishCurrentTreeSnapshot()
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        var body = new TreeSnapshotBody
        {
            Sequence = Interlocked.Increment(ref _treeSnapshotSequence),
            Snapshot = BuildCurrentTreeSnapshot()
        };

        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.TreeSnapshot,
            identity.DeviceId,
            body));
    }

    public void SendProjectAdd(string projectId, string name, string path)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ProjectAdd,
            identity.DeviceId,
            new ProjectAddBody { ProjectId = projectId, Path = path, Name = name }));
    }

    public void SendProjectRemove(string projectId)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ProjectRemove,
            identity.DeviceId,
            new ProjectRemoveBody { ProjectId = projectId }));
    }

    public void SendProjectRename(string projectId, string newName)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ProjectRename,
            identity.DeviceId,
            new ProjectRenameBody { ProjectId = projectId, NewName = newName }));
    }

    public void SendProjectClone(string projectId, string newName)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ProjectClone,
            identity.DeviceId,
            new ProjectCloneBody { ProjectId = projectId, NewName = newName }));
    }

    public void SendThreadAdd(string projectId, string name, string? targetDeviceId = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ThreadAdd,
            identity.DeviceId,
            new ThreadAddBody { ProjectId = projectId, Name = name },
            targetDeviceId: targetDeviceId));
    }

    public void SendThreadRemove(string projectId, string threadId, string? targetDeviceId = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ThreadRemove,
            identity.DeviceId,
            new ThreadRemoveBody { ProjectId = projectId, ThreadId = threadId },
            targetDeviceId: targetDeviceId));
    }

    public void SendThreadRename(string projectId, string threadId, string newName, string? targetDeviceId = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ThreadRename,
            identity.DeviceId,
            new ThreadRenameBody { ProjectId = projectId, ThreadId = threadId, NewName = newName },
            targetDeviceId: targetDeviceId));
    }

    public void SendThreadClone(string projectId, string threadId, string newName, string? targetDeviceId = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ThreadClone,
            identity.DeviceId,
            new ThreadCloneBody { ProjectId = projectId, ThreadId = threadId, NewName = newName },
            targetDeviceId: targetDeviceId));
    }

    public void SendThreadSetAutomation(string projectId, string threadId, bool enabled, string? targetDeviceId = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ThreadSetAutomation,
            identity.DeviceId,
            new ThreadSetAutomationBody { ProjectId = projectId, ThreadId = threadId, Enabled = enabled },
            targetDeviceId: targetDeviceId));
    }

    public void SendConversationCompact(string stateId)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationCompact,
            identity.DeviceId,
            new ConversationCompactBody { StateId = stateId }));
    }

    public void SendConversationSetPermissionMode(string stateId, bool fullPermissionMode)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationSetPermissionMode,
            identity.DeviceId,
            new ConversationSetPermissionModeBody { StateId = stateId, FullPermissionMode = fullPermissionMode }));
    }

    public void SendConversationStop(string stateId)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationStop,
            identity.DeviceId,
            new ConversationStopBody { StateId = stateId }));
    }

    public void SendRemotePermissionResponse(string remoteDeviceId, string requestId, bool granted)
    {
        if (string.IsNullOrWhiteSpace(remoteDeviceId) || string.IsNullOrWhiteSpace(requestId))
        {
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionEvent,
            identity.DeviceId,
            new SessionEventBody
            {
                Kind = "permission_response",
                Stream = "permission_response",
                Chunk = JsonSerializer.Serialize(new RemotePermissionResponseBody
                {
                    RequestId = requestId,
                    Granted = granted
                })
            },
            targetDeviceId: remoteDeviceId,
            replyTo: requestId));
    }

    /// <summary>
    /// Answers a question a remote device is waiting on. Safe to call for a
    /// question that has already been answered or timed out - the far side
    /// simply finds nothing pending and drops it.
    /// </summary>
    public void SendRemoteQuestionResponse(string remoteDeviceId, string requestId, QuestionResponse response)
    {
        AutomatonDebug.Log($"[RemoteSessionService] Enter {nameof(SendRemoteQuestionResponse)} - device={remoteDeviceId}, requestId={requestId}, timedOut={response?.TimedOut}");

        if (string.IsNullOrWhiteSpace(remoteDeviceId) || string.IsNullOrWhiteSpace(requestId))
        {
            AutomatonDebug.LogWarning($"[RemoteSessionService] Exit {nameof(SendRemoteQuestionResponse)} - missing device or request id");
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionEvent,
            identity.DeviceId,
            new SessionEventBody
            {
                Kind = "question_response",
                Stream = "question_response",
                Chunk = JsonSerializer.Serialize(new RemoteQuestionResponseBody
                {
                    RequestId = requestId,
                    Response = response ?? QuestionResponse.Unanswered()
                })
            },
            targetDeviceId: remoteDeviceId,
            replyTo: requestId));

        AutomatonDebug.Log($"[RemoteSessionService] Exit {nameof(SendRemoteQuestionResponse)} - sent");
    }

    public void SendGoalAdd(string projectId, string goalId, string description, string? workingFolder, List<string>? successCriteria, List<GoalMilestoneBody>? milestones, List<string>? plan, List<GoalDownloadedDocBody>? downloadedDocs = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GoalAdd,
            identity.DeviceId,
            new GoalAddBody
            {
                ProjectId = projectId,
                GoalId = goalId,
                Description = description,
                WorkingFolder = workingFolder,
                SuccessCriteria = successCriteria ?? new(),
                Milestones = milestones ?? new(),
                Plan = plan ?? new(),
                DownloadedDocs = downloadedDocs ?? new()
            }));
    }

    public void SendGoalUpdate(string projectId, string goalId, string? description = null, string? workingFolder = null, List<string>? successCriteria = null, List<GoalMilestoneBody>? milestones = null, List<string>? plan = null, List<GoalDownloadedDocBody>? downloadedDocs = null, string? status = null)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GoalUpdate,
            identity.DeviceId,
            new GoalUpdateBody
            {
                ProjectId = projectId,
                GoalId = goalId,
                Description = description,
                WorkingFolder = workingFolder,
                SuccessCriteria = successCriteria,
                Milestones = milestones,
                Plan = plan,
                DownloadedDocs = downloadedDocs,
                Status = status
            }));
    }

    public void SendGoalDelete(string projectId, string goalId)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GoalDelete,
            identity.DeviceId,
            new GoalDeleteBody { ProjectId = projectId, GoalId = goalId }));
    }

    public void SendGoalMove(string projectId, string goalId, string newStatus)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GoalMove,
            identity.DeviceId,
            new GoalMoveBody { ProjectId = projectId, GoalId = goalId, NewStatus = newStatus }));
    }

    public void SendGoalSnapshot(string projectId, List<ProjectGoalBody> goals)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GoalSnapshot,
            identity.DeviceId,
            new GoalSnapshotBody { ProjectId = projectId, Goals = goals }));
    }

    /// <summary>
    /// Shares a provider configuration with all connected devices.
    /// Silently skips devices that already have the provider.
    /// </summary>
    public void ShareProvider(string providerKey, ProviderConfig providerConfig, string providerName)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        var envelope = ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ProviderShare,
            identity.DeviceId,
            new ProviderShareBody
            {
                ProviderKey = providerKey,
                ProviderConfig = providerConfig
            });
        
        EmitOutbound(envelope);
        
        // Fire event to notify UI that share was sent
        ProviderShareSent?.Invoke(this, new ProviderShareEventArgs
        {
            ProviderKey = providerKey,
            ProviderName = providerName,
            RecipientCount = 0 // The actual count would require knowing connected devices
        });
    }

    /// <summary>
    /// Broadcasts an inbox alert to all connected peers. The sender should already have
    /// persisted the item locally; inbound peers persist the same alert id for dedupe.
    /// </summary>
    public void BroadcastInboxAlert(InboxItem item)
    {
        if (item == null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.InboxAlert,
            identity.DeviceId,
            new InboxAlertBody { Item = item }));

        AutomatonDebug.Log($"[RemoteSessionService] BroadcastInboxAlert: id={item.Id}, title={item.Title ?? "(untitled)"}");
    }

    /// <summary>
    /// Sends a GET_TREE request to a specific remote device.
    /// The response will be received via TreeResponseReceived event.
    /// </summary>
    public void SendGetTreeRequest(string targetDeviceId, long ifRevisionGreaterThan = 0)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GetTree,
            identity.DeviceId,
            new GetTreeBody { IfRevisionGreaterThan = ifRevisionGreaterThan },
            targetDeviceId: targetDeviceId));
        AutomatonDebug.Log($"[RemoteSessionService] SendGetTreeRequest: target={targetDeviceId}, ifRevisionGreaterThan={ifRevisionGreaterThan}");
    }

    /// <summary>
    /// Sends a GET_CONVERSATION request to a specific remote device.
    /// The response will be received via ConversationResponseReceived event.
    /// </summary>
    public void SendGetConversationRequest(string targetDeviceId, string stateId, long ifRevisionGreaterThan = 0)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.GetConversation,
            identity.DeviceId,
            new GetConversationBody { StateId = stateId, IfRevisionGreaterThan = ifRevisionGreaterThan },
            targetDeviceId: targetDeviceId));
        AutomatonDebug.Log($"[RemoteSessionService] SendGetConversationRequest: target={targetDeviceId}, stateId={stateId}, ifRevisionGreaterThan={ifRevisionGreaterThan}");
    }

    /// <summary>
    /// Handles an inbound provider share message from a remote device.
    /// Imports the provider if it doesn't already exist.
    /// </summary>
    internal void HandleProviderShare(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ProviderShareBody>(envelope);
        if (body == null)
        {
            AutomatonDebug.LogWarning("[RemoteSessionService] HandleProviderShare: body is null");
            return;
        }

        if (string.IsNullOrWhiteSpace(body.ProviderKey) || body.ProviderConfig == null)
        {
            AutomatonDebug.LogWarning($"[RemoteSessionService] HandleProviderShare: discarded share from {envelope.SourceDeviceId} with key='{body.ProviderKey}' configPresent={body.ProviderConfig != null}");
            return;
        }

        var sourceDeviceId = envelope.SourceDeviceId;
        var sourceDeviceName = ResolveDeviceName(sourceDeviceId);

        AutomatonDebug.Log($"[RemoteSessionService] HandleProviderShare: provider={body.ProviderKey} from {sourceDeviceName}");

        var wasImported = false;
        var message = string.Empty;

        // Import the provider (silently skip if already exists)
        try
        {
            var configService = GetConfigService();
            if (configService == null)
            {
                message = "Config service not available";
                AutomatonDebug.LogError($"[RemoteSessionService] {message}: provider={body.ProviderKey} from {sourceDeviceName} was not imported (no ConfigService and no service provider set)");
            }
            else
            {
                var config = configService.LoadOrCreateConfig();
            
                if (config.Providers.ContainsKey(body.ProviderKey))
                {
                    message = $"Provider '{body.ProviderKey}' already exists, skipping import";
                    AutomatonDebug.Log($"[RemoteSessionService] {message}");
                }
                else
                {
                    config.Providers[body.ProviderKey] = body.ProviderConfig;
                    configService.SaveConfig(config);
                    wasImported = true;
                    message = $"Provider '{body.ProviderKey}' imported successfully";
                    AutomatonDebug.Log($"[RemoteSessionService] {message}");
                }
            }
        }
        catch (Exception ex)
        {
            message = $"Failed to import provider: {ex.Message}";
            AutomatonDebug.LogError($"[RemoteSessionService] {message}");
        }

        // Fire event to notify UI
        ProviderShareReceived?.Invoke(this, new ProviderShareReceivedEventArgs
        {
            SourceDeviceId = sourceDeviceId,
            SourceDeviceName = sourceDeviceName,
            ProviderKey = body.ProviderKey,
            ProviderName = body.ProviderConfig.DefaultModel ?? body.ProviderKey,
            WasImported = wasImported,
            Message = message
        });

        // Send result back to the sender
        SendProviderShareResult(sourceDeviceId, body.ProviderKey, wasImported, message, envelope.ReplyTo);
    }

    private void HandleInboxAlert(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<InboxAlertBody>(envelope);
        if (body?.Item == null)
        {
            AutomatonDebug.LogWarning("[RemoteSessionService] HandleInboxAlert: body/item is null");
            return;
        }

        var inboxService = _inboxService ?? new InboxService();
        StartRemoteRequest(envelope, "remote inbox alert", async token =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(body.Item.Id)
                    && await inboxService.GetAsync(body.Item.Id).ConfigureAwait(false) != null)
                {
                    AutomatonDebug.Log($"[RemoteSessionService] HandleInboxAlert: duplicate alert skipped id={body.Item.Id}");
                    return;
                }

                token.ThrowIfCancellationRequested();
                await inboxService.AddAsync(body.Item).ConfigureAwait(false);
                AutomatonDebug.Log($"[RemoteSessionService] HandleInboxAlert: stored alert id={body.Item.Id} from {envelope.SourceDeviceId}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[RemoteSessionService] HandleInboxAlert failed: {ex.Message}");
            }
        }, background: true);
    }

    private string ResolveDeviceName(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return "Unknown";
        }

        var localIdentity = _deviceIdentityService.LoadOrCreate();
        if (string.Equals(localIdentity.DeviceId, deviceId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(localIdentity.DeviceName))
        {
            return localIdentity.DeviceName;
        }

        var device = _deviceTopologyService?.Devices.FirstOrDefault(candidate =>
            string.Equals(candidate.DeviceId, deviceId, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(device?.DeviceName))
        {
            return device.DeviceName;
        }

        var session = GetSessionByRemoteDeviceId(deviceId);
        if (!string.IsNullOrWhiteSpace(session?.RemoteDeviceName))
        {
            return session.RemoteDeviceName;
        }

        return deviceId;
    }

    private void SendProviderShareResult(string targetDeviceId, string providerKey, bool success, string message, string? replyTo)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ProviderShareResult,
            identity.DeviceId,
            new ProviderShareResultBody
            {
                ProviderKey = providerKey,
                Success = success,
                Message = message,
                DeviceId = identity.DeviceId,
                DeviceName = identity.DeviceName
            },
            targetDeviceId: targetDeviceId,
            replyTo: replyTo));
    }

    private static IServiceProvider? _serviceProvider;

    public static void SetServiceProvider(IServiceProvider? provider)
    {
        _serviceProvider = provider;
    }

    /// <summary>
    /// The config store an inbound provider share is imported into. A host that does not
    /// call <see cref="SetServiceProvider"/> (the CLI) sets this instead; when it is set it
    /// wins over the static provider, so one process's import never lands in another
    /// host's config.
    /// </summary>
    public IConfigService? ConfigService { get; set; }

    private IConfigService? GetConfigService()
    {
        if (ConfigService != null)
        {
            return ConfigService;
        }

        return _serviceProvider?.GetService(typeof(IConfigService)) as IConfigService;
    }

    /// <summary>
    /// Converts a RemoteConversationStreamEvent to SessionEventBody for protocol transmission.
    /// This is only needed when sending events over the wire to a remote viewer.
    /// </summary>
    private static SessionEventBody? ConvertStreamEventToSessionEvent(RemoteConversationStreamEvent streamEvent)
    {
        if (streamEvent == null || string.IsNullOrWhiteSpace(streamEvent.Kind))
        {
            return null;
        }

        return streamEvent.Kind switch
        {
            "compaction_started" => new SessionEventBody
            {
                Kind = "output",
                Stream = "compaction_started",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "compaction_completed" => new SessionEventBody
            {
                Kind = "output",
                Stream = "compaction_completed",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "tool_call_started" => new SessionEventBody
            {
                Kind = "output",
                Stream = "tool_call_started",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "tool_call_completed" => new SessionEventBody
            {
                Kind = "output",
                Stream = "tool_call_completed",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "tool_call_failed" => new SessionEventBody
            {
                Kind = "output",
                Stream = "tool_call_failed",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "role_response" => new SessionEventBody
            {
                Kind = "output",
                Stream = "role_response",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "assistant_response_rejected" => new SessionEventBody
            {
                Kind = "output",
                Stream = "assistant_response_rejected",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "streaming_loop_aborted" => new SessionEventBody
            {
                Kind = "output",
                Stream = "streaming_loop_aborted",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "provider_retrying" => new SessionEventBody
            {
                Kind = "output",
                Stream = "provider_retrying",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            "tool_progress" => new SessionEventBody
            {
                Kind = "output",
                Stream = "tool_progress",
                Chunk = JsonSerializer.Serialize(streamEvent)
            },
            _ => null
        };
    }

    /// <summary>
    /// One spoken turn from a phone's live voice talking to a chat (XADVPS.md §0f): sent as a remote
    /// client's streamed message is, so the desk sees it run and the chat keeps it, with the reply's
    /// text handed to <paramref name="onTextDelta"/> as it streams for the voice to speak. Prompts
    /// are not offered: a spoken conversation has nowhere to show them.
    /// </summary>
    public Task<RemoteCommandResult> SendSpokenTurnAsync(
        string chatId,
        string message,
        Action<string> onTextDelta,
        CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[RemoteSessionService] SendSpokenTurnAsync: Entry - chat={chatId}, {message?.Length ?? 0} chars");
        if (string.IsNullOrWhiteSpace(chatId))
        {
            throw new ArgumentException("A chat is required.", nameof(chatId));
        }

        ArgumentNullException.ThrowIfNull(onTextDelta);
        var input = new SessionInputBody
        {
            Kind = SessionInputBody.KindConversationSendStreaming,
            StateId = chatId,
            UserMessage = message ?? string.Empty
        };
        return ExecuteConversationSendStreamingAsync(input, onTextDelta, null, null, null, null, cancellationToken);
    }

    private Task<RemoteConversationTranscript> RunRolesNowForInputAsync(
        SessionInputBody input,
        string resolvedStateId,
        string fallbackWorkingDirectory,
        Action<string>? onTextDelta,
        Action<RemoteConversationStreamEvent> onStreamEvent,
        Func<PermissionRequest, Task>? askPermission,
        Func<QuestionRequest, Task<QuestionResponse>>? askQuestion,
        CancellationToken cancellationToken)
    {
        var roles = input.RunRoles ?? new List<string>();
        AutomatonDebug.Log($"[RemoteSessionService] RunRolesNowForInputAsync: stateId={resolvedStateId}, roles={(roles.Count == 0 ? "all" : string.Join(",", roles))}");
        return _remoteConversationService!.RunRolesNowAsync(
            resolvedStateId,
            input.DisplayName ?? input.StateId ?? "Conversation",
            fallbackWorkingDirectory,
            roles,
            onTextDelta: onTextDelta,
            onStreamEvent: onStreamEvent,
            askPermission: askPermission,
            askQuestion: askQuestion,
            cancellationToken: cancellationToken);
    }

    private Task<RemoteCommandResult> ExecuteConversationSendStreamingAsync(
        SessionInputBody input, Action<string>? onTextDelta, Action<RemoteConversationStreamEvent>? onStreamEvent,
        Func<PermissionRequest, Task>? askPermission, Func<QuestionRequest, Task<QuestionResponse>>? askQuestion,
        RawStreamRecorder? rawStreamRecorder, CancellationToken cancellationToken) =>
        ExecuteConversationSendWithInteractionsAsync(input, onTextDelta, onStreamEvent, askPermission, askQuestion, rawStreamRecorder, cancellationToken);

    private async Task<RemoteCommandResult> ExecuteConversationSendWithInteractionsAsync(
        SessionInputBody input,
        Action<string>? onTextDelta,
        Action<RemoteConversationStreamEvent>? onStreamEvent,
        Func<PermissionRequest, Task>? askPermission,
        Func<QuestionRequest, Task<QuestionResponse>>? askQuestion,
        RawStreamRecorder? rawStreamRecorder,
        CancellationToken cancellationToken,
        RemoteConversationInteractions? interactions = null)
    {
        if (_remoteConversationService == null)
        {
            return new RemoteCommandResult
            {
                Success = false,
                Output = "Remote conversation service is not available on this device."
            };
        }

        if (input.PromptProtocolVersion != null &&
            (input.PromptProtocolVersion != 1 || _remoteConversationService is not IRemoteConversationInteractions || interactions == null))
            return new RemoteCommandResult { Success = false, Output = "This owner cannot provide the requested cancellable prompt protocol." };

        var resolvedStateId = ResolveConversationStateId(input.StateId);
        if (string.IsNullOrWhiteSpace(resolvedStateId))
        {
            return new RemoteCommandResult { Success = false, Output = "Conversation state id is required." };
        }

        // Attachments alone are a valid turn: a pasted screenshot with no typed text. A request to
        // run roles has no message at all.
        if (input.AttachmentProtocolVersion != null)
        {
            try
            {
                if (input.AttachmentProtocolVersion != 1) throw new ArgumentException("Unsupported attachment protocol version.");
                if (input.SelectedProviderKey != null || input.SelectedModelId != null)
                    throw new ArgumentException("Configure the peer model separately before an attachment send.");
                var saved = await new ConversationPersistenceService(resolvedStateId).LoadStateAsync().ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Save or initialize the peer chat before sending attachments.");
                var model = TryResolveConversationModel(saved);
                RemoteAttachmentPolicy.Validate(input.Attachments, RemoteAttachmentPolicy.Capabilities(model?.ProviderConfig.Type));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            { return new RemoteCommandResult { Success = false, Output = ex.Message }; }
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (input.RunRoles == null && string.IsNullOrWhiteSpace(input.UserMessage) && (input.Attachments == null || input.Attachments.Count == 0))
        {
            return new RemoteCommandResult { Success = false, Output = "Conversation message is required." };
        }

        AutomatonDebug.Log($"[REMOTE_BUSY_START] ExecuteConversationSendStreamingAsync: ENTRY stateId='{input.StateId}' resolvedStateId='{resolvedStateId}' displayName='{input.DisplayName}' userMessageLen={input.UserMessage?.Length ?? 0}");
        AutomatonDebug.Log($"[REMOTE_BUSY] ExecuteConversationSendStreamingAsync site=SEND_STREAMING_ENTER raising True/LLM busy for stateId='{resolvedStateId}'");
        SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(
            resolvedStateId,
            true,
            "LLM busy"));

        lock (_lock)
        {
            _activeGenerationStateIds[resolvedStateId] = 0;
        }

        var sendEnterTimestamp = DateTimeOffset.UtcNow;
        try
        {
            // The send carries the sender's current settings, newer than anything held mid-turn.
            var sendSettings = ConversationSettingsChange.FromInput(input);
            ConversationSettingsDuringTurn.Supersede(resolvedStateId, sendSettings);
            var configureResult = await ApplyConversationSettingsAsync(
                sendSettings,
                resolvedStateId,
                input.FallbackWorkingDirectory ?? string.Empty).ConfigureAwait(false);
            if (!configureResult.Success)
            {
                AutomatonDebug.LogWarning($"[REMOTE_BUSY_START] ExecuteConversationSendStreamingAsync: ApplyConversationSettingsAsync FAILED, returning early - this will fire premature False/Ready! stateId='{resolvedStateId}' reason='{configureResult.Output}'");
                return configureResult;
            }

            // Use streaming - OnTextDelta fires incrementally as text is generated
            var fallbackWorkingDirectory = ResolveConversationWorkingDirectory(
                resolvedStateId,
                input.FallbackWorkingDirectory ?? string.Empty);
            void EmitStreamEvent(RemoteConversationStreamEvent streamEvent)
            {
                SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(resolvedStateId, streamEvent));
                onStreamEvent?.Invoke(streamEvent);
            }

            // "Run roles now": the same streaming request, carrying the roles to run instead of a
            // user message, so the chat shows it busy, streams the feedback and can be stopped
            // exactly as for a turn.
            var transcript = input.RunRoles != null
                ? await RunRolesNowForInputAsync(input, resolvedStateId, fallbackWorkingDirectory, onTextDelta, EmitStreamEvent, askPermission, askQuestion, cancellationToken).ConfigureAwait(false)
                : input.PromptProtocolVersion == 1
                ? await ((IRemoteConversationInteractions)_remoteConversationService).SendMessageWithCancellableInteractionsAsync(
                    resolvedStateId, input.DisplayName ?? input.StateId ?? "Conversation", fallbackWorkingDirectory, input.UserMessage ?? string.Empty,
                    interactions!, onTextDelta, EmitStreamEvent, rawStreamRecorder: rawStreamRecorder, attachments: input.Attachments,
                    cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _remoteConversationService.SendMessageWithStreamingAsync(
                    resolvedStateId,
                    input.DisplayName ?? input.StateId ?? "Conversation",
                    fallbackWorkingDirectory,
                    input.UserMessage ?? string.Empty,
                    onTextDelta: onTextDelta,
                    onStreamEvent: EmitStreamEvent,
                    askPermission: askPermission,
                    askQuestion: askQuestion,
                    rawStreamRecorder: rawStreamRecorder,
                    attachments: input.Attachments,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return new RemoteCommandResult
            {
                Success = true,
                Output = System.Text.Json.JsonSerializer.Serialize(transcript)
            };
        }
        finally
        {
            var elapsed = DateTimeOffset.UtcNow - sendEnterTimestamp;
            lock (_lock)
            {
                _activeGenerationStateIds.Remove(resolvedStateId);
            }

            AutomatonDebug.Log($"[REMOTE_BUSY_START] ExecuteConversationSendStreamingAsync: EXIT stateId='{resolvedStateId}' elapsedMs={elapsed.TotalMilliseconds:F0}");
            AutomatonDebug.Log($"[REMOTE_BUSY] ExecuteConversationSendStreamingAsync site=SEND_STREAMING_FINALLY raising False/Ready for stateId='{resolvedStateId}' after elapsedMs={elapsed.TotalMilliseconds:F0}");
            SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(
                resolvedStateId,
                false,
                "Ready"));
        }
    }

    /// <summary>
    /// Asks the device driving this conversation to answer a question, and waits.
    ///
    /// Bounded by <see cref="QuestionRequest.AnswerTimeout"/>: the far side may be
    /// a phone in a pocket, and a turn that waits forever on it looks exactly like
    /// a crash from every other surface.
    /// </summary>
    private async Task<QuestionResponse> RequestQuestionFromRemoteAsync(
        string remoteDeviceId, string sessionRequestId, QuestionRequest request,
        CancellationToken cancellationToken, int? protocolVersion = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var requestId = Guid.NewGuid().ToString();
        var completion = new TaskCompletionSource<QuestionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _pendingQuestionResponses[requestId] = new(remoteDeviceId, protocolVersion == 1, completion);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(QuestionRequest.AnswerTimeout);
        try
        {
            EmitPrompt(remoteDeviceId, sessionRequestId, "question_request",
                JsonSerializer.Serialize(new RemoteQuestionRequestBody { RequestId = requestId, Request = request }));
            var response = await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return QuestionResponse.Unanswered();
        }
        finally
        {
            lock (_lock) _pendingQuestionResponses.Remove(requestId);
            if (protocolVersion == 1) EmitPromptClosed(remoteDeviceId, sessionRequestId, requestId, "question");
        }
    }

    private async Task RequestPermissionFromRemoteAsync(
        string remoteDeviceId, string sessionRequestId, PermissionRequest request,
        CancellationToken cancellationToken, int? protocolVersion = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var requestId = Guid.NewGuid().ToString();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _pendingPermissionResponses[requestId] = new(remoteDeviceId, protocolVersion == 1, completion);
        try
        {
            EmitPrompt(remoteDeviceId, sessionRequestId, "permission_request",
                JsonSerializer.Serialize(new RemotePermissionRequestBody { RequestId = requestId, Request = request }));
            var granted = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!granted) throw new UnauthorizedAccessException($"Permission denied for {request.Permission}");
        }
        finally
        {
            lock (_lock) _pendingPermissionResponses.Remove(requestId);
            if (protocolVersion == 1) EmitPromptClosed(remoteDeviceId, sessionRequestId, requestId, "permission");
        }
    }

    private void EmitPrompt(string peer, string parent, string stream, string chunk) =>
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionEvent,
            _deviceIdentityService.LoadOrCreate().DeviceId,
            new SessionEventBody { Kind = stream, Stream = stream, Chunk = chunk, Seq = NextSequence(peer) },
            targetDeviceId: peer, replyTo: parent));

    private void EmitPromptClosed(string peer, string parent, string requestId, string kind)
    {
        try { EmitPrompt(peer, parent, "prompt_closed", JsonSerializer.Serialize(new RemotePromptClosedBody { RequestId = requestId, PromptKind = kind })); }
        catch (Exception ex) { AutomatonDebug.LogWarning("Could not deliver remote prompt closure: " + ex.Message); }
    }

    private Task<RemoteCommandResult> ExecuteConversationGetAsync(SessionInputBody input)
    {
        var resolvedStateId = ResolveConversationStateId(input.StateId);
        if (string.IsNullOrWhiteSpace(resolvedStateId))
        {
            return Task.FromResult(new RemoteCommandResult { Success = false, Output = "Conversation state id is required." });
        }

        var persistence = new ConversationPersistenceService(resolvedStateId);
        return BuildTranscriptResultAsync(
            persistence,
            resolvedStateId,
            input.DisplayName ?? input.StateId ?? "Conversation",
            maxMessages: input.MaxMessages);
    }

    private async Task<RemoteCommandResult> ExecuteConversationSendAsync(SessionInputBody input, CancellationToken cancellationToken)
    {
        if (input.PromptProtocolVersion != null)
            return new RemoteCommandResult { Success = false, Output = "Cancellable prompts require the streaming conversation protocol." };
        if (input.AttachmentProtocolVersion != null)
            return new RemoteCommandResult { Success = false, Output = "Bounded attachment sends require the streaming conversation protocol." };
        if (_remoteConversationService == null)
        {
            return new RemoteCommandResult
            {
                Success = false,
                Output = "Remote conversation service is not available on this device."
            };
        }

        var resolvedStateId = ResolveConversationStateId(input.StateId);
        if (string.IsNullOrWhiteSpace(resolvedStateId))
        {
            return new RemoteCommandResult { Success = false, Output = "Conversation state id is required." };
        }

        if (string.IsNullOrWhiteSpace(input.UserMessage))
        {
            return new RemoteCommandResult { Success = false, Output = "Conversation message is required." };
        }

        AutomatonDebug.Log($"[REMOTE_BUSY_START] ExecuteConversationSendAsync: ENTRY stateId='{input.StateId}' resolvedStateId='{resolvedStateId}' displayName='{input.DisplayName}' userMessageLen={input.UserMessage?.Length ?? 0}");
        AutomatonDebug.Log($"[REMOTE_BUSY] ExecuteConversationSendAsync site=SEND_ENTER raising True/LLM busy for stateId='{resolvedStateId}'");
        SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(
            resolvedStateId,
            true,
            "LLM busy"));

        lock (_lock)
        {
            _activeGenerationStateIds[resolvedStateId] = 0;
        }

        var sendEnterTimestamp = DateTimeOffset.UtcNow;
        try
        {
            // The send carries the sender's current settings, newer than anything held mid-turn.
            var sendSettings = ConversationSettingsChange.FromInput(input);
            ConversationSettingsDuringTurn.Supersede(resolvedStateId, sendSettings);
            var configureResult = await ApplyConversationSettingsAsync(
                sendSettings,
                resolvedStateId,
                input.FallbackWorkingDirectory ?? string.Empty).ConfigureAwait(false);
            if (!configureResult.Success)
            {
                AutomatonDebug.LogWarning($"[REMOTE_BUSY_START] ExecuteConversationSendAsync: ApplyConversationSettingsAsync FAILED, returning early - this will fire premature False/Ready! stateId='{resolvedStateId}' reason='{configureResult.Output}'");
                return configureResult;
            }

            var fallbackWorkingDirectory = ResolveConversationWorkingDirectory(
                resolvedStateId,
                input.FallbackWorkingDirectory ?? string.Empty);
            var transcript = await _remoteConversationService.SendMessageAsync(
                resolvedStateId,
                input.DisplayName ?? input.StateId ?? "Conversation",
                fallbackWorkingDirectory,
                input.UserMessage,
                cancellationToken).ConfigureAwait(false);

            return new RemoteCommandResult
            {
                Success = true,
                Output = System.Text.Json.JsonSerializer.Serialize(transcript)
            };
        }
        finally
        {
            var elapsed = DateTimeOffset.UtcNow - sendEnterTimestamp;
            lock (_lock)
            {
                _activeGenerationStateIds.Remove(resolvedStateId);
            }

            AutomatonDebug.Log($"[REMOTE_BUSY_START] ExecuteConversationSendAsync: EXIT stateId='{resolvedStateId}' elapsedMs={elapsed.TotalMilliseconds:F0}");
            AutomatonDebug.Log($"[REMOTE_BUSY] ExecuteConversationSendAsync site=SEND_FINALLY raising False/Ready for stateId='{resolvedStateId}' after elapsedMs={elapsed.TotalMilliseconds:F0}");
            SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(
                resolvedStateId,
                false,
                "Ready"));
        }
    }

    private RemoteCommandResult ExecuteConversationClear(SessionInputBody input)
    {
        if (_remoteConversationService == null)
        {
            return new RemoteCommandResult
            {
                Success = false,
                Output = "Remote conversation service is not available on this device."
            };
        }

        var resolvedStateId = ResolveConversationStateId(input.StateId);
        if (string.IsNullOrWhiteSpace(resolvedStateId))
        {
            return new RemoteCommandResult { Success = false, Output = "Conversation state id is required." };
        }

        _remoteConversationService.ClearConversation(resolvedStateId);
        return new RemoteCommandResult { Success = true, Output = "Conversation cleared." };
    }

    private async Task<RemoteCommandResult> ExecuteConversationConfigureAsync(SessionInputBody input)
    {
        var resolvedStateId = ResolveConversationStateId(input.StateId);
        if (string.IsNullOrWhiteSpace(resolvedStateId))
        {
            return new RemoteCommandResult { Success = false, Output = "Conversation state id is required." };
        }

        AutomatonDebug.Log($"RemoteSessionService.ExecuteConversationConfigureAsync: Entry - stateId='{resolvedStateId}'");
        var change = ConversationSettingsChange.FromInput(input);
        var fallbackWorkingDirectory = input.FallbackWorkingDirectory ?? string.Empty;
        var persistence = new ConversationPersistenceService(resolvedStateId);

        // A turn keeps the whole state in memory and saves it when it ends, so a change written
        // now would be overwritten by that save, and refusing it loses it just the same: the
        // desktop does not retry. The change is held for the turn to save instead.
        using (var settingsLease = ConversationExecutionGate.TryEnter(resolvedStateId))
        {
            if (settingsLease == null)
            {
                if (ConversationSettingsDuringTurn.Hold(resolvedStateId, change))
                {
                    StartHeldSettingsWriter(resolvedStateId, fallbackWorkingDirectory);
                }

                AutomatonDebug.Log($"RemoteSessionService.ExecuteConversationConfigureAsync: Exit - stateId='{resolvedStateId}' is mid-turn; held {change} for the turn to save");
                return await BuildTranscriptResultAsync(
                    persistence,
                    resolvedStateId,
                    input.DisplayName ?? input.StateId ?? "Conversation").ConfigureAwait(false);
            }

            // Anything still held is older than this request and goes underneath it.
            var held = ConversationSettingsDuringTurn.Take(resolvedStateId);
            var toApply = held == null ? change : held.OverlaidWith(change);
            var result = await ApplyConversationSettingsAsync(
                toApply,
                resolvedStateId,
                fallbackWorkingDirectory).ConfigureAwait(false);
            if (!result.Success)
            {
                if (held != null && ConversationSettingsDuringTurn.Restore(resolvedStateId, held))
                {
                    StartHeldSettingsWriter(resolvedStateId, fallbackWorkingDirectory);
                }

                AutomatonDebug.LogWarning($"RemoteSessionService.ExecuteConversationConfigureAsync: Exit - stateId='{resolvedStateId}' save failed: {result.Output}");
                return result;
            }
        }

        AutomatonDebug.Log($"RemoteSessionService.ExecuteConversationConfigureAsync: Exit - stateId='{resolvedStateId}' applied {change}");
        return await BuildTranscriptResultAsync(
            persistence,
            resolvedStateId,
            input.DisplayName ?? input.StateId ?? "Conversation").ConfigureAwait(false);
    }

    private static void StartHeldSettingsWriter(string stateId, string fallbackWorkingDirectory)
    {
        AutomatonDebug.Log($"RemoteSessionService.StartHeldSettingsWriter: stateId='{stateId}'");
        _ = Task.Run(async () =>
        {
            try
            {
                await WriteHeldSettingsWhenFreeAsync(stateId, fallbackWorkingDirectory).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"RemoteSessionService.StartHeldSettingsWriter: stateId='{stateId}' writer failed: {ex}");
            }
        });
    }

    /// <summary>
    /// Writes a chat's held settings once nothing owns the chat. Normally the turn that was running
    /// has already saved them and there is nothing left; this covers a turn that ended without its
    /// final save and anything else that held the gate (a scheduled run, a CLI workspace action).
    /// It waits as long as the chat stays busy, because the change is the user's and must land.
    /// </summary>
    private static async Task WriteHeldSettingsWhenFreeAsync(string stateId, string fallbackWorkingDirectory)
    {
        AutomatonDebug.Log($"RemoteSessionService.WriteHeldSettingsWhenFreeAsync: Entry - stateId='{stateId}' waiting for the chat to be free");
        if (string.IsNullOrWhiteSpace(stateId))
        {
            AutomatonDebug.LogWarning("RemoteSessionService.WriteHeldSettingsWhenFreeAsync: Exit - no state id");
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            ConversationSettingsChange? change;
            RemoteCommandResult result;
            using (await ConversationExecutionGate.EnterAsync(stateId, CancellationToken.None).ConfigureAwait(false))
            {
                change = ConversationSettingsDuringTurn.TakeAsWriter(stateId);
                if (change == null)
                {
                    AutomatonDebug.Log($"RemoteSessionService.WriteHeldSettingsWhenFreeAsync: Exit - stateId='{stateId}' nothing left to write");
                    return;
                }

                try
                {
                    result = await ApplyConversationSettingsAsync(change, stateId, fallbackWorkingDirectory ?? string.Empty).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = new RemoteCommandResult { Success = false, Output = ex.Message };
                }
            }

            if (result.Success)
            {
                AutomatonDebug.Log($"RemoteSessionService.WriteHeldSettingsWhenFreeAsync: Exit - stateId='{stateId}' wrote {change} on attempt {attempt}");
                return;
            }

            // Never dropped: it goes back and is written again once the chat is next free.
            AutomatonDebug.LogWarning($"RemoteSessionService.WriteHeldSettingsWhenFreeAsync: stateId='{stateId}' attempt {attempt} could not write {change}: {result.Output}; holding it again");
            if (!ConversationSettingsDuringTurn.Restore(stateId, change))
            {
                AutomatonDebug.Log($"RemoteSessionService.WriteHeldSettingsWhenFreeAsync: Exit - stateId='{stateId}' another writer took over");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt))).ConfigureAwait(false);
        }
    }

    private async Task<RemoteCommandResult> BuildTranscriptResultAsync(
        ConversationPersistenceService persistence,
        string stateId,
        string displayName,
        int? maxMessages = null)
    {
        var state = await persistence.LoadStateAsync().ConfigureAwait(false);
        if (state == null)
        {
            return new RemoteCommandResult
            {
                Success = false,
                Output = $"No saved conversation found for {displayName}."
            };
        }

        var allMessages = state.Messages ?? [];
        var totalCount = allMessages.Count;
        var truncated = maxMessages.HasValue && maxMessages.Value > 0 && totalCount > maxMessages.Value;

        var messagesToSend = truncated
            ? allMessages.Skip(totalCount - maxMessages!.Value)
            : allMessages;

        // Attachments are the part of a transcript most likely to go missing
        // silently: they are loaded from a separate column, resolved against a
        // separate store, and dropped rather than errored when either is absent.
        // Counting them next to the state they came from is what distinguishes
        // "wrong conversation" from "attachments lost on the way".
        AutomatonDebug.Log(
            $"[Transcript] stateId={stateId} messages={totalCount} sending={messagesToSend.Count()} " +
            $"withAttachments={allMessages.Count(m => m.Attachments.Count > 0)} " +
            $"attachments={allMessages.Sum(m => m.Attachments.Count)}");

        // Overlay live generation status onto the persisted snapshot. The transcript
        // is loaded from disk and the file's IsProcessing/StatusText typically reflect
        // a save point, not the running state. A remote peer rebuilding its view from
        // this transcript needs the live value so the spinner survives master restarts
        // and similar fresh-fetch scenarios.
        bool liveIsActive;
        lock (_lock)
        {
            liveIsActive = _activeGenerationStateIds.ContainsKey(stateId);
        }
        var effectiveIsProcessing = liveIsActive || state.IsProcessing;
        var effectiveStatusText = liveIsActive
            ? (string.IsNullOrWhiteSpace(state.StatusText) ? "LLM busy" : state.StatusText)
            : state.StatusText;
        AutomatonDebug.Log($"[REMOTE_BUSY] BuildTranscriptResultAsync: stateId='{stateId}' persisted.IsProcessing={state.IsProcessing} liveIsActive={liveIsActive} -> effectiveIsProcessing={effectiveIsProcessing} effectiveStatusText='{effectiveStatusText}'");

        var resolvedModel = TryResolveConversationModel(state);

        var transcript = new RemoteConversationTranscript
        {
            DisplayName = displayName,
            Revision = state.Revision,
            AttachmentCapabilities = _remoteConversationService == null ? null : RemoteAttachmentPolicy.Capabilities(resolvedModel?.ProviderConfig.Type),
            PromptProtocolVersion = _remoteConversationService is IRemoteConversationInteractions ? 1 : null,
            StateId = stateId,
            SessionId = state.SessionId,
            Directory = state.Directory,
            Worktree = state.Worktree,
            LastSavedAt = state.LastSavedAt.ToString("O"),
            UseRolesEnabled = state.UseRolesEnabled,
            ShowThinkingEnabled = state.ShowThinkingEnabled,
            ShowToolCallsEnabled = state.ShowToolCallsEnabled,
            CollapseThinkingEnabled = state.CollapseThinkingEnabled,
            CollapseToolCallsEnabled = state.CollapseToolCallsEnabled,
            SelectedProviderKey = state.SelectedProviderKey,
            SelectedModelId = state.SelectedModelId,
            ResolvedProviderKey = resolvedModel?.ProviderKey,
            ResolvedModelId = resolvedModel?.ModelId,
            ResolvedBaseUrl = resolvedModel?.BaseUrl,
            ModelSubstitutionReason = resolvedModel?.SubstitutionReason,
            ReasoningEffort = state.ReasoningEffort,
            Verbosity = state.Verbosity,
            TaskList = Automaton.Core.Services.TaskLists.ChatTaskListStore.ReadSafely(state.SessionId),
            IsProcessing = effectiveIsProcessing,
            StatusText = effectiveStatusText,
            ContextUsage = RemoteConversationTranscript.BuildContextUsage(state.Messages ?? [], state.CompressionSettings),
            AvailableModels = BuildRemoteModelOptions(),
            HasMore = truncated,
            TotalMessageCount = totalCount,
            Messages = messagesToSend
                .Where(message => message != null)
                .Select(message => new RemoteConversationTranscriptMessage
                {
                    Id = message.Id ?? string.Empty,
                    Role = message.Role ?? string.Empty,
                    Content = message.Content ?? string.Empty,
                    Parts = message.Parts ?? [],
                    // Metadata only; the bytes stay in the attachment store.
                    Attachments = RemoteConversationTranscriptMessage.Describe(message.Attachments)
                })
                .ToList()
        };

        var heldSettings = ConversationSettingsDuringTurn.Peek(stateId);
        if (heldSettings != null)
        {
            AutomatonDebug.Log($"[Transcript] stateId={stateId} showing settings held for the running turn: {heldSettings}");
            heldSettings.OverlayOn(transcript);
        }

        return new RemoteCommandResult
        {
            Success = true,
            Output = System.Text.Json.JsonSerializer.Serialize(transcript)
        };
    }

    private static List<RemoteConversationModelOption> BuildRemoteModelOptions()
    {
        try
        {
            var config = new ConfigService().LoadOrCreateConfig();
            return BuildRemoteModelOptions(config);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"RemoteSessionService.BuildRemoteModelOptions: failed to load config - {ex.Message}");
            return [];
        }
    }

    private static List<RemoteConversationModelOption> BuildRemoteModelOptions(AppConfig config)
    {
        if (config?.Providers == null || !config.Providers.Values.Any(provider => provider.Enabled))
        {
            return [];
        }

        return ConversationModelResolver.BuildModelOptions(config);
    }

    /// <summary>
    /// Resolves what this device would actually run the conversation on, so a
    /// transcript fetched without sending anything still reports the truth
    /// rather than only echoing the client's request back at it.
    /// </summary>
    private static ConversationModelResolution? TryResolveConversationModel(ConversationState state)
    {
        if (state == null)
        {
            return null;
        }

        try
        {
            var config = new ConfigService().LoadOrCreateConfig();
            return ConversationModelResolver.Resolve(config, state.SelectedProviderKey, state.SelectedModelId);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"RemoteSessionService.TryResolveConversationModel: failed to resolve - {ex.Message}");
            return null;
        }
    }

    private static string? ResolveConversationStateId(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return null;
        }

        var trimmed = conversationId.Trim();

        // Handle special desktop/default identifiers
        if (string.Equals(trimmed, "workspace", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "desktop", StringComparison.OrdinalIgnoreCase))
        {
            return "desktop_default";
        }

        var db = ConfigDatabase.Instance;

        // If the value is already a valid ConversationState.Id, return it directly
        var existingState = db.Query(
                "SELECT Id FROM ConversationState WHERE Id = @Id LIMIT 1",
                new Microsoft.Data.Sqlite.SqliteParameter("@Id", trimmed))
            .FirstOrDefault();
        if (existingState?["Id"] is string existingId && !string.IsNullOrWhiteSpace(existingId))
        {
            return existingId;
        }

        // If the value is a valid Thread.Id, resolve to the thread's StateFilePath
        var thread = db.Query(@"
                SELECT StateFilePath
                FROM Threads
                WHERE Id = @Id OR Name = @Id
                ORDER BY LastModifiedAt DESC
                LIMIT 1",
                new Microsoft.Data.Sqlite.SqliteParameter("@Id", trimmed))
            .FirstOrDefault();

        if (thread?["StateFilePath"] is string stateFilePath && !string.IsNullOrWhiteSpace(stateFilePath))
        {
            return stateFilePath;
        }

        return null;
    }

    private static string GetDisplayText(SessionInputBody input)
    {
        return input.Kind switch
        {
            SessionInputBody.KindConversationGet => $"conversation:get {input.DisplayName ?? input.StateId}",
            SessionInputBody.KindConversationSend => DescribeUserMessage(input),
            SessionInputBody.KindConversationSendStreaming => DescribeUserMessage(input),
            SessionInputBody.KindConversationConfigure => $"conversation:configure {input.DisplayName ?? input.StateId}",
            SessionInputBody.KindConversationClear => $"conversation:clear {input.DisplayName ?? input.StateId}",
            SessionInputBody.KindAttachmentGet => $"attachment:get {input.AttachmentId}",
            SessionInputBody.KindConversationSuggestReply => $"conversation:suggest-reply {input.DisplayName ?? input.StateId}",
            _ => input.Text?.Trim() ?? string.Empty
        };
    }

    /// <summary>
    /// Session-log text for an outgoing user message. An attachment-only turn has no
    /// text of its own, and logging it as an empty line loses the fact that anything
    /// was sent at all.
    /// </summary>
    private static string DescribeUserMessage(SessionInputBody input)
    {
        var text = input.UserMessage?.Trim() ?? string.Empty;
        var count = input.Attachments?.Count ?? 0;
        if (count == 0)
        {
            return text;
        }

        var names = string.Join(", ", input.Attachments!.Select(attachment => attachment.FileName));
        var suffix = $"[{count} attachment{(count == 1 ? "" : "s")}: {names}]";
        return string.IsNullOrEmpty(text) ? suffix : $"{text} {suffix}";
    }

    public void HandleInboundEnvelope(ConnectionEnvelope envelope)
        => RunHostCallback("remote inbound " + envelope?.Type, () => HandleInboundEnvelopeCore(envelope!));

    private void HandleInboundEnvelopeCore(ConnectionEnvelope envelope)
    {
        if (envelope == null) return;
        if (_retention != null && (string.IsNullOrWhiteSpace(envelope.SourceDeviceId) || envelope.SourceDeviceId.Length > 128 ||
            string.IsNullOrWhiteSpace(envelope.Id) || envelope.Id.Length > 128))
        { FailInboundPeer(envelope.SourceDeviceId, "Remote envelope identity exceeds the host retention limits."); return; }
        AutomatonDebug.Log($"[INBOUNDMESSAGE][{Environment.MachineName}] RemoteSessionService.HandleInboundEnvelope: Entry - type={envelope?.Type}, id={envelope?.Id} target={envelope?.TargetDeviceId} source={envelope?.SourceDeviceId}");
        switch (envelope?.Type)
        {
            case ConnectionMessageTypes.TreeSnapshot:
            case ConnectionMessageTypes.ConversationUpdated:
                EnqueueStateUpdate(envelope);
                break;
            case ConnectionMessageTypes.SessionOpen:
                HandleSessionOpen(envelope);
                break;
            case ConnectionMessageTypes.SessionOpened:
                HandleSessionOpened(envelope);
                break;
            case ConnectionMessageTypes.SessionInput:
                StartRemoteRequest(envelope, "remote session input", token => HandleSessionInput(envelope, token), background: _workHost != null);
                break;
            case ConnectionMessageTypes.SessionEvent:
                HandleSessionEventCore(envelope);
                break;
            case ConnectionMessageTypes.SessionCancel:
                HandleSessionCancel(envelope);
                break;
            case ConnectionMessageTypes.ProjectAdd:
                HandleProjectAdd(envelope);
                break;
            case ConnectionMessageTypes.ProjectRemove:
                HandleProjectRemove(envelope);
                break;
            case ConnectionMessageTypes.ProjectRename:
                HandleProjectRename(envelope);
                break;
            case ConnectionMessageTypes.ProjectClone:
                HandleProjectClone(envelope);
                break;
            case ConnectionMessageTypes.ThreadAdd:
                HandleThreadAdd(envelope);
                break;
            case ConnectionMessageTypes.ThreadRemove:
                HandleThreadRemove(envelope);
                break;
            case ConnectionMessageTypes.ThreadRename:
                HandleThreadRename(envelope);
                break;
            case ConnectionMessageTypes.ThreadClone:
                HandleThreadClone(envelope);
                break;
            case ConnectionMessageTypes.ThreadSetAutomation:
                HandleThreadSetAutomation(envelope);
                break;
            case ConnectionMessageTypes.ConversationCompact:
                HandleConversationCompact(envelope);
                break;
            case ConnectionMessageTypes.ConversationSetPermissionMode:
                StartRemoteRequest(envelope, "remote permission mode", token => HandleConversationSetPermissionMode(envelope, token));
                break;
            case ConnectionMessageTypes.ConversationStop:
                HandleConversationStop(envelope);
                break;
            case ConnectionMessageTypes.GoalAdd:
                HandleGoalAdd(envelope);
                break;
            case ConnectionMessageTypes.GoalUpdate:
                HandleGoalUpdate(envelope);
                break;
            case ConnectionMessageTypes.GoalDelete:
                HandleGoalDelete(envelope);
                break;
            case ConnectionMessageTypes.GoalMove:
                HandleGoalMove(envelope);
                break;
            case ConnectionMessageTypes.GoalSnapshot:
                HandleGoalSnapshot(envelope);
                break;
            case ConnectionMessageTypes.ProviderShare:
                HandleProviderShare(envelope);
                break;
            case ConnectionMessageTypes.InboxAlert:
                HandleInboxAlert(envelope);
                break;
            case ConnectionMessageTypes.GetTree:
                HandleGetTree(envelope);
                break;
            case ConnectionMessageTypes.TreeResponse:
                // tree_response is handled asynchronously via EnqueueStateUpdate
                EnqueueStateUpdate(envelope);
                break;
            case ConnectionMessageTypes.GetConversation:
                HandleGetConversation(envelope);
                break;
            case ConnectionMessageTypes.ConversationResponse:
                // conversation_response is handled asynchronously via EnqueueStateUpdate
                EnqueueStateUpdate(envelope);
                break;
            case ConnectionMessageTypes.RememberSearch:
                if (TryHandleMemoryPage(envelope)) break;
                StartRemoteRequest(envelope, "remote legacy search", token => { token.ThrowIfCancellationRequested(); HandleRememberSearch(envelope); return Task.CompletedTask; }, background: true);
                break;
            case ConnectionMessageTypes.RememberSearchResponse:
                HandleRememberSearchResponse(envelope);
                break;
            case ConnectionMessageTypes.RememberGet:
                if (TryHandleMemoryPage(envelope)) break;
                StartRemoteRequest(envelope, "remote legacy history", token => { token.ThrowIfCancellationRequested(); HandleRememberGet(envelope); return Task.CompletedTask; }, background: _workHost != null);
                break;
            case ConnectionMessageTypes.RememberGetResponse:
                HandleRememberGetResponse(envelope);
                break;
            case ConnectionMessageTypes.ToolInvoke:
                HandleToolInvoke(envelope);
                break;
            case ConnectionMessageTypes.ToolInvokeResponse:
                HandleToolInvokeResponse(envelope);
                break;
            case ConnectionMessageTypes.Error:
                HandleRpcTransportError(envelope);
                break;
        }
        AutomatonDebug.Log("RemoteSessionService.HandleInboundEnvelope: Exiting");
    }

    private void EnqueueStateUpdate(ConnectionEnvelope envelope)
    {
        var failConnection = _workHost?.CaptureRemotePeerFailure(envelope.SourceDeviceId);
        var update = ReserveStateUpdate(envelope, failConnection);
        if (update == null)
        {
            RecordStateUpdate(envelope, "Rejected: state queue capacity exceeded");
            FailInboundPeer(envelope.SourceDeviceId, "Remote state queue capacity exceeded. State must be refreshed after reconnecting.", failConnection);
            return;
        }
        try
        {
            var history = RecordStateUpdate(envelope, "Queued");
            if (_retention != null) update.History = history;
            _inboundStateUpdates.Enqueue(update);
        }
        catch { ReleaseStateUpdate(update); throw; }
        if (Interlocked.Exchange(ref _stateUpdateProcessorActive, 1) == 0)
        {
            if (!StartRemoteWork("remote state updates", _ => ProcessInboundStateUpdatesAsync(), background: true))
            {
                Interlocked.Exchange(ref _stateUpdateProcessorActive, 0);
                if (_retention != null) DiscardUnstartedStateUpdates();
            }
        }
    }

    public IReadOnlyList<RemoteSessionQueueSnapshotItem> GetInboundStateUpdateSnapshot()
    {
        lock (_stateUpdateHistoryLock)
        {
            return _stateUpdateHistory
                .Select(item => new RemoteSessionQueueSnapshotItem
                {
                    Id = item.Id,
                    Status = item.Status,
                    Type = item.Type,
                    SourceDeviceId = item.SourceDeviceId,
                    TargetDeviceId = item.TargetDeviceId,
                    SessionId = item.SessionId,
                    ReplyTo = item.ReplyTo,
                    TimestampUtc = item.TimestampUtc,
                    BodyJson = item.BodyJson
                })
                .OrderByDescending(item => item.TimestampUtc)
                .ToList();
        }
    }

    private Task ProcessInboundStateUpdatesAsync()
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        while (true)
        {
            try
            {
                while (_inboundStateUpdates.TryDequeue(out var update))
                {
                    var envelope = update.Envelope;
                    try
                    {
                        UpdateStateUpdateStatus(update, "Processing");
                        if (string.Equals(envelope.Type, ConnectionMessageTypes.TreeSnapshot, StringComparison.Ordinal))
                        {
                            var body = ConnectionMessageSerializer.DeserializeBody<TreeSnapshotBody>(envelope);
                            if (body?.Snapshot != null)
                            {
                                TreeSnapshotReceived?.Invoke(this, new RemoteTreeSnapshotEnvelope
                                {
                                    SourceDeviceId = envelope.SourceDeviceId,
                                    Snapshot = body.Snapshot,
                                    Sequence = body.Sequence
                                });
                            }

                            UpdateStateUpdateStatus(update, "Processed");
                            continue;
                        }

                        if (string.Equals(envelope.Type, ConnectionMessageTypes.ConversationUpdated, StringComparison.Ordinal))
                        {
                            var body = ConnectionMessageSerializer.DeserializeBody<ConversationUpdatedBody>(envelope);
                            if (body != null)
                            {
                                ConversationUpdatedReceived?.Invoke(this, new RemoteConversationUpdatedEnvelope
                                {
                                    SourceDeviceId = envelope.SourceDeviceId,
                                    Revision = body.Revision,
                                    DisplayName = body.DisplayName,
                                    StateId = body.StateId,
                                    LastSavedAt = body.LastSavedAt,
                                    Messages = body.Messages,
                                    IsProcessing = body.IsProcessing,
                                    StatusText = body.StatusText,
                                    ContextUsage = body.ContextUsage,
                                    StreamingMessageId = body.StreamingMessageId,
                                    StreamingRole = body.StreamingRole,
                                    StreamingContent = body.StreamingContent,
                                    StreamingDelta = body.StreamingDelta,
                                    IsStreamingFinal = body.IsStreamingFinal,
                                    UserMessage = body.UserMessage,
                                    StreamEvent = body.StreamEvent
                                });

                                // A host saved a conversation into the shared config.db. The indexer
                                // only hears its own process's save event, so this is how a host's turn
                                // reaches the index without waiting for the reconciliation poll. The
                                // quiet period absorbs the stream of saves a single turn produces, and a
                                // state id this machine does not have is a no-op. See SEARCH.md.
                                Search.SearchIndexer.Current?.QueueConversation(body.StateId);
                            }

                            UpdateStateUpdateStatus(update, "Processed");
                            continue;
                        }

                        // Handle request/response for GET_TREE
                        if (string.Equals(envelope.Type, ConnectionMessageTypes.TreeResponse, StringComparison.Ordinal))
                        {
                            var body = ConnectionMessageSerializer.DeserializeBody<TreeResponseBody>(envelope);
                            if (body != null)
                            {
                                TreeResponseReceived?.Invoke(this, new TreeResponseEnvelope
                                {
                                    SourceDeviceId = envelope.SourceDeviceId,
                                    Revision = body.Revision,
                                    Snapshot = body.Snapshot,
                                    IsEmpty = body.IsEmpty,
                                    SessionId = body.SessionId ?? string.Empty
                                });
                            }

                            UpdateStateUpdateStatus(update, "Processed");
                            continue;
                        }

                        // Handle request/response for GET_CONVERSATION
                        if (string.Equals(envelope.Type, ConnectionMessageTypes.ConversationResponse, StringComparison.Ordinal))
                        {
                            var body = ConnectionMessageSerializer.DeserializeBody<ConversationResponseBody>(envelope);
                            if (body != null)
                            {
                                ConversationResponseReceived?.Invoke(this, new ConversationResponseEnvelope
                                {
                                    SourceDeviceId = envelope.SourceDeviceId,
                                    Revision = body.Revision,
                                    StateId = body.StateId,
                                    DisplayName = body.DisplayName,
                                    LastSavedAt = body.LastSavedAt,
                                    Messages = body.Messages,
                                    IsProcessing = body.IsProcessing,
                                    StatusText = body.StatusText,
                                    ContextUsage = body.ContextUsage,
                                    IsEmpty = body.IsEmpty
                                });
                            }

                            UpdateStateUpdateStatus(update, "Processed");
                            continue;
                        }
                    }
                    catch (Exception ex) when (_retention != null)
                    {
                        UpdateStateUpdateStatus(update, "Failed");
                        AutomatonDebug.LogWarning($"Remote state processing failed: {ex.Message}");
                        FailInboundPeer(envelope.SourceDeviceId, "Remote state could not be applied. State must be refreshed after reconnecting.", update.FailConnection);
                    }
                    finally { ReleaseStateUpdate(update); }
                }
            }
            catch (Exception ex) { failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            finally
            {
                Interlocked.Exchange(ref _stateUpdateProcessorActive, 0);
            }
            if (_inboundStateUpdates.IsEmpty || Interlocked.CompareExchange(ref _stateUpdateProcessorActive, 1, 0) != 0) break;
        }
        failure?.Throw();
        return Task.CompletedTask;
    }

    private void OnConversationSavedDetailed(ConversationSavedEventInfo info)
    {
        if (info.State == null)
        {
            throw new ArgumentNullException(nameof(info.State));
        }
        
        AutomatonDebug.Log($"[REMOTECHAT] OnConversationSavedDetailed: stateId={info.StateId}, messageCount={info.State.Messages?.Count ?? 0}, lastSavedAt={info.State.LastSavedAt}");
        
        var resolvedKey = ResolveConversationBroadcastKey(info.StateId);
        var displayName = ResolveConversationDisplayName(info.StateId);
        AutomatonDebug.Log($"[REMOTECHAT] OnConversationSavedDetailed: resolvedKey={resolvedKey}, displayName={displayName}");

        bool isActiveGeneration;
        lock (_lock)
        {
            // info.StateId is the ConversationState.Id, which matches the key
            // stored by ExecuteConversationSendStreamingAsync / ExecuteConversationSendAsync.
            isActiveGeneration = _activeGenerationStateIds.ContainsKey(info.StateId);
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        var body = new ConversationUpdatedBody
        {
            Revision = info.State.Revision,
            StateId = resolvedKey,
            DisplayName = displayName,
            LastSavedAt = info.State.LastSavedAt.ToString("O"),
            // Full message refreshes are served by get_conversation and streaming
            // deltas. Sending the whole transcript here makes routine save/status
            // broadcasts scale with conversation size and can stall remote peers.
            Messages = [],
            IsProcessing = isActiveGeneration ? true : null,
            StatusText = isActiveGeneration ? "LLM busy" : null,
            ContextUsage = RemoteConversationTranscript.BuildContextUsage(info.State.Messages ?? [], info.State.CompressionSettings)
        };

        AutomatonDebug.Log($"[REMOTECHAT] OnConversationSavedDetailed: broadcasting ConversationUpdated to all connected devices (isActiveGeneration={isActiveGeneration})");
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationUpdated,
            identity.DeviceId,
            body));
        AutomatonDebug.Log($"[REMOTECHAT] OnConversationSavedDetailed: Done");
    }

    /// <summary>
    /// Sends a mid-turn context figure to every connected device, on the conversation_updated
    /// message a save already sends - so a chat in a headless host, or on another machine,
    /// moves its viewer's ring as the turn goes, through the handling that already exists.
    /// </summary>
    private void OnConversationContextUsage(ConversationContextUsageEventInfo info)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.StateId))
        {
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationUpdated,
            identity.DeviceId,
            new ConversationUpdatedBody
            {
                StateId = ResolveConversationBroadcastKey(info.StateId),
                Messages = [],
                ContextUsage = info.ContextUsage
            }));
    }

    private void OnConversationStreamingUpdated(ConversationStreamingEventInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.StateId) ||
            string.IsNullOrWhiteSpace(info.MessageId) ||
            !string.Equals(info.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationUpdated,
            identity.DeviceId,
            new ConversationUpdatedBody
            {
                StateId = ResolveConversationBroadcastKey(info.StateId),
                DisplayName = ResolveConversationDisplayName(info.StateId),
                LastSavedAt = DateTimeOffset.UtcNow.ToString("O"),
                StreamingMessageId = info.MessageId,
                StreamingRole = info.Role,
                StreamingContent = info.Content,
                StreamingDelta = info.Delta,
                IsStreamingFinal = info.IsFinal,
                UserMessage = info.UserMessage,
                // IMPORTANT: Do NOT set IsProcessing here.  Streaming finalisation
                // only means the current LLM text-chunk is done; the conversation
                // turn may still have tool calls and follow-up rounds pending.
                // ConversationGenerationStatusChanged owns the true busy/idle signal.
                IsProcessing = null,
                StatusText = null
            }));
    }

    private void OnConversationStreamEvent(ConversationStreamEventInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.StateId) || info.StreamEvent == null)
        {
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationUpdated,
            identity.DeviceId,
            new ConversationUpdatedBody
            {
                StateId = ResolveConversationBroadcastKey(info.StateId),
                DisplayName = ResolveConversationDisplayName(info.StateId),
                LastSavedAt = DateTimeOffset.UtcNow.ToString("O"),
                StreamEvent = info.StreamEvent,
                IsProcessing = null,
                StatusText = null
            }));
    }

    /// <summary>
    /// Whether a turn is running on this machine for the conversation right now.
    /// </summary>
    /// <remarks>
    /// While one is, the conversation's messages belong to that turn: it holds the only
    /// complete copy, and writes it when it ends. Anything else holding a copy - the desktop's
    /// view of the chat above all - is behind it for as long as the turn runs.
    /// </remarks>
    public bool IsGenerationActive(string? stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return false;
        }

        var resolved = ResolveConversationStateId(stateId);
        lock (_lock)
        {
            return _activeGenerationStateIds.ContainsKey(stateId)
                || (!string.IsNullOrWhiteSpace(resolved) && _activeGenerationStateIds.ContainsKey(resolved));
        }
    }

    private void OnConversationGenerationStatusChanged(ConversationGenerationStatusEventInfo info)
    {
        AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationGenerationStatusChanged: ENTRY stateId='{info.StateId}' isProcessing={info.IsProcessing} statusText='{info.StatusText}'");
        if (string.IsNullOrWhiteSpace(info.StateId))
        {
            AutomatonDebug.LogWarning("[REMOTE_BUSY] OnConversationGenerationStatusChanged: EXIT (empty stateId, not broadcasting)");
            return;
        }

        // Snapshot which device sessions are open right now - these are the peers that
        // will receive the broadcast envelope (or have it buffered).
        string[] openSessionIds;
        int activeCount;
        lock (_lock)
        {
            // A generation that did not come through this service's own send path (a
            // scheduled run) is tracked from the event, so the busy rebroadcast and a
            // mid-run transcript fetch both see it.
            if (info.IsProcessing && !_activeGenerationStateIds.ContainsKey(info.StateId))
            {
                _activeGenerationStateIds[info.StateId] = 0;
                _eventTrackedGenerationStateIds.Add(info.StateId);
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationGenerationStatusChanged: tracking '{info.StateId}' from the event (not one of this service's sends)");
            }
            else if (!info.IsProcessing && _eventTrackedGenerationStateIds.Remove(info.StateId))
            {
                _activeGenerationStateIds.Remove(info.StateId);
                AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationGenerationStatusChanged: stopped tracking '{info.StateId}'");
            }

            openSessionIds = _sessions.Keys.ToArray();
            activeCount = _activeGenerationStateIds.Count;
        }

        var resolvedKey = ResolveConversationBroadcastKey(info.StateId);
        var identity = _deviceIdentityService.LoadOrCreate();
        AutomatonDebug.Log($"[REMOTE_BUSY] OnConversationGenerationStatusChanged: BROADCASTING conversation_updated sourceDeviceId={identity.DeviceId} originalStateId='{info.StateId}' broadcastStateId='{resolvedKey}' isProcessing={info.IsProcessing} statusText='{info.StatusText}' openRemoteSessions=[{string.Join(", ", openSessionIds)}] _activeGenerationStateIds.Count={activeCount}");
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationUpdated,
            identity.DeviceId,
            new ConversationUpdatedBody
            {
                StateId = resolvedKey,
                DisplayName = ResolveConversationDisplayName(info.StateId),
                LastSavedAt = DateTimeOffset.UtcNow.ToString("O"),
                IsProcessing = info.IsProcessing,
                StatusText = info.StatusText
            }));
    }

    private void HandleSessionOpen(ConnectionEnvelope envelope)
    {
        var identity = _deviceIdentityService.LoadOrCreate();
        AutomatonDebug.Log($"[REMOTE_BUSY_START] HandleSessionOpen: ENTRY remote sourceDeviceId={envelope.SourceDeviceId} envelopeId={envelope.Id} localIdentity={identity.DeviceName}({identity.DeviceId})");

        // Snapshot current active-generation set so we can see, on the master side log,
        // exactly what was busy at the moment the remote reconnected.
        string[] activeIdsSnapshot;
        lock (_lock)
        {
            activeIdsSnapshot = _activeGenerationStateIds.Keys.ToArray();
        }
        AutomatonDebug.Log($"[REMOTE_BUSY_START] HandleSessionOpen: _activeGenerationStateIds count={activeIdsSnapshot.Length} ids=[{string.Join(", ", activeIdsSnapshot)}]");
        foreach (var activeId in activeIdsSnapshot)
        {
            var broadcastKey = ResolveConversationBroadcastKey(activeId);
            AutomatonDebug.Log($"[REMOTE_BUSY_START] HandleSessionOpen: active generation stateId='{activeId}' broadcastKey='{broadcastKey}' (this conversation is currently busy but the reconnecting remote will NOT learn this until either a status TRANSITION fires or it explicitly GETs the conversation)");
        }

        RemoteDeviceSession session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(envelope.SourceDeviceId, out session!))
            {
                session = EnsureSession(envelope.SourceDeviceId);
                AutomatonDebug.Log($"[REMOTE_BUSY_START] HandleSessionOpen: created new RemoteDeviceSession sessionId={session.SessionId} for remote {envelope.SourceDeviceId}");
            }
            else
            {
                AutomatonDebug.Log($"[REMOTE_BUSY_START] HandleSessionOpen: reusing existing RemoteDeviceSession sessionId={session.SessionId} for remote {envelope.SourceDeviceId} (this is a RECONNECT - prior session was retained)");
            }

            AddMessage(session, "system", $"Incoming session request from {session.RemoteDeviceName}.");
        }

        RaiseChanged(session.SessionId);

        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionOpened,
            identity.DeviceId,
            new SessionOpenedBody { Accepted = true, Message = $"Connected to {identity.DeviceName}" },
            targetDeviceId: envelope.SourceDeviceId,
            replyTo: envelope.Id));

        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionEvent,
            identity.DeviceId,
            new SessionEventBody
            {
                Kind = "status",
                Stream = "session",
                Chunk = _remoteCommandHandler.GetWelcomeText(),
                Seq = NextSequence(envelope.SourceDeviceId)
            },
            targetDeviceId: envelope.SourceDeviceId,
            replyTo: envelope.Id));
    }

    private void HandleSessionOpened(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log($"[REMOTE_BUSY_START] HandleSessionOpened: ENTRY (we connected to a remote and it accepted) sourceDeviceId={envelope.SourceDeviceId} envelopeId={envelope.Id}");
        var body = ConnectionMessageSerializer.DeserializeBody<SessionOpenedBody>(envelope);
        if (body == null)
        {
            return;
        }

        RemoteDeviceSession? session;
        lock (_lock)
        {
            session = EnsureSession(envelope.SourceDeviceId);
            AddMessage(session, "system", body.Message);
        }

        RaiseChanged(session.SessionId);
    }

    private async Task HandleSessionInput(ConnectionEnvelope envelope, CancellationToken hostToken)
    {
        hostToken.ThrowIfCancellationRequested();
        using var outboundFlow = OutboundFlowScope.Enter(_workHost, envelope.SourceDeviceId);
        var body = ConnectionMessageSerializer.DeserializeBody<SessionInputBody>(envelope);
        if (body == null)
        {
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        RemoteDeviceSession session;
        lock (_lock)
        {
            session = EnsureSession(envelope.SourceDeviceId);
        }

        // A suggestion is asked for after every reply. It is background housekeeping, not
        // something the device's session log should show as a command received.
        var isReplySuggestion = string.Equals(body.Kind, SessionInputBody.KindConversationSuggestReply, StringComparison.Ordinal);
        if (isReplySuggestion)
        {
            await HandleReplySuggestionInputAsync(envelope, body, identity.DeviceId, hostToken).ConfigureAwait(false);
            return;
        }

        var displayText = GetDisplayText(body);
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(displayText))
            {
                AddMessage(session, "incoming", displayText);
            }
        }
        RaiseChanged(session.SessionId);

        if (string.Equals(body.Kind, SessionInputBody.KindConversationSendStreaming, StringComparison.Ordinal))
        {
            using var inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            lock (_lock)
            {
                _activeSessionInputCancellations[(envelope.SourceDeviceId, envelope.Id)] = new(envelope.SourceDeviceId, inputCancellation);
            }

            try
            {
                var textChunkSequence = 0;
                var textSeqLock = new object();
                var rawStreamRecorder = _workHost?.CreateRawStreamRecorder() ?? new RawStreamRecorder();
                var streamingResult = await ExecuteConversationSendWithInteractionsAsync(
                    body,
                    delta =>
                    {
                        if (string.IsNullOrEmpty(delta))
                        {
                            return;
                        }

                        int nextTextSeq;
                        lock (textSeqLock)
                        {
                            textChunkSequence++;
                            nextTextSeq = textChunkSequence;
                        }

                        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                            ConnectionMessageTypes.SessionEvent,
                            identity.DeviceId,
                            new SessionEventBody
                            {
                                Kind = "output",
                                Stream = "text",
                                Chunk = Convert.ToBase64String(Encoding.UTF8.GetBytes(delta)),
                                Seq = NextSequence(envelope.SourceDeviceId),
                                TextSeq = nextTextSeq
                            },
                            targetDeviceId: envelope.SourceDeviceId,
                            replyTo: envelope.Id));
                    },
                    streamEvent =>
                    {
                        // Convert RemoteConversationStreamEvent back to SessionEventBody for protocol
                        var sessionEvent = ConvertStreamEventToSessionEvent(streamEvent);
                        if (sessionEvent != null)
                        {
                            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                                ConnectionMessageTypes.SessionEvent,
                                identity.DeviceId,
                                sessionEvent,
                                targetDeviceId: envelope.SourceDeviceId,
                                replyTo: envelope.Id));
                        }
                    },
                    request => RequestPermissionFromRemoteAsync(
                        envelope.SourceDeviceId,
                        envelope.Id,
                        request,
                        inputCancellation.Token),
                    request => RequestQuestionFromRemoteAsync(
                        envelope.SourceDeviceId,
                        envelope.Id,
                        request,
                        inputCancellation.Token),
                    rawStreamRecorder,
                    inputCancellation.Token,
                    interactions: body.PromptProtocolVersion == 1 ? new RemoteConversationInteractions(
                        (request, token) => RequestPermissionFromRemoteAsync(envelope.SourceDeviceId, envelope.Id, request, token, 1),
                        (request, token) => RequestQuestionFromRemoteAsync(envelope.SourceDeviceId, envelope.Id, request, token, 1)) : null).ConfigureAwait(false);

                // M3 (XCHAT): after the streaming call returns, replay the
                // recorded raw SSE lines to the remote as Stream = "raw"
                // SessionEvents. The remote replay client (M4) consumes this
                // stream kind and feeds the lines through the shared
                // OpenAIStreamDecoder + LlmStreamApplier, arriving at
                // byte-identical state with the owner. The emit happens before
                // the session status frame so the remote sees raw lines first.
                if (rawStreamRecorder.Lines.Count > 0)
                {
                    // Blank lines are SSE event separators and decode to nothing.
                    // They are not sent and take no sequence number, so the
                    // numbering the remote waits on has no holes.
                    var rawChunkSequence = 0;
                    var blankLinesSkipped = 0;
                    foreach (var rawLine in rawStreamRecorder.Lines)
                    {
                        if (string.IsNullOrWhiteSpace(rawLine))
                        {
                            blankLinesSkipped++;
                            continue;
                        }

                        rawChunkSequence++;
                        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                            ConnectionMessageTypes.SessionEvent,
                            identity.DeviceId,
                            new SessionEventBody
                            {
                                Kind = "output",
                                Stream = "raw",
                                Chunk = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawLine)),
                                Seq = NextSequence(envelope.SourceDeviceId),
                                TextSeq = rawChunkSequence
                            },
                            targetDeviceId: envelope.SourceDeviceId,
                            replyTo: envelope.Id));
                        await OutboundFlowScope.WaitAsync(inputCancellation.Token).ConfigureAwait(false);
                    }
                    AutomatonDebug.Log($"[XCHAT-RAW] Emitted {rawChunkSequence} raw line(s) to {envelope.SourceDeviceId} for envelope {envelope.Id}, skipped {blankLinesSkipped} blank separator line(s)");
                }

                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.SessionEvent,
                    identity.DeviceId,
                    new SessionEventBody
                    {
                        Kind = streamingResult.Success ? "status" : "error",
                        Stream = "session",
                        Chunk = streamingResult.Output,
                        Seq = NextSequence(envelope.SourceDeviceId)
                    },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
            }
            catch (OperationCanceledException) when (inputCancellation.IsCancellationRequested)
            {
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.SessionEvent,
                    identity.DeviceId,
                    new SessionEventBody
                    {
                        Kind = "error",
                        Stream = "session",
                        Chunk = "Remote generation cancelled.",
                        Seq = NextSequence(envelope.SourceDeviceId)
                    },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
            }
            catch (Exception ex)
            {
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.SessionEvent,
                    identity.DeviceId,
                    new SessionEventBody
                    {
                        Kind = "error",
                        Stream = "session",
                        Chunk = $"Remote command failed: {ex.Message}",
                        Seq = NextSequence(envelope.SourceDeviceId)
                    },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
            }
            finally
            {
                lock (_lock)
                {
                    _activeSessionInputCancellations.Remove((envelope.SourceDeviceId, envelope.Id));
                }
            }

            return;
        }

        RemoteCommandResult result;
        using var commandLifetime = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        lock (_lock) _activeSessionInputCancellations[(envelope.SourceDeviceId, envelope.Id)] = new(envelope.SourceDeviceId, commandLifetime);
        try
        {
            result = await HandleSessionInputAsync(body, commandLifetime.Token);
            commandLifetime.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            result = new RemoteCommandResult
            {
                Success = false,
                Output = $"Remote command failed: {ex.Message}"
            };
        }
        finally { lock (_lock) _activeSessionInputCancellations.Remove((envelope.SourceDeviceId, envelope.Id)); }

        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionEvent,
            identity.DeviceId,
            new SessionEventBody
            {
                Kind = result.Success ? "output" : "error",
                Stream = "text",
                Chunk = result.Output,
                Seq = NextSequence(envelope.SourceDeviceId)
            },
            targetDeviceId: envelope.SourceDeviceId,
            replyTo: envelope.Id));
    }

    private void HandleSessionCancel(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<SessionCancelBody>(envelope);
        var requestId = body?.RequestId;
        if (string.IsNullOrWhiteSpace(requestId))
        {
            requestId = envelope.ReplyTo;
        }

        if (string.IsNullOrWhiteSpace(requestId))
        {
            AutomatonDebug.LogWarning($"[SESSION_CANCEL] HandleSessionCancel: received session_cancel with no usable requestId (body.RequestId and envelope.ReplyTo both empty); ignoring, envelopeId={envelope?.Id}");
            return;
        }

        AutomatonDebug.LogWarning($"[SESSION_CANCEL] HandleSessionCancel: received session_cancel for requestId={requestId} (envelopeId={envelope?.Id}, from={envelope?.SourceDeviceId})");
        if (CancelMemoryPage(envelope, requestId)) return;
        if ((string.IsNullOrEmpty(envelope.TargetDeviceId) || envelope.TargetDeviceId == LocalDeviceId) &&
            _workHost?.CancelRemoteRequest(envelope.SourceDeviceId, requestId) == true) return;

        CancellationTokenSource? cancellation;
        lock (_lock)
        {
            if (!_activeSessionInputCancellations.TryGetValue((envelope.SourceDeviceId, requestId), out var active) ||
                !string.IsNullOrEmpty(envelope.TargetDeviceId) && envelope.TargetDeviceId != LocalDeviceId)
            {
                AutomatonDebug.LogWarning($"[SESSION_CANCEL] HandleSessionCancel: no active session_input CTS for requestId={requestId} (turn may have already ended, or never started on this host); nothing to cancel");
                return;
            }
            cancellation = active.Cancellation;
        }

        AutomatonDebug.LogWarning($"[SESSION_CANCEL] HandleSessionCancel: cancelling active session_input CTS for requestId={requestId}; the LLM/tool loop should now unwind");
        cancellation.Cancel();
        AutomatonDebug.LogWarning($"[SESSION_CANCEL] HandleSessionCancel: cancellation issued for requestId={requestId}");
    }

    /// <summary>
    /// Serves one attachment's bytes to the device asking for it, base64 encoded.
    /// </summary>
    /// <remarks>
    /// Only the attachment store is consulted, and the id has to be one it
    /// recognises - this answers "send me that image again", not "read me a
    /// file". Nothing outside the store is reachable through it.
    /// </remarks>
    private static RemoteCommandResult ExecuteAttachmentGet(SessionInputBody body)
    {
        var id = body.AttachmentId;
        if (string.IsNullOrWhiteSpace(id))
        {
            return new RemoteCommandResult { Success = false, Output = "Attachment id is required." };
        }

        var bytes = AttachmentStore.TryLoad(id);
        if (bytes is null)
        {
            AutomatonDebug.Log($"[Attachments] Asked for '{id}', which this device does not hold");
            return new RemoteCommandResult { Success = false, Output = "No such attachment on this device." };
        }

        AutomatonDebug.Log($"[Attachments] Serving '{id}' ({bytes.Length} bytes) to a remote device");
        return new RemoteCommandResult { Success = true, Output = Convert.ToBase64String(bytes) };
    }

    /// <summary>
    /// Runs a <see cref="SessionInputBody.KindConversationSuggestReply"/> request for another
    /// device with a cancellation source registered under the request id, as a streaming send
    /// has, so the asker's session_cancel aborts the model request instead of letting it run on.
    /// </summary>
    private async Task HandleReplySuggestionInputAsync(ConnectionEnvelope envelope, SessionInputBody body, string localDeviceId, CancellationToken hostToken)
    {
        if (envelope == null)
        {
            throw new ArgumentNullException(nameof(envelope));
        }

        if (body == null)
        {
            throw new ArgumentNullException(nameof(body));
        }

        AutomatonDebug.Log($"[ReplySuggestion] RemoteSessionService.HandleReplySuggestionInputAsync: Entry - requestId={envelope.Id}, stateId={body.StateId}, from={envelope.SourceDeviceId}");
        using var inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        lock (_lock)
        {
            _activeSessionInputCancellations[(envelope.SourceDeviceId, envelope.Id)] = new(envelope.SourceDeviceId, inputCancellation);
        }

        RemoteCommandResult result;
        try
        {
            result = await ExecuteConversationSuggestReplyAsync(body, inputCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (inputCancellation.IsCancellationRequested)
        {
            AutomatonDebug.Log($"[ReplySuggestion] RemoteSessionService.HandleReplySuggestionInputAsync: cancelled by the asker - requestId={envelope.Id}");
            result = new RemoteCommandResult { Success = false, Output = "Reply suggestion cancelled." };
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[ReplySuggestion] RemoteSessionService.HandleReplySuggestionInputAsync: failed - requestId={envelope.Id}, {ex.GetType().Name}: {ex.Message}");
            result = new RemoteCommandResult { Success = false, Output = $"Reply suggestion failed: {ex.Message}" };
        }
        finally
        {
            lock (_lock)
            {
                _activeSessionInputCancellations.Remove((envelope.SourceDeviceId, envelope.Id));
            }
        }

        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.SessionEvent,
            localDeviceId,
            new SessionEventBody
            {
                Kind = result.Success ? "output" : "error",
                Stream = "text",
                Chunk = result.Output,
                Seq = NextSequence(envelope.SourceDeviceId)
            },
            targetDeviceId: envelope.SourceDeviceId,
            replyTo: envelope.Id));
        AutomatonDebug.Log($"[ReplySuggestion] RemoteSessionService.HandleReplySuggestionInputAsync: Exit - requestId={envelope.Id}, success={result.Success}");
    }

    /// <summary>
    /// Asks this device's conversation runner for a suggested next reply. Deliberately not
    /// wrapped in the busy/ready generation events a send raises: it must never make the chat
    /// look as if it were working.
    /// </summary>
    private async Task<RemoteCommandResult> ExecuteConversationSuggestReplyAsync(SessionInputBody input, CancellationToken cancellationToken)
    {
        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        if (_remoteConversationService == null)
        {
            AutomatonDebug.LogWarning("[ReplySuggestion] RemoteSessionService.ExecuteConversationSuggestReplyAsync: no conversation service on this device");
            return new RemoteCommandResult
            {
                Success = false,
                Output = "Remote conversation service is not available on this device."
            };
        }

        var resolvedStateId = ResolveConversationStateId(input.StateId);
        if (string.IsNullOrWhiteSpace(resolvedStateId))
        {
            AutomatonDebug.LogWarning($"[ReplySuggestion] RemoteSessionService.ExecuteConversationSuggestReplyAsync: no state id resolved from '{input.StateId}'");
            return new RemoteCommandResult { Success = false, Output = "Conversation state id is required." };
        }

        AutomatonDebug.Log($"[ReplySuggestion] RemoteSessionService.ExecuteConversationSuggestReplyAsync: Entry - stateId='{input.StateId}', resolved='{resolvedStateId}'");
        var suggestion = await _remoteConversationService.SuggestNextUserMessageAsync(resolvedStateId, cancellationToken).ConfigureAwait(false)
            ?? ReplySuggestionBody.Skipped("conversation runner returned nothing");
        AutomatonDebug.Log($"[ReplySuggestion] RemoteSessionService.ExecuteConversationSuggestReplyAsync: Exit - stateId='{resolvedStateId}', hasSuggestion={suggestion.Suggestion != null}, skipped='{suggestion.SkippedReason ?? "-"}'");
        return new RemoteCommandResult
        {
            Success = true,
            Output = JsonSerializer.Serialize(suggestion)
        };
    }

    private async Task<RemoteCommandResult> HandleSessionInputAsync(SessionInputBody body, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Route conversation-specific kinds before falling back to text commands
        if (string.Equals(body.Kind, SessionInputBody.KindConversationGet, StringComparison.Ordinal))
        {
            return await ExecuteConversationGetAsync(body).ConfigureAwait(false);
        }

        if (string.Equals(body.Kind, SessionInputBody.KindConversationSend, StringComparison.Ordinal))
        {
            return await ExecuteConversationSendAsync(body, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(body.Kind, SessionInputBody.KindConversationSendStreaming, StringComparison.Ordinal))
        {
            return await ExecuteConversationSendStreamingAsync(body, null, null, null, null, null, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(body.Kind, SessionInputBody.KindConversationConfigure, StringComparison.Ordinal))
        {
            return await ExecuteConversationConfigureAsync(body).ConfigureAwait(false);
        }

        if (string.Equals(body.Kind, SessionInputBody.KindConversationClear, StringComparison.Ordinal))
        {
            return ExecuteConversationClear(body);
        }

        if (string.Equals(body.Kind, SessionInputBody.KindAttachmentGet, StringComparison.Ordinal))
        {
            return ExecuteAttachmentGet(body);
        }

        if (string.Equals(body.Kind, SessionInputBody.KindConversationSuggestReply, StringComparison.Ordinal))
        {
            return await ExecuteConversationSuggestReplyAsync(body, cancellationToken).ConfigureAwait(false);
        }

        // Fallback to command handler for text commands
        if (string.IsNullOrEmpty(body.Text))
        {
            return new RemoteCommandResult { Success = false, Output = "No command received. Try `help`." };
        }

        return await _remoteCommandHandler.ExecuteAsync(body.Text, cancellationToken).ConfigureAwait(false);
    }

    private void HandleSessionEvent(ConnectionEnvelope envelope)
    {
        try
        {
            HandleSessionEventCore(envelope);
        }
        catch (InvalidOperationException ex)
        {
            AutomatonDebug.LogError($"[RemoteSessionService] Streaming sequence error: {ex.Message}");
            throw;
        }
    }

    private void HandleSessionEventUnchecked(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<SessionEventBody>(envelope);
        if (body == null)
        {
            return;
        }

        if (string.Equals(body.Stream, "permission_response", StringComparison.OrdinalIgnoreCase))
        {
            RemotePermissionResponseBody? response = null;
            if (!string.IsNullOrWhiteSpace(body.Chunk))
            {
                try
                {
                    response = JsonSerializer.Deserialize<RemotePermissionResponseBody>(body.Chunk);
                }
                catch (JsonException ex)
                {
                    AutomatonDebug.LogError($"[RemoteSessionService] Failed to parse permission response: {ex.Message}");
                }
            }

            var requestId = response?.RequestId;
            if (string.IsNullOrWhiteSpace(requestId))
            {
                requestId = envelope.ReplyTo;
            }

            if (!string.IsNullOrWhiteSpace(requestId))
            {
                PendingPrompt<bool>? pendingPermission = null;
                lock (_lock)
                {
                    if (_pendingPermissionResponses.TryGetValue(requestId, out var candidate) && candidate.Accepts(envelope, requestId, _deviceIdentityService.LoadOrCreate().DeviceId))
                    {
                        pendingPermission = candidate;
                        _pendingPermissionResponses.Remove(requestId);
                    }
                }

                if (pendingPermission != null)
                {
                    AutomatonDebug.Log($"[RemoteSessionService] Received permission response: requestId={requestId}, granted={response?.Granted == true}");
                    pendingPermission.Completion.TrySetResult(response?.Granted == true);
                    return;
                }
            }
            return; // An expired or mismatched approval is control metadata, never session text.
        }

        if (string.Equals(body.Stream, "question_response", StringComparison.OrdinalIgnoreCase))
        {
            RemoteQuestionResponseBody? questionResponse = null;
            if (!string.IsNullOrWhiteSpace(body.Chunk))
            {
                try
                {
                    questionResponse = JsonSerializer.Deserialize<RemoteQuestionResponseBody>(body.Chunk);
                }
                catch (JsonException ex)
                {
                    AutomatonDebug.LogError($"[RemoteSessionService] Failed to parse question response: {ex.Message}");
                }
            }

            var questionRequestId = questionResponse?.RequestId;
            if (string.IsNullOrWhiteSpace(questionRequestId))
            {
                questionRequestId = envelope.ReplyTo;
            }

            if (!string.IsNullOrWhiteSpace(questionRequestId))
            {
                PendingPrompt<QuestionResponse>? pendingQuestion = null;
                lock (_lock)
                {
                    if (_pendingQuestionResponses.TryGetValue(questionRequestId, out var candidate) && candidate.Accepts(envelope, questionRequestId, _deviceIdentityService.LoadOrCreate().DeviceId))
                    {
                        pendingQuestion = candidate;
                        _pendingQuestionResponses.Remove(questionRequestId);
                    }
                }

                if (pendingQuestion != null)
                {
                    AutomatonDebug.Log($"[RemoteSessionService] Received question response: requestId={questionRequestId}, timedOut={questionResponse?.Response?.TimedOut == true}");
                    pendingQuestion.Completion.TrySetResult(questionResponse?.Response ?? QuestionResponse.Unanswered());
                    return;
                }

                // Answered twice, or answered after the wait gave up. Not an error:
                // two surfaces can both be showing the same question.
                AutomatonDebug.Log($"[RemoteSessionService] Question response for {questionRequestId} arrived with nothing waiting - ignoring");
            }
            return;
        }

        // Prompt closure is control metadata consumed by a negotiated client bridge.
        // It must never complete a query or become a conversation message.
        if (string.Equals(body.Stream, "prompt_closed", StringComparison.OrdinalIgnoreCase)) return;

        // Forward question_request events the same way permission requests go, so
        // whichever device is driving the chat is the one that gets asked.
        if (string.Equals(body.Stream, "question_request", StringComparison.OrdinalIgnoreCase))
        {
            AutomatonDebug.Log($"[RemoteSessionService] Question request received from {envelope.SourceDeviceId}");
            RemoteQuestionRequestReceived?.Invoke(this, new RemoteQuestionRequestEventArgs
            {
                SourceDeviceId = envelope.SourceDeviceId,
                Body = body
            });
            return;
        }

        // Forward permission_request events to the UI so the user can grant/deny.
        // Without this handler, remote conversation tool calls hang indefinitely
        // because the permission request is silently dropped.
        if (string.Equals(body.Stream, "permission_request", StringComparison.OrdinalIgnoreCase))
        {
            RemotePermissionRequestReceived?.Invoke(this, new RemotePermissionRequestEventArgs
            {
                SourceDeviceId = envelope.SourceDeviceId,
                Body = body
            });
            return;
        }

        PendingRemoteQuery? pendingQuery = null;
        var completingQuery = false;
        if (!string.IsNullOrWhiteSpace(envelope.ReplyTo))
        {
            lock (_lock)
            {
                // Only look up and remove if this is a completion event (status or error)
                // For streaming, we don't remove until we get the final event
                if (_pendingQueries.TryGetValue(envelope.ReplyTo, out pendingQuery))
                {
                    if (string.Equals(body.Kind, "status", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(body.Kind, "error", StringComparison.OrdinalIgnoreCase) ||
                        !pendingQuery.IsStreaming)
                    {
                        // This is a completion event or non-streaming query - remove now
                        _pendingQueries.Remove(envelope.ReplyTo);
                        pendingQuery.StreamingCompleted = true;
                        completingQuery = true;
                    }
                }
            }
        }

        if (pendingQuery != null)
        {
            if (completingQuery)
            {
                // Keep lock order pending -> service, and never hold the service
                // lock while applying replay state or invoking user callbacks.
                lock (pendingQuery)
                {
                    if (pendingQuery.PendingOutOfOrderChunks.Count > 0)
                    {
                        AutomatonDebug.LogWarning($"[STREAMORDER] Stream completed with {pendingQuery.PendingOutOfOrderChunks.Count} chunks still buffered; canonical transcript reconciliation will recover content.");
                        pendingQuery.PendingOutOfOrderChunks.Clear();
                    }
                    pendingQuery.PendingRawOutOfOrderChunks.Clear();
                    FlushRawReplay(pendingQuery);
                }
            }
            // For streaming queries, call OnStreamEvent only for structured
            // conversation events. Text chunks and final status payloads share
            // SessionEvent but use different chunk formats.
            if (pendingQuery.IsStreaming &&
                pendingQuery.OnStreamEvent != null &&
                string.Equals(body.Kind, "output", StringComparison.OrdinalIgnoreCase) &&
                IsStructuredConversationStream(body.Stream))
            {
                try
                {
                    var streamEvent = JsonSerializer.Deserialize<RemoteConversationStreamEvent>(body.Chunk ?? "{}");
                    if (streamEvent != null && !string.IsNullOrWhiteSpace(streamEvent.Kind))
                    {
                        pendingQuery.OnStreamEvent(streamEvent);
                    }
                }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[RemoteSessionService] Error in OnStreamEvent callback: {ex.Message}");
                }
            }

            // For streaming queries, call OnChunk only for incremental text output.
            // Order/dedup uses TextSeq (per-stream text-only counter) rather than
            // the global per-device Seq, because non-text envelopes (permission
            // requests, status, structured events) consume Seq numbers but never
            // reach DeliverStreamingChunk and would otherwise create phantom
            // gaps that strand text chunks in the reorder buffer.
            if (pendingQuery.IsStreaming &&
                pendingQuery.OnChunk != null &&
                string.Equals(body.Kind, "output", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(body.Stream, "text", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(body.Chunk))
            {
                try
                {
                    var usingTextSeq = body.TextSeq >= 0;
                    var orderingSeq = usingTextSeq ? body.TextSeq : body.Seq;
                    var expectedFirstSeq = usingTextSeq ? 1 : -1;
                    DeliverStreamingChunk(pendingQuery, orderingSeq, body.Chunk, expectedFirstSeq);
                }
                catch (RemoteQueryResponseException) { throw; }
                catch (Exception ex) when (_queryResponseLimits != null && ex is FormatException or System.Text.DecoderFallbackException)
                { throw new RemoteQueryResponseException("Remote query text stream contains invalid base64/UTF-8. The request was not replayed."); }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[RemoteSessionService] Error decoding base64 chunk in OnChunk callback: {ex.Message}");
                }
            }

            // M4 (XCHAT): raw stream replay. When the owner ships the raw
            // SSE bytes (M3), the remote replays them through the same pure
            // decoder + isolated apply pipeline the owner ran, producing the
            // same text-delta stream that the decoded-text path would have.
            // The raw stream uses its own TextSeq space (§9.4), so the
            // order/dedup buffer is separate from the text path. Per the
            // rollout shape decision in §9.2, both raw and text may arrive
            // for the same query during the rollout window; we replay both
            // into the same OnChunk callback. In practice only one will
            // arrive per stream — owners running a new build emit raw,
            // owners running an old build emit text. The two paths converge
            // to the same text-delta stream, so replaying both is harmless
            // if it does happen (the OnChunk consumer on the UI side
            // dedupes by content equality).
            // An empty chunk is let through when it is numbered: older owners
            // send blank SSE separator lines that way, and each one holds a
            // TextSeq slot the reorder buffer waits for.
            if (pendingQuery.IsStreaming &&
                pendingQuery.OnChunk != null &&
                string.Equals(body.Kind, "output", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(body.Stream, "raw", StringComparison.OrdinalIgnoreCase) &&
                (!string.IsNullOrEmpty(body.Chunk) || body.TextSeq >= 0))
            {
                try
                {
                    var usingTextSeq = body.TextSeq >= 0;
                    var orderingSeq = usingTextSeq ? body.TextSeq : body.Seq;
                    var expectedFirstSeq = usingTextSeq ? 1 : -1;
                    DeliverRawLineChunk(pendingQuery, orderingSeq, body.Chunk, expectedFirstSeq);
                }
                catch (RemoteQueryResponseException) { throw; }
                catch (Exception ex) when (_queryResponseLimits != null && ex is FormatException or System.Text.DecoderFallbackException)
                { throw new RemoteQueryResponseException("Remote query raw stream contains invalid base64/UTF-8. The request was not replayed."); }
                catch (Exception ex)
                {
                    AutomatonDebug.LogError($"[XCHAT-RAW] Error decoding base64 raw line in DeliverRawLineChunk: {ex.Message}");
                }
            }

            if (pendingQuery.RecordInSession)
            {
                RemoteDeviceSession pendingSession;
                lock (_lock)
                {
                    pendingSession = EnsureSession(envelope.SourceDeviceId);
                    AddMessage(pendingSession, "incoming", body.Chunk ?? string.Empty);
                }

                RaiseChanged(pendingSession.SessionId);
            }

            // Only complete the query on status or error (final events), or for non-streaming queries
            if (!pendingQuery.IsStreaming || pendingQuery.StreamingCompleted)
            {
                CompleteQueryResponse(pendingQuery, new RemoteCommandResult
                {
                    Success = !string.Equals(body.Kind, "error", StringComparison.OrdinalIgnoreCase),
                    Output = body.Chunk ?? string.Empty
                });
            }
            return;
        }

        RemoteDeviceSession session;
        lock (_lock)
        {
            session = EnsureSession(envelope.SourceDeviceId);
            AddMessage(session, "incoming", body.Chunk ?? string.Empty);
        }

        RaiseChanged(session.SessionId);
    }

    private static bool IsStructuredConversationStream(string? stream)
    {
        return stream is "compaction_started"
            or "compaction_completed"
            or "tool_call_started"
            or "tool_call_completed"
            or "tool_call_failed"
            or "role_response"
            or "assistant_response_rejected"
            or "streaming_loop_aborted"
            or "provider_retrying"
            or "tool_progress";
    }

    private void HandleProjectAdd(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ProjectAddBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleProjectAdd: projectId={body.ProjectId}, path={body.Path}, name={body.Name}");
        var db = ConfigDatabase.Instance;
        db.SaveProject(body.ProjectId, body.Name, body.Path);
        SystemEvents.RaiseProjectTreeChanged();
    }

    private void HandleProjectRemove(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ProjectRemoveBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleProjectRemove: projectId={body.ProjectId}");
        var db = ConfigDatabase.Instance;
        db.DeleteProject(body.ProjectId);
        SystemEvents.RaiseProjectTreeChanged();
    }

    private void HandleProjectRename(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ProjectRenameBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleProjectRename: projectId={body.ProjectId}, newName={body.NewName}");
        var db = ConfigDatabase.Instance;
        var project = db.GetProject(body.ProjectId);
        if (project != null)
        {
            db.SaveProject(body.ProjectId, body.NewName, project["Path"] as string ?? string.Empty);
            SystemEvents.RaiseProjectTreeChanged();
        }
        else
        {
            AutomatonDebug.Log($"[RemoteSessionService] HandleProjectRename: project not found, projectId={body.ProjectId}");
        }
    }

    private void HandleProjectClone(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ProjectCloneBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleProjectClone: projectId={body.ProjectId}, newName={body.NewName}");
        var db = ConfigDatabase.Instance;
        var project = db.GetProject(body.ProjectId);
        if (project != null)
        {
            var newId = Guid.NewGuid().ToString();
            db.SaveProject(newId, body.NewName, project["Path"] as string ?? string.Empty);
            SystemEvents.RaiseProjectTreeChanged();
        }
        else
        {
            AutomatonDebug.Log($"[RemoteSessionService] HandleProjectClone: project not found, projectId={body.ProjectId}");
        }
    }

    private void HandleThreadAdd(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ThreadAddBody>(envelope);
        if (body == null || string.IsNullOrWhiteSpace(body.ProjectId) || string.IsNullOrWhiteSpace(body.Name))
        {
            AutomatonDebug.Log($"[RemoteSessionService] HandleThreadAdd: invalid message, projectId={body?.ProjectId}, name={body?.Name}");
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleThreadAdd: projectId={body.ProjectId}, name={body.Name}");
        var db = ConfigDatabase.Instance;
        var newThreadId = Guid.NewGuid().ToString();
        var stateFilePath = $"projects/{body.ProjectId}/{newThreadId}.json";
        db.SaveThread(newThreadId, body.ProjectId, body.Name, stateFilePath, false, DateTime.UtcNow, DateTime.UtcNow);
        SystemEvents.RaiseProjectTreeChanged();
    }

    private void HandleThreadRemove(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ThreadRemoveBody>(envelope);
        if (body == null || string.IsNullOrWhiteSpace(body.ProjectId) || string.IsNullOrWhiteSpace(body.ThreadId))
        {
            AutomatonDebug.Log($"[RemoteSessionService] HandleThreadRemove: invalid message, projectId={body?.ProjectId}, threadId={body?.ThreadId}");
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleThreadRemove: projectId={body.ProjectId}, threadId={body.ThreadId}");
        var db = ConfigDatabase.Instance;
        db.DeleteThread(body.ThreadId);
        SystemEvents.RaiseRemoteThreadRemoved(new RemoteThreadRemovedEventInfo(body.ProjectId, body.ThreadId));
        SystemEvents.RaiseProjectTreeChanged();
    }

    private void HandleThreadRename(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ThreadRenameBody>(envelope);
        if (body == null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(body.ProjectId) || string.IsNullOrWhiteSpace(body.ThreadId))
        {
            AutomatonDebug.Log($"[RemoteSessionService] HandleThreadRename: invalid message, projectId={body.ProjectId}, threadId={body.ThreadId}");
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleThreadRename: projectId={body.ProjectId}, threadId={body.ThreadId}, newName={body.NewName}");
        var db = ConfigDatabase.Instance;
        var threads = db.GetThreadsForProject(body.ProjectId);
        var thread = threads.FirstOrDefault(t => string.Equals(t["Id"] as string, body.ThreadId, StringComparison.Ordinal));
        if (thread != null)
        {
            // Name only: SaveThread would rewrite every flag, and this message carries
            // none of them, so it used to switch dream mode off on every rename.
            db.RenameThread(body.ThreadId, body.NewName);
            SystemEvents.RaiseRemoteThreadRenamed(new RemoteThreadRenamedEventInfo(body.ProjectId, body.ThreadId, body.NewName));
            SystemEvents.RaiseProjectTreeChanged();
        }
        else
        {
            var availableThreadIds = threads.Select(t => t["Id"] as string).Where(id => id != null).ToArray();
            AutomatonDebug.LogWarning($"[RemoteSessionService] HandleThreadRename: thread not found, projectId={body.ProjectId}, threadId={body.ThreadId}, availableThreads=[{string.Join(", ", availableThreadIds)}]");
        }
    }

    private void HandleThreadClone(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ThreadCloneBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleThreadClone: projectId={body.ProjectId}, threadId={body.ThreadId}, newName={body.NewName}");
        var db = ConfigDatabase.Instance;
        var threads = db.GetThreadsForProject(body.ProjectId);
        var sourceThread = threads.FirstOrDefault(t => string.Equals(t["Id"] as string, body.ThreadId, StringComparison.Ordinal));
        if (sourceThread == null)
        {
            AutomatonDebug.Log($"[RemoteSessionService] HandleThreadClone: source thread not found, threadId={body.ThreadId}");
            return;
        }

        var newThreadId = Guid.NewGuid().ToString();
        var newStateFilePath = $"projects/{body.ProjectId}/{newThreadId}.json";
        db.SaveThread(
            newThreadId,
            body.ProjectId,
            body.NewName,
            newStateFilePath,
            Convert.ToInt32(sourceThread["IsAutomationEnabled"] ?? 0) == 1,
            DateTime.UtcNow,
            DateTime.UtcNow);
        SystemEvents.RaiseProjectTreeChanged();
    }

    private void HandleThreadSetAutomation(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ThreadSetAutomationBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleThreadSetAutomation: projectId={body.ProjectId}, threadId={body.ThreadId}, enabled={body.Enabled}");
        var db = ConfigDatabase.Instance;
        var threads = db.GetThreadsForProject(body.ProjectId);
        var thread = threads.FirstOrDefault(t => string.Equals(t["Id"] as string, body.ThreadId, StringComparison.Ordinal));
        if (thread != null)
        {
            db.SaveThread(
                body.ThreadId,
                body.ProjectId,
                thread["Name"] as string ?? string.Empty,
                thread["StateFilePath"] as string ?? string.Empty,
                body.Enabled,
                Convert.ToDateTime(thread["CreatedAt"] ?? DateTime.UtcNow),
                DateTime.UtcNow,
                Convert.ToInt32(thread["IsDreamEnabled"] ?? 0) == 1);
            SystemEvents.RaiseProjectTreeChanged();
        }
    }

    private void HandleConversationStop(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ConversationStopBody>(envelope);
        if (body == null || string.IsNullOrWhiteSpace(body.StateId))
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleConversationStop: stateId={body.StateId} from {envelope.SourceDeviceId}");
        ConversationStopRequested?.Invoke(this, body.StateId);
    }

    private void HandleConversationCompact(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<ConversationCompactBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleConversationCompact: stateId={body.StateId}");
        // Conversation compaction is handled by the conversation service
        // Just raise the event to trigger any listeners
        // The actual compaction will happen when the conversation is next loaded
    }

    private async Task HandleConversationSetPermissionMode(ConnectionEnvelope envelope, CancellationToken hostToken)
    {
        hostToken.ThrowIfCancellationRequested();
        var body = ConnectionMessageSerializer.DeserializeBody<ConversationSetPermissionModeBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleConversationSetPermissionMode: stateId={body.StateId}, fullPermissionMode={body.FullPermissionMode}");

        // Persist the permission mode to the conversation state immediately
        try
        {
            var stateId = body.StateId;
            if (!string.IsNullOrWhiteSpace(stateId))
            {
                var persistence = new ConversationPersistenceService(stateId);
                var state = await persistence.LoadStateAsync();
                if (state != null)
                {
                    hostToken.ThrowIfCancellationRequested();
                    state.FullPermissionMode = body.FullPermissionMode;
                    await persistence.SaveStateAsync(state);
                    AutomatonDebug.Log($"[RemoteSessionService] HandleConversationSetPermissionMode: Persisted FullPermissionMode={body.FullPermissionMode} to state {stateId}");
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[RemoteSessionService] HandleConversationSetPermissionMode: Failed to persist: {ex.Message}");
        }
    }

    // ── Goals from a remote device ────────────────────────────────────────
    //
    // A remote device is a person using another head, so these act as the human. They used to
    // write the Goals table directly, which bypassed the completion gate and - once tasks and
    // criteria hang off a goal by foreign key - would have deleted them on every snapshot.
    // They now go through GoalTrackingService like every other caller (GOALSUPDATE.md §5).

    private static List<Goals.LegacyMilestone> ToLegacyMilestones(List<GoalMilestoneBody>? milestones)
    {
        return (milestones ?? new List<GoalMilestoneBody>())
            .Where(milestone => milestone != null)
            .Select(milestone => new Goals.LegacyMilestone
            {
                Id = milestone.Id,
                Description = milestone.Description,
                Criteria = milestone.Criteria,
                DependsOn = milestone.DependsOn
            })
            .ToList();
    }

    private static List<Automaton.Core.Models.Goals.GoalCriterionDraft> ToCriterionDrafts(List<string>? criteria)
    {
        return (criteria ?? new List<string>())
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => new Automaton.Core.Models.Goals.GoalCriterionDraft { Description = text })
            .ToList();
    }

    /// <summary>
    /// Runs one remote goal change. A rule refusal, a conflict or an unknown goal is logged
    /// and sent back to the device that asked, never thrown into the message pump.
    /// </summary>
    private void RunRemoteGoalChange(ConnectionEnvelope envelope, string operation, string projectId, string? goalId, Action<Goals.GoalTrackingService, Goals.GoalCaller> change)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            AutomatonDebug.LogWarning($"[RemoteSessionService] {operation}: Exit - no projectId");
            return;
        }

        try
        {
            var service = new Goals.GoalTrackingService();
            change(service, Goals.GoalCaller.ForHuman(projectId));
            AutomatonDebug.Log($"[RemoteSessionService] {operation}: Exit - applied, projectId={projectId}, goalId={goalId ?? "-"}");
            SystemEvents.RaiseProjectTreeChanged();
        }
        catch (Exception ex) when (ex is Goals.GoalRuleException || ex is Goals.GoalConflictException || ex is Goals.GoalNotFoundException)
        {
            AutomatonDebug.LogWarning($"[RemoteSessionService] {operation}: Exit - refused for projectId={projectId}, goalId={goalId ?? "-"}: {ex.Message}");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.Error,
                _deviceIdentityService.LoadOrCreate().DeviceId,
                new ErrorBody { Message = ex.Message },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
        }
    }

    private void HandleGoalAdd(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<GoalAddBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleGoalAdd: Entry - projectId={body.ProjectId}, description={body.Description}");
        RunRemoteGoalChange(envelope, "HandleGoalAdd", body.ProjectId, body.GoalId, (service, caller) =>
        {
            service.CreateGoal(caller, new Automaton.Core.Models.Goals.GoalDraft
            {
                Id = body.GoalId,
                Description = body.Description,
                WorkingFolder = body.WorkingFolder ?? string.Empty,
                DownloadedDocsJson = System.Text.Json.JsonSerializer.Serialize(body.DownloadedDocs ?? new List<GoalDownloadedDocBody>()),

                // New goals from a remote device have always landed in the backlog (status 0).
                Status = GoalStatus.Backlog,
                Tasks = Goals.GoalTrackingService.ToTaskDrafts(ToLegacyMilestones(body.Milestones), body.Plan),
                Criteria = ToCriterionDrafts(body.SuccessCriteria)
            });
        });
    }

    private void HandleGoalUpdate(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<GoalUpdateBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleGoalUpdate: Entry - projectId={body.ProjectId}, goalId={body.GoalId}");
        RunRemoteGoalChange(envelope, "HandleGoalUpdate", body.ProjectId, body.GoalId, (service, caller) =>
        {
            ApplyRemoteGoalFields(service, caller, body.GoalId, body.Description, body.WorkingFolder, body.DownloadedDocs, body.Milestones, body.Plan, body.SuccessCriteria);

            if (string.IsNullOrEmpty(body.Status) || !Enum.TryParse<GoalStatus>(body.Status, true, out var parsedStatus))
            {
                return;
            }

            if (parsedStatus == GoalStatus.AwaitingReview)
            {
                return;
            }

            // Completed goes through the gate; a refusal is reported back to the device.
            service.SetGoalStatus(caller, body.GoalId, parsedStatus);
        });
    }

    /// <summary>
    /// The remote protocol describes a goal as lists of strings. Steps and criteria whose text
    /// is unchanged keep their task or criterion, with its status; the rest are added or removed.
    /// </summary>
    private static void ApplyRemoteGoalFields(
        Goals.GoalTrackingService service,
        Goals.GoalCaller caller,
        string goalId,
        string? description,
        string? workingFolder,
        List<GoalDownloadedDocBody>? downloadedDocs,
        List<GoalMilestoneBody>? milestones,
        List<string>? plan,
        List<string>? successCriteria)
    {
        service.UpdateGoalFields(caller, goalId, new Automaton.Core.Models.Goals.GoalFieldChanges
        {
            Description = description,
            WorkingFolder = workingFolder,
            DownloadedDocsJson = downloadedDocs == null ? null : System.Text.Json.JsonSerializer.Serialize(downloadedDocs)
        });

        if (milestones != null || plan != null)
        {
            var current = service.GetGoal(caller, goalId);
            var wanted = Goals.GoalTrackingService.ToTaskDrafts(ToLegacyMilestones(milestones), plan ?? current.Tasks.Select(task => task.Description)).Select(draft => draft.Description).ToList();

            // A device that sends only milestones is adding to the plan, not replacing it.
            if (plan == null)
            {
                wanted = current.Tasks.Select(task => task.Description).Concat(wanted.Where(text => current.Tasks.All(task => task.Description != text))).ToList();
            }

            service.MergeTaskDescriptions(caller, goalId, wanted);
        }

        if (successCriteria != null)
        {
            service.ReplaceCriteriaByDescription(caller, goalId, successCriteria);
        }
    }

    private void HandleGoalDelete(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<GoalDeleteBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleGoalDelete: Entry - projectId={body.ProjectId}, goalId={body.GoalId}");
        RunRemoteGoalChange(envelope, "HandleGoalDelete", body.ProjectId, body.GoalId, (service, caller) => service.DeleteGoal(caller, body.GoalId));
    }

    private void HandleGoalMove(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<GoalMoveBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleGoalMove: Entry - projectId={body.ProjectId}, goalId={body.GoalId}, newStatus={body.NewStatus}");

        if (!Enum.TryParse<GoalStatus>(body.NewStatus, true, out var newStatus) || newStatus == GoalStatus.AwaitingReview)
        {
            AutomatonDebug.LogWarning($"[RemoteSessionService] HandleGoalMove: Exit - invalid status '{body.NewStatus}', expected one of: Backlog, Active, Completed, Blocked, Cancelled");
            return;
        }

        RunRemoteGoalChange(envelope, "HandleGoalMove", body.ProjectId, body.GoalId, (service, caller) => service.SetGoalStatus(caller, body.GoalId, newStatus));
    }

    private void HandleGetTree(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<GetTreeBody>(envelope);
        var currentRevision = Interlocked.Read(ref _treeSnapshotSequence);
        if (currentRevision <= 0)
        {
            currentRevision = Interlocked.Increment(ref _treeSnapshotSequence);
        }
        
        AutomatonDebug.Log($"[REMOTESESSION] HandleGetTree: currentRevision={currentRevision}, ifGreaterThan={body?.IfRevisionGreaterThan ?? 0}");
        
        // Return empty response if client already has the latest revision.
        // IfRevisionGreaterThan is the revision the client already knows about;
        // when it equals or exceeds currentRevision there is nothing new to send.
        if (body != null && currentRevision <= body.IfRevisionGreaterThan)
        {
            AutomatonDebug.Log("[REMOTESESSION] HandleGetTree: returning empty (revision not changed)");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.TreeResponse,
                _deviceIdentityService.LoadOrCreate().DeviceId,
                new TreeResponseBody { Revision = currentRevision, IsEmpty = true, SessionId = _treeSessionId },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
            return;
        }

        // Build full tree snapshot
        var snapshot = BuildCurrentTreeSnapshot();
        AutomatonDebug.Log($"[REMOTESESSION] HandleGetTree: returning snapshot with {snapshot.Projects.Count} projects, {snapshot.Threads.Count} threads");

        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.TreeResponse,
            _deviceIdentityService.LoadOrCreate().DeviceId,
            new TreeResponseBody
            {
                Revision = currentRevision,
                Snapshot = snapshot,
                SessionId = _treeSessionId
            },
            targetDeviceId: envelope.SourceDeviceId,
            replyTo: envelope.Id));
    }

    private void HandleGetConversation(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log("[REMOTESESSION] HandleGetConversation: Entry");
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("[REMOTESESSION] HandleGetConversation: envelope is null");
            return;
        }

        var body = ConnectionMessageSerializer.DeserializeBody<GetConversationBody>(envelope);
        if (body == null || string.IsNullOrWhiteSpace(body.StateId))
        {
            AutomatonDebug.Log("[REMOTESESSION] HandleGetConversation: missing stateId");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.Error,
                _deviceIdentityService.LoadOrCreate().DeviceId,
                new ErrorBody { Message = "stateId is required" },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
            return;
        }

        AutomatonDebug.Log($"[REMOTESESSION] HandleGetConversation: stateId={body.StateId}, ifRevisionGreaterThan={body.IfRevisionGreaterThan}");

        var resolvedStateId = ResolveConversationStateId(body.StateId);
        var lookupStateId = !string.IsNullOrWhiteSpace(resolvedStateId) ? resolvedStateId! : body.StateId;
        AutomatonDebug.Log($"[REMOTESESSION] HandleGetConversation: lookupStateId='{lookupStateId}' (raw='{body.StateId}', resolved='{resolvedStateId ?? "<null>"}')");

        var persistence = new ConversationPersistenceService(lookupStateId);
        var state = persistence.LoadStateAsync().GetAwaiter().GetResult();

        if (state == null && !string.Equals(lookupStateId, body.StateId, StringComparison.Ordinal))
        {
            AutomatonDebug.Log($"[REMOTESESSION] HandleGetConversation: not found at resolved id, retrying raw stateId='{body.StateId}'");
            persistence = new ConversationPersistenceService(body.StateId);
            state = persistence.LoadStateAsync().GetAwaiter().GetResult();
        }

        if (state == null)
        {
            AutomatonDebug.Log($"[REMOTESESSION] HandleGetConversation: state not found for raw='{body.StateId}', resolved='{resolvedStateId ?? "<null>"}'");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.ConversationResponse,
                _deviceIdentityService.LoadOrCreate().DeviceId,
                new ConversationResponseBody
                {
                    StateId = body.StateId,
                    IsEmpty = true
                },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
            return;
        }

        var canonicalStateId = resolvedStateId;
        bool liveIsActive;
        lock (_lock)
        {
            liveIsActive = !string.IsNullOrWhiteSpace(canonicalStateId)
                && _activeGenerationStateIds.ContainsKey(canonicalStateId!);
        }
        var effectiveIsProcessing = liveIsActive || state.IsProcessing;
        var effectiveStatusText = liveIsActive
            ? (string.IsNullOrWhiteSpace(state.StatusText) ? "LLM busy" : state.StatusText)
            : state.StatusText;
        AutomatonDebug.Log($"[REMOTE_BUSY] HandleGetConversation: stateId='{body.StateId}' canonicalStateId='{canonicalStateId}' persisted.IsProcessing={state.IsProcessing} liveIsActive={liveIsActive} -> effectiveIsProcessing={effectiveIsProcessing} effectiveStatusText='{effectiveStatusText}'");

        if (body.IfRevisionGreaterThan >= state.Revision)
        {
            AutomatonDebug.Log($"[REMOTESESSION] HandleGetConversation: revision not changed ({state.Revision} <= {body.IfRevisionGreaterThan})");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.ConversationResponse,
                _deviceIdentityService.LoadOrCreate().DeviceId,
                new ConversationResponseBody
                {
                    Revision = state.Revision,
                    StateId = body.StateId,
                    IsProcessing = effectiveIsProcessing,
                    StatusText = effectiveStatusText,
                    ContextUsage = RemoteConversationTranscript.BuildContextUsage(state.Messages ?? [], state.CompressionSettings),
                    IsEmpty = true
                },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
            return;
        }

        // Return full conversation state
        AutomatonDebug.Log($"[REMOTESESSION] HandleGetConversation: returning {state.Messages.Count} messages, revision={state.Revision}");
        EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
            ConnectionMessageTypes.ConversationResponse,
            _deviceIdentityService.LoadOrCreate().DeviceId,
            new ConversationResponseBody
            {
                Revision = state.Revision,
                StateId = body.StateId,
                DisplayName = state.DisplayName ?? body.StateId,
                LastSavedAt = state.LastSavedAt.ToString("O"),
                Messages = state.Messages ?? new List<Core.Interfaces.Message>(),
                IsProcessing = effectiveIsProcessing,
                StatusText = effectiveStatusText,
                ContextUsage = RemoteConversationTranscript.BuildContextUsage(state.Messages ?? [], state.CompressionSettings),
                IsEmpty = false
            },
            targetDeviceId: envelope.SourceDeviceId,
            replyTo: envelope.Id));
    }

    private void HandleGoalSnapshot(ConnectionEnvelope envelope)
    {
        var body = ConnectionMessageSerializer.DeserializeBody<GoalSnapshotBody>(envelope);
        if (body == null)
        {
            return;
        }

        AutomatonDebug.Log($"[RemoteSessionService] HandleGoalSnapshot: Entry - projectId={body.ProjectId}, goalCount={body.Goals?.Count}");

        // A snapshot is a full sync of one project from another device. It used to delete every
        // goal and insert the snapshot's, which would now take every task, criterion and journal
        // with it. It is applied goal by goal instead: new ones are created, known ones updated
        // in place, and only goals the snapshot no longer contains are deleted.
        RunRemoteGoalChange(envelope, "HandleGoalSnapshot", body.ProjectId, null, (service, caller) =>
        {
            var incoming = (body.Goals ?? new List<ProjectGoalBody>()).Where(goal => goal != null && !string.IsNullOrWhiteSpace(goal.Id)).ToList();
            var existing = service.ListGoals(caller).ToDictionary(header => header.Goal.Id, header => header.Goal, StringComparer.OrdinalIgnoreCase);
            var created = 0;
            var updated = 0;
            var deleted = 0;
            var refused = new List<string>();

            foreach (var goal in incoming)
            {
                var status = int.TryParse(goal.Status, out var parsed) && Enum.IsDefined(typeof(GoalStatus), parsed) ? (GoalStatus)parsed : GoalStatus.Backlog;

                try
                {
                    if (!existing.ContainsKey(goal.Id))
                    {
                        service.CreateGoal(caller, new Automaton.Core.Models.Goals.GoalDraft
                        {
                            Id = goal.Id,
                            Description = goal.Description,
                            WorkingFolder = goal.WorkingFolder ?? string.Empty,
                            DownloadedDocsJson = System.Text.Json.JsonSerializer.Serialize(goal.DownloadedDocs ?? new List<GoalDownloadedDocBody>()),
                            Status = status == GoalStatus.Completed || status == GoalStatus.AwaitingReview ? GoalStatus.Active : status,
                            Tasks = Goals.GoalTrackingService.ToTaskDrafts(ToLegacyMilestones(goal.Milestones), goal.Plan),
                            Criteria = ToCriterionDrafts(goal.SuccessCriteria)
                        });
                        created++;
                    }
                    else
                    {
                        ApplyRemoteGoalFields(service, caller, goal.Id, goal.Description, goal.WorkingFolder, goal.DownloadedDocs, goal.Milestones, goal.Plan, goal.SuccessCriteria);
                        updated++;
                    }

                    if (status == GoalStatus.AwaitingReview)
                    {
                        continue;
                    }

                    // The sending device is where the goal was completed; this one mirrors it.
                    service.SetGoalStatus(caller, goal.Id, status, "synced from another device", overrideGate: status == GoalStatus.Completed);
                }
                catch (Exception ex) when (ex is Goals.GoalRuleException || ex is Goals.GoalConflictException)
                {
                    refused.Add($"{goal.Id}: {ex.Message}");
                }
            }

            var incomingIds = new HashSet<string>(incoming.Select(goal => goal.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var goalId in existing.Keys.Where(id => !incomingIds.Contains(id)).ToList())
            {
                service.DeleteGoal(caller, goalId);
                deleted++;
            }

            AutomatonDebug.Log($"[RemoteSessionService] HandleGoalSnapshot: created={created}, updated={updated}, deleted={deleted}, refused={refused.Count}{(refused.Count == 0 ? string.Empty : " - " + string.Join(" | ", refused))}");
        });
    }

    private RemoteDeviceSession EnsureSession(string remoteDeviceId)
    {
        if (_sessions.TryGetValue(remoteDeviceId, out var session))
        {
            TouchSession(session);
            return session;
        }

        MakeSessionCapacity(remoteDeviceId);
        session = new RemoteDeviceSession
        {
            RemoteDeviceId = remoteDeviceId,
            RemoteDeviceName = remoteDeviceId
        };
        _sessions[remoteDeviceId] = session;
        TouchSession(session);
        return session;
    }

    private void AddMessage(RemoteDeviceSession session, string direction, string text)
    {
        if (_retention != null)
        {
            if (!_sessions.TryGetValue(session.RemoteDeviceId, out var retained) || !ReferenceEquals(retained, session)) return;
            if (text.Length > _retention.MessageCharacters) { text = Clip(text, _retention.MessageCharacters); MarkTrimmed(session); }
            _sessionCharacters += text.Length;
            TouchSession(session);
        }
        session.Messages.Add(new RemoteDeviceSessionMessage
        {
            Direction = direction,
            Text = text
        });
        TrimSessionLog(session);
    }

    private void DeliverStreamingChunk(PendingRemoteQuery pendingQuery, int seq, string base64Chunk, int expectedFirstSeq)
    {
        AutomatonDebug.Log($"[STREAMORDER] DeliverStreamingChunk: Entry seq={seq} expectedFirstSeq={expectedFirstSeq} last={pendingQuery?.LastReceivedSeq ?? -2}");
        if (pendingQuery == null)
        {
            AutomatonDebug.LogWarning("[STREAMORDER] DeliverStreamingChunk: pendingQuery is null, skipping");
            return;
        }

        if (string.IsNullOrEmpty(base64Chunk))
        {
            AutomatonDebug.LogWarning($"[STREAMORDER] DeliverStreamingChunk: empty chunk for seq={seq}, skipping");
            return;
        }

        var decodedChunk = DecodeQueryChunk(base64Chunk);
        ChargeDecodedResponse(pendingQuery, decodedChunk.Length);

        if (seq < 0)
        {
            AutomatonDebug.Log($"[STREAMORDER] DeliverStreamingChunk: legacy chunk without seq, delivering immediately, length={decodedChunk.Length}");
            if (!IsQueryResponseActive(pendingQuery)) return;
            pendingQuery.OnChunk?.Invoke(decodedChunk);
            if (_queryResponseLimits == null) pendingQuery.StreamingChunks.Add(base64Chunk);
            AutomatonDebug.Log("[STREAMORDER] DeliverStreamingChunk: Exit (legacy)");
            return;
        }

        List<string> readyChunks;
        List<string> readyBase64Chunks;
        int firstReadySeq;
        int lastReadySeq;
        int bufferedAfter;

        lock (pendingQuery)
        {
            if (pendingQuery.ProcessedSequences.Contains(seq))
            {
                AutomatonDebug.LogWarning($"[STREAMORDER] Duplicate streaming chunk ignored: seq={seq}, last={pendingQuery.LastReceivedSeq}, processedCount={pendingQuery.ProcessedSequences.Count}");
                return;
            }

            // Establish the expected-next sequence:
            //  * Deterministic senders (TextSeq path) pass expectedFirstSeq >= 0,
            //    so we wait for that exact starting seq and buffer anything past it.
            //    A reordered first arrival (e.g. seq=3 before 1, 2) is buffered,
            //    not silently adopted as the new baseline.
            //  * Legacy senders pass expectedFirstSeq = -1; the first observed
            //    seq becomes the baseline because the global per-device counter
            //    can begin at any value after reconnect/replay.
            int expectedNext;
            if (pendingQuery.LastReceivedSeq < 0)
            {
                if (expectedFirstSeq < 0)
                {
                    AutomatonDebug.Log($"[STREAMORDER] First streaming chunk (legacy seq), adopting seq={seq} as baseline");
                    expectedNext = seq;
                }
                else
                {
                    expectedNext = expectedFirstSeq;
                }
            }
            else
            {
                if (_queryResponseLimits != null && pendingQuery.LastReceivedSeq == int.MaxValue)
                    throw new RemoteQueryResponseException("Remote query text sequence is exhausted.");
                expectedNext = pendingQuery.LastReceivedSeq + 1;
            }

            if (seq < expectedNext)
            {
                AutomatonDebug.LogWarning($"[STREAMORDER] Stale streaming chunk ignored: seq={seq}, expectedNext={expectedNext}, last={pendingQuery.LastReceivedSeq}");
                return;
            }

            if (seq > expectedNext)
            {
                if (pendingQuery.PendingOutOfOrderChunks.ContainsKey(seq))
                {
                    AutomatonDebug.LogWarning($"[STREAMORDER] Out-of-order chunk already buffered, ignoring duplicate: seq={seq}");
                    return;
                }

                CheckResponseOrdering(pendingQuery, seq, expectedNext, pendingQuery.PendingOutOfOrderChunks.Count);
                pendingQuery.PendingOutOfOrderChunks[seq] = decodedChunk;
                AutomatonDebug.LogWarning($"[STREAMORDER] Buffering out-of-order chunk: seq={seq}, expectedNext={expectedNext}, missing={seq - expectedNext}, bufferedCount={pendingQuery.PendingOutOfOrderChunks.Count}");
                return;
            }

            readyChunks = new List<string> { decodedChunk };
            readyBase64Chunks = new List<string> { base64Chunk };
            firstReadySeq = seq;
            pendingQuery.ProcessedSequences.Add(seq);
            pendingQuery.LastReceivedSeq = seq;

            while (pendingQuery.PendingOutOfOrderChunks.TryGetValue(pendingQuery.LastReceivedSeq + 1, out var nextChunk))
            {
                var nextSeq = pendingQuery.LastReceivedSeq + 1;
                pendingQuery.PendingOutOfOrderChunks.Remove(nextSeq);
                readyChunks.Add(nextChunk);
                if (_queryResponseLimits == null) readyBase64Chunks.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(nextChunk)));
                pendingQuery.ProcessedSequences.Add(nextSeq);
                pendingQuery.LastReceivedSeq = nextSeq;
            }

            lastReadySeq = pendingQuery.LastReceivedSeq;
            bufferedAfter = pendingQuery.PendingOutOfOrderChunks.Count;
        }

        AutomatonDebug.Log($"[STREAMORDER] Delivering {readyChunks.Count} contiguous chunks: seqRange={firstReadySeq}..{lastReadySeq}, bufferedRemaining={bufferedAfter}");

        for (var i = 0; i < readyChunks.Count; i++)
        {
            try
            {
                if (!IsQueryResponseActive(pendingQuery)) return;
                pendingQuery.OnChunk?.Invoke(readyChunks[i]);
                if (_queryResponseLimits == null) pendingQuery.StreamingChunks.Add(readyBase64Chunks[i]);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[STREAMORDER] OnChunk callback threw for seq={firstReadySeq + i}: {ex.Message}");
            }
        }

        AutomatonDebug.Log($"[STREAMORDER] DeliverStreamingChunk: Exit lastReceived={lastReadySeq} buffered={bufferedAfter}");
    }

    /// <summary>
    /// M4 (XCHAT): receive a single raw SSE line from the owner and replay
    /// it through the same pure-decode + isolated-apply pipeline the owner
    /// ran. Mirrors the shape of <see cref="DeliverStreamingChunk"/> (dedup
    /// via <c>RawProcessedSequences</c>, reorder via
    /// <c>PendingRawOutOfOrderChunks</c>) but the "ready" items are SSE
    /// lines fed through <see cref="OpenAIStreamDecoder.DecodeLine"/> +
    /// <see cref="LlmStreamApplier.Apply"/>, with the same
    /// <c>pendingQuery.OnChunk</c> callback as the text path. The remote UI
    /// sees a byte-identical text-delta stream as the owner, just produced
    /// by replaying raw bytes rather than the already-decoded deltas.
    /// </summary>
    private void DeliverRawLineChunk(PendingRemoteQuery pendingQuery, int seq, string base64Line, int expectedFirstSeq)
    {
        if (pendingQuery == null)
        {
            AutomatonDebug.LogWarning("[XCHAT-RAW] DeliverRawLineChunk: pendingQuery is null, skipping");
            return;
        }

        // Owners before 5 Nov 2026 number every recorded SSE line, including the
        // blank separator between events, and send that blank line as an empty
        // chunk. It carries nothing to replay but it does hold a sequence number:
        // dropping it strands every later line in the reorder buffer.
        if (string.IsNullOrEmpty(base64Line) && seq < 0)
        {
            AutomatonDebug.LogWarning($"[XCHAT-RAW] DeliverRawLineChunk: empty raw line without TextSeq, nothing to replay, skipping");
            return;
        }

        if (string.IsNullOrEmpty(base64Line))
        {
            AutomatonDebug.Log($"[XCHAT-RAW] DeliverRawLineChunk: blank separator line seq={seq}, taking its sequence slot");
        }

        var decodedLine = string.IsNullOrEmpty(base64Line) ? string.Empty : DecodeQueryChunk(base64Line);
        ChargeDecodedResponse(pendingQuery, decodedLine.Length);

        if (seq < 0)
        {
            // Legacy/unspecified seq: deliver immediately.
            AutomatonDebug.LogWarning($"[XCHAT-RAW] DeliverRawLineChunk: legacy raw line without TextSeq, delivering immediately, length={decodedLine.Length}");
            ReplayRawLine(pendingQuery, decodedLine);
            return;
        }

        List<string> readyLines;
        int firstReadySeq;
        int lastReadySeq;
        int bufferedAfter;

        lock (pendingQuery)
        {
            if (pendingQuery.RawProcessedSequences.Contains(seq))
            {
                AutomatonDebug.LogWarning($"[XCHAT-RAW] Duplicate raw line ignored: seq={seq}, last={pendingQuery.LastReceivedRawSeq}, processedCount={pendingQuery.RawProcessedSequences.Count}");
                return;
            }

            int expectedNext;
            if (pendingQuery.LastReceivedRawSeq < 0)
            {
                if (expectedFirstSeq < 0)
                {
                    expectedNext = seq;
                }
                else
                {
                    expectedNext = expectedFirstSeq;
                }
            }
            else
            {
                if (_queryResponseLimits != null && pendingQuery.LastReceivedRawSeq == int.MaxValue)
                    throw new RemoteQueryResponseException("Remote query raw sequence is exhausted.");
                expectedNext = pendingQuery.LastReceivedRawSeq + 1;
            }

            if (seq < expectedNext)
            {
                AutomatonDebug.LogWarning($"[XCHAT-RAW] Stale raw line ignored: seq={seq}, expectedNext={expectedNext}, last={pendingQuery.LastReceivedRawSeq}");
                return;
            }

            if (seq > expectedNext)
            {
                if (pendingQuery.PendingRawOutOfOrderChunks.ContainsKey(seq))
                {
                    AutomatonDebug.LogWarning($"[XCHAT-RAW] Out-of-order raw line already buffered, ignoring duplicate: seq={seq}");
                    return;
                }

                CheckResponseOrdering(pendingQuery, seq, expectedNext, pendingQuery.PendingRawOutOfOrderChunks.Count);
                pendingQuery.PendingRawOutOfOrderChunks[seq] = decodedLine;
                AutomatonDebug.LogWarning($"[XCHAT-RAW] Buffering out-of-order raw line: seq={seq}, expectedNext={expectedNext}, missing={seq - expectedNext}, bufferedCount={pendingQuery.PendingRawOutOfOrderChunks.Count}");
                return;
            }

            readyLines = new List<string> { decodedLine };
            firstReadySeq = seq;
            pendingQuery.RawProcessedSequences.Add(seq);
            pendingQuery.LastReceivedRawSeq = seq;

            while (pendingQuery.PendingRawOutOfOrderChunks.TryGetValue(pendingQuery.LastReceivedRawSeq + 1, out var nextLine))
            {
                var nextSeq = pendingQuery.LastReceivedRawSeq + 1;
                pendingQuery.PendingRawOutOfOrderChunks.Remove(nextSeq);
                readyLines.Add(nextLine);
                pendingQuery.RawProcessedSequences.Add(nextSeq);
                pendingQuery.LastReceivedRawSeq = nextSeq;
            }

            lastReadySeq = pendingQuery.LastReceivedRawSeq;
            bufferedAfter = pendingQuery.PendingRawOutOfOrderChunks.Count;
        }

        AutomatonDebug.Log($"[XCHAT-RAW] Replaying {readyLines.Count} contiguous raw line(s): seqRange={firstReadySeq}..{lastReadySeq}, bufferedRemaining={bufferedAfter}");

        for (var i = 0; i < readyLines.Count; i++)
        {
            try
            {
                lock (pendingQuery) ReplayRawLine(pendingQuery, readyLines[i]);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[XCHAT-RAW] ReplayRawLine threw for seq={firstReadySeq + i}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// M4 (XCHAT): run one raw SSE line through the shared decoder + apply
    /// pipeline. Lazily allocates the per-stream replay state on the first
    /// call so streams that only get decoded text don't pay the cost.
    /// </summary>
    private void ReplayRawLine(PendingRemoteQuery pendingQuery, string rawLine)
    {
        if (pendingQuery.RawContentBuilder == null)
        {
            pendingQuery.RawContentBuilder = new StringBuilder();
            pendingQuery.RawReasoningBuilder = new StringBuilder();
            pendingQuery.RawToolCalls = new Dictionary<int, StreamingToolCallBuilder>();
            pendingQuery.RawAiResponse = new AIResponse();
            pendingQuery.RawLiveThinkState = new LiveThinkBlockState();
            pendingQuery.RawReplayFlushed = false;
            AutomatonDebug.Log("[XCHAT-RAW] Initialised raw replay state for new stream");
        }

        foreach (var streamEvent in OpenAIStreamDecoder.DecodeLine(rawLine))
        {
            // StreamDoneEvent is the IO-loop stop signal in the owner; on the
            // remote replay side there is no IO loop, so we just drop it.
            if (streamEvent is StreamDoneEvent)
            {
                continue;
            }

            LlmStreamApplier.Apply(
                streamEvent,
                pendingQuery.RawContentBuilder,
                pendingQuery.RawReasoningBuilder,
                pendingQuery.RawToolCalls,
                pendingQuery.RawAiResponse,
                delta => pendingQuery.RawEmitted.Append(delta),
                pendingQuery.RawLiveThinkState);
        }
    }

    /// <summary>
    /// M4 (XCHAT): flush any pending reasoning on stream end, mirroring the
    /// owner's post-loop <c>FlushPendingReasoningBlock</c> call.
    /// </summary>
    private void FlushRawReplay(PendingRemoteQuery pendingQuery)
    {
        if (pendingQuery.RawLiveThinkState == null)
        {
            return;
        }

        if (pendingQuery.RawReplayFlushed)
        {
            return;
        }

        pendingQuery.RawReplayFlushed = true;
        LlmStreamApplier.FlushPendingReasoningBlock(pendingQuery.RawLiveThinkState, delta => pendingQuery.RawEmitted.Append(delta));
        AutomatonDebug.Log($"[XCHAT-RAW] Replay reconstructed {pendingQuery.RawEmitted.Length} chars (not emitted to UI; text stream drives display)");
    }

    private int NextSequence(string remoteDeviceId)
    {
        lock (_lock)
        {
            var next = _sessionSequences.TryGetValue(remoteDeviceId, out var current) ? current + 1 : 1;
            _sessionSequences[remoteDeviceId] = next;
            return next;
        }
    }

    /// <summary>
    /// Receives a <c>remember_search</c> RPC: runs the local FTS search and replies with hits.
    /// </summary>
    private void HandleRememberSearch(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log("[REMOTESESSION] HandleRememberSearch: Entry");
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("[REMOTESESSION] HandleRememberSearch: envelope is null");
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        var body = ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(envelope);
        if (body == null || string.IsNullOrWhiteSpace(body.Query))
        {
            AutomatonDebug.Log("[REMOTESESSION] HandleRememberSearch: missing query");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.RememberSearchResponse,
                identity.DeviceId,
                new RememberSearchResponseBody { Error = "query is required" },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
            return;
        }

        AutomatonDebug.Log($"[REMOTESESSION] HandleRememberSearch: query='{body.Query}', max={body.MaxResults}, source={body.Source}, global={body.Global}, projectFilter='{body.ProjectFilter ?? "<null>"}', detailed={body.Detailed}");

        try
        {
            if (body.Detailed)
            {
                var detailed = BuildDetailedSearchResponse(body);
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.RememberSearchResponse,
                    identity.DeviceId,
                    detailed,
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
                AutomatonDebug.Log($"[REMOTESESSION] HandleRememberSearch: Exiting - detailed, {detailed.Hits.Count} hit(s) in {detailed.Conversations?.Count ?? 0} conversation(s)");
                return;
            }

            var search = ConversationSearchService.Instance;
            var maxResults = body.MaxResults <= 0 ? 10 : Math.Min(body.MaxResults, 50);
            var sourceEnum = body.Source?.Trim().ToLowerInvariant() switch
            {
                "dreams" or "dream" => SearchSource.Dreams,
                "both" or "all" => SearchSource.Both,
                _ => SearchSource.Chats
            };

            // remember_global passes Global=true so we ignore any inbound project filter.
            var projectFilter = body.Global ? null : body.ProjectFilter;

            var hits = search.Search(body.Query, maxResults, projectFilter, sourceEnum);

            var response = new RememberSearchResponseBody
            {
                TotalMessagesIndexed = search.GetTotalMessagesIndexed(),
                IndexedConversations = search.GetIndexedCount(),
                Hits = hits.Select(h => new RememberSearchHitBody
                {
                    ConversationId = h.ConversationId,
                    ProjectId = h.ProjectId,
                    Role = h.Role,
                    Snippet = h.Snippet,
                    Rank = h.Rank,
                    Source = h.Source,
                    Timestamp = h.Timestamp,
                    Origin = h.Origin
                }).ToList()
            };

            AutomatonDebug.Log($"[REMOTESESSION] HandleRememberSearch: returning {response.Hits.Count} hits ({response.Hits.Count(h => h.Origin == Search.SearchOrigins.Compressed)} compressed)");

            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.RememberSearchResponse,
                identity.DeviceId,
                response,
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTESESSION] HandleRememberSearch failed: {ex.Message}");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.RememberSearchResponse,
                identity.DeviceId,
                new RememberSearchResponseBody { Error = ex.Message },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
        }
        AutomatonDebug.Log("[REMOTESESSION] HandleRememberSearch: Exiting");
    }

    /// <summary>Most hits a detailed search returns; the search dialog's own limit.</summary>
    private const int MaxDetailedSearchHits = 400;

    /// <summary>
    /// The search dialog's search, run here for a peer that asked across the mesh: the same
    /// keyword origins, meaning and dates the dialog uses locally, every hit with the detail the
    /// dialog shows, and each conversation's label and place in this device's tree.
    /// </summary>
    private static RememberSearchResponseBody BuildDetailedSearchResponse(RememberSearchBody body)
    {
        AutomatonDebug.Log($"[REMOTESESSION] BuildDetailedSearchResponse: Entry - query='{body.Query}', semantic={body.Semantic}, origins={string.Join("+", body.Origins ?? new List<string>())}, from={body.From:yyyy-MM-dd}, to={body.To:yyyy-MM-dd}");

        var search = ConversationSearchService.Instance;
        var maxHits = body.MaxResults <= 0 ? MaxDetailedSearchHits : Math.Min(body.MaxResults, MaxDetailedSearchHits);
        var hits = search
            .SearchMessagesAsync(
                body.Query,
                maxHits,
                semantic: body.Semantic && search.SemanticAvailable,
                origins: body.Origins ?? new List<string>(),
                dates: new SearchDateRange(ToUtcOffset(body.From), ToUtcOffset(body.To)))
            .GetAwaiter().GetResult();

        var sessionIds = hits
            .Select(hit => hit.ConversationId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var summaries = ConversationHistoryReader.LoadSummaries(sessionIds);

        var stateIds = summaries.Values.Select(summary => summary.StateId)
            .Concat(hits.Select(hit => hit.StateId));
        var chats = ChatLocator.FindByStateIds(ConfigDatabase.Instance, stateIds);

        var response = new RememberSearchResponseBody
        {
            TotalMessagesIndexed = search.GetTotalMessagesIndexed(),
            IndexedConversations = search.GetIndexedCount(),
            Hits = hits.Select(hit => new RememberSearchHitBody
            {
                ConversationId = hit.ConversationId,
                ProjectId = hit.ProjectId,
                Role = hit.Role,
                Snippet = hit.MarkedSnippet,
                Rank = hit.Rank,
                Timestamp = hit.Timestamp,
                Origin = hit.Origin,
                StateId = hit.StateId,
                MessageId = hit.MessageId,
                MessageIndex = hit.MessageIndex,
                MarkedSnippet = hit.MarkedSnippet,
                MatchKind = hit.MatchKind,
                Distance = hit.Distance,
                Importance = hit.Importance
            }).ToList(),
            Conversations = summaries.Values.Select(summary =>
            {
                chats.TryGetValue(summary.StateId, out var chat);
                return new RememberSearchConversationBody
                {
                    SessionId = summary.SessionId,
                    StateId = summary.StateId,
                    Title = summary.Title,
                    ProjectId = summary.ProjectId,
                    ProjectName = summary.ProjectName,
                    UpdatedAt = summary.UpdatedAt,
                    MessageCount = summary.MessageCount,
                    IsArchived = summary.IsArchived,
                    Chat = chat
                };
            }).ToList()
        };

        AutomatonDebug.Log($"[REMOTESESSION] BuildDetailedSearchResponse: Exit - {response.Hits.Count} hit(s), {response.Conversations.Count} conversation(s), {chats.Count} of them chats");
        return response;
    }

    /// <summary>A date sent as UTC, back as the offset the search's date range takes.</summary>
    private static DateTimeOffset? ToUtcOffset(DateTime? utc)
    {
        return utc.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc))
            : null;
    }

    /// <summary>
    /// Receives a <c>remember_search_response</c> reply and completes the matching pending RPC.
    /// </summary>
    private void HandleRememberSearchResponse(ConnectionEnvelope envelope) => CompletePendingRpc(envelope, _pendingRememberSearches);

    /// <summary>
    /// Issues a <c>remember_search</c> RPC to another device on the network and awaits its reply.
    /// Times out after <paramref name="timeout"/> (default 60s) and throws <see cref="TimeoutException"/>.
    /// </summary>
    public async Task<RememberSearchResponseBody> SearchRemoteMemoryAsync(
        string targetDeviceId,
        string query,
        int maxResults,
        string source,
        string? projectFilter,
        bool global,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[REMOTESESSION] SearchRemoteMemoryAsync: Entry - target={targetDeviceId}, query='{query}', max={maxResults}, source={source}, global={global}");
        Assertions.AssertNotNullOrEmpty(query, "query");

        return await SearchRemoteMemoryAsync(
            targetDeviceId,
            new RememberSearchBody
            {
                Query = query,
                MaxResults = maxResults,
                Source = source,
                ProjectFilter = projectFilter,
                Global = global
            },
            timeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues a <c>remember_search</c> RPC carrying <paramref name="request"/> as it is - the
    /// form the search dialog uses to ask for a detailed search - and awaits the reply. Times
    /// out after <paramref name="timeout"/> (default 60s) and throws <see cref="TimeoutException"/>.
    /// </summary>
    public async Task<RememberSearchResponseBody> SearchRemoteMemoryAsync(
        string targetDeviceId,
        RememberSearchBody request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[REMOTESESSION] SearchRemoteMemoryAsync(request): Entry - target={targetDeviceId}, query='{request?.Query}', detailed={request?.Detailed}");
        Assertions.AssertNotNullOrEmpty(targetDeviceId, "targetDeviceId");
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        Assertions.AssertNotNullOrEmpty(request.Query, "request.Query");
        if (request.Page != null) cancellationToken.ThrowIfCancellationRequested();

        var identity = _deviceIdentityService.LoadOrCreate();
        targetDeviceId = ResolveTargetDeviceId(targetDeviceId, identity.DeviceId);

        if (string.Equals(targetDeviceId, identity.DeviceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("targetDeviceId is this device; call ConversationSearchService directly instead.");
        }

        return await SendRpcAndAwaitAsync(ConnectionMessageTypes.RememberSearch, identity.DeviceId, targetDeviceId,
            request, request.Page != null, _pendingRememberSearches, timeout ?? TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Receives a <c>remember_get</c> RPC: loads a conversation by id and replies with its messages.
    /// </summary>
    private void HandleRememberGet(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log("[REMOTESESSION] HandleRememberGet: Entry");
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("[REMOTESESSION] HandleRememberGet: envelope is null");
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        var body = ConnectionMessageSerializer.DeserializeBody<RememberGetBody>(envelope);
        if (body == null || string.IsNullOrWhiteSpace(body.ConversationId))
        {
            AutomatonDebug.Log("[REMOTESESSION] HandleRememberGet: missing conversationId");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.RememberGetResponse,
                identity.DeviceId,
                new RememberGetResponseBody { Error = "conversationId is required" },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
            return;
        }

        AutomatonDebug.Log($"[REMOTESESSION] HandleRememberGet: conversationId='{body.ConversationId}', maxMessages={body.MaxMessages}, transcript={body.Transcript}");

        try
        {
            if (body.Transcript)
            {
                // The search dialog reading a hit on this device: the transcript exactly as the
                // dialog reads a local one, so it can find and highlight the matched message.
                var transcript = ConversationHistoryReader.LoadTranscript(body.ConversationId, body.Probe);
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.RememberGetResponse,
                    identity.DeviceId,
                    new RememberGetResponseBody
                    {
                        Found = transcript != null,
                        ConversationId = body.ConversationId,
                        SessionId = transcript?.SessionId ?? string.Empty,
                        ProjectId = transcript?.ProjectId,
                        LastSavedAt = transcript?.UpdatedAt,
                        TotalMessages = transcript?.Messages.Count ?? 0,
                        Transcript = transcript
                    },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
                AutomatonDebug.Log($"[REMOTESESSION] HandleRememberGet: Exiting - transcript found={transcript != null}, messages={transcript?.Messages.Count ?? 0}");
                return;
            }

            var db = ConfigDatabase.Instance;
            var idPrefix = body.ConversationId + "%";
            var row = db.Query(
                @"SELECT Id, ProjectId, State,
                  json_extract(State, '$.sessionId') as SessionId
                  FROM ConversationState
                  WHERE Id = @Id
                     OR json_extract(State, '$.sessionId') = @Id
                     OR Id LIKE @IdPrefix
                     OR json_extract(State, '$.sessionId') LIKE @IdPrefix
                  LIMIT 1",
                new SqliteParameter("@Id", body.ConversationId),
                new SqliteParameter("@IdPrefix", idPrefix))
                .FirstOrDefault();

            if (row == null)
            {
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.RememberGetResponse,
                    identity.DeviceId,
                    new RememberGetResponseBody { Found = false, ConversationId = body.ConversationId },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
                return;
            }

            var stateJson = row["State"] as string;
            var projectId = row["ProjectId"] as string;

            if (string.IsNullOrEmpty(stateJson))
            {
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.RememberGetResponse,
                    identity.DeviceId,
                    new RememberGetResponseBody { Found = true, ConversationId = body.ConversationId, ProjectId = projectId },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
                return;
            }

            var state = JsonSerializer.Deserialize<ConversationState>(stateJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (state == null)
            {
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                    ConnectionMessageTypes.RememberGetResponse,
                    identity.DeviceId,
                    new RememberGetResponseBody { Error = "Failed to parse conversation state", ConversationId = body.ConversationId },
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id));
                return;
            }

            var maxMessages = body.MaxMessages;
            IEnumerable<Interfaces.Message> messages = state.Messages;
            if (maxMessages > 0 && state.Messages.Count > maxMessages)
            {
                messages = messages.TakeLast(maxMessages);
            }

            var response = new RememberGetResponseBody
            {
                Found = true,
                ConversationId = body.ConversationId,
                SessionId = state.SessionId,
                ProjectId = projectId,
                TotalMessages = state.Messages.Count,
                LastSavedAt = state.LastSavedAt == default ? null : state.LastSavedAt.ToString("O"),
                Messages = messages.Select(m => new RememberGetMessageBody
                {
                    Role = m.Role,
                    Content = m.Content ?? string.Empty
                }).ToList()
            };

            AutomatonDebug.Log($"[REMOTESESSION] HandleRememberGet: returning {response.Messages.Count}/{response.TotalMessages} messages");

            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.RememberGetResponse,
                identity.DeviceId,
                response,
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTESESSION] HandleRememberGet failed: {ex.Message}");
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.RememberGetResponse,
                identity.DeviceId,
                new RememberGetResponseBody { Error = ex.Message, ConversationId = body.ConversationId },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id));
        }
        AutomatonDebug.Log("[REMOTESESSION] HandleRememberGet: Exiting");
    }

    /// <summary>
    /// Receives a <c>remember_get_response</c> reply and completes the matching pending RPC.
    /// </summary>
    private void HandleRememberGetResponse(ConnectionEnvelope envelope) => CompletePendingRpc(envelope, _pendingRememberGets);

    /// <summary>
    /// Issues a <c>remember_get</c> RPC to another device on the network and awaits its reply.
    /// </summary>
    public async Task<RememberGetResponseBody> GetRemoteConversationAsync(
        string targetDeviceId,
        string conversationId,
        int maxMessages,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[REMOTESESSION] GetRemoteConversationAsync: Entry - target={targetDeviceId}, conversationId='{conversationId}', maxMessages={maxMessages}");
        Assertions.AssertNotNullOrEmpty(conversationId, "conversationId");

        return await GetRemoteConversationAsync(
            targetDeviceId,
            new RememberGetBody
            {
                ConversationId = conversationId,
                MaxMessages = maxMessages
            },
            timeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues a <c>remember_get</c> RPC carrying <paramref name="request"/> as it is - the form
    /// the search dialog uses to ask for a whole transcript - and awaits the reply. Times out
    /// after <paramref name="timeout"/> (default 60s) and throws <see cref="TimeoutException"/>.
    /// </summary>
    public async Task<RememberGetResponseBody> GetRemoteConversationAsync(
        string targetDeviceId,
        RememberGetBody request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[REMOTESESSION] GetRemoteConversationAsync(request): Entry - target={targetDeviceId}, conversationId='{request?.ConversationId}', transcript={request?.Transcript}");
        Assertions.AssertNotNullOrEmpty(targetDeviceId, "targetDeviceId");
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        Assertions.AssertNotNullOrEmpty(request.ConversationId, "request.ConversationId");
        if (request.Page != null) cancellationToken.ThrowIfCancellationRequested();

        var identity = _deviceIdentityService.LoadOrCreate();
        targetDeviceId = ResolveTargetDeviceId(targetDeviceId, identity.DeviceId);

        if (string.Equals(targetDeviceId, identity.DeviceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("targetDeviceId is this device; query the local conversation store directly instead.");
        }

        return await SendRpcAndAwaitAsync(ConnectionMessageTypes.RememberGet, identity.DeviceId, targetDeviceId,
            request, request.Page != null, _pendingRememberGets, timeout ?? TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>This device's own canonical DeviceId.</summary>
    public string LocalDeviceId => _deviceIdentityService.LoadOrCreate().DeviceId;

    /// <summary>
    /// Public wrapper around <see cref="ResolveTargetDeviceId"/>: resolves a DeviceId-or-name to a
    /// canonical DeviceId (or this device's id for "self"/local). Throws if no device matches.
    /// </summary>
    public string ResolveDeviceId(string targetIdOrName) => ResolveTargetDeviceId(targetIdOrName, LocalDeviceId);

    /// <summary>
    /// Every device in the topology other than this one, online or not. Empty when
    /// there is no topology, as on a device that has never connected.
    /// </summary>
    public IReadOnlyList<ConnectedDeviceInfo> GetOtherDevices()
    {
        var localDeviceId = LocalDeviceId;
        var devices = _deviceTopologyService?.Devices
            .Where(device => !string.Equals(device.DeviceId, localDeviceId, StringComparison.Ordinal))
            .ToList() ?? [];

        AutomatonDebug.Log($"[REMOTESESSION] GetOtherDevices: {devices.Count} device(s)");
        return devices;
    }

    /// <summary>
    /// Receives a <c>tool_invoke</c> RPC: runs the named tool locally via the registry and replies
    /// with the serialized <see cref="ToolResult"/>. Executed off the dispatcher thread because tool
    /// execution (shell, ssh, etc.) can block for a long time.
    /// </summary>
    private void HandleToolInvoke(ConnectionEnvelope envelope)
    {
        AutomatonDebug.Log("[REMOTESESSION] HandleToolInvoke: Entry");
        if (envelope == null)
        {
            AutomatonDebug.LogWarning("[REMOTESESSION] HandleToolInvoke: envelope is null");
            return;
        }

        StartRemoteRequest(envelope, "remote tool invocation", token => RunToolInvokeAsync(envelope, token), background: true);
    }

    private async Task RunToolInvokeAsync(ConnectionEnvelope envelope, CancellationToken hostToken)
    {
        hostToken.ThrowIfCancellationRequested();
        using var invocationLifetime = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        lock (_lock) _activeSessionInputCancellations[(envelope.SourceDeviceId, envelope.Id)] = new(envelope.SourceDeviceId, invocationLifetime);
        var identity = _deviceIdentityService.LoadOrCreate();
        var sourceDeviceId = envelope.SourceDeviceId;
        var replyTo = envelope.Id;

        void Reply(ToolInvokeResponseBody body)
        {
            EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(
                ConnectionMessageTypes.ToolInvokeResponse,
                identity.DeviceId,
                body,
                targetDeviceId: sourceDeviceId,
                replyTo: replyTo));
        }

        try
        {
            var body = ConnectionMessageSerializer.DeserializeBody<ToolInvokeBody>(envelope);
            if (body == null || string.IsNullOrWhiteSpace(body.ToolId))
            {
                AutomatonDebug.Log("[REMOTESESSION] RunToolInvokeAsync: missing toolId");
                Reply(new ToolInvokeResponseBody { Error = "toolId is required" });
                return;
            }

            AutomatonDebug.Log($"[REMOTESESSION] RunToolInvokeAsync: toolId='{body.ToolId}', argsLen={body.ArgsJson?.Length ?? 0}");

            var registry = ToolRegistry.Current;
            if (registry == null)
            {
                AutomatonDebug.LogError("[REMOTESESSION] RunToolInvokeAsync: no ToolRegistry available");
                Reply(new ToolInvokeResponseBody { Error = "No tool registry available on remote device" });
                return;
            }

            var tool = await registry.GetToolAsync(body.ToolId).ConfigureAwait(false);
            if (tool == null)
            {
                AutomatonDebug.Log($"[REMOTESESSION] RunToolInvokeAsync: tool '{body.ToolId}' not found");
                Reply(new ToolInvokeResponseBody { Error = $"Tool '{body.ToolId}' is not registered on the remote device" });
                return;
            }

            if (tool is not IRemoteInvokable)
            {
                AutomatonDebug.LogWarning($"[REMOTESESSION] RunToolInvokeAsync: tool '{body.ToolId}' is not remote-invokable");
                Reply(new ToolInvokeResponseBody { Error = $"Tool '{body.ToolId}' is not remote-invokable" });
                return;
            }

            var context = BuildRemoteToolContext();
            context.CancellationToken = invocationLifetime.Token;
            AutomatonDebug.Log($"[REMOTESESSION] RunToolInvokeAsync: executing '{body.ToolId}' with directory='{context.Directory}'");
            invocationLifetime.Token.ThrowIfCancellationRequested();
            var result = await tool.ExecuteAsync(body.ArgsJson ?? "{}", context).ConfigureAwait(false);
            invocationLifetime.Token.ThrowIfCancellationRequested();

            var resultJson = JsonSerializer.Serialize(result);
            AutomatonDebug.Log($"[REMOTESESSION] RunToolInvokeAsync: tool '{body.ToolId}' completed, resultLen={resultJson.Length}");
            Reply(new ToolInvokeResponseBody { ResultJson = resultJson });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[REMOTESESSION] RunToolInvokeAsync failed: {ex.Message}");
            Reply(new ToolInvokeResponseBody { Error = ex.Message });
        }
        finally { lock (_lock) _activeSessionInputCancellations.Remove((envelope.SourceDeviceId, envelope.Id)); }
        AutomatonDebug.Log("[REMOTESESSION] RunToolInvokeAsync: Exiting");
    }

    /// <summary>
    /// Builds a ToolContext for executing a remotely-invoked tool. The permission callback is a
    /// non-null no-op (some tools dereference it without a null check), and the working directory
    /// defaults to the user profile so shell/ssh have a valid CWD.
    /// </summary>
    private static ToolContext BuildRemoteToolContext()
    {
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            directory = AppContext.BaseDirectory;
        }

        return new ToolContext
        {
            Directory = directory,
            Worktree = directory,
            AskPermissionCallback = _ => Task.CompletedTask
        };
    }

    /// <summary>
    /// Receives a <c>tool_invoke_response</c> reply and completes the matching pending RPC.
    /// </summary>
    private void HandleToolInvokeResponse(ConnectionEnvelope envelope) => CompletePendingRpc(envelope, _pendingToolInvokes);

    /// <summary>
    /// Issues a <c>tool_invoke</c> RPC to another device: runs <paramref name="toolId"/> there with
    /// <paramref name="argsJson"/> and awaits the serialized result. Default timeout is generous
    /// (5 min) because remote tools like shell can run for minutes.
    /// </summary>
    public async Task<ToolInvokeResponseBody> InvokeRemoteToolAsync(
        string targetDeviceId,
        string toolId,
        string argsJson,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log($"[REMOTESESSION] InvokeRemoteToolAsync: Entry - target={targetDeviceId}, toolId={toolId}");
        Assertions.AssertNotNullOrEmpty(targetDeviceId, "targetDeviceId");
        Assertions.AssertNotNullOrEmpty(toolId, "toolId");

        var identity = _deviceIdentityService.LoadOrCreate();
        targetDeviceId = ResolveTargetDeviceId(targetDeviceId, identity.DeviceId);

        if (string.Equals(targetDeviceId, identity.DeviceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("targetDeviceId is this device; run the tool locally instead.");
        }

        return await SendRpcAndAwaitAsync(ConnectionMessageTypes.ToolInvoke, identity.DeviceId, targetDeviceId,
            new ToolInvokeBody { ToolId = toolId, ArgsJson = argsJson }, false, _pendingToolInvokes, timeout ?? TimeSpan.FromSeconds(300), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a user-supplied target value (either DeviceId or DeviceName) against the current
    /// topology. Returns the canonical DeviceId. Throws if no device matches — failing fast here
    /// avoids the 10s timeout that would otherwise occur when the master silently drops envelopes
    /// addressed to unknown devices.
    /// </summary>
    private string ResolveTargetDeviceId(string targetIdOrName, string localDeviceId)
    {
        if (_deviceTopologyService == null)
        {
            // No topology available — assume caller passed a valid DeviceId.
            return targetIdOrName;
        }

        var devices = _deviceTopologyService.Devices;
        AutomatonDebug.Log($"[REMOTESESSION] ResolveTargetDeviceId: looking up '{targetIdOrName}' in {devices.Count} known device(s)");

        var match = devices.FirstOrDefault(d => string.Equals(d.DeviceId, targetIdOrName, StringComparison.Ordinal));
        if (match != null)
        {
            return match.DeviceId;
        }

        match = devices.FirstOrDefault(d => string.Equals(d.DeviceName, targetIdOrName, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            AutomatonDebug.Log($"[REMOTESESSION] ResolveTargetDeviceId: resolved name '{targetIdOrName}' -> id '{match.DeviceId}'");
            return match.DeviceId;
        }

        // Allow "self" as a sentinel string and as the local device's own name/id even when
        // topology hasn't yet been broadcast back to us.
        if (string.Equals(targetIdOrName, "self", StringComparison.OrdinalIgnoreCase))
        {
            return localDeviceId;
        }

        var available = devices.Count == 0
            ? "(no devices in topology)"
            : string.Join(", ", devices.Select(d => $"{d.DeviceName} [{d.DeviceId}]"));
        throw new InvalidOperationException(
            $"No connected device matches '{targetIdOrName}' by ID or name. Connected devices: {available}");
    }

    private void EmitOutbound(ConnectionEnvelope envelope)
    {
        var json = ConnectionMessageSerializer.Serialize(envelope);
        RecordOutboundMessage(envelope);
        OutboundMessageCreated?.Invoke(this, json);
    }

    private void RecordOutboundMessage(ConnectionEnvelope envelope)
    {
        lock (_stateUpdateHistoryLock)
        {
            _stateUpdateHistory.Add(new RemoteSessionQueueSnapshotItem
            {
                Id = RetainedMetadata(envelope.Id),
                Status = "Outbound",
                Type = RetainedMetadata(envelope.Type),
                SourceDeviceId = RetainedMetadata(envelope.SourceDeviceId),
                TargetDeviceId = RetainedMetadata(envelope.TargetDeviceId),
                SessionId = RetainedMetadata(envelope.SessionId),
                ReplyTo = RetainedMetadata(envelope.ReplyTo),
                TimestampUtc = envelope.TsUtc,
                BodyJson = DescribeRetainedBody(envelope.Body)
            });

            if (_stateUpdateHistory.Count > (_retention?.DiagnosticEntries ?? 200))
            {
                _stateUpdateHistory.RemoveRange(0, _stateUpdateHistory.Count - (_retention?.DiagnosticEntries ?? 200));
            }
        }
    }

    /// <summary>This device's projects and chats, as tree_snapshot and Chat mode's director_chat_tree carry them.</summary>
    public static RemoteTreeSnapshot BuildCurrentTreeSnapshot()
    {
        var db = ConfigDatabase.Instance;
        var projects = db.Query(@"
            SELECT p.Id, p.Name, p.Path, COUNT(t.Id) AS ThreadCount
            FROM Projects p
            LEFT JOIN Threads t ON t.ProjectId = p.Id AND t.IsArchived = 0
            GROUP BY p.Id, p.Name, p.Path
            ORDER BY p.UpdatedAt DESC");

        // Archived chats are left out: every peer's tree is built from this, so
        // leaving them out is what hides them everywhere - including on peers that
        // predate archiving. manage_chats lists them by asking the owning device.
        var threads = db.Query(@"
            SELECT t.Id, t.Name, t.IsAutomationEnabled, t.LastModifiedAt, p.Id AS ProjectId, p.Name AS ProjectName, p.Path AS ProjectPath
            FROM Threads t
            INNER JOIN Projects p ON p.Id = t.ProjectId
            WHERE t.IsArchived = 0
            ORDER BY t.LastModifiedAt DESC");

        return new RemoteTreeSnapshot
        {
            Projects = projects
                .Select(project => new RemoteTreeProjectItem
                {
                    Id = project["Id"] as string ?? string.Empty,
                    Name = project["Name"] as string ?? "(unnamed)",
                    Path = project["Path"] as string ?? string.Empty,
                    ThreadCount = Convert.ToInt32(project["ThreadCount"] ?? 0)
                })
                .ToList(),
            Threads = threads
                .Select(thread => new RemoteTreeThreadItem
                {
                    Id = thread["Id"] as string ?? string.Empty,
                    Name = thread["Name"] as string ?? "(thread)",
                    ProjectId = thread["ProjectId"] as string ?? string.Empty,
                    ProjectName = thread["ProjectName"] as string ?? "(project)",
                    ProjectPath = thread["ProjectPath"] as string ?? string.Empty,
                    AutomationEnabled = Convert.ToInt32(thread["IsAutomationEnabled"] ?? 0) == 1,
                    LastModifiedAt = thread["LastModifiedAt"] as string ?? string.Empty
                })
                .ToList()
        };
    }

    private static string ResolveConversationBroadcastKey(string stateId)
    {
        // High-frequency call site (every streaming chunk); logging removed after diagnosis confirmed key resolution is consistent.
        if (string.Equals(stateId, "desktop_default", StringComparison.Ordinal))
        {
            return "desktop_default";
        }

        var db = ConfigDatabase.Instance;
        var row = db.Query(@"
                SELECT Id
                FROM Threads
                WHERE StateFilePath = @StateFilePath
                LIMIT 1",
                new Microsoft.Data.Sqlite.SqliteParameter("@StateFilePath", stateId))
            .FirstOrDefault();

        return row?["Id"] as string ?? stateId;
    }

    private static string ResolveConversationDisplayName(string stateId)
    {
        if (string.Equals(stateId, "desktop_default", StringComparison.Ordinal))
        {
            return "Workspace Chat";
        }

        var db = ConfigDatabase.Instance;
        var row = db.Query(@"
                SELECT t.Name, p.Name AS ProjectName
                FROM Threads t
                INNER JOIN Projects p ON p.Id = t.ProjectId
                WHERE t.StateFilePath = @StateFilePath
                LIMIT 1",
                new Microsoft.Data.Sqlite.SqliteParameter("@StateFilePath", stateId))
            .FirstOrDefault();

        if (row == null)
        {
            return stateId;
        }

        var threadName = row["Name"] as string ?? "Conversation";
        var projectName = row["ProjectName"] as string;
        return string.IsNullOrWhiteSpace(projectName) ? threadName : $"{projectName} / {threadName}";
    }

    private static string ResolveConversationWorkingDirectory(string stateId, string fallbackWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(fallbackWorkingDirectory))
        {
            return fallbackWorkingDirectory;
        }

        if (string.Equals(stateId, "desktop_default", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var db = ConfigDatabase.Instance;
        var row = db.Query(@"
                SELECT p.Path
                FROM Threads t
                INNER JOIN Projects p ON p.Id = t.ProjectId
                WHERE t.StateFilePath = @StateFilePath OR t.Id = @StateFilePath
                LIMIT 1",
                new SqliteParameter("@StateFilePath", stateId))
            .FirstOrDefault();

        return row?["Path"] as string ?? string.Empty;
    }

    private static async Task<RemoteCommandResult> ApplyConversationSettingsAsync(
        ConversationSettingsChange change,
        string resolvedStateId,
        string fallbackWorkingDirectory)
    {
        if (change == null)
        {
            throw new ArgumentNullException(nameof(change));
        }

        if (change.IsEmpty)
        {
            return new RemoteCommandResult { Success = true, Output = string.Empty };
        }

        AutomatonDebug.Log($"RemoteSessionService.ApplyConversationSettingsAsync: Entry - stateId='{resolvedStateId}' change={change}");
        var workingDirectory = ResolveConversationWorkingDirectory(resolvedStateId, fallbackWorkingDirectory);
        var persistence = new ConversationPersistenceService(resolvedStateId);
        var state = await persistence.LoadStateAsync().ConfigureAwait(false) ?? new ConversationState
        {
            Directory = workingDirectory,
            Worktree = workingDirectory
        };
        state.Messages ??= [];

        if (string.IsNullOrWhiteSpace(state.Directory))
        {
            state.Directory = workingDirectory;
        }

        if (string.IsNullOrWhiteSpace(state.Worktree))
        {
            state.Worktree = string.IsNullOrWhiteSpace(state.Directory) ? workingDirectory : state.Directory;
        }

        change.ApplyTo(state);

        var saved = await persistence.SaveStateAsync(state).ConfigureAwait(false);
        AutomatonDebug.Log($"RemoteSessionService.ApplyConversationSettingsAsync: Exit - stateId='{resolvedStateId}' saved={saved}");
        return saved
            ? new RemoteCommandResult { Success = true, Output = string.Empty }
            : new RemoteCommandResult { Success = false, Output = "Failed to save remote conversation settings." };
    }

    private void RaiseChanged(string sessionId)
    {
        SessionsChanged?.Invoke(this, EventArgs.Empty);
        SessionChanged?.Invoke(this, sessionId);
    }

    private RemoteSessionQueueSnapshotItem RecordStateUpdate(ConnectionEnvelope envelope, string status)
    {
        lock (_stateUpdateHistoryLock)
        {
            var entry = new RemoteSessionQueueSnapshotItem
            {
                Id = RetainedMetadata(envelope.Id),
                Status = status,
                Type = RetainedMetadata(envelope.Type),
                SourceDeviceId = RetainedMetadata(envelope.SourceDeviceId),
                TargetDeviceId = RetainedMetadata(envelope.TargetDeviceId),
                SessionId = RetainedMetadata(envelope.SessionId),
                ReplyTo = RetainedMetadata(envelope.ReplyTo),
                TimestampUtc = envelope.TsUtc,
                BodyJson = DescribeRetainedBody(envelope.Body)
            };
            _stateUpdateHistory.Add(entry);

            if (_stateUpdateHistory.Count > (_retention?.DiagnosticEntries ?? 200))
            {
                _stateUpdateHistory.RemoveRange(0, _stateUpdateHistory.Count - (_retention?.DiagnosticEntries ?? 200));
            }
            return entry;
        }
    }

    private void UpdateStateUpdateStatus(string envelopeId, string status, string? peer = null)
    {
        lock (_stateUpdateHistoryLock)
        {
            var item = _stateUpdateHistory.LastOrDefault(candidate => string.Equals(candidate.Id, envelopeId, StringComparison.Ordinal)
                && (peer == null || candidate.SourceDeviceId == peer));
            if (item != null)
            {
                item.Status = status;
            }
        }
    }

    private RemoteDeviceSession Clone(RemoteDeviceSession session)
    {
        var result = new RemoteDeviceSession
        {
            SessionId = session.SessionId,
            RemoteDeviceId = session.RemoteDeviceId,
            RemoteDeviceName = session.RemoteDeviceName,
            DiagnosticHistoryTruncated = session.DiagnosticHistoryTruncated,
            Messages = session.Messages
                .Select(message => new RemoteDeviceSessionMessage
                {
                    TimestampUtc = message.TimestampUtc,
                    Direction = message.Direction,
                    Text = message.Text
                })
                .ToList()
        };
        if (session.DiagnosticHistoryTruncated)
            result.Messages.Insert(0, new RemoteDeviceSessionMessage { Direction = "system", Text = TrimNotice });
        return result;
    }
}
