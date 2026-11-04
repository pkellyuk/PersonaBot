using Automaton.Core.Models;
using Automaton.Core.Interfaces;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    /// <summary>Complete only the RPC refused before transmission, without disconnecting its peer.</summary>
    public void NotifyRequestNotSent(ConnectionEnvelope envelope)
    {
        const string message = "The client policy refused this destination or message type; no request was sent.";
        Action? complete = null;
        lock (_lock)
        {
            var id = envelope.Id;
            var peer = envelope.TargetDeviceId;
            if (envelope.Type == ConnectionMessageTypes.SessionInput && _pendingQueries.TryGetValue(id, out var query) && query.RemoteDeviceId == peer)
            { _pendingQueries.Remove(id); CloseQueryResponse(query); complete = () => query.Completion.TrySetResult(new() { Success = false, Output = message }); }
            else if (envelope.Type == ConnectionMessageTypes.RememberSearch && _pendingRememberSearches.TryGetValue(id, out var search) && search.Peer == peer)
            { _pendingRememberSearches.Remove(id); CloseRpcReply(search.ResponseLease); complete = () => search.Completion.TrySetException(new IOException(message)); }
            else if (envelope.Type == ConnectionMessageTypes.RememberGet && _pendingRememberGets.TryGetValue(id, out var get) && get.Peer == peer)
            { _pendingRememberGets.Remove(id); CloseRpcReply(get.ResponseLease); complete = () => get.Completion.TrySetException(new IOException(message)); }
            else if (envelope.Type == ConnectionMessageTypes.ToolInvoke && _pendingToolInvokes.TryGetValue(id, out var tool) && tool.Peer == peer)
            { _pendingToolInvokes.Remove(id); CloseRpcReply(tool.ResponseLease); complete = () => tool.Completion.TrySetResult(new() { Error = message }); }
        }
        complete?.Invoke();
    }

    /// <summary>Fail affected RPCs and cancel requests owned by a disconnected source. Null means the entire relay transport was lost.</summary>
    public void NotifyTransportDisconnected(string? peer, string reason)
    {
        if (peer == null) Volatile.Write(ref _trustedQueryRouter, null);
        _workHost?.CancelRemoteRequests(peer);
        if (reason.Length > 2048) reason = reason[..2048];
        var message = $"Remote transport disconnected: {reason} Started work may have an unknown outcome; it was not replayed.";
        var completions = new List<Action>(); var cancellations = new List<CancellationTokenSource>();
        bool Matches(string source) => peer == null || source == peer;
        lock (_lock)
        {
            foreach (var pair in _pendingQueries.Where(pair => Matches(pair.Value.RemoteDeviceId)).ToArray())
            { _pendingQueries.Remove(pair.Key); var pending = pair.Value; CloseQueryResponse(pending); completions.Add(() => pending.Completion.TrySetResult(new() { Success = false, Output = message })); }
            foreach (var pair in _pendingRememberSearches.Where(pair => Matches(pair.Value.Peer)).ToArray())
            { _pendingRememberSearches.Remove(pair.Key); var pending = pair.Value; CloseRpcReply(pending.ResponseLease); completions.Add(() => pending.Completion.TrySetException(new IOException(message))); }
            foreach (var pair in _pendingRememberGets.Where(pair => Matches(pair.Value.Peer)).ToArray())
            { _pendingRememberGets.Remove(pair.Key); var pending = pair.Value; CloseRpcReply(pending.ResponseLease); completions.Add(() => pending.Completion.TrySetException(new IOException(message))); }
            foreach (var pair in _pendingToolInvokes.Where(pair => Matches(pair.Value.Peer)).ToArray())
            { _pendingToolInvokes.Remove(pair.Key); var pending = pair.Value; CloseRpcReply(pending.ResponseLease); completions.Add(() => pending.Completion.TrySetResult(new() { Error = message })); }
            foreach (var pair in _pendingPermissionResponses.Where(pair => Matches(pair.Value.Peer)).ToArray())
            { _pendingPermissionResponses.Remove(pair.Key); var pending = pair.Value; completions.Add(() => pending.Completion.TrySetResult(false)); }
            foreach (var pair in _pendingQuestionResponses.Where(pair => Matches(pair.Value.Peer)).ToArray())
            { _pendingQuestionResponses.Remove(pair.Key); var pending = pair.Value; completions.Add(() => pending.Completion.TrySetResult(QuestionResponse.Unanswered())); }
            cancellations.AddRange(_activeSessionInputCancellations.Values.Where(active => Matches(active.Peer)).Select(active => active.Cancellation));
            cancellations.AddRange(_activeMemoryPages.Where(pair => peer == null || pair.Key.Peer == peer).Select(pair => pair.Value));
        }
        foreach (var cancellation in cancellations)
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException ex) { AutomatonDebug.LogWarning($"Remote disconnect cancellation callback failed: {ex.Message}"); }
        }
        foreach (var complete in completions) complete();
    }

    private void SendCancellationControl(string local, string peer, string request)
    {
        try { EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionCancel, local, new SessionCancelBody { RequestId = request }, peer, request)); }
        catch (Exception ex) { AutomatonDebug.LogWarning($"Could not deliver remote cancellation: {ex.Message}"); }
    }
}
