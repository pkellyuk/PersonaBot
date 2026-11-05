using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Services;
using Automaton.UI.Surfaces;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// Holds the browsers currently watching the master and keeps them in step with
/// its conversation.
/// </summary>
/// <remarks>
/// <para>
/// Every connected browser sees the same thing, because there is only one thing
/// to see: the master's active session. So the hub does not track per-browser
/// state - on any change it rebuilds one transcript payload and writes that same
/// payload to every socket.
/// </para>
/// <para>
/// A slow or dead browser must never stall the others or the view-model, so each
/// socket owns a send lock and every failure closes only that socket.
/// </para>
/// </remarks>
public sealed class WebUiHub : IAsyncDisposable
{
    private readonly IWebUiChatBridge _bridge;
    private readonly ConcurrentDictionary<Guid, Connection> _connections = new();
    private int _subscribed;

    public WebUiHub(IWebUiChatBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    /// <summary>Number of browsers currently connected.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>
    /// Runs one browser's socket until it closes. Pushes the current transcript
    /// immediately so a browser that connects mid-conversation is not left blank,
    /// then pumps inbound messages until the socket ends.
    /// </summary>
    public async Task RunConnectionAsync(WebSocket socket, string? remoteHost, CancellationToken cancellationToken)
    {
        var connection = new Connection(socket);
        _connections[connection.Id] = connection;
        EnsureSubscribed();

        AutomatonDebug.Log($"WebUiHub: browser connected from {remoteHost} ({_connections.Count} total)");

        try
        {
            // Tree first: a browser needs something to pick before a transcript
            // means anything.
            await connection.SendAsync(_bridge.BuildTreeJson(), cancellationToken);
            await connection.SendAsync(_bridge.BuildModelsJson(), cancellationToken);
            await connection.SendAsync(_bridge.BuildEffortJson(), cancellationToken);
            await connection.SendAsync(_bridge.BuildTranscriptJson(), cancellationToken);

            // Last, so a browser joining mid-reply shows the master working
            // rather than idle. Sent after the transcript because applying one
            // resets the Shell's status line.
            await connection.SendAsync(_bridge.BuildAttachmentsJson(), cancellationToken);
            await connection.SendAsync(_bridge.BuildStatusJson(), cancellationToken);

            // A browser joining while something is waiting on consent must see
            // it, not sit in front of a conversation that has silently stopped.
            await connection.SendAsync(_bridge.BuildPermissionJson(), cancellationToken);
            await connection.SendAsync(_bridge.BuildQuestionJson(), cancellationToken);
            await PumpInboundAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Master shutting down or the request aborted; not an error.
        }
        catch (WebSocketException ex)
        {
            AutomatonDebug.Log($"WebUiHub: socket from {remoteHost} ended: {ex.Message}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WebUiHub: connection from {remoteHost} failed: {ex.Message}");
        }
        finally
        {
            _connections.TryRemove(connection.Id, out _);
            connection.Dispose();
            AutomatonDebug.Log($"WebUiHub: browser from {remoteHost} disconnected ({_connections.Count} remain)");
        }
    }

    private async Task PumpInboundAsync(Connection connection, CancellationToken cancellationToken)
    {
        // The Shell's messages are small JSON objects; anything larger is not
        // something it sent, so a modest ceiling is a free sanity check.
        var buffer = new byte[8 * 1024];

        while (connection.Socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var received = await connection.Socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            if (received.MessageType != WebSocketMessageType.Text || received.Count == 0)
            {
                continue;
            }

            if (!received.EndOfMessage)
            {
                AutomatonDebug.LogWarning("WebUiHub: dropping oversized inbound frame");
                await DrainAsync(connection.Socket, buffer, cancellationToken);
                continue;
            }

            await HandleInboundAsync(Encoding.UTF8.GetString(buffer, 0, received.Count), connection, cancellationToken);
        }
    }

    private static async Task DrainAsync(WebSocket socket, byte[] buffer, CancellationToken cancellationToken)
    {
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
        }
        while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
    }

