using System;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed class SlaveConnectionService : IDisposable, IScreenViewCoordinator, ISlaveScreenViewTransport
{
    /// <summary>
    /// How often the socket proves the master is still there, and how long an
    /// unanswered proof is tolerated. Without a timeout a connection that died
    /// silently leaves the receive loop waiting forever and the status at
    /// "Connected"; with one the socket aborts and RunAsync reconnects.
    /// </summary>
    private static readonly TimeSpan KeepAlivePing = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The WebSocket keepalive above only proves the socket is alive. A master can
    /// keep the socket open, keep reading from it, and still have lost this device
    /// from its routing table - then nothing is ever sent here again and every
    /// remote request times out while the status reads "Connected". So an
    /// application-level ping is sent as well, which the master answers through that
    /// routing table, and a connection that has heard nothing at all for
    /// <see cref="DeafnessTimeout"/> is dropped and re-registered.
    /// </summary>
    private static readonly TimeSpan DeafnessPingInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeafnessTimeout = TimeSpan.FromSeconds(45);

    private long _lastInboundTicks;

    /// <summary>
    /// Set once the master has answered a ping on the current connection. A master
    /// that predates the ping never answers, and silence from it proves nothing, so
    /// the deafness check stays off until this is true.
    /// </summary>
    private volatile bool _masterAnswersPings;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly DeviceTopologyService _deviceTopologyService;
    private readonly RemoteSessionService _remoteSessionService;
    private readonly Automaton.Core.Interfaces.IHostedWork? _workHost;
    private readonly IConnectionSendQueue? _sendQueue;
    private readonly ISlaveCertificatePolicy? _certificatePolicy;
    private readonly ScreenViewService? _screenViewService;
    private readonly string[] _capabilities;
    private ClientWebSocket? _client;
    private CancellationTokenSource? _cts;
    private Task? _backgroundTask;
    private bool _registered;
    private readonly IConnectionTopologyPolicy? _topologyPolicy;
    private string? _authenticatedTopologyMaster;
    private string? _topologyRefusal;
    private string? _activeScreenViewerDeviceId;
    private IConnectionClientPolicy? _clientPolicy;
    private string[]? _clientCapabilities;

    /// <summary>Configure before starting; no policy is installed by default.</summary>
    public void ConfigureClientPolicy(IConnectionClientPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var capabilities = policy.Capabilities.ToArray();
        if (capabilities.Length > 64 || capabilities.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)))
            throw new ArgumentException("Invalid client capability metadata.", nameof(policy));
        lock (_stateLock)
        {
            if (_backgroundTask != null || _cts != null || _client != null || _registered) throw new InvalidOperationException("Configure the client policy before starting the connection.");
            _clientPolicy = policy; _clientCapabilities = capabilities;
        }
    }

    public event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;
    public event EventHandler<ConnectionEnvelope>? EnvelopeReceived;

    /// <summary>
    /// A binary frame that is not a screen frame - the envelope header plus its payload.
    /// Director audio arrives here.
    /// </summary>
    public event EventHandler<BinaryFrameReceivedEventArgs>? BinaryFrameReceived;

    /// <summary>
    /// Creates a slave connection service. On platforms that have screen-capture
    /// support (desktop), pass a <see cref="ScreenViewService"/>; on platforms
    /// that don't (Android), pass null and screen-view messages will be routed
    /// through the <see cref="EnvelopeReceived"/> event instead.
    /// </summary>
    public SlaveConnectionService(
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        RemoteSessionService remoteSessionService,
        ScreenViewService? screenViewService = null)
        : this(deviceIdentityService, connectionConfigService, connectionRuntimeStatusService, deviceTopologyService, remoteSessionService, screenViewService, null)
    {
    }

    public SlaveConnectionService(
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        RemoteSessionService remoteSessionService,
        ScreenViewService? screenViewService,
        Automaton.Core.Interfaces.IHostedWork? workHost)
        : this(deviceIdentityService, connectionConfigService, connectionRuntimeStatusService, deviceTopologyService, remoteSessionService, screenViewService, workHost, null)
    {
    }

    public SlaveConnectionService(
        DeviceIdentityService deviceIdentityService, ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService, DeviceTopologyService deviceTopologyService,
        RemoteSessionService remoteSessionService, ScreenViewService? screenViewService,
        IHostedWork? workHost, IConnectionSendQueue? sendQueue)
        : this(deviceIdentityService, connectionConfigService, connectionRuntimeStatusService, deviceTopologyService,
            remoteSessionService, screenViewService, workHost, sendQueue, null)
    {
    }

    public SlaveConnectionService(
        DeviceIdentityService deviceIdentityService, ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService, DeviceTopologyService deviceTopologyService,
        RemoteSessionService remoteSessionService, ScreenViewService? screenViewService,
        IHostedWork? workHost, IConnectionSendQueue? sendQueue, ISlaveCertificatePolicy? certificatePolicy)
        : this(deviceIdentityService, connectionConfigService, connectionRuntimeStatusService, deviceTopologyService,
            remoteSessionService, screenViewService, workHost, sendQueue, certificatePolicy, null)
    {
    }

    public SlaveConnectionService(
        DeviceIdentityService deviceIdentityService, ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService, DeviceTopologyService deviceTopologyService,
        RemoteSessionService remoteSessionService, ScreenViewService? screenViewService,
        IHostedWork? workHost, IConnectionSendQueue? sendQueue, ISlaveCertificatePolicy? certificatePolicy, IConnectionTopologyPolicy? topologyPolicy)
    {
        AutomatonDebug.Log("SlaveConnectionService: Constructor entry");
        _deviceIdentityService = deviceIdentityService;
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
        _remoteSessionService = remoteSessionService;
        _workHost = workHost;
        _sendQueue = sendQueue;
        _certificatePolicy = certificatePolicy;
        _topologyPolicy = topologyPolicy;
        if (_sendQueue != null) _sendQueue.Failed += OnSocketFailed;
        _remoteSessionService.OutboundMessageCreated += OnOutboundMessageCreated;
        _screenViewService = screenViewService;
        _capabilities = screenViewService != null
            ? ["topology"]
            : ["topology", "chat", "screen_view"];

        if (_screenViewService != null)
        {
            _screenViewService.FrameReady += OnScreenFrameReady;
        }

        AutomatonDebug.Log($"SlaveConnectionService: Constructor exit - capabilities=[{string.Join(",", _capabilities)}]");
    }

    /// <summary>
    /// True once something on this device is hosting a Director for remote clients.
    ///
    /// Read at registration rather than captured in the constructor, so a reconnect
    /// picks up the current answer. Without this a slave never advertises the
    /// capability, and a phone's device picker cannot offer the very machine that has
    /// the speech stack and the model on it.
    /// </summary>
    public bool HostsDirector { get; set; }

    /// <summary>
    /// Asked at registration whether this device can actually serve a Director, not
    /// merely whether something is listening. Off Windows the speech factories return
    /// stubs, so a device can host the plumbing and still be unable to hear or speak;
    /// advertising the capability there would offer a client a machine that cannot do
    /// the job. Null means "yes" for anything that sets HostsDirector without a probe.
    /// </summary>
    public Func<bool>? DirectorServiceable { get; set; }

    public void Start()
    {
        AutomatonDebug.Log("SlaveConnectionService.Start: Entry");
        lock (_stateLock)
        {
            if (_backgroundTask != null)
            {
                AutomatonDebug.Log("SlaveConnectionService.Start: Already running, no-op");
                return;
            }

            _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Starting, "Slave mode is starting.");
            _cts = new CancellationTokenSource();
            _backgroundTask = Task.Run(() => RunAsync(_cts.Token));
        }
        AutomatonDebug.Log("SlaveConnectionService.Start: Exiting - started");
    }

    public Task StopAsync() => StopAsync(CancellationToken.None);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("SlaveConnectionService.StopAsync: Entry");
        CancellationTokenSource? cts;
        Task? backgroundTask;
        ClientWebSocket? client;

        lock (_stateLock)
        {
            cts = _cts;
            backgroundTask = _backgroundTask;
            client = _client;
            _cts = null;
            _backgroundTask = null;
            _client = null;
            _registered = false;
            _authenticatedTopologyMaster = null;
            _topologyRefusal = null;
        }

        if (cts == null && backgroundTask == null && client == null)
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Idle, "Slave mode stopped.");
            AutomatonDebug.Log("SlaveConnectionService.StopAsync: Already stopped");
            return;
        }

        try
        {
            cts?.Cancel();

            if (client?.State == WebSocketState.Open)
            {
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping slave mode", cancellationToken);
            }

            if (backgroundTask != null)
            {
                await backgroundTask;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[SlaveConnectionService] Stop failed: {ex.Message}");
        }
        finally
        {
            // A cancelled/failed close must not abandon the receive loop. Abort
            // the socket, then retain ownership until its final callbacks return.
            client?.Abort();
            if (backgroundTask != null)
            {
                try { await backgroundTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { AutomatonDebug.LogError($"[SlaveConnectionService] Background stop failed: {ex.Message}"); }
            }
            if (_screenViewService != null)
            {
                _screenViewService.FrameReady -= OnScreenFrameReady;
            }
            client?.Dispose();
            cts?.Dispose();
            _deviceTopologyService.Clear();
            _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Idle, "Slave mode stopped.");
        }
        AutomatonDebug.Log("SlaveConnectionService.StopAsync: Exiting - stopped");
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("SlaveConnectionService.RunAsync: Entry");
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var config = _connectionConfigService.LoadOrCreate();
                if (config.Mode != ConnectionMode.Slave || string.IsNullOrWhiteSpace(config.Slave.Server) || config.Slave.Port <= 0)
                {
                    _connectionRuntimeStatusService.Update(
                        ConnectionMode.Slave,
                        ConnectionRuntimeState.Idle,
                        "Waiting for slave server and port.",
                        null);
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                var identity = _deviceIdentityService.LoadOrCreate();
                using var client = new ClientWebSocket();
                client.Options.KeepAliveInterval = KeepAlivePing;
                client.Options.KeepAliveTimeout = KeepAliveTimeout;
                lock (_stateLock) { _client = client; _registered = false; }

                try
                {
                    var uri = new Uri($"wss://{config.Slave.Server}:{config.Slave.Port}/ws");
                    // Legacy constructors retain other hosts' existing behavior.
                    // The CLI opts into its endpoint-scoped validation policy.
                    client.Options.RemoteCertificateValidationCallback = _certificatePolicy?.CreateValidator(uri) ?? ((_, _, _, _) => true);
                    _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Connecting, "Connecting to master...", uri.ToString());
                    await client.ConnectAsync(uri, cancellationToken);
                    _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Authenticating, "Connected. Authenticating with master...", uri.ToString());
                    await RegisterAsync(client, identity, config, cancellationToken);
                    _remoteSessionService.PublishCurrentTreeSnapshot();
                    _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Connected, $"Connected to master as {identity.DeviceName}.", uri.ToString());

                    using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var watchdog = WatchForDeafnessAsync(client, identity.DeviceId, watchdogCts.Token);
                    try
                    {
                        await ReceiveLoopAsync(client, cancellationToken);
                    }
                    finally
                    {
                        watchdogCts.Cancel();
                        await watchdog;
                    }

                    _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Idle, "Connection closed. Retrying...", uri.ToString());
                }
                finally
                {
                    if (_sendQueue != null)
                    {
                        await _sendQueue.CloseAsync(client).ConfigureAwait(false);
                        bool current;
                        lock (_stateLock) { current = _client == null || ReferenceEquals(_client, client); if (current) { _client = null; _registered = false; _authenticatedTopologyMaster = null; _topologyRefusal = null; } }
                        if (current) _remoteSessionService.NotifyTransportDisconnected(null, "The master transport closed.");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[SlaveConnectionService] Connection loop error: {ex.Message}");
                _deviceTopologyService.Clear();
                _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Error, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
        AutomatonDebug.Log("SlaveConnectionService.RunAsync: Exiting");
    }

    private async Task RegisterAsync(ClientWebSocket client, DeviceIdentity identity, ConnectionConfig config, CancellationToken cancellationToken)
    {
        using var handshake = _sendQueue == null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (handshake != null) { handshake.CancelAfter(TimeSpan.FromSeconds(10)); cancellationToken = handshake.Token; }
        var canServeDirector = _clientPolicy == null && HostsDirector && (DirectorServiceable?.Invoke() ?? true);
        var capabilities = canServeDirector
            ? [.. _capabilities, DirectorProtocol.Capability]
            : _clientCapabilities ?? _capabilities;

        var hello = new RegisterHelloBody
        {
            DeviceName = identity.DeviceName,
            Platform = identity.Platform.ToString().ToLowerInvariant(),
            Role = "slave",
            AppVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0",
            Capabilities = capabilities
        };

        AutomatonDebug.Log($"SlaveConnectionService.RegisterAsync: capabilities=[{string.Join(",", capabilities)}]");

        await SendAsync(client, ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RegisterHello, identity.DeviceId, hello), cancellationToken);

        var challengeEnvelope = await ReceiveSingleAsync(client, cancellationToken);
        if (challengeEnvelope?.Type != ConnectionMessageTypes.AuthChallenge)
        {
            throw new InvalidOperationException("Expected auth challenge from master.");
        }

        var challenge = ConnectionMessageSerializer.DeserializeBody<AuthChallengeBody>(challengeEnvelope)
            ?? throw new InvalidOperationException("Auth challenge body missing.");

        var timestampUtc = DateTime.UtcNow;
        var signature = ConnectionAuthService.ComputeSignature(
            config.Auth.SharedKey ?? string.Empty,
            challenge.Nonce,
            identity.DeviceId,
            timestampUtc);

        var responseBody = new AuthResponseBody
        {
            TimestampUtc = timestampUtc,
            Signature = signature
        };

        await SendAsync(client,
            ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.AuthResponse,
                identity.DeviceId,
                responseBody,
                targetDeviceId: challengeEnvelope.SourceDeviceId,
                replyTo: challengeEnvelope.Id),
            cancellationToken);

        var ackEnvelope = await ReceiveSingleAsync(client, cancellationToken);
        if (ackEnvelope?.Type != ConnectionMessageTypes.RegisterAck)
        {
            throw new InvalidOperationException("Expected register acknowledgement from master.");
        }
        _sendQueue?.BindPeer(ackEnvelope.SourceDeviceId, client, relay: true);
        lock (_stateLock)
        {
            if (ReferenceEquals(_client, client))
            {
                _registered = true;
                _authenticatedTopologyMaster = ackEnvelope.SourceDeviceId;
                _topologyRefusal = null;
                _remoteSessionService.NotifyRelayConnected(ackEnvelope.SourceDeviceId);
            }
        }
    }

    /// <summary>
    /// Pings the master and drops the connection when it has gone silent. Never
    /// throws: it runs beside the receive loop, which owns the connection's outcome.
    /// </summary>
    private async Task WatchForDeafnessAsync(ClientWebSocket client, string deviceId, CancellationToken cancellationToken)
    {
        _masterAnswersPings = false;
        Volatile.Write(ref _lastInboundTicks, Environment.TickCount64);

        try
        {
            while (client.State == WebSocketState.Open)
            {
                await Task.Delay(DeafnessPingInterval, cancellationToken);

                var silentFor = TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastInboundTicks));
                if (_masterAnswersPings && silentFor > DeafnessTimeout)
                {
                    AutomatonDebug.LogError($"[SlaveConnectionService] Nothing received from the master for {silentFor.TotalSeconds:0}s although the socket is open; dropping the connection to re-register.");
                    client.Abort();
                    return;
                }

                await SendAsync(client,
                    ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.Ping, deviceId, new { ok = true }),
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[SlaveConnectionService] Deafness watchdog stopped: {ex.Message}");
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        while (client.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await ReceiveAsync(client, cancellationToken);
            if (result == null)
            {
                continue;
            }

            Volatile.Write(ref _lastInboundTicks, Environment.TickCount64);

            if (result.IsBinary)
            {
                if (_clientPolicy is { AllowBinaryFrames: false }) continue;
                if (result.BinaryData == null || result.BinaryData.Length == 0)
                {
                    continue;
                }

                // A binary frame is not automatically a screen frame: the envelope type
                // says what the payload is. Director audio arrives the same way.
                if (result.Envelope != null && result.Envelope.Type != ConnectionMessageTypes.ScreenViewFrame)
                {
                    AutomatonDebug.Log($"[SlaveConnectionService] Binary frame type={result.Envelope.Type}, bytes={result.BinaryData.Length}");
                    BinaryFrameReceived?.Invoke(this, new BinaryFrameReceivedEventArgs
                    {
                        Envelope = result.Envelope,
                        Payload = result.BinaryData
                    });
                    continue;
                }

                ScreenFrameReceived?.Invoke(this, new ScreenFrameReceivedEventArgs
                {
                    JpegData = result.BinaryData,
                    SourceDeviceId = result.SourceDeviceId ?? string.Empty,
                    TimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                continue;
            }

            var envelope = result.Envelope;
            if (envelope == null)
            {
                continue;
            }

            if (_clientPolicy != null)
            {
                string? master;
                lock (_stateLock) master = ReferenceEquals(_client, client) && _registered ? _authenticatedTopologyMaster : null;
                if (master == null || !_clientPolicy.AcceptIncoming(envelope, master)) continue;
            }

            // Let external coordinators (e.g. AndroidScreenViewCoordinator) intercept
            // messages before we dispatch them internally.
            if (envelope.Type == ConnectionMessageTypes.TopologySnapshot && _topologyPolicy != null)
            {
                string? master;
                lock (_stateLock) master = ReferenceEquals(_client, client) && _registered ? _authenticatedTopologyMaster : null;
                if (master == null) continue;
                var status = _connectionRuntimeStatusService.Current;
                if (!_topologyPolicy.TryValidate(envelope, master, out var refusal))
                {
                    _topologyRefusal = refusal ?? "Topology update refused by the host policy.";
                    if (status.State == ConnectionRuntimeState.Connected && status.Message != _topologyRefusal)
                        _connectionRuntimeStatusService.Update(status.Mode, status.State, _topologyRefusal, status.Endpoint);
                    continue;
                }
                if (_topologyRefusal != null && status.State == ConnectionRuntimeState.Connected && status.Message == _topologyRefusal)
                    _connectionRuntimeStatusService.Update(status.Mode, status.State, "Connected; topology accepted.", status.Endpoint);
                _topologyRefusal = null;
            }
            EnvelopeReceived?.Invoke(this, envelope);

            switch (envelope.Type)
            {
                case ConnectionMessageTypes.TopologySnapshot:
                    var topology = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(envelope);
                    if (topology != null)
                    {
                        var previousPeers = _deviceTopologyService.Devices.Select(device => device.DeviceId).ToArray();
                        _deviceTopologyService.UpdateTopology(topology.MasterDeviceId, topology.Devices);
                        if (_sendQueue != null)
                        {
                            var live = topology.Devices.Select(device => device.DeviceId).ToHashSet(StringComparer.Ordinal);
                            foreach (var lost in previousPeers.Where(peer => !live.Contains(peer)))
                                _remoteSessionService.NotifyTransportDisconnected(lost, "The owning peer left the topology.");
                        }
                        _remoteSessionService.PublishCurrentTreeSnapshot();
                    }
                    break;
                case ConnectionMessageTypes.Ping:
                    var identity = _deviceIdentityService.LoadOrCreate();
                    await SendAsync(client,
                        ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.Pong, identity.DeviceId, new { ok = true }, targetDeviceId: envelope.SourceDeviceId, replyTo: envelope.Id),
                        cancellationToken);
                    break;
                case ConnectionMessageTypes.Pong:
                    _masterAnswersPings = true;
                    break;
                case ConnectionMessageTypes.Error:
                    var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(envelope);
                    AutomatonDebug.LogError($"[SlaveConnectionService] Master error: {error?.Message}");
                    _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Error, error?.Message ?? "Master reported an unknown error.");
                    break;
                case ConnectionMessageTypes.SessionOpen:
                case ConnectionMessageTypes.SessionOpened:
                case ConnectionMessageTypes.SessionInput:
                case ConnectionMessageTypes.SessionEvent:
                case ConnectionMessageTypes.SessionCancel:
                case ConnectionMessageTypes.TreeSnapshot:
                case ConnectionMessageTypes.ConversationUpdated:
                case ConnectionMessageTypes.ProjectAdd:
                case ConnectionMessageTypes.ProjectRemove:
                case ConnectionMessageTypes.ProjectRename:
                case ConnectionMessageTypes.ProjectClone:
                case ConnectionMessageTypes.ThreadAdd:
                case ConnectionMessageTypes.ThreadRemove:
                case ConnectionMessageTypes.ThreadRename:
                case ConnectionMessageTypes.ThreadClone:
                case ConnectionMessageTypes.ThreadSetAutomation:
                case ConnectionMessageTypes.ConversationCompact:
                case ConnectionMessageTypes.ConversationSetPermissionMode:
                case ConnectionMessageTypes.ConversationStop:
                case ConnectionMessageTypes.GoalAdd:
                case ConnectionMessageTypes.GoalUpdate:
                case ConnectionMessageTypes.GoalDelete:
                case ConnectionMessageTypes.GoalMove:
                case ConnectionMessageTypes.GoalSnapshot:
                case ConnectionMessageTypes.ProviderShare:
                case ConnectionMessageTypes.ProviderShareResult:
                case ConnectionMessageTypes.InboxAlert:
                case ConnectionMessageTypes.GetTree:
                case ConnectionMessageTypes.TreeResponse:
                case ConnectionMessageTypes.GetConversation:
                case ConnectionMessageTypes.ConversationResponse:
                case ConnectionMessageTypes.RememberSearch:
                case ConnectionMessageTypes.RememberSearchResponse:
                case ConnectionMessageTypes.RememberGet:
                case ConnectionMessageTypes.RememberGetResponse:
                case ConnectionMessageTypes.ToolInvoke:
                case ConnectionMessageTypes.ToolInvokeResponse:
                    _remoteSessionService.HandleInboundEnvelope(envelope);
                    break;
                case ConnectionMessageTypes.ScreenViewRequest:
                    if (_screenViewService != null) HandleScreenViewRequest(envelope);
                    break;
                case ConnectionMessageTypes.ScreenViewStop:
                    if (_screenViewService != null) HandleScreenViewStop();
                    break;
                case ConnectionMessageTypes.ScreenViewInput:
                    if (_screenViewService != null) HandleScreenViewInput(envelope);
                    break;
            }
        }
    }

    private void OnSocketFailed(WebSocket socket, string reason)
    {
        bool current; lock (_stateLock) current = ReferenceEquals(_client, socket);
        if (current) _remoteSessionService.NotifyTransportDisconnected(null, reason);
    }

    private void OnOutboundMessageCreated(object? sender, string json)
    {
        if (_clientPolicy != null)
        {
            var candidate = ConnectionMessageSerializer.DeserializeEnvelope(json);
            string? master; lock (_stateLock) master = _authenticatedTopologyMaster;
            if (candidate == null || !_clientPolicy.AcceptOutgoing(candidate, master))
            {
                // Unserved broadcasts are expected for a client-only host. Fail
                // targeted RPCs promptly rather than leaving their callers waiting.
                if (!string.IsNullOrEmpty(candidate?.TargetDeviceId))
                    _remoteSessionService.NotifyRequestNotSent(candidate);
                return;
            }
        }
        if (_workHost != null)
        {
            var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
            ClientWebSocket? client; CancellationToken connectionToken; bool active, ready;
            lock (_stateLock)
            {
                client = _client;
                active = _cts != null; ready = _sendQueue == null || _registered;
                connectionToken = _cts?.Token ?? CancellationToken.None;
            }
            if (client?.State != WebSocketState.Open || !ready)
            {
                if (active && _sendQueue != null) _remoteSessionService.NotifyTransportDisconnected(null, "The master transport is not connected and authenticated.");
                return;
            }
            async Task SendOwned(CancellationToken token)
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, connectionToken);
                try { await SendAsync(client, json, lifetime.Token, envelope).ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (ConnectionRequestCancelledException) { }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or ConnectionTransportException)
                { AutomatonDebug.LogWarning($"Slave outbound transport closed: {ex.Message}"); }
            }
            if (envelope != null && ConnectionShutdownControl.IsControl(envelope))
            {
                if (!_workHost.TryRunCleanup("slave cancellation control", SendOwned))
                {
                    client.Abort();
                    _remoteSessionService.NotifyTransportDisconnected(null, "Cancellation control admission was exhausted or closed.");
                }
            }
            else _workHost.TryRun("slave outbound", SendOwned);
            return;
        }
        if (_client?.State != WebSocketState.Open)
        {
            return;
        }

        _ = SendAsync(_client, json, _cts?.Token ?? CancellationToken.None);
    }

    private async Task SendAsync(ClientWebSocket client, string json, CancellationToken cancellationToken, ConnectionEnvelope? envelope = null)
    {
        if (_clientPolicy != null)
        {
            envelope ??= ConnectionMessageSerializer.DeserializeEnvelope(json);
            string? master; lock (_stateLock) master = _authenticatedTopologyMaster;
            if (envelope == null || (envelope.Type is not (ConnectionMessageTypes.RegisterHello or ConnectionMessageTypes.AuthResponse) && !_clientPolicy.AcceptOutgoing(envelope, master)))
                throw new InvalidOperationException("The client policy refused this destination or message type; no request was sent.");
        }
        if (_sendQueue != null)
        {
            try { await _sendQueue.SendTextAsync(client, json, envelope ?? ConnectionMessageSerializer.DeserializeEnvelope(json), cancellationToken).ConfigureAwait(false); }
            catch (ConnectionTransportException ex) { _remoteSessionService.NotifyTransportDisconnected(null, ex.Message); throw; }
            return;
        }
        AutomatonDebug.Log($"[WebSocket SEND] Entry: jsonLength={json?.Length ?? -1}");
        if (client == null)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND] client is null, skipping send");
            return;
        }

        if (string.IsNullOrEmpty(json))
        {
            AutomatonDebug.LogWarning("[WebSocket SEND] json is null/empty, skipping send");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        var dataPreview = json.Length > 2000 ? json[..2000] + $"...[{json.Length - 2000} chars truncated]" : json;
        AutomatonDebug.Log($"[WebSocket SEND] bytes={bytes.Length}, preview={dataPreview}");

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await client.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
            AutomatonDebug.Log($"[WebSocket SEND] Completed successfully, bytesSent={bytes.Length}");
        }
        catch (OperationCanceledException ex)
        {
            AutomatonDebug.LogError($"[WebSocket SEND] Cancelled: {ex.Message}");
            throw;
        }
        catch (TimeoutException ex)
        {
            AutomatonDebug.LogError($"[WebSocket SEND] Timeout: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WebSocket SEND] Error: {ex.Message}");
            throw;
        }
        finally
        {
            _sendLock.Release();
            AutomatonDebug.Log("[WebSocket SEND] Exit");
        }
    }

    private async Task SendBinaryAsync(ClientWebSocket client, byte[] data, CancellationToken cancellationToken)
    {
        if (_clientPolicy is { AllowBinaryFrames: false }) throw new ConnectionTransportException("Binary hosting is unavailable for this client connection.");
        if (_sendQueue != null)
        {
            try { await _sendQueue.SendBinaryAsync(client, data, cancellationToken).ConfigureAwait(false); }
            catch (ConnectionTransportException ex) { _remoteSessionService.NotifyTransportDisconnected(null, ex.Message); throw; }
            return;
        }
        AutomatonDebug.Log($"[WebSocket SEND BIN] Entry: dataLength={data?.Length ?? -1}");
        if (client == null)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND BIN] client is null, skipping send");
            return;
        }

        if (data == null || data.Length == 0)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND BIN] data is null/empty, skipping send");
            return;
        }

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await client.SendAsync(data, WebSocketMessageType.Binary, true, cancellationToken);
            AutomatonDebug.Log($"[WebSocket SEND BIN] Completed successfully, bytesSent={data.Length}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WebSocket SEND BIN] Error: {ex.Message}");
            throw;
        }
        finally
        {
            _sendLock.Release();
            AutomatonDebug.Log("[WebSocket SEND BIN] Exit");
        }
    }

    private async Task<ConnectionEnvelope?> ReceiveSingleAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();

        AutomatonDebug.Log("[WebSocket RECEIVE] Starting single message receive...");
        try
        {
            while (true)
            {
                var result = await client.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    AutomatonDebug.Log("[WebSocket RECEIVE] Connection closed by remote");
                    return null;
                }

                if (_sendQueue != null && stream.Length + result.Count > 65536)
                    throw new ConnectionTransportException("Connection handshake exceeds its size limit.");
                stream.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    break;
                }
            }

            var json = Encoding.UTF8.GetString(stream.ToArray());
            var dataPreview = json.Length > 2000 ? json[..2000] + $"...[{json.Length - 2000} chars truncated]" : json;
            AutomatonDebug.Log($"[WebSocket RECEIVE] Completed, bytes={stream.Length}, preview={dataPreview}");
            return ConnectionMessageSerializer.DeserializeEnvelope(json);
        }
        catch (OperationCanceledException ex)
        {
            AutomatonDebug.LogError($"[WebSocket RECEIVE] Cancelled: {ex.Message}");
            throw;
        }
        catch (TimeoutException ex)
        {
            AutomatonDebug.LogError($"[WebSocket RECEIVE] Timeout: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WebSocket RECEIVE] Error: {ex.Message}");
            throw;
        }
    }

    private async Task<ReceiveResult?> ReceiveAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        void WriteBounded(int count)
        {
            if (_sendQueue != null && stream.Length + count > _sendQueue.MaximumMessageBytes)
                throw new ConnectionTransportException("Inbound connection frame exceeds its limit.");
            stream.Write(buffer, 0, count);
        }

        AutomatonDebug.Log("[WebSocket RECEIVE] Starting receive...");
        try
        {
            var result = await client.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                AutomatonDebug.Log("[WebSocket RECEIVE] Connection closed by remote");
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                WriteBounded(result.Count);
                while (!result.EndOfMessage)
                {
                    result = await client.ReceiveAsync(buffer, cancellationToken);
                    WriteBounded(result.Count);
                }

                var data = stream.ToArray();
                AutomatonDebug.Log($"[WebSocket RECEIVE] Binary message, bytes={data.Length}");
                if (ConnectionBinaryFrame.TrySplit(data, out var envelope, out var payload))
                {
                    AutomatonDebug.Log($"[WebSocket RECEIVE] Binary parsed - type={envelope?.Type}, payload={payload.Length} bytes");
                    return new ReceiveResult
                    {
                        Envelope = envelope,
                        BinaryData = payload,
                        IsBinary = true,
                        SourceDeviceId = envelope?.SourceDeviceId
                    };
                }

                return null;
            }

            WriteBounded(result.Count);
            while (!result.EndOfMessage)
            {
                result = await client.ReceiveAsync(buffer, cancellationToken);
                WriteBounded(result.Count);
            }

            var jsonText = Encoding.UTF8.GetString(stream.ToArray());
            var dataPreview = jsonText.Length > 2000 ? jsonText[..2000] + $"...[{jsonText.Length - 2000} chars truncated]" : jsonText;
            AutomatonDebug.Log($"[WebSocket RECEIVE] Completed, bytes={stream.Length}, preview={dataPreview}");
            var envelopeText = ConnectionMessageSerializer.DeserializeEnvelope(jsonText);
            return new ReceiveResult
            {
                Envelope = envelopeText,
                IsBinary = false,
                SourceDeviceId = envelopeText?.SourceDeviceId
            };
        }
        catch (OperationCanceledException ex)
        {
            AutomatonDebug.LogError($"[WebSocket RECEIVE] Cancelled: {ex.Message}");
            throw;
        }
        catch (TimeoutException ex)
        {
            AutomatonDebug.LogError($"[WebSocket RECEIVE] Timeout: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WebSocket RECEIVE] Error: {ex.Message}");
            throw;
        }
    }

    public async Task SendMessageToDeviceAsync(string deviceId, string json)
    {
        if (_client?.State == WebSocketState.Open)
        {
            await SendAsync(_client, json, _cts?.Token ?? CancellationToken.None);
        }
    }

    public async Task BroadcastToPeersAsync(string json)
    {
        if (_client?.State == WebSocketState.Open)
        {
            await SendAsync(_client, json, _cts?.Token ?? CancellationToken.None);
        }
    }

    /// <summary>
    /// Sends an already-built binary frame (envelope header followed by payload) up to
    /// the master, which routes it on by the envelope's target.
    /// </summary>
    public async Task SendBinaryFrameAsync(byte[] frame)
    {
        AutomatonDebug.Log($"SlaveConnectionService.SendBinaryFrameAsync: Entry - bytes={frame?.Length ?? -1}");

        if (frame == null || frame.Length == 0)
        {
            AutomatonDebug.LogWarning("SlaveConnectionService.SendBinaryFrameAsync: Exiting - frame is null or empty");
            return;
        }

        if (_client?.State != WebSocketState.Open)
        {
            AutomatonDebug.LogWarning($"SlaveConnectionService.SendBinaryFrameAsync: Exiting - socket state is {_client?.State}");
            return;
        }

        await SendBinaryAsync(_client, frame, _cts?.Token ?? CancellationToken.None);
        AutomatonDebug.Log("SlaveConnectionService.SendBinaryFrameAsync: Exiting");
    }

    private void HandleScreenViewRequest(ConnectionEnvelope envelope)
    {
        var request = ConnectionMessageSerializer.DeserializeBody<ScreenViewRequestBody>(envelope);
        if (request == null)
        {
            AutomatonDebug.LogError("[SlaveConnectionService] ScreenViewRequest: null body");
            return;
        }

        AutomatonDebug.Log($"[SlaveConnectionService] ScreenViewRequest: {request.Width}x{request.Height} quality={request.CompressQuality}");
        _screenViewService.StartCapture(request.Width, request.Height, request.CompressQuality);
        _activeScreenViewerDeviceId = envelope.SourceDeviceId;

        var identity = _deviceIdentityService.LoadOrCreate();
        var acceptBody = new ScreenViewAcceptBody
        {
            Width = request.Width,
            Height = request.Height,
            PixelFormat = "RGB32"
        };

        lock (_stateLock)
        {
            if (_client?.State == WebSocketState.Open)
            {
                var acceptJson = ConnectionMessageSerializer.Serialize(
                    ConnectionMessageTypes.ScreenViewAccept,
                    identity.DeviceId,
                    acceptBody,
                    targetDeviceId: envelope.SourceDeviceId,
                    replyTo: envelope.Id);
                _ = SendAsync(_client, acceptJson, _cts?.Token ?? CancellationToken.None);
            }
        }
    }

    private void HandleScreenViewStop()
    {
        AutomatonDebug.Log("[SlaveConnectionService] ScreenViewStop");
        _screenViewService.StopCapture();
        _activeScreenViewerDeviceId = null;
    }

    private void HandleScreenViewInput(ConnectionEnvelope envelope)
    {
        var input = ConnectionMessageSerializer.DeserializeBody<ScreenViewInputBody>(envelope);
        if (input == null)
        {
            return;
        }

        if (input.Kind == "pointer")
        {
            _screenViewService.ApplyPointerEvent(input.X, input.Y, input.Buttons);
        }
        else if (input.Kind == "key")
        {
            _screenViewService.ApplyKeyEvent(input.Keysym, input.Pressed);
        }
    }

    private void OnScreenFrameReady(object? sender, ScreenFrameReadyEventArgs e)
    {
        if (_clientPolicy is { AllowBinaryFrames: false }) return;
        lock (_stateLock)
        {
            if (_client?.State != WebSocketState.Open)
            {
                AutomatonDebug.LogError($"[SlaveConnectionService] OnScreenFrameReady: client state is {_client?.State}");
                return;
            }

            var identity = _deviceIdentityService.LoadOrCreate();
            var frameBody = new ScreenViewFrameBody
            {
                Sequence = e.Sequence,
                TimestampUtc = e.TimestampUtc,
                JpegLength = e.JpegData.Length
            };

            var frameJson = ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.ScreenViewFrame,
                identity.DeviceId,
                frameBody,
                targetDeviceId: _activeScreenViewerDeviceId);

            var combined = ConnectionBinaryFrame.Combine(frameJson, e.JpegData);

            _ = SendBinaryAsync(_client, combined, _cts?.Token ?? CancellationToken.None)
                .ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        AutomatonDebug.LogError($"[SlaveConnectionService] SendScreenFrame error: {t.Exception?.GetBaseException().Message}");
                        return;
                    }
                    AutomatonDebug.Log($"[SlaveConnectionService] Sent frame {e.Sequence}, size={e.JpegData.Length}");
                }, TaskScheduler.Default);
        }
    }

    public async Task<bool> WaitForConnectionAsync(TimeSpan timeout)
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < timeout)
        {
            if (_client?.State == WebSocketState.Open)
            {
                return true;
            }

            if (_cts?.IsCancellationRequested == true)
            {
                return false;
            }

            await Task.Delay(100);
        }

        return _client?.State == WebSocketState.Open;
    }

    public async Task<bool> SendMessageAsync(string json, TimeSpan timeout)
    {
        if (!await WaitForConnectionAsync(timeout))
        {
            return false;
        }

        await SendAsync(_client!, json, _cts?.Token ?? CancellationToken.None);
        return true;
    }

    public void Dispose()
    {
        if (_screenViewService != null)
        {
            _screenViewService.FrameReady -= OnScreenFrameReady;
            _screenViewService.Dispose();
        }
        _remoteSessionService.OutboundMessageCreated -= OnOutboundMessageCreated;
        if (_sendQueue != null) _sendQueue.Failed -= OnSocketFailed;
        _ = StopAsync();
    }

    private sealed class ReceiveResult
    {
        public ConnectionEnvelope? Envelope { get; init; }
        public byte[]? BinaryData { get; init; }
        public bool IsBinary { get; init; }
        public string? SourceDeviceId { get; init; }
    }
}
