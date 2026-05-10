using System;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Android;

public sealed class AndroidSlaveChatService : IDisposable, ISlaveScreenViewTransport
{
    private readonly object _stateLock = new();
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly DeviceTopologyService _deviceTopologyService;
    private readonly RemoteSessionService _remoteSessionService;
    private ClientWebSocket? _client;
    private CancellationTokenSource? _cts;
    private Task? _backgroundTask;

    public event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;
    public event EventHandler<ConnectionEnvelope>? EnvelopeReceived;

    public AndroidSlaveChatService(
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        RemoteSessionService remoteSessionService)
    {
        AutomatonDebug.Log("AndroidSlaveChatService: Constructor Entry");
        _deviceIdentityService = deviceIdentityService;
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
        _remoteSessionService = remoteSessionService;
        _remoteSessionService.OutboundMessageCreated += OnOutboundMessageCreated;
        AutomatonDebug.Log("AndroidSlaveChatService: Constructor Exit");
    }

    public void Start()
    {
        AutomatonDebug.Log("AndroidSlaveChatService.Start: Entry");
        lock (_stateLock)
        {
            if (_backgroundTask != null)
            {
                AutomatonDebug.Log("AndroidSlaveChatService.Start: Already running, no-op");
                return;
            }

            _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Starting, "Slave mode is starting.");
            _cts = new CancellationTokenSource();
            _backgroundTask = Task.Run(() => RunAsync(_cts.Token));
        }
        AutomatonDebug.Log("AndroidSlaveChatService.Start: Exiting - started");
    }

    public async Task StopAsync()
    {
        AutomatonDebug.Log("AndroidSlaveChatService.StopAsync: Entry");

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
        }

        if (cts == null && backgroundTask == null && client == null)
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Idle, "Slave mode stopped.");
            AutomatonDebug.Log("AndroidSlaveChatService.StopAsync: Already stopped");
            return;
        }

        try
        {
            cts?.Cancel();

            if (client?.State == WebSocketState.Open)
            {
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping slave mode", CancellationToken.None);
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
            AutomatonDebug.LogError($"[AndroidSlaveChatService] Stop failed: {ex.Message}");
        }
        finally
        {
            client?.Dispose();
            cts?.Dispose();
            _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Idle, "Slave mode stopped.");
        }
        AutomatonDebug.Log("AndroidSlaveChatService.StopAsync: Exiting");
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("AndroidSlaveChatService.RunAsync: Entry");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var config = _connectionConfigService.LoadOrCreate();
                if (string.IsNullOrWhiteSpace(config.Slave?.Server) || config.Slave?.Port <= 0)
                {
                    _connectionRuntimeStatusService.Update(
                        ConnectionMode.Slave,
                        ConnectionRuntimeState.Idle,
                        "Waiting for master server address (set server hostname in slave settings).");
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                    continue;
                }

                var identity = _deviceIdentityService.LoadOrCreate();
                using var client = new ClientWebSocket();
                client.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                _client = client;

                var uri = new Uri($"wss://{config.Slave.Server}:{config.Slave.Port}/ws");
                _connectionRuntimeStatusService.Update(
                    ConnectionMode.Slave,
                    ConnectionRuntimeState.Connecting,
                    "Connecting to master...",
                    uri.ToString());

                await client.ConnectAsync(uri, cancellationToken);

                _connectionRuntimeStatusService.Update(
                    ConnectionMode.Slave,
                    ConnectionRuntimeState.Authenticating,
                    "Authenticating with master...",
                    uri.ToString());

                await RegisterAsync(client, identity, config, cancellationToken);

                // Publish the current project/thread snapshot immediately so peer devices
                // can see this slave's existing conversations without waiting for a later edit.
                _remoteSessionService.PublishCurrentTreeSnapshot();

                _connectionRuntimeStatusService.Update(
                    ConnectionMode.Slave,
                    ConnectionRuntimeState.Connected,
                    $"Connected to master as {identity.DeviceName}.",
                    uri.ToString());

                await ReceiveLoopAsync(client, cancellationToken);

                _connectionRuntimeStatusService.Update(
                    ConnectionMode.Slave,
                    ConnectionRuntimeState.Idle,
                    "Connection closed. Retrying...",
                    uri.ToString());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[AndroidSlaveChatService] Connection loop error: {ex.Message}");
                _connectionRuntimeStatusService.Update(
                    ConnectionMode.Slave,
                    ConnectionRuntimeState.Error,
                    ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
        AutomatonDebug.Log("AndroidSlaveChatService.RunAsync: Exiting");
    }

    private static async Task RegisterAsync(
        ClientWebSocket client,
        DeviceIdentity identity,
        ConnectionConfig config,
        CancellationToken cancellationToken)
    {
        var hello = new RegisterHelloBody
        {
            DeviceName = identity.DeviceName,
            Platform = identity.Platform.ToString().ToLowerInvariant(),
            Role = "slave",
            AppVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0",
            Capabilities = ["topology", "chat", "screen_view"]
        };

        await SendAsync(client,
            ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.RegisterHello,
                identity.DeviceId,
                hello),
            cancellationToken);
        AutomatonDebug.Log($"[AndroidSlaveChatService] RegisterAsync: RegisterHello sent, waiting for AuthChallenge");

        var challengeEnvelope = await ReceiveSingleAsync(client, cancellationToken);
        AutomatonDebug.Log($"[AndroidSlaveChatService] RegisterAsync: received envelope type={(challengeEnvelope?.Type).ToString() ?? "null"}");
        if (challengeEnvelope?.Type != ConnectionMessageTypes.AuthChallenge)
        {
            throw new InvalidOperationException("Expected auth challenge from master.");
        }

        var challenge = ConnectionMessageSerializer.DeserializeBody<AuthChallengeBody>(challengeEnvelope)
            ?? throw new InvalidOperationException("Auth challenge body missing.");

        var timestampUtc = DateTime.UtcNow;
        var signature = ConnectionAuthService.ComputeSignature(
            config.Auth?.SharedKey ?? string.Empty,
            challenge.Nonce,
            identity.DeviceId,
            timestampUtc);

        var responseBody = new AuthResponseBody
        {
            TimestampUtc = timestampUtc,
            Signature = signature
        };

        AutomatonDebug.Log($"[AndroidSlaveChatService] RegisterAsync: sending AuthResponse, deviceId={identity.DeviceId}, nonce={challenge.Nonce?.Substring(0, Math.Min(8, challenge.Nonce?.Length ?? 0))}..., ts={timestampUtc:O}");
        await SendAsync(client,
            ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.AuthResponse,
                identity.DeviceId,
                responseBody,
                targetDeviceId: challengeEnvelope.SourceDeviceId,
                replyTo: challengeEnvelope.Id),
            cancellationToken);

        var ackEnvelope = await ReceiveSingleAsync(client, cancellationToken);
        AutomatonDebug.Log($"[AndroidSlaveChatService] RegisterAsync: received envelope type={(ackEnvelope?.Type).ToString() ?? "null"}, id={ackEnvelope?.Id}, source={ackEnvelope?.SourceDeviceId}");
        if (ackEnvelope == null)
        {
            throw new InvalidOperationException("Connection closed before register acknowledgement received.");
        }
        if (ackEnvelope.Type != ConnectionMessageTypes.RegisterAck)
        {
            var errorBody = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(ackEnvelope);
            throw new InvalidOperationException($"Registration rejected: {errorBody?.Message ?? "Unknown error"}");
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: Entry");
        while (client.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await ReceiveAsync(client, cancellationToken);
            if (result == null)
            {
                AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: result is null");
                continue;
            }

            if (result.IsBinary)
            {
                AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: Binary frame received");
                if (result.BinaryData != null && result.BinaryData.Length > 0)
                {
                    ScreenFrameReceived?.Invoke(this, new ScreenFrameReceivedEventArgs
                    {
                        JpegData = result.BinaryData,
                        SourceDeviceId = result.SourceDeviceId ?? string.Empty,
                        TimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    });
                }

                continue;
            }

            var envelope = result.Envelope;
            if (envelope == null)
            {
                AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: envelope is null");
                continue;
            }

            AutomatonDebug.Log($"[AndroidSlaveChatService] ReceiveLoopAsync: EnvelopeReceived - type={envelope.Type}");
            EnvelopeReceived?.Invoke(this, envelope);

            switch (envelope.Type)
            {
                case ConnectionMessageTypes.TopologySnapshot:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: TopologySnapshot");
                    var topology = ConnectionMessageSerializer.DeserializeBody<TopologySnapshotBody>(envelope);
                    if (topology != null)
                    {
                        _deviceTopologyService.UpdateTopology(topology.MasterDeviceId, topology.Devices);
                        _remoteSessionService.PublishCurrentTreeSnapshot();
                    }
                    break;
                case ConnectionMessageTypes.Ping:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: Ping");
                    var identity = _deviceIdentityService.LoadOrCreate();
                    await SendAsync(client,
                        ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.Pong, identity.DeviceId, new { ok = true }, targetDeviceId: envelope.SourceDeviceId, replyTo: envelope.Id),
                        cancellationToken);
                    break;
                case ConnectionMessageTypes.Error:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: Error");
                    var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(envelope);
                    AutomatonDebug.LogError($"[AndroidSlaveChatService] Master error: {error?.Message}");
                    _connectionRuntimeStatusService.Update(ConnectionMode.Slave, ConnectionRuntimeState.Error, error?.Message ?? "Master reported an unknown error.");
                    break;
                case ConnectionMessageTypes.SessionOpen:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: SessionOpen");
                    goto case ConnectionMessageTypes.SessionOpened;
                case ConnectionMessageTypes.SessionOpened:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: SessionOpened");
                    goto case ConnectionMessageTypes.SessionInput;
                case ConnectionMessageTypes.SessionInput:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: SessionInput");
                    goto case ConnectionMessageTypes.SessionEvent;
                case ConnectionMessageTypes.SessionEvent:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: SessionEvent");
                    goto case ConnectionMessageTypes.TreeSnapshot;
                case ConnectionMessageTypes.TreeSnapshot:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: TreeSnapshot");
                    goto case ConnectionMessageTypes.ConversationUpdated;
                case ConnectionMessageTypes.ConversationUpdated:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ConversationUpdated");
                    goto case ConnectionMessageTypes.ProjectAdd;
                case ConnectionMessageTypes.ProjectAdd:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ProjectAdd");
                    goto case ConnectionMessageTypes.ProjectRemove;
                case ConnectionMessageTypes.ProjectRemove:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ProjectRemove");
                    goto case ConnectionMessageTypes.ProjectRename;
                case ConnectionMessageTypes.ProjectRename:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ProjectRename");
                    goto case ConnectionMessageTypes.ProjectClone;
                case ConnectionMessageTypes.ProjectClone:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ProjectClone");
                    goto case ConnectionMessageTypes.ThreadAdd;
                case ConnectionMessageTypes.ThreadAdd:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ThreadAdd");
                    goto case ConnectionMessageTypes.ThreadRemove;
                case ConnectionMessageTypes.ThreadRemove:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ThreadRemove");
                    goto case ConnectionMessageTypes.ThreadRename;
                case ConnectionMessageTypes.ThreadRename:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ThreadRename");
                    goto case ConnectionMessageTypes.ThreadClone;
                case ConnectionMessageTypes.ThreadClone:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ThreadClone");
                    goto case ConnectionMessageTypes.ThreadSetAutomation;
                case ConnectionMessageTypes.ThreadSetAutomation:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ThreadSetAutomation");
                    goto case ConnectionMessageTypes.ConversationCompact;
                case ConnectionMessageTypes.ConversationCompact:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ConversationCompact");
                    goto case ConnectionMessageTypes.ConversationSetPermissionMode;
                case ConnectionMessageTypes.ConversationSetPermissionMode:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ConversationSetPermissionMode");
                    goto case ConnectionMessageTypes.GoalAdd;
                case ConnectionMessageTypes.GoalAdd:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: GoalAdd");
                    goto case ConnectionMessageTypes.GoalUpdate;
                case ConnectionMessageTypes.GoalUpdate:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: GoalUpdate");
                    goto case ConnectionMessageTypes.GoalDelete;
                case ConnectionMessageTypes.GoalDelete:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: GoalDelete");
                    goto case ConnectionMessageTypes.GoalMove;
                case ConnectionMessageTypes.GoalMove:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: GoalMove");
                    goto case ConnectionMessageTypes.GoalSnapshot;
                case ConnectionMessageTypes.GoalSnapshot:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: GoalSnapshot");
                    goto case ConnectionMessageTypes.ProviderShare;
                case ConnectionMessageTypes.ProviderShare:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ProviderShare");
                    goto case ConnectionMessageTypes.ProviderShareResult;
                case ConnectionMessageTypes.ProviderShareResult:
                    AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: ProviderShareResult");
                    _remoteSessionService.HandleInboundEnvelope(envelope);
                    break;
                default:
                    AutomatonDebug.Log($"[AndroidSlaveChatService] ReceiveLoopAsync: Unhandled type={envelope.Type}");
                    break;
            }
        }
        AutomatonDebug.Log("[AndroidSlaveChatService] ReceiveLoopAsync: Exit");
    }

    private void OnOutboundMessageCreated(object? sender, string json)
    {
        AutomatonDebug.Log($"[AndroidSlaveChatService] OnOutboundMessageCreated: Entry - json.Length={json?.Length ?? 0}");
        if (_client?.State != WebSocketState.Open)
        {
            AutomatonDebug.Log("[AndroidSlaveChatService] OnOutboundMessageCreated: Client not open, skipping");
            return;
        }

        _ = SendAsync(_client, json, _cts?.Token ?? CancellationToken.None);
        AutomatonDebug.Log("[AndroidSlaveChatService] OnOutboundMessageCreated: Exit");
    }

    public async Task<bool> WaitForConnectionAsync(TimeSpan timeout)
    {
        AutomatonDebug.Log($"[AndroidSlaveChatService] WaitForConnectionAsync: Entry - timeout={timeout}");
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < timeout)
        {
            if (_client?.State == WebSocketState.Open)
            {
                AutomatonDebug.Log("[AndroidSlaveChatService] WaitForConnectionAsync: Connected");
                return true;
            }

            if (_cts?.IsCancellationRequested == true)
            {
                AutomatonDebug.Log("[AndroidSlaveChatService] WaitForConnectionAsync: Cancelled");
                return false;
            }

            await Task.Delay(100);
        }

        var result = _client?.State == WebSocketState.Open;
        AutomatonDebug.Log($"[AndroidSlaveChatService] WaitForConnectionAsync: Exit - result={result}");
        return result;
    }

    public async Task<bool> SendMessageAsync(string json, TimeSpan timeout)
    {
        AutomatonDebug.Log($"[AndroidSlaveChatService] SendMessageAsync: Entry - json.Length={json?.Length ?? 0}, timeout={timeout}");
        if (!await WaitForConnectionAsync(timeout))
        {
            AutomatonDebug.Log("[AndroidSlaveChatService] SendMessageAsync: Failed - not connected");
            return false;
        }

        await SendAsync(_client!, json, _cts?.Token ?? CancellationToken.None);
        AutomatonDebug.Log("[AndroidSlaveChatService] SendMessageAsync: Exit - success");
        return true;
    }

    private static async Task SendAsync(ClientWebSocket client, string json, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[WebSocket SEND] Entry - json.Length={json?.Length ?? 0}");
        if (json != null && json.Length <= 500)
        {
            AutomatonDebug.Log($"[WebSocket SEND] json={{ json }}");
        }
        else if (json != null)
        {
            AutomatonDebug.Log($"[WebSocket SEND] json={json.Substring(0, Math.Min(500, json.Length))}...");
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        await client.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);

        AutomatonDebug.Log($"[WebSocket SEND] Exit - sent {bytes.Length} bytes");
    }

    private static async Task<ConnectionEnvelope?> ReceiveSingleAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[WebSocket RECEIVE_SINGLE] Entry");
        var buffer = new byte[8192];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await client.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                AutomatonDebug.Log("[WebSocket RECEIVE_SINGLE] Close received, returning null");
                return null;
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                break;
            }
        }

        var json = Encoding.UTF8.GetString(stream.ToArray());
        AutomatonDebug.Log($"[WebSocket RECEIVE_SINGLE] Exit - json.Length={json.Length}");
        return ConnectionMessageSerializer.DeserializeEnvelope(json);
    }

    private static async Task<ReceiveResult?> ReceiveAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log("[WebSocket RECEIVE] Entry");

        var buffer = new byte[8192];
        using var stream = new MemoryStream();

        var result = await client.ReceiveAsync(buffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            AutomatonDebug.Log("[WebSocket RECEIVE] Close message received, returning null");
            return null;
        }

        if (result.MessageType == WebSocketMessageType.Binary)
        {
            AutomatonDebug.Log("[WebSocket RECEIVE] Binary message received, reading...");

            stream.Write(buffer, 0, result.Count);
            while (!result.EndOfMessage)
            {
                result = await client.ReceiveAsync(buffer, cancellationToken);
                stream.Write(buffer, 0, result.Count);
            }

            var data = stream.ToArray();
            AutomatonDebug.Log($"[WebSocket RECEIVE] Binary complete - totalLength={data.Length}");

            var jsonLength = FindJsonLength(data);
            AutomatonDebug.Log($"[WebSocket RECEIVE] Binary - jsonLength={jsonLength}, binaryLength={data.Length - jsonLength}");

            if (jsonLength > 0 && jsonLength < data.Length)
            {
                var json = Encoding.UTF8.GetString(data, 0, jsonLength);
                var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
                var jpegData = new byte[data.Length - jsonLength];
                Buffer.BlockCopy(data, jsonLength, jpegData, 0, jpegData.Length);
                AutomatonDebug.Log($"[WebSocket RECEIVE] Binary with envelope - type={envelope?.Type}");

                return new ReceiveResult
                {
                    Envelope = envelope,
                    BinaryData = jpegData,
                    IsBinary = true,
                    SourceDeviceId = envelope?.SourceDeviceId
                };
            }

            AutomatonDebug.Log("[WebSocket RECEIVE] Binary - no valid envelope found, returning null");
            return null;
        }

        stream.Write(buffer, 0, result.Count);
        while (!result.EndOfMessage)
        {
            result = await client.ReceiveAsync(buffer, cancellationToken);
            stream.Write(buffer, 0, result.Count);
        }

        var jsonText = Encoding.UTF8.GetString(stream.ToArray());
        AutomatonDebug.Log($"[WebSocket RECEIVE] Text message - json.Length={jsonText.Length}");

        var envelopeText = ConnectionMessageSerializer.DeserializeEnvelope(jsonText);
        var receiveResult = new ReceiveResult
        {
            Envelope = envelopeText,
            IsBinary = false,
            SourceDeviceId = envelopeText?.SourceDeviceId
        };
        AutomatonDebug.Log($"[WebSocket RECEIVE] Exit - type={envelopeText?.Type}");
        return receiveResult;
    }

    private static int FindJsonLength(byte[] data)
    {
        AutomatonDebug.Log($"[AndroidSlaveChatService] FindJsonLength: Entry - data.Length={data.Length}");
        var jsonEnd = -1;
        var braceCount = 0;
        var inString = false;
        var escaped = false;

        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (b == '\\' && !escaped)
            {
                escaped = true;
                continue;
            }

            if (b == '"' && !escaped)
            {
                inString = !inString;
                escaped = false;
                continue;
            }

            if (inString)
            {
                escaped = false;
                continue;
            }

            if (b == '{')
            {
                braceCount++;
                if (jsonEnd == -1)
                {
                    jsonEnd = i;
                }
            }
            else if (b == '}')
            {
                braceCount--;
                if (braceCount == 0)
                {
                    AutomatonDebug.Log($"[AndroidSlaveChatService] FindJsonLength: Exit - jsonEnd={i + 1}");
                    return i + 1;
                }
            }

            escaped = false;
        }

        var result = jsonEnd > 0 ? jsonEnd : 0;
        AutomatonDebug.Log($"[AndroidSlaveChatService] FindJsonLength: Exit - result={result}");
        return result;
    }

    public void Dispose()
    {
        AutomatonDebug.Log("AndroidSlaveChatService.Dispose: Entry");
        _remoteSessionService.OutboundMessageCreated -= OnOutboundMessageCreated;
        _ = StopAsync();
        AutomatonDebug.Log("AndroidSlaveChatService.Dispose: Exit");
    }

    private sealed class ReceiveResult
    {
        public ConnectionEnvelope? Envelope { get; init; }
        public byte[]? BinaryData { get; init; }
        public bool IsBinary { get; init; }
        public string? SourceDeviceId { get; init; }
    }
}

