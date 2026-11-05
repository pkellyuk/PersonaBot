using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.Core.Services.Guests;

namespace Automaton.Desktop.Services.Guests;

/// <summary>
/// The sockets of guest pages, each locked to the one chat its invite names.
/// See GUESTS.md.
/// </summary>
/// <remarks>
/// <para>
/// Unlike the WebUI hub, which shows every browser the same thing, each guest is
/// built their own transcript: their own messages are "you", and what history they
/// may see depends on their invite. A change in a chat is sent only to the sockets
/// of that chat, and an invite never reaches anything outside its chat.
/// </para>
/// <para>
/// Every message from a guest is checked against the invite store before it acts,
/// and a revoked invite closes its sockets at once.
/// </para>
/// </remarks>
public sealed class GuestHub : IAsyncDisposable
{
    /// <summary>Longest inbound frame accepted; a message is capped at 8,000 characters, which is under this in UTF-8.</summary>
    private const int MaxInboundBytes = 64 * 1024;

    /// <summary>Transcript pushes per chat are coalesced over this interval.</summary>
    private static readonly TimeSpan TranscriptDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>Live text pushes per chat are coalesced over this interval.</summary>
    private static readonly TimeSpan LiveDelay = TimeSpan.FromMilliseconds(100);

    private readonly GuestInviteService _invites;
    private readonly GuestChatService _chats;
    private readonly ConcurrentDictionary<Guid, Connection> _connections = new();
    private readonly ConcurrentDictionary<string, byte> _transcriptPending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _livePending = new(StringComparer.Ordinal);

    public GuestHub(GuestInviteService invites, GuestChatService chats)
    {
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _chats = chats ?? throw new ArgumentNullException(nameof(chats));

        _chats.ChatChanged += OnChatChanged;
        _chats.BusyChanged += OnBusyChanged;
        _chats.LiveText += OnLiveText;
        _chats.TurnFailed += OnTurnFailed;
        _invites.InviteRevoked += OnInviteRevoked;
    }

    /// <summary>Guest pages connected now.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>
    /// Runs one guest page's socket until it closes. The invite has already been
    /// checked by the endpoint; it is checked again before anything the guest asks for.
    /// </summary>
    public async Task RunConnectionAsync(WebSocket socket, GuestInviteRecord invite, string? remoteHost, CancellationToken cancellationToken)
    {
        if (socket == null)
        {
            throw new ArgumentNullException(nameof(socket));
        }

        if (invite == null)
        {
            throw new ArgumentNullException(nameof(invite));
        }

        var connection = new Connection(socket, invite.Id, invite.StateId);
        _connections[connection.Id] = connection;
        AutomatonDebug.Log($"GuestHub: '{invite.GuestName}' (invite {invite.Id}) connected from {remoteHost} to {invite.StateId} ({_connections.Count} guest socket(s))");

        try
        {
            await connection.SendAsync(Json(new { @event = "hello", guestName = invite.GuestName, chatName = invite.ChatName }), cancellationToken);
            await SendTranscriptAsync(connection, cancellationToken);
            await SendStatusAsync(connection, cancellationToken);

            var live = _chats.CurrentLiveText(invite.StateId);
            if (!string.IsNullOrEmpty(live))
            {
                await connection.SendAsync(Json(new { @event = "live", text = live }), cancellationToken);
            }

            await PumpInboundAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The master is stopping or the request was aborted.
        }
        catch (WebSocketException ex)
        {
            AutomatonDebug.Log($"GuestHub: socket for invite {invite.Id} ended: {ex.Message}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"GuestHub: connection for invite {invite.Id} failed: {ex.Message}");
        }
        finally
        {
            _connections.TryRemove(connection.Id, out _);
            connection.Dispose();
            AutomatonDebug.Log($"GuestHub: invite {invite.Id} disconnected ({_connections.Count} guest socket(s) remain)");
        }
    }

    private async Task PumpInboundAsync(Connection connection, CancellationToken cancellationToken)
    {
        var buffer = new byte[8 * 1024];
        using var message = new MemoryStream();

        while (connection.Socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var received = await connection.Socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            if (received.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            if (message.Length + received.Count > MaxInboundBytes)
            {
                AutomatonDebug.LogWarning($"GuestHub: invite {connection.InviteId} sent a frame over {MaxInboundBytes} bytes; closing");
                await CloseAsync(connection, WebSocketCloseStatus.MessageTooBig, "Message too large.");
                return;
            }

            message.Write(buffer, 0, received.Count);
            if (!received.EndOfMessage)
            {
                continue;
            }

            var raw = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            await HandleInboundAsync(raw, connection, cancellationToken);
        }
    }

    private async Task HandleInboundAsync(string raw, Connection connection, CancellationToken cancellationToken)
    {
        string? type;
        string? text;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            type = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
            text = root.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String ? textElement.GetString() : null;
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"GuestHub: ignoring malformed frame from invite {connection.InviteId}: {ex.Message}");
            return;
        }

        // Re-read every time: the owner may have ended the invite a moment ago.
        var invite = _invites.FindById(connection.InviteId);
        if (invite == null || invite.StatusAt(_invites.Now) != GuestInviteStatus.Joined)
        {
            AutomatonDebug.Log($"GuestHub: invite {connection.InviteId} has ended; closing its socket");
            await EndAsync(connection, "This invite has ended.");
            return;
        }

        switch (type)
        {
            case "send":
            {
                var result = _chats.Send(invite, text);
                if (!result.Accepted)
                {
                    await connection.SendAsync(Json(new { @event = "error", text = result.Reason ?? "Message not sent." }), cancellationToken);
                }

                break;
            }

            case "stop":
                _chats.Stop(invite);
                break;

            case "refresh":
                await SendTranscriptAsync(connection, cancellationToken);
                await SendStatusAsync(connection, cancellationToken);
                break;

            default:
                AutomatonDebug.Log($"GuestHub: ignoring unknown frame type '{type}' from invite {connection.InviteId}");
                break;
        }
    }

