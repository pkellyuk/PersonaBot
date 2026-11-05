using System.Runtime.InteropServices;
using System.Text.Json;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

public sealed partial class RemoteSessionService
{
    private readonly RemoteRetentionLimits? _retention;
    private sealed record InboundStateUpdate(ConnectionEnvelope Envelope, int Bytes, Action<string>? FailConnection)
    {
        internal RemoteSessionQueueSnapshotItem? History { get; set; }
    }
    private readonly object _stateCapacityLock = new();
    private readonly Dictionary<string, (int Count, long Bytes)> _stateCapacityByPeer = new(StringComparer.Ordinal);
    private int _retainedStateUpdates;
    private long _retainedStateBytes;
    private const string TrimNotice = "[Diagnostic history trimmed by retention limits.]";
    private readonly Dictionary<string, long> _sessionRecency = new(StringComparer.Ordinal);
    private long _sessionTick, _sessionCharacters;

    private void TouchSession(RemoteDeviceSession session)
    {
        if (_retention != null) _sessionRecency[session.RemoteDeviceId] = ++_sessionTick;
    }

    private void MakeSessionCapacity(string peer)
    {
        if (_retention == null) return;
        if (string.IsNullOrWhiteSpace(peer) || peer.Length > 128) throw new ArgumentException("Remote device id exceeds the host retention limit.", nameof(peer));
        if (_sessions.Count < _retention.Sessions) return;
        var oldest = _sessionRecency.MinBy(item => item.Value).Key;
        var expired = _sessions[oldest];
        _sessionCharacters -= SessionCharacters(expired);
        _sessions.Remove(oldest); _sessionRecency.Remove(oldest);
        // A running request may still hold the old diagnostic object. Release
        // its payload and refuse later appends to that detached log.
        expired.Messages.Clear(); expired.DiagnosticHistoryTruncated = true;
    }

    private static long SessionCharacters(RemoteDeviceSession session) => session.Messages.Sum(message => (long)message.Text.Length)
        + (session.DiagnosticHistoryTruncated ? TrimNotice.Length : 0);

    private void MarkTrimmed(RemoteDeviceSession session)
    {
        if (session.DiagnosticHistoryTruncated) return;
        session.DiagnosticHistoryTruncated = true; _sessionCharacters += TrimNotice.Length;
    }

    private void RemoveOldestMessage(RemoteDeviceSession session)
    {
        MarkTrimmed(session);
        _sessionCharacters -= session.Messages[0].Text.Length;
        session.Messages.RemoveAt(0);
    }

    private void TrimSessionLog(RemoteDeviceSession session)
    {
        if (_retention == null) return;
        while (session.Messages.Count + (session.DiagnosticHistoryTruncated ? 1 : 0) > _retention.MessagesPerSession ||
            SessionCharacters(session) > _retention.SessionCharacters) RemoveOldestMessage(session);
        while (_sessionCharacters > _retention.TotalSessionCharacters)
        {
            var oldest = _sessions.Values.Where(item => item.Messages.Count != 0).MinBy(item => item.Messages[0].TimestampUtc);
            if (oldest == null) break; // Validation reserves room for every log's trim notice.
            RemoveOldestMessage(oldest);
        }
    }

    private void SetSessionName(RemoteDeviceSession session, string name) => session.RemoteDeviceName = _retention == null ? name : Clip(name, 512);

    private InboundStateUpdate? ReserveStateUpdate(ConnectionEnvelope envelope, Action<string>? failConnection)
    {
        if (_retention == null) return new(envelope, 0, failConnection);
        var bytes = envelope.Body.ValueKind == JsonValueKind.Undefined ? 0 : JsonMarshal.GetRawUtf8Value(envelope.Body).Length;
        lock (_stateCapacityLock)
        {
            var peer = _stateCapacityByPeer.GetValueOrDefault(envelope.SourceDeviceId);
            if (_retainedStateUpdates >= _retention.StateUpdates || peer.Count >= _retention.StateUpdatesPerPeer ||
                bytes > _retention.StateBytes - _retainedStateBytes || bytes > _retention.StateBytesPerPeer - peer.Bytes) return null;
            _retainedStateUpdates++; _retainedStateBytes += bytes;
            _stateCapacityByPeer[envelope.SourceDeviceId] = (peer.Count + 1, peer.Bytes + bytes);
            return new(envelope, bytes, failConnection);
        }
    }

    private void ReleaseStateUpdate(InboundStateUpdate update)
    {
        if (_retention == null) return;
        lock (_stateCapacityLock)
        {
            var peer = _stateCapacityByPeer[update.Envelope.SourceDeviceId];
            _retainedStateUpdates--; _retainedStateBytes -= update.Bytes;
            if (peer.Count == 1) _stateCapacityByPeer.Remove(update.Envelope.SourceDeviceId);
            else _stateCapacityByPeer[update.Envelope.SourceDeviceId] = (peer.Count - 1, peer.Bytes - update.Bytes);
        }
    }

    private void FailInboundPeer(string peer, string reason, Action<string>? failConnection = null)
    {
        if (failConnection != null) { failConnection(reason); return; }
        NotifyTransportDisconnected(peer, reason);
        _workHost?.FailRemotePeer(peer, reason);
    }

    private void DiscardUnstartedStateUpdates()
    {
        while (_inboundStateUpdates.TryDequeue(out var update))
        {
            ReleaseStateUpdate(update);
            UpdateStateUpdateStatus(update, "Discarded: host stopping");
            FailInboundPeer(update.Envelope.SourceDeviceId, "The host stopped before applying queued state. Refresh state after reconnecting.", update.FailConnection);
        }
    }

    private string DescribeRetainedBody(JsonElement body)
    {
        if (_retention == null) return DescribeQueueBody(body);
        if (body.ValueKind == JsonValueKind.Undefined) return string.Empty;
        var bytes = JsonMarshal.GetRawUtf8Value(body).Length;
        if (bytes <= _retention.DiagnosticBodyCharacters)
        {
            var preview = DescribeQueueBody(body);
            if (preview.Length <= _retention.DiagnosticBodyCharacters) return preview;
        }
        return JsonSerializer.Serialize(new { omitted = true, bodyBytes = bytes, reason = "Diagnostic preview limit" });
    }

    private void UpdateStateUpdateStatus(InboundStateUpdate update, string status)
    {
        if (update.History == null) { UpdateStateUpdateStatus(update.Envelope.Id, status, update.Envelope.SourceDeviceId); return; }
        lock (_stateUpdateHistoryLock) update.History.Status = status;
    }

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
    private string? RetainedMetadata(string? value) => _retention == null || value == null ? value : Clip(value, 128);
    private static string Clip(string text, int maximum)
    {
        if (text.Length <= maximum) return text;
        var count = maximum - 14;
        if (count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
        return text[..count] + "… [truncated]";
    }
}
