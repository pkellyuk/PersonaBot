using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Interfaces;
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
    private readonly IHostedWork? _workHost;
    private readonly IConnectionSendQueue _sendQueue;
    private readonly bool _ownsSendQueue;
    private readonly IConnectionTopologyPolicy _topologyPolicy;
    private readonly CliMasterMessageRouter _router;
    private readonly ConcurrentDictionary<string, AuthenticatedSocket> _connections = new(StringComparer.Ordinal);
    private readonly CliTreeSnapshotCache _treeSnapshots = new();
    private long _localTreeSequence;
    private int _activeSocketRequests;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CliTopologyPublication _topologyPublication;
    private bool _disposed;
    private IHost? _host;
    private X509Certificate2? _serverCertificate;
    internal (string? Path, string? Thumbprint)? AppliedCertificate { get; private set; }
    internal event EventHandler<ConnectionEnvelope>? LocalEnvelopeReceived;

    public CliMasterServerService(
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        IMasterCertificateService certificateService,
        RemoteSessionService remoteSessionService,
        IHostedWork? workHost = null,
        IConnectionSendQueue? sendQueue = null,
        IConnectionTopologyPolicy? topologyPolicy = null)
    {
        AutomatonDebug.Log("CliMasterServerService: Constructor entry");
        _deviceIdentityService = deviceIdentityService;
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
        _certificateService = certificateService;
        _remoteSessionService = remoteSessionService;
        _workHost = workHost;
        _sendQueue = sendQueue ?? new CliSocketSendQueue();
        _ownsSendQueue = sendQueue == null;
        _topologyPolicy = topologyPolicy ?? new CliTopologyPolicy();
        _topologyPublication = new(PublishTopologyOnceAsync);
        _sendQueue.Failed += OnSocketFailed;
        _router = new CliMasterMessageRouter(
            () => _deviceIdentityService.LoadOrCreate().DeviceId,
            envelope =>
            {
                LocalEnvelopeReceived?.Invoke(this, envelope);
                _remoteSessionService.HandleInboundEnvelope(envelope);
            },
            SendEnvelopeToPeerAsync,
            (envelope, excluded, token) => BroadcastEnvelopeAsync(envelope, excluded, token));
        _remoteSessionService.OutboundMessageCreated += OnOutboundMessageCreated;
        AutomatonDebug.Log("CliMasterServerService: Constructor exit");
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(_disposed, this); await StartCoreAsync(cancellationToken).ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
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

        if (!_topologyPublication.IsOpen) _topologyPublication = new(PublishTopologyOnceAsync);
        var identity = _deviceIdentityService.LoadOrCreate();
        if (!ValidateTopology(identity, [], out var initialRefusal)) throw new InvalidOperationException(initialRefusal ?? "Master topology metadata is invalid.");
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
                    options.Limits.MaxConcurrentConnections = CliTopologyPolicy.MaximumPeers + 16;
                    options.Limits.MaxConcurrentUpgradedConnections = CliTopologyPolicy.MaximumPeers + 16;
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
            AppliedCertificate = (certificateResult.CertificatePath, certificateResult.Thumbprint);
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
            _host.Dispose();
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
        // Once cleanup is requested, a cancelled caller cannot abandon its owner.
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { if (!_disposed) await StopCoreAsync(cancellationToken).ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var publication = _topologyPublication; publication.Close();
        var host = _host; _host = null;
        AppliedCertificate = null;
        List<AuthenticatedSocket> connections;
        lock (_treeSnapshots.Sync)
        {
            connections = _connections.Values.ToList(); _connections.Clear(); _treeSnapshots.Clear(); _localTreeSequence = 0;
        }
        var failures = new List<Exception>();
        foreach (var connection in connections)
        {
            try { connection.Socket.Abort(); } catch (ObjectDisposedException) { } catch (Exception ex) { failures.Add(ex); }
            try { _remoteSessionService.NotifyTransportDisconnected(connection.DeviceId, "The master connection stopped."); } catch (Exception ex) { failures.Add(ex); }
        }
        try
        {
            try { await publication.StopAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
            var drains = connections.Select(async connection =>
            {
                try { await _sendQueue.CloseAsync(connection.Socket).ConfigureAwait(false); }
                catch (Exception ex) { lock (failures) failures.Add(ex); }
            });
            await Task.WhenAll(drains).ConfigureAwait(false);
            if (host != null) { try { await host.StopAsync(cancellationToken).ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); } }
        }
        finally
        {
            try { host?.Dispose(); } catch (Exception ex) { failures.Add(ex); }
            try { _serverCertificate?.Dispose(); } catch (Exception ex) { failures.Add(ex); }
            _serverCertificate = null;
            try { _deviceTopologyService.Clear(); } catch (Exception ex) { failures.Add(ex); }
            try { _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Idle, "Master mode stopped."); } catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count > 0) throw new AggregateException("CLI master cleanup failed after draining its owned work.", failures);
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

            // Application admission also covers multiplexed HTTP/2 WebSockets;
            // Kestrel's upgraded-connection limit alone covers HTTP/1 upgrades.
            if (Interlocked.Increment(ref _activeSocketRequests) > CliTopologyPolicy.MaximumPeers + 16)
            {
                Interlocked.Decrement(ref _activeSocketRequests);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            try
            {
                var publication = _topologyPublication;
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await HandleSocketForPublicationAsync(socket, publication, context.RequestAborted);
            }
            finally { Interlocked.Decrement(ref _activeSocketRequests); }
        });
    }

    private Task HandleSocketAsync(WebSocket socket, CancellationToken cancellationToken)
        => HandleSocketForPublicationAsync(socket, _topologyPublication, cancellationToken);

    private async Task HandleSocketForPublicationAsync(WebSocket socket, CliTopologyPublication publication, CancellationToken cancellationToken)
    {
        if (!publication.IsOpen) return;
        using var connectionLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, publication.Token);
        cancellationToken = connectionLifetime.Token;
        string? authenticatedDeviceId = null;
        AuthenticatedSocket? registered = null;
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            var helloEnvelope = (await ReceiveAsync(socket, handshake.Token, 65536))?.Envelope;
            if (helloEnvelope?.Type != ConnectionMessageTypes.RegisterHello)
            {
                await SendErrorAsync(socket, "Expected register_hello.", cancellationToken);
                return;
            }

            var helloBody = ConnectionMessageSerializer.DeserializeBody<RegisterHelloBody>(helloEnvelope);
            if (helloBody == null || !CliTopologyPolicy.ValidRegistration(helloEnvelope.SourceDeviceId, helloBody))
            {
                await SendErrorAsync(socket, "Invalid or oversized registration metadata.", cancellationToken);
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

            var authEnvelope = (await ReceiveAsync(socket, handshake.Token, 65536))?.Envelope;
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
            var duplicate = false;
            string? admissionRefusal = null;
            lock (_treeSnapshots.Sync)
            {
                if (_connections.TryGetValue(authenticatedDeviceId, out var existingConnection) &&
                    !ReferenceEquals(existingConnection.Socket, socket) && existingConnection.Socket.State == WebSocketState.Open)
                    duplicate = true;
                else if (!publication.IsOpen || !ReferenceEquals(publication, _topologyPublication)) admissionRefusal = "Master connection lifetime ended.";
                else
                {
                    var peers = _connections.Values.Where(connection => connection.DeviceId != authenticatedDeviceId)
                        .Select(connection => CreateDeviceInfo(connection.DeviceId, connection.DeviceName, connection.Platform, "slave", "online", connection.Capabilities)).ToList();
                    peers.Add(CreateDeviceInfo(authenticatedDeviceId, helloBody.DeviceName, helloBody.Platform, "slave", "online", helloBody.Capabilities));
                    if (peers.Count > CliTopologyPolicy.MaximumPeers) admissionRefusal = "CLI master peer capacity reached.";
                    else if (ValidateTopology(masterIdentity, peers, out admissionRefusal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        registered = new AuthenticatedSocket(authenticatedDeviceId, helloBody.DeviceName, helloBody.Platform, socket, helloBody.Capabilities);
                        // Registration starts a new owner epoch. Never replay the
                        // previous process's serialized tree while awaiting its push.
                        _treeSnapshots.Remove(authenticatedDeviceId);
                        _connections[authenticatedDeviceId] = registered;
                        _sendQueue.BindPeer(authenticatedDeviceId, socket);
                    }
                }
            }
            if (!duplicate && registered == null) admissionRefusal ??= "CLI master topology admission refused.";
            if (admissionRefusal != null)
            {
                await SendErrorAsync(socket, admissionRefusal, cancellationToken);
                return;
            }
            if (duplicate)
            {
                var duplicateMessage =
                    $"Duplicate device identity detected for '{helloBody.DeviceName}' ({authenticatedDeviceId}). " +
                    "Another connected device is already using this deviceId. Reset one device identity in settings/configcli.db and reconnect.";

                _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Error, duplicateMessage);
                await SendErrorAsync(socket, duplicateMessage, cancellationToken);
                return;
            }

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

            await publication.Request().WaitAsync(cancellationToken);
            _remoteSessionService.PublishCurrentTreeSnapshot();
            await ReplayCachedTreeSnapshotsAsync(authenticatedDeviceId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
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

                await RouteWithSnapshotCacheAsync(envelope, authenticatedDeviceId, registered, cancellationToken);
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
                lock (_treeSnapshots.Sync)
                {
                    // A replaced socket must not clear its successor's hint.
                    if (!_connections.ContainsKey(registered.DeviceId)) _treeSnapshots.Remove(registered.DeviceId);
                }
                _remoteSessionService.NotifyTransportDisconnected(registered.DeviceId, "The peer connection closed.");
                _ = publication.Request();
                if (publication.IsOpen && ReferenceEquals(publication, _topologyPublication))
                    _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Listening, $"Slave '{registered.DeviceName}' disconnected.", null);
            }
            await _sendQueue.CloseAsync(socket).ConfigureAwait(false);
        }
    }

    private void OnSocketFailed(WebSocket socket, string reason)
    {
        var peer = _connections.Values.FirstOrDefault(connection => ReferenceEquals(connection.Socket, socket));
        if (peer != null) _remoteSessionService.NotifyTransportDisconnected(peer.DeviceId, reason);
    }

    private void OnOutboundMessageCreated(object? sender, string message)
    {
        var publication = _topologyPublication;
        if (_host == null || !publication.IsOpen || string.IsNullOrWhiteSpace(message)) return;

        var envelope = ConnectionMessageSerializer.DeserializeEnvelope(message);
        if (envelope == null) return;

        if (_workHost != null)
        {
            if (ConnectionShutdownControl.IsControl(envelope))
            {
                if (!_workHost.TryRunCleanup("CLI master cancellation control", token => RouteOutboundForPublicationAsync(envelope, publication, token)) &&
                    publication.IsOpen && ReferenceEquals(publication, _topologyPublication) &&
                    envelope.TargetDeviceId != null && _connections.TryGetValue(envelope.TargetDeviceId, out var target))
                {
                    target.Socket.Abort();
                    _remoteSessionService.NotifyTransportDisconnected(target.DeviceId, "Cancellation control admission was exhausted or closed.");
                }
            }
            else _workHost.TryRun("CLI master outbound", token => RouteOutboundForPublicationAsync(envelope, publication, token));
        }
        else _ = RouteOutboundForPublicationAsync(envelope, publication, CancellationToken.None);
    }

    private async Task RouteOutboundAsync(ConnectionEnvelope envelope, CancellationToken token)
        => await RouteOutboundForPublicationAsync(envelope, _topologyPublication, token);

    private async Task RouteOutboundForPublicationAsync(ConnectionEnvelope envelope, CliTopologyPublication publication, CancellationToken token)
    {
        try
        {
            if (!publication.IsOpen || !ReferenceEquals(publication, _topologyPublication)) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, publication.Token);
            await RouteWithSnapshotCacheForPublicationAsync(envelope, envelope.SourceDeviceId, null, publication, linked.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || publication.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[CliMaster] Outbound route failed: {ex.Message}");
        }
    }

    private async Task<bool> SendEnvelopeToPeerAsync(string deviceId, ConnectionEnvelope envelope, CancellationToken token)
    {
        if (!_connections.TryGetValue(deviceId, out var connection) || connection.Socket.State != WebSocketState.Open)
        {
            return false;
        }
        try { await SendAsync(connection, ConnectionMessageSerializer.Serialize(envelope), token, envelope); }
        catch (ConnectionTransportException) { return false; }
        return true;
    }

    private Task BroadcastTopologyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _topologyPublication.Request().WaitAsync(cancellationToken);
    }

    private async Task PublishTopologyOnceAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        var devices = _connections.Values
            .Select(c => CreateDeviceInfo(c.DeviceId, c.DeviceName, c.Platform, "slave", "online", c.Capabilities))
            .ToList();
        if (!ValidateTopology(masterIdentity, devices, out var refusal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Listening, refusal ?? "CLI master topology publication refused.");
            return;
        }
        devices.Insert(0, CreateDeviceInfo(masterIdentity, "master", "online"));

        cancellationToken.ThrowIfCancellationRequested();
        _deviceTopologyService.UpdateTopology(masterIdentity.DeviceId, devices);

        var topologyBody = new TopologySnapshotBody { MasterDeviceId = masterIdentity.DeviceId, Devices = devices };
        var topologyEnvelope = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.TopologySnapshot,
            masterIdentity.DeviceId,
            topologyBody);

        await Task.WhenAll(_connections.Values.Where(c => c.Socket.State == WebSocketState.Open)
            .Select(async conn =>
            {
                try { await SendAsync(conn, topologyEnvelope, cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) when (ex is ConnectionTransportException or WebSocketException or ObjectDisposedException)
                { cancellationToken.ThrowIfCancellationRequested(); }
            })).ConfigureAwait(false);
    }

    private bool ValidateTopology(DeviceIdentity master, IReadOnlyList<ConnectedDeviceInfo> peers, out string? refusal)
    {
        var devices = new List<ConnectedDeviceInfo>(peers.Count + 1) { CreateDeviceInfo(master, "master", "online") };
        devices.AddRange(peers);
        return _topologyPolicy.TryValidate(new ConnectionEnvelope { Type = ConnectionMessageTypes.TopologySnapshot, SourceDeviceId = master.DeviceId,
            Body = JsonSerializer.SerializeToElement(new TopologySnapshotBody { MasterDeviceId = master.DeviceId, Devices = devices }) }, master.DeviceId, out refusal);
    }

    private static ConnectedDeviceInfo CreateDeviceInfo(string deviceId, string deviceName, string platform, string role, string status, string[]? capabilities = null)
    {
        return new ConnectedDeviceInfo
        {
            DeviceId = deviceId,
            DeviceName = deviceName,
            Platform = platform,
            Role = role,
            Status = status,
            Capabilities = capabilities ?? []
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
            Status = status,
            Capabilities = ["topology", "chat", "tree"]
        };
    }

    private Task SendAsync(WebSocket socket, string message, CancellationToken cancellationToken) =>
        _sendQueue.SendTextAsync(socket, message, ConnectionMessageSerializer.DeserializeEnvelope(message), cancellationToken);

    private async Task SendAsync(AuthenticatedSocket connection, string message, CancellationToken cancellationToken, ConnectionEnvelope? envelope = null)
    {
        try { await _sendQueue.SendTextAsync(connection.Socket, message, envelope ?? ConnectionMessageSerializer.DeserializeEnvelope(message), cancellationToken).ConfigureAwait(false); }
        catch (ConnectionTransportException ex)
        {
            if (_connections.TryGetValue(connection.DeviceId, out var current) && ReferenceEquals(current, connection))
                _remoteSessionService.NotifyTransportDisconnected(connection.DeviceId, ex.Message);
            throw;
        }
    }

    private async Task SendBinaryAsync(AuthenticatedSocket connection, byte[] data, CancellationToken cancellationToken)
    {
        try { await _sendQueue.SendBinaryAsync(connection.Socket, data, cancellationToken).ConfigureAwait(false); }
        catch (ConnectionTransportException ex)
        {
            if (_connections.TryGetValue(connection.DeviceId, out var current) && ReferenceEquals(current, connection))
                _remoteSessionService.NotifyTransportDisconnected(connection.DeviceId, ex.Message);
            throw;
        }
    }

    private async Task SendErrorAsync(WebSocket socket, string error, CancellationToken cancellationToken)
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
        var json = ConnectionMessageSerializer.Serialize(envelope);
        await Task.WhenAll(_connections.Values.Where(c => c.Socket.State == WebSocketState.Open &&
            (string.IsNullOrWhiteSpace(excludedDeviceId) || c.DeviceId != excludedDeviceId))
            .Select(conn => SendAsync(conn, json, cancellationToken, envelope))).ConfigureAwait(false);
    }

    private async Task ForwardBinaryEnvelopeAsync(ConnectionEnvelope envelope, byte[] binaryData, string? sourceDeviceId, CancellationToken cancellationToken)
    {
        var envelopeJson = System.Text.Json.JsonSerializer.Serialize(envelope);
        var envelopeBytes = Encoding.UTF8.GetBytes(envelopeJson);
        if ((long)envelopeBytes.Length + binaryData.Length > _sendQueue.MaximumMessageBytes)
            throw new ConnectionTransportException("Relayed binary connection frame exceeds its limit.");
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

        await Task.WhenAll(_connections.Values.Where(c => c.Socket.State == WebSocketState.Open &&
            (string.IsNullOrWhiteSpace(sourceDeviceId) || c.DeviceId != sourceDeviceId))
            .Select(conn => SendBinaryAsync(conn, combined, cancellationToken))).ConfigureAwait(false);
    }

    private Task RouteWithSnapshotCacheAsync(ConnectionEnvelope envelope, string sourceDeviceId, AuthenticatedSocket? source, CancellationToken token)
        => RouteWithSnapshotCacheForPublicationAsync(envelope, sourceDeviceId, source, _topologyPublication, token);

    private Task RouteWithSnapshotCacheForPublicationAsync(ConnectionEnvelope envelope, string sourceDeviceId, AuthenticatedSocket? source, CliTopologyPublication publication, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!publication.IsOpen || !ReferenceEquals(publication, _topologyPublication)) return Task.CompletedTask;
        if (envelope.Type != ConnectionMessageTypes.TreeSnapshot || !string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
            return _router.RouteAsync(envelope, sourceDeviceId, token);

        lock (_treeSnapshots.Sync)
        {
            token.ThrowIfCancellationRequested();
            if (!publication.IsOpen || !ReferenceEquals(publication, _topologyPublication)) return Task.CompletedTask;
            // A snapshot belongs to its authenticated socket, never to a claimed
            // owner or a retired connection. Other protocol routing is unchanged.
            if (envelope.SourceDeviceId != sourceDeviceId ||
                (source != null && (!_connections.TryGetValue(sourceDeviceId, out var current) || !ReferenceEquals(source, current))))
                return Task.CompletedTask;
            // Positive push sequences are scoped to the current owner socket.
            // Keep this watermark outside the evictable serialized cache.
            if (envelope.Body.ValueKind == System.Text.Json.JsonValueKind.Object &&
                (envelope.Body.TryGetProperty("sequence", out var sequenceValue) || envelope.Body.TryGetProperty("Sequence", out sequenceValue)) &&
                sequenceValue.ValueKind == System.Text.Json.JsonValueKind.Number &&
                sequenceValue.TryGetInt64(out var sequence) && sequence > 0)
            {
                if (sequence <= (source?.TreeSequence ?? _localTreeSequence)) return Task.CompletedTask;
                if (source == null) _localTreeSequence = sequence;
                else source.TreeSequence = sequence;
            }
            _treeSnapshots.Store(envelope);
            // The router and socket queue enqueue synchronously before their first
            // await. Replay shares this gate, so it cannot enqueue an older hint
            // after this live broadcast. Never await a socket while holding it.
            return _router.RouteAsync(envelope, sourceDeviceId, token);
        }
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

        var masterId = _deviceIdentityService.LoadOrCreate().DeviceId;
        // Enumerate identities, not serialized values: an arbitrarily slow replay
        // must not retain a second copy of the entire cache.
        foreach (var peer in _connections.Keys.Append(masterId))
        {
            if (peer == authenticatedDeviceId) continue;
            CliTreeSnapshotCache.Lease? lease;
            Task? send = null;
            lock (_treeSnapshots.Sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_connections.TryGetValue(authenticatedDeviceId, out var current) || !ReferenceEquals(connection, current)) return;
                lease = _treeSnapshots.Acquire(peer);
                try
                {
                    if (lease != null) send = SendAsync(connection, lease.Text, cancellationToken);
                }
                catch { lease?.Dispose(); throw; }
            }

            try
            {
                if (send == null)
                {
                    // Read-only resync on behalf of the joining client. The
                    // existing response is addressed straight to that client;
                    // no new pending-RPC map or reply buffer is retained here.
                    // Local tree construction must run outside the cache gate.
                    var refresh = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.GetTree,
                        authenticatedDeviceId, new GetTreeBody { IfRevisionGreaterThan = 0 }, peer);
                    send = _router.RouteAsync(refresh, authenticatedDeviceId, cancellationToken);
                }
                await send.ConfigureAwait(false);
            }
            finally { lease?.Dispose(); }
        }
    }

    private async Task<ReceiveResult?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken, int? maximum = null)
    {
        var buffer = new byte[8192];
        using var memory = new MemoryStream();
        void WriteBounded(int count)
        {
            if (memory.Length + count > (maximum ?? _sendQueue.MaximumMessageBytes))
                throw new ConnectionTransportException("Inbound connection frame exceeds its limit.");
            memory.Write(buffer, 0, count);
        }

        var result = await socket.ReceiveAsync(buffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            return null;
        }

        if (result.MessageType == WebSocketMessageType.Binary)
        {
            WriteBounded(result.Count);
            while (!result.EndOfMessage)
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken);
                WriteBounded(result.Count);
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

        WriteBounded(result.Count);
        while (!result.EndOfMessage)
        {
            result = await socket.ReceiveAsync(buffer, cancellationToken);
            WriteBounded(result.Count);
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
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return; _disposed = true;
            _remoteSessionService.OutboundMessageCreated -= OnOutboundMessageCreated;
            _sendQueue.Failed -= OnSocketFailed;
            try { await StopCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            finally { if (_ownsSendQueue && _sendQueue is IAsyncDisposable owned) await owned.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _lifecycle.Release(); }
    }

    private sealed class AuthenticatedSocket
    {
        public string DeviceId { get; }
        public string DeviceName { get; }
        public string Platform { get; }
        public WebSocket Socket { get; }
        public string[] Capabilities { get; }
        public long TreeSequence { get; set; }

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