    private async Task SendTranscriptAsync(Connection connection, CancellationToken cancellationToken)
    {
        var invite = _invites.FindById(connection.InviteId);
        if (invite == null)
        {
            return;
        }

        var entries = await _chats.LoadTranscriptAsync(invite);
        await connection.SendAsync(
            Json(new
            {
                @event = "transcript",
                messages = entries.Select(entry => new { id = entry.Id, who = entry.Who, name = entry.Name, text = entry.Text }),
            }),
            cancellationToken);
    }

    private async Task SendStatusAsync(Connection connection, CancellationToken cancellationToken)
    {
        await connection.SendAsync(
            Json(new
            {
                @event = "status",
                busy = _chats.IsBusy(connection.StateId),
                mine = _chats.IsGuestTurnRunning(connection.StateId, connection.InviteId),
            }),
            cancellationToken);
    }

    private void OnChatChanged(string stateId)
    {
        if (!HasConnectionsFor(stateId) || !_transcriptPending.TryAdd(stateId, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TranscriptDelay);
            _transcriptPending.TryRemove(stateId, out _);
            foreach (var connection in ConnectionsFor(stateId))
            {
                await GuardedAsync(connection, token => SendTranscriptAsync(connection, token));
            }
        });
    }

    private void OnBusyChanged(string stateId)
    {
        foreach (var connection in ConnectionsFor(stateId))
        {
            _ = GuardedAsync(connection, token => SendStatusAsync(connection, token));
        }
    }

    private void OnLiveText(string stateId, string text)
    {
        if (!HasConnectionsFor(stateId))
        {
            return;
        }

        // Only the newest text matters; a push already waiting will carry it.
        var first = !_livePending.ContainsKey(stateId);
        _livePending[stateId] = text ?? string.Empty;
        if (!first)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(LiveDelay);
            if (!_livePending.TryRemove(stateId, out var latest))
            {
                return;
            }

            var payload = Json(new { @event = "live", text = latest });
            foreach (var connection in ConnectionsFor(stateId))
            {
                await GuardedAsync(connection, token => connection.SendAsync(payload, token));
            }
        });
    }

    private void OnTurnFailed(string stateId, string message)
    {
        var payload = Json(new { @event = "error", text = message });
        foreach (var connection in ConnectionsFor(stateId))
        {
            _ = GuardedAsync(connection, token => connection.SendAsync(payload, token));
        }
    }

    private void OnInviteRevoked(object? sender, GuestInviteRecord invite)
    {
        if (invite == null)
        {
            return;
        }

        _chats.StopInvite(invite.Id);
        foreach (var connection in _connections.Values.Where(c => string.Equals(c.InviteId, invite.Id, StringComparison.Ordinal)).ToList())
        {
            AutomatonDebug.Log($"GuestHub: closing invite {invite.Id}'s socket - revoked");
            _ = EndAsync(connection, "The host has ended this invite.");
        }
    }

    private async Task EndAsync(Connection connection, string message)
    {
        try
        {
            await connection.SendAsync(Json(new { @event = "ended", text = message }), CancellationToken.None);
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"GuestHub: could not tell invite {connection.InviteId} it ended: {ex.Message}");
        }

        await CloseAsync(connection, WebSocketCloseStatus.PolicyViolation, "Invite ended.");
    }

    private async Task CloseAsync(Connection connection, WebSocketCloseStatus status, string description)
    {
        try
        {
            if (connection.Socket.State == WebSocketState.Open)
            {
                await connection.Socket.CloseOutputAsync(status, description, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"GuestHub: close for invite {connection.InviteId} failed: {ex.Message}");
        }

        _connections.TryRemove(connection.Id, out _);
    }

    /// <summary>Runs a send for one socket; a failure drops that socket and nothing else.</summary>
    private async Task GuardedAsync(Connection connection, Func<CancellationToken, Task> send)
    {
        try
        {
            await send(CancellationToken.None);
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log($"GuestHub: dropping invite {connection.InviteId}'s socket after a send failed: {ex.Message}");
            _connections.TryRemove(connection.Id, out _);
            connection.Dispose();
        }
    }

    private bool HasConnectionsFor(string stateId) =>
        !string.IsNullOrEmpty(stateId) && _connections.Values.Any(c => string.Equals(c.StateId, stateId, StringComparison.Ordinal));

    private Connection[] ConnectionsFor(string stateId) =>
        string.IsNullOrEmpty(stateId)
            ? []
            : _connections.Values.Where(c => string.Equals(c.StateId, stateId, StringComparison.Ordinal)).ToArray();

    private static string Json(object payload) => JsonSerializer.Serialize(payload);

    public async ValueTask DisposeAsync()
    {
        _chats.ChatChanged -= OnChatChanged;
        _chats.BusyChanged -= OnBusyChanged;
        _chats.LiveText -= OnLiveText;
        _chats.TurnFailed -= OnTurnFailed;
        _invites.InviteRevoked -= OnInviteRevoked;

        foreach (var connection in _connections.Values)
        {
            try
            {
                if (connection.Socket.State == WebSocketState.Open)
                {
                    await connection.Socket.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "Automaton stopping.", CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log($"GuestHub: close during dispose failed: {ex.Message}");
            }
            finally
            {
                connection.Dispose();
            }
        }

        _connections.Clear();
        AutomatonDebug.Log("GuestHub: disposed");
    }

    /// <summary>One guest page's socket. The lock serialises writes, which WebSocket requires.</summary>
    private sealed class Connection : IDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private int _disposed;

        public Connection(WebSocket socket, string inviteId, string stateId)
        {
            Socket = socket;
            InviteId = inviteId;
            StateId = stateId;
        }

        public Guid Id { get; } = Guid.NewGuid();

        public WebSocket Socket { get; }

        public string InviteId { get; }

        public string StateId { get; }

        public async Task SendAsync(string payload, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                if (Socket.State != WebSocketState.Open)
                {
                    return;
                }

                await Socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            _sendLock.Dispose();
            Socket.Dispose();
        }
    }
}
