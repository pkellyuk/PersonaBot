using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    private sealed record PendingRpc<T>(string Peer, bool Strict, TaskCompletionSource<T> Completion)
    {
        internal QueryResponseLease? ResponseLease { get; init; }
        internal bool ReplyStarted { get; set; }
    }

    private bool IsRpcRoutingFailure(ConnectionEnvelope envelope)
    {
        if (!IsTrustedReplyRouter(envelope.SourceDeviceId) || !TryBoundedError(envelope.Body,
            envelope.Type == ConnectionMessageTypes.Error ? "message" : "error", out _)) return false;
        if (envelope.Type == ConnectionMessageTypes.Error) return true;
        bool Empty(string name) => !envelope.Body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ||
            value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0;
        bool Null(string name) => !envelope.Body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;
        return envelope.Type switch
        {
            ConnectionMessageTypes.ToolInvokeResponse => Null("resultJson"),
            ConnectionMessageTypes.RememberSearchResponse => Null("page") && Empty("hits") && Empty("conversations"),
            ConnectionMessageTypes.RememberGetResponse => Null("page") && Null("transcript") && Empty("messages") &&
                (!envelope.Body.TryGetProperty("found", out var found) || found.ValueKind == JsonValueKind.False),
            _ => false
        };
    }

    private static bool TryBoundedError(JsonElement body, string name, out string message)
    {
        message = string.Empty;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var error) || error.ValueKind != JsonValueKind.String ||
            JsonMarshal.GetRawUtf8Value(error).Length > 4096) return false;
        message = error.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(message);
    }

    private static T RpcFailure<T>(string error) where T : class => (T)(object)(typeof(T) == typeof(ToolInvokeResponseBody)
        ? (object)new ToolInvokeResponseBody { Error = error }
        : typeof(T) == typeof(RememberSearchResponseBody) ? new RememberSearchResponseBody { Error = error }
        : typeof(T) == typeof(RememberGetResponseBody) ? new RememberGetResponseBody { Error = error }
        : throw new InvalidOperationException("Unsupported RPC reply type."));

    private void RemovePendingRpc<T>(Dictionary<string, PendingRpc<T>> pending, string request)
    {
        lock (_lock) { if (pending.Remove(request, out var item)) CloseRpcReply(item.ResponseLease); }
    }

    private async Task<T> SendRpcAndAwaitAsync<T>(string type, string local, string peer, object body, bool strict,
        Dictionary<string, PendingRpc<T>> pending, TimeSpan timeout, CancellationToken caller) where T : class
    {
        caller.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller);
        if (timeout == TimeSpan.Zero) lifetime.Cancel(); else lifetime.CancelAfter(timeout);
        var request = Guid.NewGuid().ToString();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) pending.Add(request, new(peer, strict, completion) { ResponseLease = ReserveRpcReply(request, peer) });
        var cancelRemote = _queryResponseLimits != null || strict || type == ConnectionMessageTypes.ToolInvoke;
        await using var registration = lifetime.Token.Register(() =>
        {
            RemovePendingRpc(pending, request);
            completion.TrySetException(caller.IsCancellationRequested ? new OperationCanceledException(caller)
                : new TimeoutException($"{type} RPC to '{peer}' timed out after {timeout.TotalSeconds:F0}s"));
            if (cancelRemote) SendCancellationControl(local, peer, request);
        });
        try
        {
            if (!lifetime.IsCancellationRequested)
            {
                try { EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(type, local, body, peer, envelopeId: request)); }
                catch (Exception) when (_queryResponseLimits != null)
                {
                    SendCancellationControl(local, peer, request);
                    throw new RemoteQueryResponseException("Remote RPC delivery failed. Started work may have an unknown outcome; it was not replayed.");
                }
            }
            var result = await completion.Task.ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            return result;
        }
        finally { RemovePendingRpc(pending, request); }
    }

    private void CompletePendingRpc<T>(ConnectionEnvelope envelope, Dictionary<string, PendingRpc<T>> pending) where T : class
    {
        if (string.IsNullOrEmpty(envelope.ReplyTo)) return;
        PendingRpc<T>? item = null; QueryResponseLease? lease = null; var claimed = false; var routingFailure = false;
        try
        {
            lock (_lock)
            {
                if (!pending.TryGetValue(envelope.ReplyTo, out item) || item.ReplyStarted) return;
                if (item.Strict ? envelope.TargetDeviceId != LocalDeviceId :
                    !string.IsNullOrEmpty(envelope.TargetDeviceId) && envelope.TargetDeviceId != LocalDeviceId) return;
                routingFailure = envelope.SourceDeviceId != item.Peer;
                if (routingFailure && !IsRpcRoutingFailure(envelope)) return;
                item.ReplyStarted = true; claimed = true; lease = item.ResponseLease;
                if (lease != null) lease.Readers++;
                ChargeRpcReply(lease, envelope);
            }
            T result;
            if (routingFailure)
            {
                TryBoundedError(envelope.Body, envelope.Type == ConnectionMessageTypes.Error ? "message" : "error", out var error);
                result = RpcFailure<T>(error); // Routers supply failures, never owner data or metadata.
            }
            else if (envelope.Type == ConnectionMessageTypes.Error)
            {
                var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(envelope);
                result = RpcFailure<T>(string.IsNullOrWhiteSpace(error?.Message) ? "Remote transport reported an error." : error.Message);
            }
            else
            {
                if (item.Strict && Encoding.UTF8.GetCharCount(JsonMarshal.GetRawUtf8Value(envelope.Body)) > MaximumMemoryReplyCharacters)
                    throw new InvalidDataException("Peer response exceeds the memory paging limit.");
                result = ConnectionMessageSerializer.DeserializeBody<T>(envelope)!;
                if (result == null)
                {
                    if (item.Strict) throw new InvalidDataException("The peer returned an empty page response.");
                    result = RpcFailure<T>("Empty response body");
                }
            }
            lock (_lock)
            {
                if (!pending.TryGetValue(envelope.ReplyTo, out var current) || !ReferenceEquals(current, item)) return;
                pending.Remove(envelope.ReplyTo); CloseRpcReply(lease); item.Completion.TrySetResult(result);
            }
        }
        catch (Exception ex) when (claimed && item != null)
        {
            RemovePendingRpc(pending, envelope.ReplyTo!);
            var failure = _queryResponseLimits != null ? ex as RemoteQueryResponseException ??
                new RemoteQueryResponseException("Remote RPC response could not be processed. The request was cancelled and was not replayed; started work may have an unknown outcome.")
                : item.Strict ? new InvalidDataException("The peer returned an invalid page response.", ex) : ex;
            item.Completion.TrySetException(failure);
            if (_queryResponseLimits != null) SendCancellationControl(LocalDeviceId, item.Peer, envelope.ReplyTo!);
        }
        finally
        {
            if (lease != null) lock (_lock) { CloseRpcReply(lease); lease.Readers--; ReleaseQueryResponse(lease); }
        }
    }

    private void HandleRpcTransportError(ConnectionEnvelope envelope)
    {
        if (string.IsNullOrEmpty(envelope.ReplyTo)) return;
        if (CompleteQueryTransportError(envelope)) return;
        // Typed dictionaries do the source/target check before accepting an error.
        CompletePendingRpc(envelope, _pendingToolInvokes);
        CompletePendingRpc(envelope, _pendingRememberSearches);
        CompletePendingRpc(envelope, _pendingRememberGets);
    }

    private bool CompleteQueryTransportError(ConnectionEnvelope envelope)
    {
        PendingRemoteQuery? pending = null; QueryResponseLease? lease = null; var claimed = false;
        try
        {
            lock (_lock)
            {
                if (!_pendingQueries.TryGetValue(envelope.ReplyTo!, out pending) ||
                    !string.IsNullOrEmpty(envelope.TargetDeviceId) && envelope.TargetDeviceId != LocalDeviceId ||
                    envelope.SourceDeviceId != pending.RemoteDeviceId && !IsRpcRoutingFailure(envelope)) return false;
                claimed = true; lease = pending.ResponseLease; if (lease != null) lease.Readers++;
                ChargeRpcReply(lease, envelope);
            }
            var error = ConnectionMessageSerializer.DeserializeBody<ErrorBody>(envelope);
            var message = string.IsNullOrWhiteSpace(error?.Message) ? "Remote transport reported an error." : error.Message;
            lock (_lock)
            {
                if (!_pendingQueries.TryGetValue(envelope.ReplyTo!, out var current) || !ReferenceEquals(current, pending)) return true;
                _pendingQueries.Remove(envelope.ReplyTo!); pending.StreamingCompleted = true;
                CompleteQueryResponse(pending, new() { Success = false, Output = message });
            }
            return true;
        }
        catch (Exception ex) when (claimed && pending != null)
        {
            FailQueryResponse(envelope.ReplyTo!, pending, ex as RemoteQueryResponseException ??
                new RemoteQueryResponseException("Remote transport error could not be processed. The request was not replayed."));
            return true;
        }
        finally { if (lease != null) lock (_lock) { lease.Readers--; ReleaseQueryResponse(lease); } }
    }
}
