using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Automaton.Cli.Services;

public sealed class CliMasterServerService : IAsyncDisposable
{
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly DeviceTopologyService _deviceTopologyService;
    private readonly IMasterCertificateService _certificateService;
    private readonly RemoteSessionService _remoteSessionService;
    private readonly ConcurrentDictionary<string, AuthenticatedSocket> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _latestTreeSnapshotsByDevice = new(StringComparer.Ordinal);
    private IHost? _host;
    private X509Certificate2? _serverCertificate;

    public CliMasterServerService(
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        IMasterCertificateService certificateService,
        RemoteSessionService remoteSessionService)
    {
        AutomatonDebug.Log("CliMasterServerService: Constructor entry");
        _deviceIdentityService = deviceIdentityService;
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
        _certificateService = certificateService;
        _remoteSessionService = remoteSessionService;
        _remoteSessionService.OutboundMessageCreated += OnOutboundMessageCreated;
        AutomatonDebug.Log("CliMasterServerService: Constructor exit");
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("CliMasterServerService.StartAsync: Entry");
        if (_host != null)
        {
            AutomatonDebug.Log("CliMasterServerService.StartAsync: Already started, no-op");
            return;
        }

        _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Starting, "Master mode is starting.");
        var config = _connectionConfigService.LoadOrCreate();
        if (config.Mode != ConnectionMode.Master)
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Idle, "Master mode is disabled.");
            AutomatonDebug.Log("CliMasterServerService.StartAsync: Master mode disabled, exiting");
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        var certificateResult = await _certificateService.GenerateAsync();
        config.Master.CertificatePath = certificateResult.CertificatePath;
        config.Master.CertificateThumbprint = certificateResult.Thumbprint;
        _connectionConfigService.Save(config);

        _deviceTopologyService.UpdateTopology(identity.DeviceId, [CreateDeviceInfo(identity, "master", "online")]);

        var certPath = certificateResult.CertificatePath;
        if (certPath == null)
        {
            throw new InvalidOperationException("Certificate path is null.");
        }
        
        _serverCertificate?.Dispose();
        _serverCertificate = X509CertificateLoader.LoadPkcs12FromFile(
            certPath,
            string.Empty,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);

        var builder = Host.CreateDefaultBuilder()
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.ConfigureKestrel(options =>
                {
                    options.ListenAnyIP(config.Master.ListenPort, listen => listen.UseHttps(_serverCertificate!));
                });

                webBuilder.Configure(app =>
                {
                    app.UseWebSockets();
                    app.Map("/health", health => health.Run(async context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync("ok");
                    }));
                    app.Map("/ws", ConfigureSocketEndpoint);
                });
            });

        _host = builder.Build();
        try
        {
            await _host.StartAsync(cancellationToken);
            _connectionRuntimeStatusService.Update(
                ConnectionMode.Master,
                ConnectionRuntimeState.Listening,
                $"Listening for slave connections on port {config.Master.ListenPort}.",
                $"https://0.0.0.0:{config.Master.ListenPort}/ws");
            AutomatonDebug.Log($"CliMasterServerService.StartAsync: Exiting - listening on port {config.Master.ListenPort}");
        }
        catch (Exception ex) when (IsPortBindingException(ex))
        {
            AutomatonDebug.LogError($"CliMasterServerService.StartAsync: Port {config.Master.ListenPort} is already in use. Master mode disabled for this instance.");
            _connectionRuntimeStatusService.Update(
                ConnectionMode.Master,
                ConnectionRuntimeState.Idle,
                $"Port {config.Master.ListenPort} is already in use. Another instance may be running as master. Use '/connection status' to check.");
            _host = null;
            _serverCertificate?.Dispose();
            _serverCertificate = null;
        }
    }

    private static bool IsPortBindingException(Exception ex)
    {
        return ex is IOException or System.Net.Sockets.SocketException { ErrorCode: 10048 } ||
               (ex.InnerException != null && IsPortBindingException(ex.InnerException));
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("CliMasterServerService.StopAsync: Entry");
        if (_host == null)
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Idle, "Master mode stopped.");
            return;
        }

        var host = _host;
        _host = null;

        // Do NOT dispose SendLock here: fire-and-forget sends may still be in
        // flight. SemaphoreSlim is fully managed (no unmanaged handle unless
        // AvailableWaitHandle is touched), so GC reclaims it once outstanding
        // sends complete.
        _connections.Clear();
        _deviceTopologyService.Clear();
        await host.StopAsync(cancellationToken);
        host.Dispose();
        _serverCertificate?.Dispose();
        _serverCertificate = null;
        _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Idle, "Master mode stopped.");
    }

    private void ConfigureSocketEndpoint(IApplicationBuilder app)
    {
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await HandleSocketAsync(socket, context.RequestAborted);
        });
    }

    private async Task HandleSocketAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        string? authenticatedDeviceId = null;
        AuthenticatedSocket? registered = null;

        try
        {
            var helloEnvelope = (await ReceiveAsync(socket, cancellationToken))?.Envelope;
            if (helloEnvelope?.Type != ConnectionMessageTypes.RegisterHello)
            {
                await SendErrorAsync(socket, "Expected register_hello.", cancellationToken);
                return;
            }

            var helloBody = ConnectionMessageSerializer.DeserializeBody<RegisterHelloBody>(helloEnvelope);
            if (helloBody == null)
            {
                await SendErrorAsync(socket, "Missing register body.", cancellationToken);
                return;
            }

            var nonce = ConnectionAuthService.CreateNonce();
            var masterIdentity = _deviceIdentityService.LoadOrCreate();
            await SendAsync(socket,
                ConnectionMessageSerializer.Serialize(
                    ConnectionMessageTypes.AuthChallenge,
                    masterIdentity.DeviceId,
                    new AuthChallengeBody { Nonce = nonce },
                    targetDeviceId: helloEnvelope.SourceDeviceId,
                    replyTo: helloEnvelope.Id),
                cancellationToken);

            var authEnvelope = (await ReceiveAsync(socket, cancellationToken))?.Envelope;
            if (authEnvelope?.Type != ConnectionMessageTypes.AuthResponse)
            {
                await SendErrorAsync(socket, "Expected auth_response.", cancellationToken);
                return;
            }

            var authBody = ConnectionMessageSerializer.DeserializeBody<AuthResponseBody>(authEnvelope);
            var config = _connectionConfigService.LoadOrCreate();
            if (authBody == null ||
                string.IsNullOrWhiteSpace(config.Auth.SharedKey) ||
                !ConnectionAuthService.VerifySignature(config.Auth.SharedKey, nonce, helloEnvelope.SourceDeviceId, authBody.TimestampUtc, authBody.Signature))
            {
                _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Error, $"Authentication failed for device '{helloBody.DeviceName}'.");
                await SendErrorAsync(socket, "Authentication failed.", cancellationToken);
                return;
            }

            authenticatedDeviceId = helloEnvelope.SourceDeviceId;
            if (_connections.TryGetValue(authenticatedDeviceId, out var existingConnection) &&
                !ReferenceEquals(existingConnection.Socket, socket) &&
                existingConnection.Socket.State == WebSocketState.Open)
            {
                var duplicateMessage =
                    $"Duplicate device identity detected for '{helloBody.DeviceName}' ({authenticatedDeviceId}). " +
                    "Another connected device is already using this deviceId. Reset one device identity in settings/configcli.db and reconnect.";

                _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Error, duplicateMessage);
                await SendErrorAsync(socket, duplicateMessage, cancellationToken);
                return;
            }

            registered = new AuthenticatedSocket(
                authenticatedDeviceId,
                helloBody.DeviceName,
                helloBody.Platform,
                socket,
                helloBody.Capabilities);
            _connections[authenticatedDeviceId] = registered;

            await SendAsync(socket,
                ConnectionMessageSerializer.Serialize(
                    ConnectionMessageTypes.RegisterAck,
                    masterIdentity.DeviceId,
                    new RegisterAckBody
                    {
                        MasterDeviceId = masterIdentity.DeviceId,
                        Message = "Authenticated"
                    },
                    targetDeviceId: authenticatedDeviceId,
                    replyTo: authEnvelope.Id),
                cancellationToken);

            await BroadcastTopologyAsync(cancellationToken);
            _remoteSessionService.PublishCurrentTreeSnapshot();
            await ReplayCachedTreeSnapshotsAsync(authenticatedDeviceId, cancellationToken);
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Listening, $"Slave '{helloBody.DeviceName}' connected.", null);

            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var received = await ReceiveAsync(socket, cancellationToken);
                if (received == null)
                {
                    break;
                }

                if (received.IsBinary)
                {
                    var binaryEnvelope = received.Envelope;
                    if (binaryEnvelope != null)
                    {
                        await ForwardBinaryEnvelopeAsync(binaryEnvelope, received.BinaryData ?? Array.Empty<byte>(), authenticatedDeviceId, cancellationToken);
                    }
                    continue;
                }

                var envelope = received.Envelope;
                if (envelope == null)
                {
                    continue;
                }

                if (envelope.Type == ConnectionMessageTypes.Pong)
                {
                    continue;
                }

                if (envelope.Type == ConnectionMessageTypes.Ping)
                {
                    // Answered through the connection table rather than this socket,
                    // on purpose: the slave uses the pong to check that the master
                    // can still route to it, not merely that the socket is open.
                    if (_connections.TryGetValue(authenticatedDeviceId, out var pinger))
                    {
                        await SendAsync(pinger,
                            ConnectionMessageSerializer.Serialize(
                                ConnectionMessageTypes.Pong,
                                masterIdentity.DeviceId,
                                new { ok = true },
                                targetDeviceId: authenticatedDeviceId,
                                replyTo: envelope.Id),
                            cancellationToken);
                    }

                    continue;
                }

                if (string.Equals(envelope.Type, ConnectionMessageTypes.TreeSnapshot, StringComparison.Ordinal))
                {
                    CacheTreeSnapshot(envelope);
                }

                if (envelope.Type is ConnectionMessageTypes.SessionOpen
                    or ConnectionMessageTypes.SessionOpened
                    or ConnectionMessageTypes.SessionInput
                    or ConnectionMessageTypes.SessionEvent
                    or ConnectionMessageTypes.SessionCancel
                    or ConnectionMessageTypes.TreeSnapshot
                    or ConnectionMessageTypes.ConversationUpdated
                    or ConnectionMessageTypes.ScreenViewRequest
                    or ConnectionMessageTypes.ScreenViewAccept
                    or ConnectionMessageTypes.ScreenViewReject
                    or ConnectionMessageTypes.ScreenViewStop
                    or ConnectionMessageTypes.ScreenViewInput
                    or ConnectionMessageTypes.RememberSearch
                    or ConnectionMessageTypes.RememberSearchResponse
                    or ConnectionMessageTypes.RememberGet
                    or ConnectionMessageTypes.RememberGetResponse
                    or ConnectionMessageTypes.ToolInvoke
                    or ConnectionMessageTypes.ToolInvokeResponse)
                {
                    if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
                        string.Equals(envelope.TargetDeviceId, _deviceIdentityService.LoadOrCreate().DeviceId, StringComparison.Ordinal))
                    {
                        _remoteSessionService.HandleInboundEnvelope(envelope);

                        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
                        {
                            _ = BroadcastEnvelopeAsync(envelope, envelope.SourceDeviceId, CancellationToken.None);
                        }
                    }
                    else if (_connections.TryGetValue(envelope.TargetDeviceId, out var targetConnection))
                    {
                        _ = SendAsync(targetConnection, System.Text.Json.JsonSerializer.Serialize(envelope), CancellationToken.None);
                    }
                }
                else if (DirectorProtocol.IsDirectorMessage(envelope.Type))
                {
                    // The CLI hosts no Director of its own - it has no speech stack - but
                    // it is a hub, so a phone connected here must still be able to drive
                    // the Director on another connected device. Binary director frames
                    // already forward through ForwardBinaryEnvelopeAsync above.
                    if (!string.IsNullOrWhiteSpace(envelope.TargetDeviceId) &&
                        _connections.TryGetValue(envelope.TargetDeviceId, out var directorTarget))
                    {
                        _ = SendAsync(directorTarget, System.Text.Json.JsonSerializer.Serialize(envelope), CancellationToken.None);
                    }
                    else
                    {
                        AutomatonDebug.LogWarning(
                            $"[CliMasterServerService] Director message '{envelope.Type}' has no reachable target " +
                            $"('{envelope.TargetDeviceId ?? "this device"}'); dropping.");
                    }
                }
            }
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            AutomatonDebug.LogError($"[CliMasterServerService] Client disconnected prematurely");
        }
        catch (OperationCanceledException)
        {
            AutomatonDebug.LogError($"[CliMasterServerService] Connection cancelled");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[CliMasterServerService] Socket error: {ex.Message}");
        }
        finally
        {
            // Remove only the entry this socket registered. A device that reconnects
            // registers a new socket under the same id; when the old socket's handler
            // (or one rejected as a duplicate) ends afterwards it must not take the
            // live entry with it, or the master stops sending to that device while
            // still receiving from it.
            if (registered != null &&
                _connections.TryRemove(new KeyValuePair<string, AuthenticatedSocket>(registered.DeviceId, registered)))
            {
                _ = BroadcastTopologyAsync(CancellationToken.None);
                _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Listening, $"Slave '{registered.DeviceName}' disconnected.", null);
            }
        }
    }

    private void OnOutboundMessageCreated(object? sender, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var envelope = ConnectionMessageSerializer.DeserializeEnvelope(message);
        if (envelope == null) return;

        if (string.Equals(envelope.Type, ConnectionMessageTypes.TreeSnapshot, StringComparison.Ordinal))
        {
            CacheTreeSnapshot(envelope);
        }

        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
        {
            _remoteSessionService.HandleInboundEnvelope(envelope);
            _ = BroadcastEnvelopeAsync(envelope, envelope.SourceDeviceId, CancellationToken.None);
            return;
        }

        if (_connections.TryGetValue(envelope.TargetDeviceId, out var conn))
        {
            _ = SendAsync(conn, message, CancellationToken.None);
        }
    }

    private async Task BroadcastTopologyAsync(CancellationToken cancellationToken)
    {
        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        var devices = _connections.Values
            .Select(c => CreateDeviceInfo(c.DeviceId, c.DeviceName, c.Platform, "slave", "online"))
            .ToList();
        devices.Insert(0, CreateDeviceInfo(masterIdentity, "master", "online"));

        _deviceTopologyService.UpdateTopology(masterIdentity.DeviceId, devices);

        var topologyBody = new TopologySnapshotBody { MasterDeviceId = masterIdentity.DeviceId, Devices = devices };
        var topologyEnvelope = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.TopologySnapshot,
            masterIdentity.DeviceId,
            topologyBody);

        foreach (var conn in _connections.Values.Where(c => c.Socket.State == WebSocketState.Open))
        {
            await SendAsync(conn, topologyEnvelope, cancellationToken);
        }
    }

    private static ConnectedDeviceInfo CreateDeviceInfo(string deviceId, string deviceName, string platform, string role, string status)
    {
        return new ConnectedDeviceInfo
        {
            DeviceId = deviceId,
            DeviceName = deviceName,
            Platform = platform,
            Role = role,
            Status = status
        };
    }

    private static ConnectedDeviceInfo CreateDeviceInfo(DeviceIdentity identity, string role, string status)
    {
        return new ConnectedDeviceInfo
        {
            DeviceId = identity.DeviceId,
            DeviceName = identity.DeviceName,
            Platform = Environment.OSVersion.Platform.ToString(),
            Role = role,
            Status = status
        };
    }

    private static async Task SendAsync(WebSocket socket, string message, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[CliMaster SEND] Entry (raw socket): messageLength={message?.Length ?? -1}");
        if (socket == null)
        {
            AutomatonDebug.LogWarning("[CliMaster SEND] socket is null, skipping send");
            return;
        }

        if (string.IsNullOrEmpty(message))
        {
            AutomatonDebug.LogWarning("[CliMaster SEND] message is null/empty, skipping send");
            return;
        }

        if (socket.State != WebSocketState.Open)
        {
            AutomatonDebug.LogWarning($"[CliMaster SEND] socket not open (state={socket.State}), skipping send");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(message);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            AutomatonDebug.Log("[CliMaster SEND] Exit (raw socket)");
        }
    }

    private static async Task SendAsync(AuthenticatedSocket connection, string message, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[CliMaster SEND] Entry (guarded): deviceId={connection?.DeviceId ?? "<null>"} messageLength={message?.Length ?? -1}");
        if (connection == null)
        {
            AutomatonDebug.LogWarning("[CliMaster SEND] connection is null, skipping send");
            return;
        }

        await connection.SendLock.WaitAsync(cancellationToken);
        try
        {
            await SendAsync(connection.Socket, message, cancellationToken);
        }
        finally
        {
            connection.SendLock.Release();
            AutomatonDebug.Log($"[CliMaster SEND] Exit (guarded): deviceId={connection.DeviceId}");
        }
    }

    private static async Task SendBinaryAsync(AuthenticatedSocket connection, byte[] data, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[CliMaster SEND BIN] Entry: deviceId={connection?.DeviceId ?? "<null>"} dataLength={data?.Length ?? -1}");
        if (connection == null)
        {
            AutomatonDebug.LogWarning("[CliMaster SEND BIN] connection is null, skipping send");
            return;
        }

        if (data == null || data.Length == 0)
        {
            AutomatonDebug.LogWarning("[CliMaster SEND BIN] data is null/empty, skipping send");
            return;
        }

        if (connection.Socket.State != WebSocketState.Open)
        {
            AutomatonDebug.LogWarning($"[CliMaster SEND BIN] socket not open for {connection.DeviceId}, skipping send");
            return;
        }

        await connection.SendLock.WaitAsync(cancellationToken);
        try
        {
            await connection.Socket.SendAsync(data, WebSocketMessageType.Binary, true, cancellationToken);
        }
        finally
        {
            connection.SendLock.Release();
            AutomatonDebug.Log($"[CliMaster SEND BIN] Exit: deviceId={connection.DeviceId}");
        }
    }

    private static async Task SendErrorAsync(WebSocket socket, string error, CancellationToken cancellationToken)
    {
        var masterIdentity = new DeviceIdentityService().LoadOrCreate();
        var envelope = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.Error,
            masterIdentity.DeviceId,
            new ErrorBody { Message = error });

        await SendAsync(socket, envelope, cancellationToken);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, error, cancellationToken);
    }

    private async Task BroadcastEnvelopeAsync(ConnectionEnvelope envelope, string? excludedDeviceId, CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(envelope);
        foreach (var conn in _connections.Values.Where(c => c.Socket.State == WebSocketState.Open))
        {
            if (!string.IsNullOrWhiteSpace(excludedDeviceId) &&
                string.Equals(conn.DeviceId, excludedDeviceId, StringComparison.Ordinal))
            {
                continue;
            }

            await SendAsync(conn, json, cancellationToken);
        }
    }

    private async Task ForwardBinaryEnvelopeAsync(ConnectionEnvelope envelope, byte[] binaryData, string? sourceDeviceId, CancellationToken cancellationToken)
    {
        var envelopeJson = System.Text.Json.JsonSerializer.Serialize(envelope);
        var envelopeBytes = Encoding.UTF8.GetBytes(envelopeJson);
        var combined = new byte[envelopeBytes.Length + binaryData.Length];
        Buffer.BlockCopy(envelopeBytes, 0, combined, 0, envelopeBytes.Length);
        Buffer.BlockCopy(binaryData, 0, combined, envelopeBytes.Length, binaryData.Length);

        if (!string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
        {
            if (_connections.TryGetValue(envelope.TargetDeviceId, out var targetConnection) &&
                targetConnection.Socket.State == WebSocketState.Open)
            {
                await SendBinaryAsync(targetConnection, combined, cancellationToken);
            }

            return;
        }

        foreach (var conn in _connections.Values.Where(c => c.Socket.State == WebSocketState.Open))
        {
            if (!string.IsNullOrWhiteSpace(sourceDeviceId) &&
                string.Equals(conn.DeviceId, sourceDeviceId, StringComparison.Ordinal))
            {
                continue;
            }

            await SendBinaryAsync(conn, combined, cancellationToken);
        }
    }

    private void CacheTreeSnapshot(ConnectionEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            return;
        }

        _latestTreeSnapshotsByDevice[envelope.SourceDeviceId] = System.Text.Json.JsonSerializer.Serialize(envelope);
    }

    private async Task ReplayCachedTreeSnapshotsAsync(string authenticatedDeviceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(authenticatedDeviceId))
        {
            AutomatonDebug.LogWarning("[CliMaster ReplayCachedTreeSnapshots] authenticatedDeviceId is null/empty, skipping");
            return;
        }

        if (!_connections.TryGetValue(authenticatedDeviceId, out var connection))
        {
            AutomatonDebug.LogWarning($"[CliMaster ReplayCachedTreeSnapshots] no connection registered for {authenticatedDeviceId}, skipping");
            return;
        }

        foreach (var entry in _latestTreeSnapshotsByDevice)
        {
            if (string.Equals(entry.Key, authenticatedDeviceId, StringComparison.Ordinal))
            {
                continue;
            }

            await SendAsync(connection, entry.Value, cancellationToken);
        }
    }

    private static async Task<ReceiveResult?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var memory = new MemoryStream();

        var result = await socket.ReceiveAsync(buffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            return null;
        }

        if (result.MessageType == WebSocketMessageType.Binary)
        {
            memory.Write(buffer, 0, result.Count);
            while (!result.EndOfMessage)
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken);
                memory.Write(buffer, 0, result.Count);
            }

            var data = memory.ToArray();
            var jsonLength = FindJsonLength(data);
            if (jsonLength > 0 && jsonLength < data.Length)
            {
                var json = Encoding.UTF8.GetString(data, 0, jsonLength);
                var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
                var jpegData = new byte[data.Length - jsonLength];
                Buffer.BlockCopy(data, jsonLength, jpegData, 0, jpegData.Length);
                return new ReceiveResult
                {
                    Envelope = envelope,
                    BinaryData = jpegData,
                    IsBinary = true
                };
            }

            return null;
        }

        memory.Write(buffer, 0, result.Count);
        while (!result.EndOfMessage)
        {
            result = await socket.ReceiveAsync(buffer, cancellationToken);
            memory.Write(buffer, 0, result.Count);
        }

        var text = Encoding.UTF8.GetString(memory.ToArray());
        return new ReceiveResult
        {
            Envelope = ConnectionMessageSerializer.DeserializeEnvelope(text),
            IsBinary = false
        };
    }

    private static int FindJsonLength(byte[] data)
    {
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
                    return i + 1;
                }
            }

            escaped = false;
        }

        return jsonEnd > 0 ? jsonEnd : 0;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private sealed class AuthenticatedSocket
    {
        public string DeviceId { get; }
        public string DeviceName { get; }
        public string Platform { get; }
        public WebSocket Socket { get; }
        public string[] Capabilities { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        public AuthenticatedSocket(string deviceId, string deviceName, string platform, WebSocket socket, string[] capabilities)
        {
            DeviceId = deviceId;
            DeviceName = deviceName;
            Platform = platform;
            Socket = socket;
            Capabilities = capabilities;
        }
    }

    private sealed class ReceiveResult
    {
        public ConnectionEnvelope? Envelope { get; init; }
        public byte[]? BinaryData { get; init; }
        public bool IsBinary { get; init; }
    }
}
