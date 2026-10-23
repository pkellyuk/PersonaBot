using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Core.Director;

/// <summary>
/// Connection state, as the UI wants to show it.
/// </summary>
public enum DirectorConnectionState
{
    Idle,
    Connecting,
    Authenticating,
    Connected,
    Retrying,
    Error
}

/// <summary>
/// A Director client's slave connection to an Automaton master.
///
/// A deliberately narrow version of Core's <c>SlaveConnectionService</c>: same wire
/// protocol, same handshake, same framing, but none of the session/tree/screen-view
/// handling. It connects outward, authenticates, keeps the socket alive, tracks the
/// device topology, and hands every other envelope to whoever is listening.
///
/// It knows nothing about the Director. Director message handling sits above this, so
/// this class stays the transport and only the transport.
///
/// Platform-neutral by construction: the BCL, the protocol types, and
/// <see cref="IDirectorClientSettings"/>. The Android Helper links this file as source
/// and a desktop client references it - one definition of the wire behaviour, not two.
/// </summary>
public sealed class DirectorSlaveClient : IDirectorTransport, IDisposable
{
    /// <summary>What this device tells the master it can do. It drives a Director; it does not host one.</summary>
    private static readonly string[] Capabilities = [DirectorProtocol.ClientCapability];

    private const int ReconnectDelaySecondsInitial = 2;
    private const int ReconnectDelaySecondsMax = 30;
    private const int ReceiveBufferBytes = 8192;

    /// <summary>
    /// How often the socket proves it is still there, and how long an unanswered proof
    /// is tolerated.
    ///
    /// This is the whole reason a sleeping phone recovers. A TCP connection that died
    /// while the radio was off does not report anything - reads simply never complete -
    /// so without a keepalive that can fail, the receive loop waits on a dead socket
    /// forever and the retry loop below never gets a turn.
    /// </summary>
    private static readonly TimeSpan KeepAlivePing = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(20);

    private readonly IDirectorClientSettings _settings;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>
    /// Released by <see cref="Nudge"/> to cut a backoff short. Waiting on this rather
    /// than on a plain delay is what turns "the network came back" into an immediate
    /// reconnect instead of a wait of up to <see cref="ReconnectDelaySecondsMax"/>.
    /// </summary>
    private readonly SemaphoreSlim _retryGate = new(0, 1);

    private ClientWebSocket? _client;
    private CancellationTokenSource? _cts;
    private Task? _backgroundTask;
    private string _masterDeviceId = string.Empty;
    private IReadOnlyList<ConnectedDeviceInfo> _devices = [];

    /// <summary>State plus a human-readable line for the status bar. Raised off the UI thread.</summary>
    public event Action<DirectorConnectionState, string>? StatusChanged;

    /// <summary>The device list from the master, whenever it changes. Raised off the UI thread.</summary>
    public event Action<IReadOnlyList<ConnectedDeviceInfo>>? TopologyChanged;

    /// <summary>Every text envelope that this class does not handle itself.</summary>
    public event Action<ConnectionEnvelope>? EnvelopeReceived;

    /// <summary>Every binary frame: the envelope header and its payload.</summary>
    public event Action<ConnectionEnvelope, byte[]>? BinaryReceived;

    public DirectorSlaveClient(IDirectorClientSettings settings)
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient: Constructor entry");

        if (settings == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient: settings is null");
            throw new ArgumentNullException(nameof(settings));
        }

        _settings = settings;

