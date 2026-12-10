using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.FileTransfer;
using Automaton.Core.Services.WebUi;
using Automaton.Desktop.Services.WebUi;
using Automaton.Core.Services.Guests;
using Automaton.Desktop.Services.Guests;
using Automaton.UI.Surfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Automaton.Desktop.Services;

public sealed class MasterServerService : IAsyncDisposable, IScreenViewCoordinator
{
    private readonly DeviceIdentityService _deviceIdentityService;
    private readonly ConnectionConfigService _connectionConfigService;
    private readonly ConnectionRuntimeStatusService _connectionRuntimeStatusService;
    private readonly DeviceTopologyService _deviceTopologyService;
    private readonly CertificateService _certificateService;
    private readonly RemoteSessionService _remoteSessionService;
    private readonly ScreenViewService _screenViewService;
    private readonly ConcurrentDictionary<string, AuthenticatedSocket> _connections = new(StringComparer.Ordinal);
    private readonly object _screenViewStateLock = new();
    private string? _activeScreenViewDeviceId;

    public event EventHandler<ScreenFrameReceivedEventArgs>? ScreenFrameReceived;

    /// <summary>
    /// A director message addressed to this device. The payload is non-null only for
    /// binary frames. Subscribed by the Director host; when nothing is subscribed the
    /// sender is told so rather than being left waiting.
    /// </summary>
    public event Action<ConnectionEnvelope, byte[]?>? DirectorMessageReceived;

    /// <summary>A file-transfer message addressed to this device rather than relayed on.</summary>
    public event Action<ConnectionEnvelope, byte[]?>? FileTransferMessageReceived;

    /// <summary>
    /// Asked, each time the topology is described, whether this device can actually
    /// serve a Director - not merely whether something is listening for the messages.
    ///
    /// A headless Linux install has neither speech recognition nor a synthesiser (both
    /// factories return stubs off Windows), so it can route director traffic but not
    /// answer it. Advertising the capability there would put a machine in the client's
    /// picker that accepts a recording and can do nothing with it.
    /// </summary>
    public Func<bool>? DirectorServiceable { get; set; }

    // The WebUI needs the chat view-model, which is built after this service, so
    // it is attached rather than injected. Left unattached the WebUI stays off
    // however the config reads - the endpoints are only mapped when both are here.
    private WebUiSessionService? _webUiSessionService;
    private IWebUiChatBridge? _webUiChatBridge;
    private WebUiFeatures? _webUiFeatures;

    // Rebuilt on every start. The config can be re-applied at any time, which
    // stops and restarts the listener; a hub carried across that boundary would
    // be holding sockets belonging to a Kestrel host that no longer exists.
    private WebUiHub? _webUiHub;
    private GuestInviteService? _guestInvites;
    private GuestChatService? _guestChats;
    private GuestHub? _guestHub;

    private IHost? _host;
    private X509Certificate2? _serverCertificate;

    public MasterServerService(
        DeviceIdentityService deviceIdentityService,
        ConnectionConfigService connectionConfigService,
        ConnectionRuntimeStatusService connectionRuntimeStatusService,
        DeviceTopologyService deviceTopologyService,
        CertificateService certificateService,
        RemoteSessionService remoteSessionService,
        ScreenViewService screenViewService)
    {
        AutomatonDebug.Log("MasterServerService: Constructor entry");
        _deviceIdentityService = deviceIdentityService;
        Assertions.AssertNotNull(_deviceIdentityService, "deviceIdentityService");
        _connectionConfigService = connectionConfigService;
        _connectionRuntimeStatusService = connectionRuntimeStatusService;
        _deviceTopologyService = deviceTopologyService;
        _certificateService = certificateService;
        _remoteSessionService = remoteSessionService;
        _screenViewService = screenViewService;
        _remoteSessionService.OutboundMessageCreated += OnOutboundMessageCreated;
        _screenViewService.FrameReady += OnScreenFrameReady;
        AutomatonDebug.Log("MasterServerService: Constructor exit");
    }

    /// <summary>
    /// Supplies the browser WebUI's collaborators. Must be called before
    /// <see cref="StartAsync"/> for the WebUI to be served; the endpoints are
    /// mapped once, as the Kestrel pipeline is built.
    /// </summary>
    /// <param name="sessionService">Issues and validates browser sessions.</param>
    /// <param name="chatBridge">The master's chat, as browsers see it.</param>
    /// <param name="features">The calendar and search served to browsers; null serves neither.</param>
    public void AttachWebUi(WebUiSessionService sessionService, IWebUiChatBridge chatBridge, WebUiFeatures? features = null)
    {
        _webUiSessionService = sessionService;
        _webUiChatBridge = chatBridge;
        _webUiFeatures = features;
        AutomatonDebug.Log(
            $"MasterServerService.AttachWebUi: WebUI collaborators attached, calendar={(features?.Calendar != null)}, search={(features?.Search != null)}");
    }