    private async Task HandleInboundAsync(string raw, Connection connection, CancellationToken cancellationToken)
    {
        string? type;
        string? text;
        string? key;
        List<string> options = [];

        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
            text = root.TryGetProperty("text", out var textElement) ? textElement.GetString() : null;
            key = root.TryGetProperty("key", out var keyElement) ? keyElement.GetString() : null;

            // Only questions send this: the option labels a person picked.
            if (root.TryGetProperty("options", out var optionsElement)
                && optionsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var option in optionsElement.EnumerateArray())
                {
                    var label = option.ValueKind == JsonValueKind.String ? option.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(label))
                    {
                        options.Add(label);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"WebUiHub: ignoring malformed inbound frame: {ex.Message}");
            return;
        }

        switch (type)
        {
            case "sendMessage":
            {
                var result = await _bridge.SendAsync(text ?? string.Empty);
                if (!result.Accepted)
                {
                    // Tell the browser why. A message that vanishes with no word
                    // is indistinguishable from a broken feature.
                    await connection.SendAsync(
                        JsonSerializer.Serialize(new
                        {
                            @event = "GenerationStatus",
                            isBusy = false,
                            statusText = result.Reason ?? "Message not sent.",
                        }),
                        cancellationToken);
                }

                break;
            }

            case "stopGeneration":
                _bridge.Stop();
                break;

            case "selectNode":
                await _bridge.SelectNodeAsync(key ?? string.Empty);
                break;

            case "openConversation":
                // From a search hit or a calendar task: "key" is a persistence
                // state id, not a tree selection key.
                await _bridge.OpenConversationAsync(key ?? string.Empty);
                break;

            case "selectModel":
                await _bridge.SelectModelAsync(key ?? string.Empty);
                break;

            case "requestModels":
                await connection.SendAsync(_bridge.BuildModelsJson(), cancellationToken);
                break;

            case "answerPermission":
                // "text" is "allow" or "deny"; anything else is treated as deny,
                // since a prompt must never be granted by a malformed frame.
                await _bridge.RespondToPermissionAsync(
                    string.Equals(text, "allow", StringComparison.Ordinal));
                break;

            case "answerQuestion":
                // "text" is anything typed, "options" the labels picked. The
                // bridge drops labels the question never offered.
                await _bridge.AnswerQuestionAsync(options, text ?? string.Empty);
                break;

            case "requestQuestion":
                await connection.SendAsync(_bridge.BuildQuestionJson(), cancellationToken);
                break;

            case "requestPermission":
                await connection.SendAsync(_bridge.BuildPermissionJson(), cancellationToken);
                break;

            case "cycleEffort":
                await _bridge.CycleEffortAsync();
                break;

            case "requestEffort":
                await connection.SendAsync(_bridge.BuildEffortJson(), cancellationToken);
                break;

            case "requestStatus":
                await connection.SendAsync(_bridge.BuildStatusJson(), cancellationToken);
                break;

            case "requestAttachments":
                await connection.SendAsync(_bridge.BuildAttachmentsJson(), cancellationToken);
                break;

            case "removeAttachment":
                await _bridge.RemoveAttachmentAsync(key ?? string.Empty);
                break;

            case "clearAttachments":
                await _bridge.ClearAttachmentsAsync();
                break;

            case "describeNode":
            {
                // Answers the right-click: the browser builds its menu from what
                // the master says applies, so it never offers an action that
                // would simply fail.
                var actions = _bridge.DescribeNodeActions(key ?? string.Empty);
                await connection.SendAsync(
                    JsonSerializer.Serialize(new
                    {
                        @event = "NodeActions",
                        key,
                        label = actions.Label,
                        canCreateChat = actions.CanCreateChat,
                        canRename = actions.CanRename,
                        canDelete = actions.CanDelete,
                        canInviteGuest = actions.CanInviteGuest,
                        messageCount = actions.MessageCount,
                    }),
                    cancellationToken);
                break;
            }

            case "createChat":
                await ReportActionAsync(connection, await _bridge.CreateChatAsync(key ?? string.Empty), cancellationToken);
                break;

            case "renameChat":
                await ReportActionAsync(connection, await _bridge.RenameChatAsync(key ?? string.Empty, text ?? string.Empty), cancellationToken);
                break;

            case "deleteChat":
                await ReportActionAsync(connection, await _bridge.DeleteChatAsync(key ?? string.Empty), cancellationToken);
                break;

            case "inviteGuest":
            {
                // GUESTS.md. "key" is the chat's tree key, "text" the guest's name, and
                // "options" carries "history" when they may see the chat so far.
                var showHistory = options.Contains("history", StringComparer.Ordinal);
                var invite = await _bridge.InviteGuestAsync(key ?? string.Empty, text ?? string.Empty, showHistory);
                await connection.SendAsync(
                    JsonSerializer.Serialize(new
                    {
                        @event = "GuestInvite",
                        key,
                        ok = invite.Ok,
                        link = invite.Link,
                        error = invite.Error,
                        warning = invite.Warning,
                    }),
                    cancellationToken);
                await SendGuestInvitesAsync(connection, key ?? string.Empty, cancellationToken);
                break;
            }

            case "listGuests":
                await SendGuestInvitesAsync(connection, key ?? string.Empty, cancellationToken);
                break;

            case "endGuest":
            {
                // "text" is the invite id; "key" the chat, so its list can be re-sent.
                var ended = await _bridge.EndGuestInviteAsync(text ?? string.Empty);
                if (!ended.Ok)
                {
                    await ReportActionAsync(connection, ended, cancellationToken);
                }

                await SendGuestInvitesAsync(connection, key ?? string.Empty, cancellationToken);
                break;
            }

            case "describeClear":
            {
                // The browser asks what a Clear would destroy so it can name the
                // chat in its own confirmation, rather than the desktop raising
                // a prompt nobody is standing in front of.
                var target = _bridge.DescribeClearTarget();
                await connection.SendAsync(
                    JsonSerializer.Serialize(new
                    {
                        @event = "ClearTarget",
                        canClear = target.CanClear,
                        chatName = target.ChatName,
                        messageCount = target.MessageCount,
                    }),
                    cancellationToken);
                break;
            }

            case "clearChat":
                await _bridge.ClearChatAsync();
                break;

            case "requestTree":
                await connection.SendAsync(_bridge.BuildTreeJson(), cancellationToken);
                break;

            case "requestTranscript":
                // The Shell's Reset button. Rather than let a browser blank
                // itself out of step with the master, re-sync it from the truth.
                await connection.SendAsync(_bridge.BuildTranscriptJson(), cancellationToken);
                break;

            default:
                AutomatonDebug.Log($"WebUiHub: ignoring unknown inbound type '{type}'");
                break;
        }
    }

    /// <summary>The invites into one chat, for the browser's guest dialog.</summary>
    private async Task SendGuestInvitesAsync(Connection connection, string key, CancellationToken cancellationToken)
    {
        var rows = _bridge.ListGuestInvites(key);
        await connection.SendAsync(
            JsonSerializer.Serialize(new
            {
                @event = "GuestInvites",
                key,
                invites = rows.Select(row => new { id = row.Id, name = row.GuestName, status = row.Status, detail = row.Detail, canEnd = row.CanEnd }),
            }),
            cancellationToken);
    }

    /// <summary>
    /// Subscribes to the bridge on the first connection and stays subscribed.
    /// The notification is already debounced upstream, and unsubscribing on the
    /// last disconnect would race a browser reconnecting.
    /// </summary>
    private void EnsureSubscribed()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            _bridge.TranscriptChanged += OnTranscriptChanged;
            _bridge.TreeChanged += OnTreeChanged;
            _bridge.ModelsChanged += OnModelsChanged;
            _bridge.StatusChanged += OnStatusChanged;
            _bridge.AttachmentsChanged += OnAttachmentsChanged;
            _bridge.EffortChanged += OnEffortChanged;
            _bridge.PermissionChanged += OnPermissionChanged;
            _bridge.QuestionChanged += OnQuestionChanged;
        }
    }

    private void OnTranscriptChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildTranscriptJson, "transcript");

    private void OnTreeChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildTreeJson, "tree");

    private void OnModelsChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildModelsJson, "models");

    private void OnStatusChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildStatusJson, "status");

    /// <summary>
    /// Tells the browser when an action did not work. Success needs no message:
    /// the tree refresh that follows is the confirmation.
    /// </summary>
    private static async Task ReportActionAsync(
        Connection connection,
        WebUiActionResult result,
        CancellationToken cancellationToken)
    {
        if (result.Ok)
        {
            return;
        }

        await connection.SendAsync(
            JsonSerializer.Serialize(new
            {
                @event = "GenerationStatus",
                isBusy = false,
                statusText = result.Error ?? "That did not work.",
            }),
            cancellationToken);
    }

    private void OnAttachmentsChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildAttachmentsJson, "attachments");

    private void OnEffortChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildEffortJson, "effort");

    private void OnPermissionChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildPermissionJson, "permission");

    private void OnQuestionChanged(object? sender, EventArgs e) =>
        Broadcast(_bridge.BuildQuestionJson, "question");

    /// <summary>
    /// Stages an uploaded file and tells every browser, so a second one watching
    /// the same master sees what was attached.
    /// </summary>
    public async Task<WebUiAttachResult> AttachAsync(string fileName, byte[] bytes) =>
        await _bridge.AttachAsync(fileName, bytes);

    /// <summary>The bytes behind a transcript image, for the image endpoint.</summary>
    public async Task<WebUiImage?> GetImageAsync(string id) =>
        await _bridge.GetTranscriptImageAsync(id);

    /// <summary>The file behind a transcript song, for the audio endpoint.</summary>
    public async Task<string?> GetSongPathAsync(string name) =>
        await _bridge.GetTranscriptSongPathAsync(name);

    /// <summary>The file behind a transcript image generate_image made, for the generated endpoint.</summary>
    public async Task<string?> GetGeneratedPathAsync(string name) =>
        await _bridge.GetTranscriptGeneratedPathAsync(name);

    /// <summary>
    /// Builds one payload and writes it to every browser - they all watch the
    /// same master, so there is nothing per-connection to compute.
    /// </summary>
    private void Broadcast(Func<string> build, string what)
    {
        if (_connections.IsEmpty)
        {
            return;
        }

        string payload;
        try
        {
            payload = build();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"WebUiHub: could not build {what}: {ex.Message}");
            return;
        }

        foreach (var connection in _connections.Values)
        {
            _ = BroadcastToAsync(connection, payload);
        }
    }

    private async Task BroadcastToAsync(Connection connection, string payload)
    {
        try
        {
            await connection.SendAsync(payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // One browser going away is routine; close it and leave the rest alone.
            AutomatonDebug.Log($"WebUiHub: dropping connection after send failure: {ex.Message}");
            _connections.TryRemove(connection.Id, out _);
            connection.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 1)
        {
            _bridge.TranscriptChanged -= OnTranscriptChanged;
            _bridge.TreeChanged -= OnTreeChanged;
            _bridge.ModelsChanged -= OnModelsChanged;
            _bridge.StatusChanged -= OnStatusChanged;
            _bridge.AttachmentsChanged -= OnAttachmentsChanged;
            _bridge.EffortChanged -= OnEffortChanged;
            _bridge.PermissionChanged -= OnPermissionChanged;
            _bridge.QuestionChanged -= OnQuestionChanged;
        }

        foreach (var connection in _connections.Values)
        {
            try
            {
                if (connection.Socket.State == WebSocketState.Open)
                {
                    await connection.Socket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "Master stopping.",
                        CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log($"WebUiHub: close during dispose failed: {ex.Message}");
            }
            finally
            {
                connection.Dispose();
            }
        }

        _connections.Clear();
    }

    /// <summary>
    /// One browser's socket. The lock serialises writes: WebSocket forbids
    /// concurrent sends, and the immediate push on connect can otherwise overlap
    /// a broadcast.
    /// </summary>
    private sealed class Connection : IDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public Connection(WebSocket socket)
        {
            Socket = socket;
        }

        public Guid Id { get; } = Guid.NewGuid();

        public WebSocket Socket { get; }

        public async Task SendAsync(string payload, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                if (Socket.State != WebSocketState.Open)
                {
                    return;
                }

                await Socket.SendAsync(
                    Encoding.UTF8.GetBytes(payload),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Dispose()
        {
            _sendLock.Dispose();
            Socket.Dispose();
        }
    }
}