        AutomatonDebug.LogInfo($"DirectorSlaveClient: Constructor exit - deviceId={_settings.DeviceId}");
    }

    public bool IsConnected => _client?.State == WebSocketState.Open;

    /// <summary>The master's device id, learned from register_ack. Empty until authenticated.</summary>
    public string MasterDeviceId
    {
        get
        {
            lock (_stateLock)
            {
                return _masterDeviceId;
            }
        }
    }

    /// <summary>The last topology the master sent, master first.</summary>
    public IReadOnlyList<ConnectedDeviceInfo> Devices
    {
        get
        {
            lock (_stateLock)
            {
                return _devices;
            }
        }
    }

    /// <summary>Starts the connect/retry loop. Idempotent.</summary>
    public void Start()
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.Start: Entry");

        lock (_stateLock)
        {
            if (_backgroundTask != null)
            {
                AutomatonDebug.LogInfo("DirectorSlaveClient.Start: Exit - already running");
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _backgroundTask = Task.Run(() => RunAsync(token));
        }

        AutomatonDebug.LogInfo("DirectorSlaveClient.Start: Exit - started");
    }

    /// <summary>
    /// Asks for a reconnection attempt right now.
    ///
    /// Called when something changed that makes a retry worth trying immediately -
    /// the network came back, the screen came on, the user opened the app. When the
    /// socket is already up this does nothing: a healthy connection must not be torn
    /// down by a screen unlock.
    /// </summary>
    public void Nudge(string reason)
    {
        AutomatonDebug.LogInfo($"DirectorSlaveClient.Nudge: Entry - reason={reason}");

        if (IsConnected)
        {
            AutomatonDebug.LogInfo("DirectorSlaveClient.Nudge: Exit - already connected");
            return;
        }

        // A connect or a receive that is hung on a socket the radio has already thrown
        // away will not end by itself. Abort turns that into an exception the retry loop
        // handles like any other failure.
        var socket = _client;
        if (socket != null && socket.State != WebSocketState.Open)
        {
            try
            {
                socket.Abort();
                AutomatonDebug.LogInfo($"DirectorSlaveClient.Nudge: aborted a socket in state {socket.State}");
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorSlaveClient.Nudge: abort failed: {ex.Message}");
            }
        }

        try
        {
            if (_retryGate.CurrentCount == 0)
            {
                _retryGate.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Two nudges racing. One retry is all that was being asked for anyway.
        }

        AutomatonDebug.LogInfo("DirectorSlaveClient.Nudge: Exit");
    }

    /// <summary>Closes the socket and stops retrying. Idempotent.</summary>
    public async Task StopAsync()
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.StopAsync: Entry");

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
            _masterDeviceId = string.Empty;
            _devices = [];
        }

        if (cts == null && backgroundTask == null && client == null)
        {
            AutomatonDebug.LogInfo("DirectorSlaveClient.StopAsync: Exit - already stopped");
            RaiseStatus(DirectorConnectionState.Idle, "Disconnected.");
            return;
        }

        try
        {
            cts?.Cancel();

            if (client?.State == WebSocketState.Open)
            {
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", CancellationToken.None);
            }

            if (backgroundTask != null)
            {
                await backgroundTask;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: cancelling is how we stop.
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"DirectorSlaveClient.StopAsync: {ex.Message}");
        }
        finally
        {
            client?.Dispose();
            cts?.Dispose();
            TopologyChanged?.Invoke([]);
            RaiseStatus(DirectorConnectionState.Idle, "Disconnected.");
        }

        AutomatonDebug.LogInfo("DirectorSlaveClient.StopAsync: Exit - stopped");
    }

    /// <summary>
    /// Sends an envelope. Returns the envelope id, so a caller can correlate the reply
    /// that comes back with replyTo set. Returns null if the socket is not open.
    /// </summary>
    public async Task<string?> SendAsync(
        string type,
        object body,
        string? targetDeviceId = null,
        string? replyTo = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"DirectorSlaveClient.SendAsync: Entry - type={type}, target={targetDeviceId ?? "(master)"}");

        if (string.IsNullOrWhiteSpace(type))
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendAsync: type is null or empty");
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendAsync: body is null");
            throw new ArgumentNullException(nameof(body));
        }

        var client = _client;
        if (client?.State != WebSocketState.Open)
        {
            AutomatonDebug.LogWarning($"DirectorSlaveClient.SendAsync: Exit - socket not open (state={client?.State})");
            return null;
        }

        var envelope = ConnectionMessageSerializer.CreateEnvelope(
            type,
            _settings.DeviceId,
            body,
            NormalizeTarget(targetDeviceId),
            replyTo);

        await SendTextAsync(client, ConnectionMessageSerializer.Serialize(envelope), cancellationToken);

        AutomatonDebug.LogInfo($"DirectorSlaveClient.SendAsync: Exit - id={envelope.Id}");
        return envelope.Id;
    }

    /// <summary>
    /// Sends a binary frame: the envelope header followed by the payload. Same
    /// correlation contract as <see cref="SendAsync"/>.
    /// </summary>
    public async Task<string?> SendBinaryAsync(
        string type,
        object body,
        byte[] payload,
        string? targetDeviceId = null,
        string? replyTo = null,
        CancellationToken cancellationToken = default)
    {
        AutomatonDebug.LogInfo($"DirectorSlaveClient.SendBinaryAsync: Entry - type={type}, payloadBytes={payload?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(type))
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendBinaryAsync: type is null or empty");
            throw new ArgumentException("Message type must not be null or empty.", nameof(type));
        }

        if (body == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendBinaryAsync: body is null");
            throw new ArgumentNullException(nameof(body));
        }

        if (payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendBinaryAsync: payload is null or empty");
            throw new ArgumentException("Payload must not be null or empty.", nameof(payload));
        }

        var client = _client;
        if (client?.State != WebSocketState.Open)
        {
            AutomatonDebug.LogWarning($"DirectorSlaveClient.SendBinaryAsync: Exit - socket not open (state={client?.State})");
            return null;
        }

        var envelope = ConnectionMessageSerializer.CreateEnvelope(
            type,
            _settings.DeviceId,
            body,
            NormalizeTarget(targetDeviceId),
            replyTo);

        var frame = ConnectionBinaryFrame.Combine(ConnectionMessageSerializer.Serialize(envelope), payload);

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await client.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }

        AutomatonDebug.LogInfo($"DirectorSlaveClient.SendBinaryAsync: Exit - id={envelope.Id}, frameBytes={frame.Length}");
        return envelope.Id;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.RunAsync: Entry");

        var retryDelaySeconds = ReconnectDelaySecondsInitial;

        while (!cancellationToken.IsCancellationRequested)
        {
            ClientWebSocket? client = null;
            try
            {
                if (!_settings.IsComplete)
                {
                    RaiseStatus(DirectorConnectionState.Idle, "Set the master address, port and shared key.");
                    await WaitBeforeRetryAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                // A nudge that arrived while the last attempt was still running has done
                // its job by getting us here; leaving it set would skip the next backoff
                // for no reason.
                DrainNudge();

                var uri = new Uri($"wss://{_settings.Server}:{_settings.Port}/ws");
                RaiseStatus(DirectorConnectionState.Connecting, $"Connecting to {_settings.Server}:{_settings.Port}…");

                client = CreateSocket();
                _client = client;
                await client.ConnectAsync(uri, cancellationToken);

                RaiseStatus(DirectorConnectionState.Authenticating, "Connected. Authenticating…");
                await RegisterAsync(client, cancellationToken);

                // Only a completed handshake counts as success; a socket that opens and
                // is then rejected must not reset the backoff, or a wrong shared key
                // becomes a tight reconnect loop.
                retryDelaySeconds = ReconnectDelaySecondsInitial;
                RaiseStatus(DirectorConnectionState.Connected, $"Connected as {_settings.DeviceName}.");

                await ReceiveLoopAsync(client, cancellationToken);

                RaiseStatus(DirectorConnectionState.Retrying, "Connection closed. Reconnecting…");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                AutomatonDebug.LogInfo("DirectorSlaveClient.RunAsync: cancelled");
                break;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"DirectorSlaveClient.RunAsync: {ex.GetType().Name}: {ex.Message}");
                RaiseStatus(DirectorConnectionState.Error, ex.Message);
            }
            finally
            {
                lock (_stateLock)
                {
                    _masterDeviceId = string.Empty;
                    _devices = [];
                }

                TopologyChanged?.Invoke([]);
                client?.Dispose();
                _client = null;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            bool nudged;
            try
            {
                AutomatonDebug.LogInfo($"DirectorSlaveClient.RunAsync: retrying in {retryDelaySeconds}s");
                nudged = await WaitBeforeRetryAsync(TimeSpan.FromSeconds(retryDelaySeconds), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Something told us conditions changed, so the accumulated backoff no longer
            // describes anything: start again from the short delay.
            retryDelaySeconds = nudged
                ? ReconnectDelaySecondsInitial
                : Math.Min(retryDelaySeconds * 2, ReconnectDelaySecondsMax);
        }

        AutomatonDebug.LogInfo("DirectorSlaveClient.RunAsync: Exit");
    }

    /// <summary>
    /// Sleeps between attempts, but wakes early if <see cref="Nudge"/> is called.
    /// Returns true when it was woken rather than timed out.
    /// </summary>
    private async Task<bool> WaitBeforeRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var nudged = await _retryGate.WaitAsync(delay, cancellationToken);
        if (nudged)
        {
            AutomatonDebug.LogInfo("DirectorSlaveClient.WaitBeforeRetryAsync: woken early by a nudge");
        }

        return nudged;
    }

    /// <summary>Throws away a pending nudge without waiting on it.</summary>
    private void DrainNudge()
    {
        if (_retryGate.CurrentCount > 0)
        {
            _retryGate.Wait(0);
        }
    }

    private ClientWebSocket CreateSocket()
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.CreateSocket: Entry");

        var client = new ClientWebSocket();

        // The master's certificate is self-signed, exactly as it is for every other
        // slave, so validation is disabled here too. Where a platform's HTTP stack
        // declines to honour this callback the handshake fails here with a TLS error
        // rather than misbehaving later; Android honours it.
        client.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        // A phone's radio sleeps and NAT tables expire; a desktop suspends. Either way
        // WebSocket-level keepalives are cheaper than discovering a dead socket only
        // when the user speaks.
        //
        // The timeout matters more than the interval: an interval on its own only sends
        // pings, and nothing ever checks that a pong came back. With a timeout set, a
        // connection that died while the phone was asleep aborts within about half a
        // minute of waking, and the loop in RunAsync reconnects it.
        client.Options.KeepAliveInterval = KeepAlivePing;
        client.Options.KeepAliveTimeout = KeepAliveTimeout;

        AutomatonDebug.LogInfo("DirectorSlaveClient.CreateSocket: Exit");
        return client;
    }

    private async Task RegisterAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.RegisterAsync: Entry");

        if (client == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.RegisterAsync: client is null");
            throw new ArgumentNullException(nameof(client));
        }

        var hello = new RegisterHelloBody
        {
            DeviceName = _settings.DeviceName,
            Platform = _settings.Platform,
            Role = "slave",
            AppVersion = typeof(DirectorSlaveClient).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            Capabilities = Capabilities
        };

        await SendTextAsync(
            client,
            ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.RegisterHello, _settings.DeviceId, hello),
            cancellationToken);

        var challengeEnvelope = await ReceiveSingleAsync(client, cancellationToken);
        if (challengeEnvelope?.Type != ConnectionMessageTypes.AuthChallenge)
        {
            AutomatonDebug.LogError($"DirectorSlaveClient.RegisterAsync: expected auth_challenge, got {challengeEnvelope?.Type ?? "(nothing)"}");
            throw new InvalidOperationException("The master did not send an authentication challenge.");
        }

        var challenge = ConnectionMessageSerializer.DeserializeBody<AuthChallengeBody>(challengeEnvelope);
        if (challenge == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.RegisterAsync: auth challenge body missing");
            throw new InvalidOperationException("The master's authentication challenge was empty.");
        }

        var timestampUtc = DateTime.UtcNow;
        var signature = ConnectionAuthService.ComputeSignature(
            _settings.SharedKey,
            challenge.Nonce,
            _settings.DeviceId,
            timestampUtc);

        await SendTextAsync(
            client,
            ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.AuthResponse,
                _settings.DeviceId,
                new AuthResponseBody { TimestampUtc = timestampUtc, Signature = signature },
                targetDeviceId: challengeEnvelope.SourceDeviceId,
                replyTo: challengeEnvelope.Id),
            cancellationToken);

        var ackEnvelope = await ReceiveSingleAsync(client, cancellationToken);
        if (ackEnvelope?.Type == ConnectionMessageTypes.Error)
        {
            var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(ackEnvelope);
            AutomatonDebug.LogError($"DirectorSlaveClient.RegisterAsync: master rejected us - {error?.Message}");
            throw new InvalidOperationException(error?.Message ?? "The master rejected this device.");
        }

        if (ackEnvelope?.Type != ConnectionMessageTypes.RegisterAck)
        {
            AutomatonDebug.LogError($"DirectorSlaveClient.RegisterAsync: expected register_ack, got {ackEnvelope?.Type ?? "(nothing)"}");
            throw new InvalidOperationException("The master did not acknowledge registration.");
        }

        var ack = ConnectionMessageSerializer.DeserializeBody<RegisterAckBody>(ackEnvelope);
        lock (_stateLock)
        {
            _masterDeviceId = ack?.MasterDeviceId ?? ackEnvelope.SourceDeviceId;
        }

        AutomatonDebug.LogInfo($"DirectorSlaveClient.RegisterAsync: Exit - authenticated, masterDeviceId={MasterDeviceId}");
    }

    private async Task ReceiveLoopAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.ReceiveLoopAsync: Entry");

        while (client.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var received = await ReceiveAsync(client, cancellationToken);
            if (received == null)
            {
                AutomatonDebug.LogInfo("DirectorSlaveClient.ReceiveLoopAsync: socket closed by master");
                break;
            }

            if (received.Envelope == null)
            {
                AutomatonDebug.LogWarning("DirectorSlaveClient.ReceiveLoopAsync: message with no readable envelope, ignoring");
                continue;
            }

            if (received.IsBinary)
            {
                BinaryReceived?.Invoke(received.Envelope, received.Payload);
                continue;
            }

            switch (received.Envelope.Type)
            {
                case ConnectionMessageTypes.TopologySnapshot:
                    HandleTopology(received.Envelope);
                    break;

                case ConnectionMessageTypes.Ping:
                    await SendTextAsync(
                        client,
                        ConnectionMessageSerializer.Serialize(
                            ConnectionMessageTypes.Pong,
                            _settings.DeviceId,
                            new { ok = true },
                            targetDeviceId: received.Envelope.SourceDeviceId,
                            replyTo: received.Envelope.Id),
                        cancellationToken);
                    break;

                case ConnectionMessageTypes.Error:
                    var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(received.Envelope);
                    AutomatonDebug.LogError($"DirectorSlaveClient.ReceiveLoopAsync: master error - {error?.Message}");
                    RaiseStatus(DirectorConnectionState.Error, error?.Message ?? "The master reported an error.");
                    break;

                default:
                    // Everything else belongs to a layer above this one.
                    EnvelopeReceived?.Invoke(received.Envelope);
                    break;
            }
        }

        AutomatonDebug.LogInfo("DirectorSlaveClient.ReceiveLoopAsync: Exit");
    }

    private void HandleTopology(ConnectionEnvelope envelope)
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.HandleTopology: Entry");

        if (envelope == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.HandleTopology: envelope is null");
            return;
        }

        var topology = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(envelope);
        if (topology == null)
        {
            AutomatonDebug.LogWarning("DirectorSlaveClient.HandleTopology: Exit - empty body");
            return;
        }

        var devices = topology.Devices ?? [];
        lock (_stateLock)
        {
            _masterDeviceId = topology.MasterDeviceId ?? _masterDeviceId;
            _devices = devices;
        }

        AutomatonDebug.LogInfo($"DirectorSlaveClient.HandleTopology: Exit - {devices.Count} device(s), master={topology.MasterDeviceId}");
        TopologyChanged?.Invoke(devices);
    }

    private async Task SendTextAsync(ClientWebSocket client, string json, CancellationToken cancellationToken)
    {
        if (client == null)
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendTextAsync: client is null");
            return;
        }

        if (string.IsNullOrEmpty(json))
        {
            AutomatonDebug.LogError("DirectorSlaveClient.SendTextAsync: json is null or empty");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await client.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task<ConnectionEnvelope?> ReceiveSingleAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        var received = await ReceiveAsync(client, cancellationToken);
        return received?.Envelope;
    }

    private static async Task<ReceivedMessage?> ReceiveAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        var buffer = new byte[ReceiveBufferBytes];
        using var stream = new System.IO.MemoryStream();

        var result = await client.ReceiveAsync(buffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            return null;
        }

        stream.Write(buffer, 0, result.Count);
        while (!result.EndOfMessage)
        {
            result = await client.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            stream.Write(buffer, 0, result.Count);
        }

        var data = stream.ToArray();

        if (result.MessageType == WebSocketMessageType.Binary)
        {
            if (!ConnectionBinaryFrame.TrySplit(data, out var binaryEnvelope, out var payload))
            {
                AutomatonDebug.LogWarning($"DirectorSlaveClient.ReceiveAsync: unreadable binary frame, bytes={data.Length}");
                return new ReceivedMessage { Envelope = null, IsBinary = true, Payload = [] };
            }

            return new ReceivedMessage { Envelope = binaryEnvelope, IsBinary = true, Payload = payload };
        }

        var json = Encoding.UTF8.GetString(data);
        return new ReceivedMessage
        {
            Envelope = ConnectionMessageSerializer.DeserializeEnvelope(json),
            IsBinary = false,
            Payload = []
        };
    }

    /// <summary>
    /// The master treats an empty target as "for me", which is what we want when no
    /// device has been chosen, and forwards a set one to that device.
    /// </summary>
    private string? NormalizeTarget(string? targetDeviceId)
    {
        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            return null;
        }

        return string.Equals(targetDeviceId, MasterDeviceId, StringComparison.Ordinal)
            ? null
            : targetDeviceId;
    }

    /// <summary>The connection's latest state, for a screen that opens after it was raised.</summary>
    public DirectorConnectionState LastState { get; private set; } = DirectorConnectionState.Idle;

    /// <summary>What was said with <see cref="LastState"/>.</summary>
    public string LastStatusMessage { get; private set; } = string.Empty;

    private void RaiseStatus(DirectorConnectionState state, string message)
    {
        AutomatonDebug.LogInfo($"DirectorSlaveClient: status {state} - {message}");
        LastState = state;
        LastStatusMessage = message ?? string.Empty;
        StatusChanged?.Invoke(state, message ?? string.Empty);
    }

    public void Dispose()
    {
        AutomatonDebug.LogInfo("DirectorSlaveClient.Dispose: Entry");
        _ = StopAsync();
        AutomatonDebug.LogInfo("DirectorSlaveClient.Dispose: Exit");
    }

    private sealed class ReceivedMessage
    {
        public ConnectionEnvelope? Envelope { get; init; }
        public bool IsBinary { get; init; }
        public byte[] Payload { get; init; } = [];
    }
}