    /// <summary>
    /// Supplies the guest invites and the service that runs guests' turns (GUESTS.md). Like
    /// the WebUI, must be called before <see cref="StartAsync"/>; the guest routes are mapped
    /// only while the WebUI is being served, on the same listener.
    /// </summary>
    public void AttachGuests(GuestInviteService invites, GuestChatService chats)
    {
        _guestInvites = invites ?? throw new ArgumentNullException(nameof(invites));
        _guestChats = chats ?? throw new ArgumentNullException(nameof(chats));
        AutomatonDebug.Log("MasterServerService.AttachGuests: guest invites attached");
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("MasterServerService.StartAsync: Entry");
        if (_host != null)
        {
            AutomatonDebug.Log("MasterServerService.StartAsync: Already started, no-op");
            return;
        }

        _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Starting, "Master mode is starting.");
        var config = _connectionConfigService.LoadOrCreate();
        if (config.Mode != ConnectionMode.Master)
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Idle, "Master mode is disabled.");
            AutomatonDebug.Log("MasterServerService.StartAsync: Master mode disabled, exiting");
            return;
        }

        var identity = _deviceIdentityService.LoadOrCreate();
        _serverCertificate?.Dispose();
        _serverCertificate = _certificateService.LoadOrCreate();
        config.Master.CertificatePath = Path.Combine(AutomatonPaths.HomeDirectory, "master-cert.pfx");
        config.Master.CertificateThumbprint = _serverCertificate.Thumbprint;
        _connectionConfigService.Save(config);

        _deviceTopologyService.UpdateTopology(identity.DeviceId, [CreateDeviceInfo(identity, "master", "online")]);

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
                    app.Map("/health", health => health.Run(async context => await context.Response.WriteAsync("ok")));
                    app.Map("/ws", ConfigureSocketEndpoint);

                    // The browser WebUI rides the same listener and certificate as
                    // the slave socket, so turning it on opens no additional port.
                    // It stays entirely unmapped when disabled - a master with the
                    // setting off serves nothing a browser could reach.
                    if (config.Master.WebUiEnabled && _webUiSessionService != null && _webUiChatBridge != null)
                    {
                        _webUiHub = new WebUiHub(_webUiChatBridge);
                        WebUiEndpoints.Map(app, _webUiSessionService, _webUiHub, _webUiFeatures);
                        AutomatonDebug.Log("MasterServerService.StartAsync: WebUI endpoints mapped");

                        // Guests ride the WebUI's listener, so they are served only while it is.
                        // Without an invite the routes grant nothing at all.
                        if (_guestInvites != null && _guestChats != null)
                        {
                            _guestHub = new GuestHub(_guestInvites, _guestChats);
                            GuestEndpoints.Map(app, _guestInvites, _guestHub);
                            AutomatonDebug.Log("MasterServerService.StartAsync: guest endpoints mapped");
                        }
                    }
                });
            });

        _host = builder.Build();
        await _host.StartAsync(cancellationToken);
        _connectionRuntimeStatusService.Update(
            ConnectionMode.Master,
            ConnectionRuntimeState.Listening,
            $"Listening for slave connections on port {config.Master.ListenPort}.",
            $"https://0.0.0.0:{config.Master.ListenPort}/ws");
        AutomatonDebug.Log($"MasterServerService.StartAsync: Exiting - listening on port {config.Master.ListenPort}");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        AutomatonDebug.Log("MasterServerService.StopAsync: Entry");
        if (_host == null)
        {
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Idle, "Master mode stopped.");
            return;
        }

        var host = _host;
        _host = null;

        // Do NOT dispose SendLock here: fire-and-forget sends may still be in
        // flight or queued behind it. The semaphore is fully managed (no
        // unmanaged handle is allocated unless AvailableWaitHandle is touched),
        // so the GC will reclaim it once outstanding sends complete.
        _connections.Clear();

        if (_webUiHub != null)
        {
            // Closes every browser socket. The hub itself is rebuilt with the
            // next Start, so a restarted master does not inherit dead sockets.
            await _webUiHub.DisposeAsync();
            _webUiHub = null;
        }

        if (_guestHub != null)
        {
            // Closes every guest page's socket; the pages reconnect when the master is back.
            await _guestHub.DisposeAsync();
            _guestHub = null;
        }

        _screenViewService.StopCapture();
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
            var helloResult = await ReceiveAsync(socket, cancellationToken);
            if (helloResult == null || helloResult.Envelope?.Type != ConnectionMessageTypes.RegisterHello)
            {
                await SendErrorAsync(socket, "Expected register_hello.", cancellationToken);
                return;
            }

            var helloEnvelope = helloResult.Envelope;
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

            var authResult = await ReceiveAsync(socket, cancellationToken);
            if (authResult == null || authResult.Envelope?.Type != ConnectionMessageTypes.AuthResponse)
            {
                await SendErrorAsync(socket, "Expected auth_response.", cancellationToken);
                return;
            }

            var authBody = ConnectionMessageSerializer.DeserializeBody<AuthResponseBody>(authResult.Envelope);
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
                    "Another connected device is already using this deviceId. Reset one device identity in settings/config.db and reconnect.";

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
                    replyTo: authResult.Envelope.Id),
                cancellationToken);

            await BroadcastTopologyAsync(cancellationToken);
            _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Listening, $"Slave '{helloBody.DeviceName}' connected.", null);

            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await ReceiveAsync(socket, cancellationToken);
                if (result == null)
                {
                    break;
                }

                if (result.IsBinary)
                {
                    // The envelope type says what the payload is. Screen frames are no
                    // longer the only binary traffic - director audio arrives this way
                    // too, and is either for us or for another device.
                    if (DirectorProtocol.IsDirectorMessage(result.Envelope?.Type))
                    {
                        await RouteDirectorBinaryAsync(result.Envelope!, result.BinaryData!, cancellationToken);
                        continue;
                    }

                    // File chunks are binary for the same reason audio is, and are either
                    // for us or for another device. Without this they fall through to the
                    // screen-frame handler below and are silently discarded.
                    if (FileTransferMessageTypes.IsFileTransferMessage(result.Envelope?.Type))
                    {
                        await RouteFileTransferAsync(result.Envelope!, result.BinaryData, cancellationToken);
                        continue;
                    }

                    // A frame from one device for a viewer on another passes through; only a
                    // frame for this device is shown here.
                    if (IsForAnotherDevice(result.Envelope))
                    {
                        await ForwardScreenViewAsync(result.Envelope!, result.BinaryData, cancellationToken);
                        continue;
                    }

                    await HandleScreenViewFrameBinaryAsync(result.BinaryData!, result.SourceDeviceId, cancellationToken);
                    continue;
                }

                var envelope = result.Envelope;
                if (envelope == null)
                {
                    break;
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

                if (envelope.Type is ConnectionMessageTypes.SessionOpen
                    or ConnectionMessageTypes.SessionOpened
                    or ConnectionMessageTypes.SessionInput
                    or ConnectionMessageTypes.SessionEvent
                    or ConnectionMessageTypes.SessionCancel
                    or ConnectionMessageTypes.TreeSnapshot
                    or ConnectionMessageTypes.ConversationUpdated
                    or ConnectionMessageTypes.ProjectAdd
                    or ConnectionMessageTypes.ProjectRemove
                    or ConnectionMessageTypes.ProjectRename
                    or ConnectionMessageTypes.ProjectClone
                    or ConnectionMessageTypes.ThreadAdd
                    or ConnectionMessageTypes.ThreadRemove
                    or ConnectionMessageTypes.ThreadRename
                    or ConnectionMessageTypes.ThreadClone
                    or ConnectionMessageTypes.ThreadSetAutomation
                    or ConnectionMessageTypes.ConversationCompact
                    or ConnectionMessageTypes.ConversationSetPermissionMode
                    or ConnectionMessageTypes.ConversationStop
                    or ConnectionMessageTypes.GoalAdd
                    or ConnectionMessageTypes.GoalUpdate
                    or ConnectionMessageTypes.GoalDelete
                    or ConnectionMessageTypes.GoalMove
                    or ConnectionMessageTypes.GoalSnapshot
                    or ConnectionMessageTypes.ProviderShare
                    or ConnectionMessageTypes.ProviderShareResult
                    or ConnectionMessageTypes.InboxAlert
                    or ConnectionMessageTypes.GetTree
                    or ConnectionMessageTypes.TreeResponse
                    or ConnectionMessageTypes.GetConversation
                    or ConnectionMessageTypes.ConversationResponse
                    or ConnectionMessageTypes.RememberSearch
                    or ConnectionMessageTypes.RememberSearchResponse
                    or ConnectionMessageTypes.RememberGet
                    or ConnectionMessageTypes.RememberGetResponse
                    or ConnectionMessageTypes.ToolInvoke
                    or ConnectionMessageTypes.ToolInvokeResponse)
                {
                    await RouteEnvelopeAsync(envelope, cancellationToken);
                }
                else if (DirectorProtocol.IsDirectorMessage(envelope.Type))
                {
                    await RouteDirectorEnvelopeAsync(envelope, cancellationToken);
                }
                else if (FileTransferMessageTypes.IsFileTransferMessage(envelope.Type))
                {
                    await RouteFileTransferAsync(envelope, null, cancellationToken);
                }
                else if (envelope.Type == ConnectionMessageTypes.ScreenViewRequest)
                {
                    await HandleScreenViewRequestAsync(socket, envelope, cancellationToken);
                }
                else if (envelope.Type == ConnectionMessageTypes.ScreenViewStop)
                {
                    await HandleScreenViewStopAsync(envelope, cancellationToken);
                }
                else if (envelope.Type == ConnectionMessageTypes.ScreenViewInput)
                {
                    await HandleScreenViewInputAsync(envelope, cancellationToken);
                }
                else if (envelope.Type == ConnectionMessageTypes.ScreenViewAccept)
                {
                    // A device answering a viewer that reached it through us.
                    await ForwardScreenViewAsync(envelope, null, cancellationToken);
                }
            }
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
                // This socket's token is already cancelled when the peer has gone,
                // and the other devices still need to hear about it.
                await BroadcastTopologyAsync(CancellationToken.None);
                _connectionRuntimeStatusService.Update(ConnectionMode.Master, ConnectionRuntimeState.Listening, $"Slave '{registered.DeviceId}' disconnected.", null);
            }
        }
    }

    private async Task BroadcastTopologyAsync(CancellationToken cancellationToken)
    {
        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        var devices = new List<ConnectedDeviceInfo>
        {
            CreateDeviceInfo(masterIdentity, "master", "online")
        };

        devices.AddRange(_connections.Values
            .Select(connection => new ConnectedDeviceInfo
            {
                DeviceId = connection.DeviceId,
                DeviceName = connection.DeviceName,
                Platform = connection.Platform,
                Role = "slave",
                Status = "online",
                Capabilities = connection.Capabilities
            }));

        _deviceTopologyService.UpdateTopology(masterIdentity.DeviceId, devices);

        var payload = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.TopologySnapshot,
            masterIdentity.DeviceId,
            new TopologySnapshotBody
            {
                MasterDeviceId = masterIdentity.DeviceId,
                Devices = devices
            });

        foreach (var connection in _connections.Values.ToList())
        {
            try
            {
                await SendAsync(connection, payload, cancellationToken);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MasterServerService] Failed to broadcast topology to {connection.DeviceId}: {ex.Message}");
            }
        }

        // Also broadcast master's tree snapshot to all slaves so they can display master's projects/threads
        await BroadcastTreeSnapshotAsync(cancellationToken);
    }

    private async Task BroadcastTreeSnapshotAsync(CancellationToken cancellationToken)
    {
        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        var body = new TreeSnapshotBody
        {
            Sequence = DateTimeOffset.UtcNow.Ticks,
            Snapshot = BuildCurrentTreeSnapshot()
        };

        var payload = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.TreeSnapshot,
            masterIdentity.DeviceId,
            body);

        foreach (var connection in _connections.Values.ToList())
        {
            try
            {
                await SendAsync(connection, payload, cancellationToken);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MasterServerService] Failed to broadcast tree snapshot to {connection.DeviceId}: {ex.Message}");
            }
        }
    }

    private static RemoteTreeSnapshot BuildCurrentTreeSnapshot()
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

    private async Task RouteEnvelopeAsync(ConnectionEnvelope envelope, CancellationToken cancellationToken)
    {
        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
            string.Equals(envelope.TargetDeviceId, masterIdentity.DeviceId, StringComparison.Ordinal))
        {
            _remoteSessionService.HandleInboundEnvelope(envelope);

            if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
            {
                await BroadcastEnvelopeAsync(envelope, envelope.SourceDeviceId, cancellationToken);
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(envelope.TargetDeviceId) && _connections.TryGetValue(envelope.TargetDeviceId, out var target))
        {
            await SendAsync(target, System.Text.Json.JsonSerializer.Serialize(envelope), cancellationToken);
        }
    }

    /// <summary>
    /// Routes a director message: to the local host when it is for us, to the named
    /// device when it is not. Unlike the session traffic above, an unaddressed director
    /// message is never broadcast - it belongs to exactly one conversation.
    /// </summary>
    private async Task RouteDirectorEnvelopeAsync(ConnectionEnvelope envelope, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"MasterServerService.RouteDirectorEnvelopeAsync: Entry - type={envelope?.Type}, target={envelope?.TargetDeviceId ?? "(master)"}");

        if (envelope == null)
        {
            AutomatonDebug.LogError("MasterServerService.RouteDirectorEnvelopeAsync: envelope is null");
            return;
        }

        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
            string.Equals(envelope.TargetDeviceId, masterIdentity.DeviceId, StringComparison.Ordinal))
        {
            var handler = DirectorMessageReceived;
            if (handler == null)
            {
                AutomatonDebug.LogWarning($"MasterServerService.RouteDirectorEnvelopeAsync: no Director host on this device, dropping {envelope.Type}");
                await SendDirectorUnavailableAsync(envelope, cancellationToken);
                return;
            }

            handler.Invoke(envelope, null);
            AutomatonDebug.Log("MasterServerService.RouteDirectorEnvelopeAsync: Exiting - handled locally");
            return;
        }

        if (!_connections.TryGetValue(envelope.TargetDeviceId, out var target))
        {
            AutomatonDebug.LogWarning($"MasterServerService.RouteDirectorEnvelopeAsync: target {envelope.TargetDeviceId} is not connected");
            await SendDirectorUnavailableAsync(envelope, cancellationToken);
            return;
        }

        await SendAsync(target, System.Text.Json.JsonSerializer.Serialize(envelope), cancellationToken);
        AutomatonDebug.Log("MasterServerService.RouteDirectorEnvelopeAsync: Exiting - forwarded");
    }

    /// <summary>
    /// A file transfer, to this device or through it. One method for both text and binary
    /// because the routing decision is identical and the payload is simply carried along.
    ///
    /// Unlike a Director message, an undeliverable one is not answered with an
    /// "unavailable" reply: the sender is already waiting on its own timeout, and a device
    /// that is not listening for files must not look like one that refused them.
    /// </summary>
    private async Task RouteFileTransferAsync(ConnectionEnvelope envelope, byte[]? payload, CancellationToken cancellationToken)
    {
        if (envelope == null)
        {
            AutomatonDebug.LogError("MasterServerService.RouteFileTransferAsync: envelope is null");
            return;
        }

        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
            string.Equals(envelope.TargetDeviceId, masterIdentity.DeviceId, StringComparison.Ordinal))
        {
            var handler = FileTransferMessageReceived;
            if (handler == null)
            {
                AutomatonDebug.LogWarning($"MasterServerService.RouteFileTransferAsync: nothing on this device receives files, dropping {envelope.Type}");
                return;
            }

            handler.Invoke(envelope, payload);
            return;
        }

        if (!_connections.TryGetValue(envelope.TargetDeviceId, out var target))
        {
            AutomatonDebug.LogWarning($"MasterServerService.RouteFileTransferAsync: target {envelope.TargetDeviceId} is not connected");
            return;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(envelope);

        if (payload is { Length: > 0 })
        {
            await SendBinaryAsync(target, ConnectionBinaryFrame.Combine(json, payload), cancellationToken);
        }
        else
        {
            await SendAsync(target, json, cancellationToken);
        }
    }

    private async Task RouteDirectorBinaryAsync(ConnectionEnvelope envelope, byte[] payload, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"MasterServerService.RouteDirectorBinaryAsync: Entry - type={envelope?.Type}, target={envelope?.TargetDeviceId ?? "(master)"}, payloadBytes={payload?.Length ?? -1}");

        if (envelope == null)
        {
            AutomatonDebug.LogError("MasterServerService.RouteDirectorBinaryAsync: envelope is null");
            return;
        }

        if (payload == null || payload.Length == 0)
        {
            AutomatonDebug.LogWarning("MasterServerService.RouteDirectorBinaryAsync: Exiting - empty payload");
            return;
        }

        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
            string.Equals(envelope.TargetDeviceId, masterIdentity.DeviceId, StringComparison.Ordinal))
        {
            var handler = DirectorMessageReceived;
            if (handler == null)
            {
                AutomatonDebug.LogWarning($"MasterServerService.RouteDirectorBinaryAsync: no Director host on this device, dropping {envelope.Type}");
                await SendDirectorUnavailableAsync(envelope, cancellationToken);
                return;
            }

            handler.Invoke(envelope, payload);
            AutomatonDebug.Log("MasterServerService.RouteDirectorBinaryAsync: Exiting - handled locally");
            return;
        }

        if (!_connections.TryGetValue(envelope.TargetDeviceId, out var target))
        {
            AutomatonDebug.LogWarning($"MasterServerService.RouteDirectorBinaryAsync: target {envelope.TargetDeviceId} is not connected");
            await SendDirectorUnavailableAsync(envelope, cancellationToken);
            return;
        }

        await SendBinaryAsync(target, ConnectionBinaryFrame.Combine(System.Text.Json.JsonSerializer.Serialize(envelope), payload), cancellationToken);
        AutomatonDebug.Log("MasterServerService.RouteDirectorBinaryAsync: Exiting - forwarded");
    }

    /// <summary>
    /// Tells the sender their message went nowhere. Silence would look identical to a
    /// Director that is simply thinking, and the client would wait forever.
    /// </summary>
    private async Task SendDirectorUnavailableAsync(ConnectionEnvelope envelope, CancellationToken cancellationToken)
    {
        if (envelope == null || string.IsNullOrWhiteSpace(envelope.SourceDeviceId))
        {
            return;
        }

        if (!_connections.TryGetValue(envelope.SourceDeviceId, out var source))
        {
            return;
        }

        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        var message = string.IsNullOrWhiteSpace(envelope.TargetDeviceId)
            ? "This device is not running a Director."
            : "That device is not connected.";

        await SendAsync(
            source,
            ConnectionMessageSerializer.Serialize(
                ConnectionMessageTypes.DirectorAttached,
                masterIdentity.DeviceId,
                new DirectorAttachedBody { Accepted = false, Message = message },
                targetDeviceId: envelope.SourceDeviceId,
                replyTo: envelope.Id),
            cancellationToken);
    }

    public async Task SendMessageToDeviceAsync(string deviceId, string json)
    {
        if (_connections.TryGetValue(deviceId, out var target))
        {
            await SendAsync(target, json, CancellationToken.None);
        }
    }

    /// <summary>
    /// Sends a prebuilt binary frame to one connected device. Public so the Director
    /// host can answer a client with audio.
    /// </summary>
    public async Task SendBinaryToDeviceAsync(string deviceId, byte[] frame)
    {
        AutomatonDebug.Log($"MasterServerService.SendBinaryToDeviceAsync: Entry - deviceId={deviceId}, bytes={frame?.Length ?? -1}");

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            AutomatonDebug.LogError("MasterServerService.SendBinaryToDeviceAsync: deviceId is null or empty");
            return;
        }

        if (frame == null || frame.Length == 0)
        {
            AutomatonDebug.LogError("MasterServerService.SendBinaryToDeviceAsync: frame is null or empty");
            return;
        }

        if (!_connections.TryGetValue(deviceId, out var target))
        {
            AutomatonDebug.LogWarning($"MasterServerService.SendBinaryToDeviceAsync: Exiting - {deviceId} is not connected");
            return;
        }

        await SendBinaryAsync(target, frame, CancellationToken.None);
        AutomatonDebug.Log("MasterServerService.SendBinaryToDeviceAsync: Exiting");
    }

    public async Task BroadcastToPeersAsync(string json)
    {
        foreach (var connection in _connections.Values.ToList())
        {
            try
            {
                await SendAsync(connection, json, CancellationToken.None);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MasterServerService] BroadcastToSlaves failed for {connection.DeviceId}: {ex.Message}");
            }
        }
    }

    private void OnOutboundMessageCreated(object? sender, string json)
    {
        var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
        if (envelope == null)
        {
            return;
        }

        // Two cases handled here:
        //
        //  (1) Envelope was emitted LOCALLY (SourceDeviceId == our id). We
        //      must NOT call HandleInboundEnvelope on ourselves — we already
        //      performed whatever local action produced the emit. Doing so
        //      reruns DB writes and logs bogus "thread not found" warnings.
        //      But we DO still need to push the envelope out to peers:
        //      targeted ones go to the named slave, untargeted ones (e.g.
        //      TreeSnapshot, ConversationUpdated) fan out to all peers.
        //
        //  (2) Envelope was originally received from a peer and re-emitted
        //      locally (SourceDeviceId != our id). Fall through to the full
        //      RouteEnvelopeAsync logic, which handles both self-targeted
        //      and broadcast-to-other-peers cases.
        var localId = _deviceIdentityService.LoadOrCreate().DeviceId;
        if (string.Equals(envelope.SourceDeviceId, localId, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
            {
                if (_connections.TryGetValue(envelope.TargetDeviceId, out var target))
                {
                    _ = SendAsync(target, json, CancellationToken.None);
                }
                return;
            }

            // Untargeted local emit -> broadcast to every connected peer.
            // SourceDeviceId is the local id, which no slave connection
            // matches, so nothing is excluded.
            _ = BroadcastEnvelopeAsync(envelope, envelope.SourceDeviceId, CancellationToken.None);
            return;
        }

        _ = RouteEnvelopeAsync(envelope, CancellationToken.None);
    }

    private async Task BroadcastEnvelopeAsync(ConnectionEnvelope envelope, string? excludedDeviceId, CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(envelope);
        foreach (var connection in _connections.Values.ToList())
        {
            if (!string.IsNullOrWhiteSpace(excludedDeviceId) &&
                string.Equals(connection.DeviceId, excludedDeviceId, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                await SendAsync(connection, json, cancellationToken);
            }
            catch (Exception ex)
            {
                AutomatonDebug.LogError($"[MasterServerService] Failed to broadcast {envelope.Type} to {connection.DeviceId}: {ex.Message}");
            }
        }
    }

    private ConnectedDeviceInfo CreateDeviceInfo(DeviceIdentity identity, string role, string status)
    {
        // "director" is advertised only while something is hosting one *and* this
        // machine can actually serve it, so a remote client's picker cannot offer a
        // device that would drop its messages or accept a recording it cannot hear.
        var canServeDirector = DirectorMessageReceived != null && (DirectorServiceable?.Invoke() ?? true);
        var capabilities = canServeDirector
            ? new[] { "topology", DirectorProtocol.Capability }
            : ["topology"];

        return new ConnectedDeviceInfo
        {
            DeviceId = identity.DeviceId,
            DeviceName = identity.DeviceName,
            Platform = identity.Platform.ToString().ToLowerInvariant(),
            Role = role,
            Status = status,
            Capabilities = capabilities
        };
    }

    private static async Task SendErrorAsync(WebSocket socket, string message, CancellationToken cancellationToken)
    {
        await SendAsync(socket,
            ConnectionMessageSerializer.Serialize(ConnectionMessageTypes.Error, "master", new ErrorBody { Message = message }),
            cancellationToken);
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, message, cancellationToken);
    }

    private async Task HandleScreenViewRequestAsync(WebSocket socket, ConnectionEnvelope envelope, CancellationToken cancellationToken)
    {
        var request = ConnectionMessageSerializer.DeserializeBody<ScreenViewRequestBody>(envelope);
        if (request == null)
        {
            AutomatonDebug.LogError("[MasterServerService] ScreenViewRequest: null body");
            return;
        }

        // A request to view another device's screen is that device's to answer. It used to be
        // answered here whoever it was for: on 8 Oct 2026 WORKSTATION asked for SECONDARY's screen,
        // this master (a Linux box that cannot capture) accepted on SECONDARY's behalf, SECONDARY never
        // heard of it, and the viewer sat on "Connecting to remote screen..." for good.
        if (IsForAnotherDevice(envelope))
        {
            await ForwardScreenViewAsync(envelope, null, cancellationToken);
            return;
        }

        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        var sourceDeviceId = envelope.SourceDeviceId;

        lock (_screenViewStateLock)
        {
            _activeScreenViewDeviceId = sourceDeviceId;
        }

        _screenViewService.StartCapture(request.Width, request.Height, request.CompressQuality);

        var acceptBody = new ScreenViewAcceptBody
        {
            Width = request.Width,
            Height = request.Height,
            PixelFormat = "RGB32"
        };

        var responseJson = ConnectionMessageSerializer.Serialize(
            ConnectionMessageTypes.ScreenViewAccept,
            masterIdentity.DeviceId,
            acceptBody,
            targetDeviceId: sourceDeviceId,
            replyTo: envelope.Id);

        if (!string.IsNullOrWhiteSpace(sourceDeviceId) && _connections.TryGetValue(sourceDeviceId, out var sourceConnection))
        {
            await SendAsync(sourceConnection, responseJson, cancellationToken);
            AutomatonDebug.Log($"[MasterServerService] ScreenViewAccept sent to {sourceDeviceId} via guarded send");
            return;
        }

        AutomatonDebug.LogWarning($"[MasterServerService] ScreenViewAccept: no registered connection for {sourceDeviceId}, falling back to raw socket send");
        await SendAsync(socket, responseJson, cancellationToken);
    }

    private async Task HandleScreenViewStopAsync(ConnectionEnvelope envelope, CancellationToken cancellationToken)
    {
        // Someone else's viewing session ending must not end one of this device's own.
        if (IsForAnotherDevice(envelope))
        {
            await ForwardScreenViewAsync(envelope, null, cancellationToken);
            return;
        }

        lock (_screenViewStateLock)
        {
            _activeScreenViewDeviceId = null;
        }

        _screenViewService.StopCapture();
        AutomatonDebug.Log("[MasterServerService] ScreenViewStop processed");
    }

    /// <summary>Whether a message names a device other than this one as its destination.</summary>
    private bool IsForAnotherDevice(ConnectionEnvelope? envelope)
    {
        if (envelope == null || string.IsNullOrWhiteSpace(envelope.TargetDeviceId))
        {
            return false;
        }

        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        return !string.Equals(envelope.TargetDeviceId, masterIdentity.DeviceId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Passes a screen-view message between two devices that both connect through this one:
    /// the request, the accept, the stop, and each frame with its picture.
    /// </summary>
    private async Task ForwardScreenViewAsync(ConnectionEnvelope envelope, byte[]? payload, CancellationToken cancellationToken)
    {
        if (envelope == null)
        {
            AutomatonDebug.LogError("[MasterServerService] ForwardScreenViewAsync: envelope is null");
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.TargetDeviceId) || !_connections.TryGetValue(envelope.TargetDeviceId, out var target))
        {
            AutomatonDebug.LogWarning($"[MasterServerService] ForwardScreenViewAsync: {envelope.Type} from {envelope.SourceDeviceId} dropped - target {envelope.TargetDeviceId ?? "(none)"} is not connected");
            return;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(envelope);
        if (payload is { Length: > 0 })
        {
            await SendBinaryAsync(target, ConnectionBinaryFrame.Combine(json, payload), cancellationToken);
        }
        else
        {
            await SendAsync(target, json, cancellationToken);
        }

        // Frames arrive many times a second; the rest are worth a line each.
        if (envelope.Type != ConnectionMessageTypes.ScreenViewFrame)
        {
            AutomatonDebug.Log($"[MasterServerService] ForwardScreenViewAsync: {envelope.Type} forwarded {envelope.SourceDeviceId} -> {envelope.TargetDeviceId}");
        }
    }

    private async Task HandleScreenViewInputAsync(ConnectionEnvelope envelope, CancellationToken cancellationToken)
    {
        var masterIdentity = _deviceIdentityService.LoadOrCreate();
        if (string.Equals(envelope.TargetDeviceId, masterIdentity.DeviceId, StringComparison.Ordinal))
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

            return;
        }

        await RouteEnvelopeAsync(envelope, cancellationToken);
    }

    private static async Task SendAsync(WebSocket socket, string json, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[WebSocket SEND] Entry (raw socket): jsonLength={json?.Length ?? -1}");
        if (socket == null)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND] socket is null, skipping send");
            return;
        }

        if (string.IsNullOrEmpty(json))
        {
            AutomatonDebug.LogWarning("[WebSocket SEND] json is null/empty, skipping send");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        var dataPreview = json.Length > 200 ? json[..200] + "...[truncated]" : json;
        AutomatonDebug.Log($"[WebSocket SEND] bytes={bytes.Length}, preview={dataPreview}");
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
            AutomatonDebug.Log($"[WebSocket SEND] Completed successfully, bytesSent={bytes.Length}");
        }
        catch (OperationCanceledException ex)
        {
            AutomatonDebug.LogWarning($"[WebSocket SEND] Cancelled: {ex.Message}");
            throw;
        }
        catch (TimeoutException ex)
        {
            AutomatonDebug.LogWarning($"[WebSocket SEND] Timeout: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"[WebSocket SEND] Error: {ex.Message}");
            throw;
        }
        finally
        {
            AutomatonDebug.Log("[WebSocket SEND] Exit (raw socket)");
        }
    }

    private static async Task SendAsync(AuthenticatedSocket connection, string json, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[WebSocket SEND] Entry (guarded): deviceId={connection?.DeviceId ?? "<null>"} jsonLength={json?.Length ?? -1}");
        if (connection == null)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND] connection is null, skipping send");
            return;
        }

        await connection.SendLock.WaitAsync(cancellationToken);
        try
        {
            await SendAsync(connection.Socket, json, cancellationToken);
        }
        finally
        {
            connection.SendLock.Release();
            AutomatonDebug.Log($"[WebSocket SEND] Exit (guarded): deviceId={connection.DeviceId}");
        }
    }

    private static async Task SendBinaryAsync(AuthenticatedSocket connection, byte[] data, CancellationToken cancellationToken)
    {
        AutomatonDebug.Log($"[WebSocket SEND BIN] Entry (guarded): deviceId={connection?.DeviceId ?? "<null>"} dataLength={data?.Length ?? -1}");
        if (connection == null)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND BIN] connection is null, skipping send");
            return;
        }

        if (data == null || data.Length == 0)
        {
            AutomatonDebug.LogWarning("[WebSocket SEND BIN] data is null/empty, skipping send");
            return;
        }

        await connection.SendLock.WaitAsync(cancellationToken);
        try
        {
            await connection.Socket.SendAsync(data, WebSocketMessageType.Binary, true, cancellationToken);
            AutomatonDebug.Log($"[WebSocket SEND BIN] Completed: deviceId={connection.DeviceId} bytesSent={data.Length}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"[WebSocket SEND BIN] Error for {connection.DeviceId}: {ex.Message}");
            throw;
        }
        finally
        {
            connection.SendLock.Release();
            AutomatonDebug.Log($"[WebSocket SEND BIN] Exit (guarded): deviceId={connection.DeviceId}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _remoteSessionService.OutboundMessageCreated -= OnOutboundMessageCreated;
        _screenViewService.FrameReady -= OnScreenFrameReady;
        await StopAsync();
    }

    private void OnScreenFrameReady(object? sender, ScreenFrameReadyEventArgs e)
    {
        string? targetDeviceId;
        lock (_screenViewStateLock)
        {
            targetDeviceId = _activeScreenViewDeviceId;
        }

        if (string.IsNullOrWhiteSpace(targetDeviceId) ||
            !_connections.TryGetValue(targetDeviceId, out var target) ||
            target.Socket.State != WebSocketState.Open)
        {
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
            targetDeviceId: targetDeviceId);

        _ = SendBinaryAsync(target, ConnectionBinaryFrame.Combine(frameJson, e.JpegData), CancellationToken.None);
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
        public string? SourceDeviceId { get; init; }
    }

    private async Task<ReceiveResult?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();

        AutomatonDebug.Log("[WebSocket RECEIVE] Starting receive...");
        try
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                AutomatonDebug.Log("[WebSocket RECEIVE] Connection closed by remote");
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                stream.Write(buffer, 0, result.Count);
                while (!result.EndOfMessage)
                {
                    result = await socket.ReceiveAsync(buffer, cancellationToken);
                    stream.Write(buffer, 0, result.Count);
                }

                var data = stream.ToArray();
                AutomatonDebug.Log($"[WebSocket RECEIVE] Binary message, bytes={data.Length}");
                var jsonLength = FindJsonLength(data);
                if (jsonLength > 0 && jsonLength < data.Length)
                {
                    var json = Encoding.UTF8.GetString(data, 0, jsonLength);
                    var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
                    var jpegData = new byte[data.Length - jsonLength];
                    Buffer.BlockCopy(data, jsonLength, jpegData, 0, jpegData.Length);
                    AutomatonDebug.Log($"[WebSocket RECEIVE] Binary parsed - JSON={jsonLength} bytes, JPEG={jpegData.Length} bytes");
                    return new ReceiveResult
                    {
                        Envelope = envelope,
                        BinaryData = jpegData,
                        IsBinary = true,
                        SourceDeviceId = envelope?.SourceDeviceId
                    };
                }

                AutomatonDebug.LogError($"[WebSocket RECEIVE] Binary data format issue, jsonLength={jsonLength}, dataLength={data.Length}");
                return null;
            }

            stream.Write(buffer, 0, result.Count);
            while (!result.EndOfMessage)
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken);
                stream.Write(buffer, 0, result.Count);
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

    private async Task HandleScreenViewFrameBinaryAsync(byte[] jpegData, string? sourceDeviceId, CancellationToken cancellationToken)
    {
        if (jpegData == null || jpegData.Length == 0)
        {
            AutomatonDebug.LogError("[MasterServerService] HandleScreenViewFrameBinaryAsync: jpegData is null or empty");
            return;
        }

        AutomatonDebug.Log($"[MasterServerService] HandleScreenViewFrameBinaryAsync: received {jpegData.Length} bytes from {sourceDeviceId}");

        var args = new ScreenFrameReceivedEventArgs
        {
            JpegData = jpegData,
            SourceDeviceId = sourceDeviceId ?? string.Empty,
            TimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        ScreenFrameReceived?.Invoke(this, args);
    }
}
