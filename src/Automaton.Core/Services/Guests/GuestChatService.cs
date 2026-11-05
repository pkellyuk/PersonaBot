using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;

namespace Automaton.Core.Services.Guests;

/// <summary>
/// Runs guests' turns and tells guest pages what is happening in their chats.
/// See GUESTS.md.
/// </summary>
/// <remarks>
/// <para>
/// A guest's turn runs the way a scheduled run does: straight through the
/// conversation runner by chat id, never through the desktop window, so a guest is
/// unaffected by whichever chat the owner happens to be looking at. Like a scheduled
/// run it announces itself on <see cref="SystemEvents"/>, so the desktop and the
/// WebUI show the chat busy while the guest's turn works in it, and the save events
/// the runner raises bring the owner's view up to date.
/// </para>
/// <para>
/// One turn per chat at a time. A chat that is busy - the owner's turn, a scheduled
/// run or another guest's turn - refuses a guest's message with a reason rather than
/// queueing it behind work the guest cannot see.
/// </para>
/// </remarks>
public sealed class GuestChatService : IDisposable
{
    /// <summary>Longest message a guest may send.</summary>
    public const int MaxMessageLength = 8000;

    private readonly GuestInviteService _invites;
    private readonly Func<IRemoteConversationService?> _runner;
    private readonly Func<string, Task<IReadOnlyList<Message>?>> _loadMessages;
    private readonly object _sync = new();
    private readonly Dictionary<string, RunningTurn> _ownTurns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _busyElsewhere = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    /// <summary>A chat's saved messages changed; its guests should re-read their transcript.</summary>
    public event Action<string>? ChatChanged;

    /// <summary>A chat became busy or idle.</summary>
    public event Action<string>? BusyChanged;

    /// <summary>The reply being written in a chat, in full so far: (stateId, text).</summary>
    public event Action<string, string>? LiveText;

    /// <summary>A guest's turn ended in an error the guest should hear about: (stateId, message).</summary>
    public event Action<string, string>? TurnFailed;

    /// <param name="invites">Re-checked before each turn, so a revoked guest cannot send.</param>
    /// <param name="runner">The conversation runner, resolved per turn because the container may build it late.</param>
    /// <param name="loadMessages">Reads a chat's saved messages; the default reads <c>config.db</c>. A seam for tests.</param>
    public GuestChatService(
        GuestInviteService invites,
        Func<IRemoteConversationService?> runner,
        Func<string, Task<IReadOnlyList<Message>?>>? loadMessages = null)
    {
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _loadMessages = loadMessages ?? LoadSavedMessagesAsync;

        SystemEvents.OnConversationSavedDetailed += OnConversationSaved;
        SystemEvents.OnConversationGenerationStatusChanged += OnGenerationStatusChanged;
        SystemEvents.OnConversationStreamingUpdated += OnStreamingUpdated;
        AutomatonDebug.Log("GuestChatService: listening for chat changes");
    }

    /// <summary>True while anything is generating in <paramref name="stateId"/>.</summary>
    public bool IsBusy(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return false;
        }

