using System.Runtime.InteropServices;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    private readonly RemoteQueryResponseLimits? _queryResponseLimits;
    private sealed class QueryResponseLease(string request, string peer)
    {
        internal readonly string Request = request, Peer = peer;
        internal long Bytes, Characters;
        internal int Events, Readers;
        internal bool Closed;
        internal RemoteQueryResponseException? Failure;
    }
    private readonly Dictionary<string, QueryResponseLease> _queryResponses = new(StringComparer.Ordinal);
    private long _queryResponseBytes;
    private string? _trustedQueryRouter;

    /// <summary>Called by the authenticated slave transport after register_ack, before topology is available.</summary>
    public void NotifyRelayConnected(string peer)
    {
        if (string.IsNullOrWhiteSpace(peer)) throw new ArgumentException("Relay identity is required.", nameof(peer));
        Volatile.Write(ref _trustedQueryRouter, peer);
    }

    private bool IsQueryRoutingFailure(ConnectionEnvelope envelope)
    {
        if (!IsTrustedReplyRouter(envelope.SourceDeviceId)) return false;
        if (envelope.Body.ValueKind != JsonValueKind.Object || !envelope.Body.TryGetProperty("kind", out var kind) ||
            kind.ValueKind != JsonValueKind.String || !string.Equals(kind.GetString(), "error", StringComparison.OrdinalIgnoreCase)) return false;
        if (envelope.Body.TryGetProperty("stream", out var stream) && stream.ValueKind != JsonValueKind.Null &&
            (stream.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(stream.GetString()) && !string.Equals(stream.GetString(), "session", StringComparison.OrdinalIgnoreCase))) return false;
        return true;
    }

    private bool IsTrustedReplyRouter(string source)
    {
        return source == LocalDeviceId ||
            Volatile.Read(ref _trustedQueryRouter) is { Length: > 0 } relay && source == relay ||
            _queryResponseLimits == null && _deviceTopologyService?.MasterDeviceId is { Length: > 0 } master && source == master;
    }
    private static readonly System.Text.UTF8Encoding StrictResponseUtf8 = new(false, true);
    private string DecodeQueryChunk(string encoded) => (_queryResponseLimits == null ? System.Text.Encoding.UTF8 : StrictResponseUtf8)
        .GetString(Convert.FromBase64String(encoded));

    private void CheckQueryResponseAdmission(string peer)
    {
        if (_queryResponseLimits == null) return;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(peer) || peer.Length > 128 || _queryResponses.Count >= _queryResponseLimits.Queries ||
            _queryResponses.Values.Count(item => item.Peer == peer) >= _queryResponseLimits.QueriesPerPeer)
            throw new RemoteQueryResponseException("Remote query admission limit exceeded. The request was not sent.");
    }

    private void RegisterPendingQuery(string request, PendingRemoteQuery pending)
    {
        // Callers already hold _lock. Register before sending anything, and keep
        // this lease after cancellation/completion while any callback still runs.
        pending.ResponseLease = ReserveRpcReply(request, pending.RemoteDeviceId);
        _pendingQueries.Add(request, pending);
    }

    private QueryResponseLease? ReserveRpcReply(string request, string peer)
    {
        CheckQueryResponseAdmission(peer);
        if (_queryResponseLimits == null) return null;
        var lease = new QueryResponseLease(request, peer);
        _queryResponses.Add(request, lease);
        return lease;
    }

    private async Task<RemoteCommandResult> SendQueryAndAwaitAsync(string request, string local, string peer, SessionInputBody input,
        TaskCompletionSource<RemoteCommandResult> completion, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                EmitOutbound(ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.SessionInput, local, input, peer, envelopeId: request));
            }
            catch (Exception) when (_queryResponseLimits != null)
            {
                SendCancellationControl(local, peer, request);
                throw new RemoteQueryResponseException("Remote query delivery failed. Started work may have an unknown outcome; the request was not replayed.");
            }
            var result = await completion.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            lock (_lock)
            {
                if (_pendingQueries.Remove(request, out var pending)) CloseQueryResponse(pending);
            }
        }
    }

    private void CloseQueryResponse(PendingRemoteQuery pending)
        => CloseRpcReply(pending.ResponseLease);

    private void CloseRpcReply(QueryResponseLease? lease)
    {
        lock (_lock)
        {
            if (lease == null) return;
            lease.Closed = true;
            ReleaseQueryResponse(lease);
        }
    }

    private void ReleaseQueryResponse(QueryResponseLease lease)
    {
        if (!lease.Closed || lease.Readers != 0 || !_queryResponses.Remove(lease.Request)) return;
        _queryResponseBytes -= lease.Bytes;
    }

    private static void RejectResponse(QueryResponseLease lease, string reason)
        => throw (lease.Failure ??= new RemoteQueryResponseException(reason + " The request was cancelled and was not replayed; started work may have an unknown outcome."));

    private void ChargeQueryResponse(PendingRemoteQuery pending, ConnectionEnvelope envelope)
        => ChargeRpcReply(pending.ResponseLease, envelope);

    private void ChargeRpcReply(QueryResponseLease? lease, ConnectionEnvelope envelope)
    {
        if (lease == null || _queryResponseLimits == null) return;
        if (lease.Failure != null) throw lease.Failure;
        var bytes = envelope.Body.ValueKind == JsonValueKind.Undefined ? 0 : JsonMarshal.GetRawUtf8Value(envelope.Body).Length;
        if (lease.Events >= _queryResponseLimits.EventsPerQuery || bytes > _queryResponseLimits.BytesPerQuery - lease.Bytes ||
            bytes > _queryResponseLimits.TotalBytes - _queryResponseBytes)
            RejectResponse(lease, "Remote query response byte/event limit exceeded.");
        lease.Events++; lease.Bytes += bytes; _queryResponseBytes += bytes;
    }

    private void ChargeDecodedResponse(PendingRemoteQuery pending, int characters)
    {
        lock (_lock)
        {
            var lease = pending.ResponseLease;
            if (lease == null || _queryResponseLimits == null) return;
            if (lease.Failure != null) throw lease.Failure;
            if (lease.Closed) throw new RemoteQueryResponseException("The remote query already ended.");
            if (characters > _queryResponseLimits.DecodedCharacters - lease.Characters)
                RejectResponse(lease, "Remote query decoded stream character limit exceeded.");
            lease.Characters += characters;
        }
    }

    private void CheckResponseOrdering(PendingRemoteQuery pending, int sequence, int expected, int buffered)
    {
        if (_queryResponseLimits == null) return;
        lock (_lock)
        {
            var lease = pending.ResponseLease!;
            if (lease.Failure != null) throw lease.Failure;
            if ((long)sequence - expected > _queryResponseLimits.SequenceGap || buffered >= _queryResponseLimits.PendingChunks)
                RejectResponse(lease, "Remote query stream reorder limit exceeded.");
        }
    }

    private bool IsQueryResponseActive(PendingRemoteQuery pending)
    { lock (_lock) return pending.ResponseLease is not { } lease || !lease.Closed && lease.Failure == null; }

    private void CompleteQueryResponse(PendingRemoteQuery pending, RemoteCommandResult result)
    {
        lock (_lock)
        {
            if (pending.ResponseLease is { } lease)
            {
                if (lease.Failure != null) throw lease.Failure;
                if (lease.Closed) return;
            }
            CloseQueryResponse(pending);
            pending.Completion.TrySetResult(result);
        }
    }

    private void FailQueryResponse(string request, PendingRemoteQuery pending, RemoteQueryResponseException failure)
    {
        lock (_lock)
        {
            if (_pendingQueries.TryGetValue(request, out var current) && ReferenceEquals(current, pending)) _pendingQueries.Remove(request);
            if (pending.ResponseLease is { } lease) lease.Failure ??= failure;
            pending.StreamingCompleted = true;
            CloseQueryResponse(pending);
        }
        pending.Completion.TrySetException(failure);
        SendCancellationControl(LocalDeviceId, pending.RemoteDeviceId, request);
    }

    private void HandleSessionEventCore(ConnectionEnvelope envelope)
    {
        PendingRemoteQuery? pending = null;
        QueryResponseLease? lease = null;
        try
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(envelope.ReplyTo) && _pendingQueries.TryGetValue(envelope.ReplyTo, out pending))
                {
                    if (!string.IsNullOrEmpty(envelope.TargetDeviceId) && envelope.TargetDeviceId != LocalDeviceId ||
                        envelope.SourceDeviceId != pending.RemoteDeviceId && !IsQueryRoutingFailure(envelope)) return;
                    lease = pending.ResponseLease;
                    if (lease != null) lease.Readers++;
                    ChargeQueryResponse(pending, envelope);
                }
            }
            HandleSessionEventUnchecked(envelope);
        }
        catch (Exception ex) when (_queryResponseLimits != null && pending != null)
        {
            var failure = ex as RemoteQueryResponseException ?? new RemoteQueryResponseException("Remote query response could not be processed. The request was not replayed.");
            FailQueryResponse(envelope.ReplyTo!, pending, failure);
        }
        finally
        {
            if (lease != null) lock (_lock) { lease.Readers--; ReleaseQueryResponse(lease); }
        }
    }
}