        lock (_sync)
        {
            return _ownTurns.ContainsKey(stateId) || _busyElsewhere.Contains(stateId);
        }
    }

    /// <summary>True while this guest's own turn is running, which is when their Stop applies.</summary>
    public bool IsGuestTurnRunning(string stateId, string inviteId)
    {
        if (string.IsNullOrWhiteSpace(stateId) || string.IsNullOrWhiteSpace(inviteId))
        {
            return false;
        }

        lock (_sync)
        {
            return _ownTurns.TryGetValue(stateId, out var turn) && string.Equals(turn.InviteId, inviteId, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Starts a guest's turn. Returns as soon as the turn has started (or been refused):
    /// the reply arrives through <see cref="LiveText"/> and <see cref="ChatChanged"/>, and
    /// the guest's socket stays free for Stop meanwhile.
    /// </summary>
    public GuestSendResult Send(GuestInviteRecord invite, string? text)
    {
        if (invite == null)
        {
            throw new ArgumentNullException(nameof(invite));
        }

        AutomatonDebug.Log($"GuestChatService.Send: Entry - invite {invite.Id} ('{invite.GuestName}') in {invite.StateId}, length={text?.Length ?? 0}");
        var message = (text ?? string.Empty).Trim();
        if (message.Length == 0)
        {
            return Refuse(invite, "Nothing to send.");
        }

        if (message.Length > MaxMessageLength)
        {
            return Refuse(invite, $"That message is too long. Keep it under {MaxMessageLength:N0} characters.");
        }

        if (!_invites.IsLive(invite.Id))
        {
            return Refuse(invite, "This invite has ended.");
        }

        var runner = _runner();
        if (runner == null)
        {
            return Refuse(invite, "Chat is not available on this machine right now.");
        }

        RunningTurn turn;
        lock (_sync)
        {
            if (_disposed)
            {
                return Refuse(invite, "Automaton is shutting down.");
            }

            if (_ownTurns.ContainsKey(invite.StateId) || _busyElsewhere.Contains(invite.StateId))
            {
                return Refuse(invite, "The assistant is still answering. Send again when it has finished.");
            }

            turn = new RunningTurn(invite.Id, CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
            _ownTurns[invite.StateId] = turn;
        }

        RaiseBusyChanged(invite.StateId);
        _ = Task.Run(() => RunTurnAsync(runner, invite, message, turn));
        AutomatonDebug.Log($"GuestChatService.Send: Exit - turn started for '{invite.GuestName}' in {invite.StateId}");
        return GuestSendResult.Ok();
    }

    /// <summary>Stops the guest's own turn. A guest cannot stop anyone else's.</summary>
    /// <returns>True when a turn of theirs was running and has been told to stop.</returns>
    public bool Stop(GuestInviteRecord invite)
    {
        if (invite == null)
        {
            throw new ArgumentNullException(nameof(invite));
        }

        RunningTurn? turn;
        lock (_sync)
        {
            if (!_ownTurns.TryGetValue(invite.StateId, out turn) || !string.Equals(turn.InviteId, invite.Id, StringComparison.Ordinal))
            {
                AutomatonDebug.Log($"GuestChatService.Stop: invite {invite.Id} has no turn running in {invite.StateId}");
                return false;
            }
        }

        AutomatonDebug.Log($"GuestChatService.Stop: stopping '{invite.GuestName}'s turn in {invite.StateId}");
        try
        {
            turn.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished between the lookup and the cancel.
            return false;
        }

        return true;
    }

    /// <summary>Stops every turn the guest of <paramref name="inviteId"/> has running. Used when an invite is revoked.</summary>
    public void StopInvite(string inviteId)
    {
        if (string.IsNullOrWhiteSpace(inviteId))
        {
            return;
        }

        List<RunningTurn> stopping = [];
        lock (_sync)
        {
            foreach (var turn in _ownTurns.Values)
            {
                if (string.Equals(turn.InviteId, inviteId, StringComparison.Ordinal))
                {
                    stopping.Add(turn);
                }
            }
        }

        foreach (var turn in stopping)
        {
            AutomatonDebug.Log($"GuestChatService.StopInvite: stopping invite {inviteId}'s running turn");
            try
            {
                turn.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }

    /// <summary>What the guest of <paramref name="invite"/> is shown of their chat now.</summary>
    public async Task<IReadOnlyList<GuestTranscriptEntry>> LoadTranscriptAsync(GuestInviteRecord invite)
    {
        if (invite == null)
        {
            throw new ArgumentNullException(nameof(invite));
        }

        IReadOnlyList<Message>? messages;
        try
        {
            messages = await _loadMessages(invite.StateId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"GuestChatService.LoadTranscriptAsync: could not read {invite.StateId} for invite {invite.Id} - {ex.Message}");
            return Array.Empty<GuestTranscriptEntry>();
        }

        if (messages == null)
        {
            AutomatonDebug.LogWarning($"GuestChatService.LoadTranscriptAsync: chat {invite.StateId} for invite {invite.Id} has no saved state");
            return Array.Empty<GuestTranscriptEntry>();
        }

        return GuestTranscript.Build(messages, invite);
    }

    /// <summary>The reply being written in <paramref name="stateId"/> by a guest's turn, or null.</summary>
    public string? CurrentLiveText(string stateId)
    {
        if (string.IsNullOrWhiteSpace(stateId))
        {
            return null;
        }

        lock (_sync)
        {
            if (!_ownTurns.TryGetValue(stateId, out var turn))
            {
                return null;
            }

            lock (turn.Live)
            {
                return turn.Live.Length == 0 ? null : ConversationSearchService.StripReasoning(turn.Live.ToString());
            }
        }
    }

    private async Task RunTurnAsync(IRemoteConversationService runner, GuestInviteRecord invite, string message, RunningTurn turn)
    {
        var stateId = invite.StateId;
        AutomatonDebug.Log($"GuestChatService.RunTurnAsync: Entry - '{invite.GuestName}' in {stateId}");

        // The desktop and the WebUI learn a chat is busy from this, as they do for a
        // scheduled run; the runner does not say it for a direct call.
        SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(stateId, true, $"Answering {invite.GuestName}"));
        try
        {
            var guest = new GuestTurn(invite.Id, invite.GuestName);
            await runner.SendGuestMessageAsync(
                stateId,
                invite.ChatName,
                Environment.CurrentDirectory,
                guest,
                message,
                onTextDelta: delta => OnOwnDelta(stateId, turn, delta),
                onStreamEvent: streamEvent => SystemEvents.RaiseConversationStreamEvent(new ConversationStreamEventInfo(stateId, streamEvent)),
                cancellationToken: turn.Cancellation.Token).ConfigureAwait(false);

            AutomatonDebug.Log($"GuestChatService.RunTurnAsync: '{invite.GuestName}'s turn in {stateId} finished");
        }
        catch (OperationCanceledException) when (turn.Cancellation.IsCancellationRequested)
        {
            AutomatonDebug.Log($"GuestChatService.RunTurnAsync: '{invite.GuestName}'s turn in {stateId} was stopped");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"GuestChatService.RunTurnAsync: '{invite.GuestName}'s turn in {stateId} failed - {ex.GetType().Name}: {ex.Message}");
            RaiseTurnFailed(stateId, "Something went wrong and the assistant could not answer. Try sending again.");
        }
        finally
        {
            lock (_sync)
            {
                if (_ownTurns.TryGetValue(stateId, out var current) && ReferenceEquals(current, turn))
                {
                    _ownTurns.Remove(stateId);
                }
            }

            turn.Cancellation.Dispose();
            SystemEvents.RaiseConversationGenerationStatusChanged(new ConversationGenerationStatusEventInfo(stateId, false, "Ready"));
            RaiseBusyChanged(stateId);
            RaiseChatChanged(stateId);
            AutomatonDebug.Log($"GuestChatService.RunTurnAsync: Exit - {stateId} is free");
        }
    }

    private void OnOwnDelta(string stateId, RunningTurn turn, string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        string text;
        lock (turn.Live)
        {
            turn.Live.Append(delta);
            text = turn.Live.ToString();
        }

        // Some models stream their thinking inline; the guest sees only the reply.
        text = ConversationSearchService.StripReasoning(text);

        RaiseLiveText(stateId, text);
    }

    private void OnConversationSaved(ConversationSavedEventInfo info)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.StateId))
        {
            return;
        }

        // A saved step is now part of the transcript, so the live text that led to it
        // must not be shown on top of it as well.
        lock (_sync)
        {
            if (_ownTurns.TryGetValue(info.StateId, out var turn))
            {
                lock (turn.Live)
                {
                    turn.Live.Clear();
                }
            }
        }

        RaiseChatChanged(info.StateId);
    }

    private void OnGenerationStatusChanged(ConversationGenerationStatusEventInfo info)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.StateId))
        {
            return;
        }

        bool changed;
        lock (_sync)
        {
            // Our own announcements come back through here too; the turn table already
            // knows about those, so only other work in the chat is recorded.
            if (_ownTurns.ContainsKey(info.StateId))
            {
                return;
            }

            changed = info.IsProcessing ? _busyElsewhere.Add(info.StateId) : _busyElsewhere.Remove(info.StateId);
        }

        if (changed)
        {
            AutomatonDebug.Log($"GuestChatService.OnGenerationStatusChanged: {info.StateId} is {(info.IsProcessing ? "busy" : "free")} ({info.StatusText})");
            RaiseBusyChanged(info.StateId);
        }
    }

    private void OnStreamingUpdated(ConversationStreamingEventInfo info)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.StateId) || info.IsFinal)
        {
            return;
        }

        if (!string.Equals(info.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_sync)
        {
            // A guest's own turn is followed through its deltas, which arrive first.
            if (_ownTurns.ContainsKey(info.StateId))
            {
                return;
            }
        }

        RaiseLiveText(info.StateId, ConversationSearchService.StripReasoning(info.Content));
    }

    private GuestSendResult Refuse(GuestInviteRecord invite, string reason)
    {
        AutomatonDebug.Log($"GuestChatService.Send: Exit - refused '{invite.GuestName}' in {invite.StateId}: {reason}");
        return GuestSendResult.Rejected(reason);
    }

    private void RaiseChatChanged(string stateId) => Raise(() => ChatChanged?.Invoke(stateId), "ChatChanged");

    private void RaiseBusyChanged(string stateId) => Raise(() => BusyChanged?.Invoke(stateId), "BusyChanged");

    private void RaiseLiveText(string stateId, string text) => Raise(() => LiveText?.Invoke(stateId, text), "LiveText");

    private void RaiseTurnFailed(string stateId, string message) => Raise(() => TurnFailed?.Invoke(stateId, message), "TurnFailed");

    private static void Raise(Action raise, string what)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            // A guest page's transport fault must never reach a turn or the runner.
            AutomatonDebug.LogWarning($"GuestChatService: a {what} listener failed - {ex.Message}");
        }
    }

    private static async Task<IReadOnlyList<Message>?> LoadSavedMessagesAsync(string stateId)
    {
        var state = await new ConversationPersistenceService(stateId).LoadStateAsync().ConfigureAwait(false);
        return state?.Messages;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        SystemEvents.OnConversationSavedDetailed -= OnConversationSaved;
        SystemEvents.OnConversationGenerationStatusChanged -= OnGenerationStatusChanged;
        SystemEvents.OnConversationStreamingUpdated -= OnStreamingUpdated;
        _lifetime.Cancel();
        _lifetime.Dispose();
        AutomatonDebug.Log("GuestChatService: disposed");
    }

    private sealed class RunningTurn
    {
        public RunningTurn(string inviteId, CancellationTokenSource cancellation)
        {
            InviteId = inviteId;
            Cancellation = cancellation;
        }

        public string InviteId { get; }

        public CancellationTokenSource Cancellation { get; }

        /// <summary>The reply streamed since the last save. Locked on itself.</summary>
        public StringBuilder Live { get; } = new();
    }
}
