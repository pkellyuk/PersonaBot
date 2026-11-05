using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

/// <summary>Records origins and forwards local scheduler alerts while the interactive host lives.</summary>
internal sealed class CliInboxBridge : IDisposable
{
    private readonly RemoteSessionService _sessions;
    private readonly CliInboxOrigins _origins;
    private readonly object _sync = new();
    private readonly Dictionary<string, Timer> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sent = new(StringComparer.Ordinal);
    private readonly Queue<string> _recent = new();
    private readonly Dictionary<string, string> _incoming = new(StringComparer.Ordinal);
    private bool _disposed;
    private bool _attributionUncertain;
    internal CliInboxBridge(RemoteSessionService sessions, CliInboxOrigins origins)
    {
        _sessions = sessions; _origins = origins;
        SystemEvents.OnInboxItemAdded += OnAdded;
        sessions.OutboundMessageCreated += OnOutbound;
    }
    internal void OnInbound(object? sender, ConnectionEnvelope envelope)
    {
        if (envelope.Type != ConnectionMessageTypes.InboxAlert || string.IsNullOrWhiteSpace(envelope.SourceDeviceId) || envelope.SourceDeviceId == _origins.LocalDeviceId ||
            !string.IsNullOrWhiteSpace(envelope.TargetDeviceId) && envelope.TargetDeviceId != _origins.LocalDeviceId) return;
        try
        {
            var item = ConnectionMessageSerializer.DeserializeBody<InboxAlertBody>(envelope)?.Item;
            if (item == null || string.IsNullOrWhiteSpace(item.Id)) return;
            lock (_sync)
            {
                if (_disposed) return;
                // Keep a bounded fallback until the asynchronously persisted inbound
                // alert raises OnAdded, so a failed origin write cannot label it local.
                if (_incoming.Count >= 1024) _incoming.Remove(_incoming.Keys.First());
                _incoming.TryAdd(item.Id, envelope.SourceDeviceId);
            }
            _origins.OnInbound(sender, envelope);
        }
        catch (Exception ex)
        {
            lock (_sync) _attributionUncertain = true;
            AutomatonDebug.LogError("CLI inbox attribution failed: " + ex.Message);
        }
    }
    private void OnAdded(InboxItem item)
    {
        try
        {
            lock (_sync)
            {
                if (_disposed) return;
                if (_incoming.Remove(item.Id, out var peer)) { _origins.Record(item.Id, peer); return; }
                var origin = _origins.Get(item.Id);
                if (origin is { Local: false }) return;
                if (origin == null && _attributionUncertain) return;
                _origins.Record(item.Id, _origins.LocalDeviceId);
                if (_sent.Contains(item.Id) || _pending.ContainsKey(item.Id)) return;
                // QuestionTool broadcasts itself. Give that existing path time to
                // emit before forwarding scheduler-generated alerts which lack it.
                _pending[item.Id] = new Timer(_ => Forward(item), null, 200, Timeout.Infinite);
            }
        }
        catch (Exception ex) { AutomatonDebug.LogError("CLI inbox forwarding failed: " + ex.Message); }
    }
    private void Forward(InboxItem item)
    {
        lock (_sync)
        {
            if (_pending.Remove(item.Id, out var timer)) timer.Dispose();
            if (_disposed || _sent.Contains(item.Id)) return;
            Remember(item.Id);
            try { _sessions.BroadcastInboxAlert(item); }
            catch (Exception ex) { AutomatonDebug.LogError("CLI inbox send failed: " + ex.Message); }
        }
    }
    private void OnOutbound(object? sender, string json)
    {
        var envelope = ConnectionMessageSerializer.DeserializeEnvelope(json);
        if (envelope?.Type != ConnectionMessageTypes.InboxAlert) return;
        var id = ConnectionMessageSerializer.DeserializeBody<InboxAlertBody>(envelope)?.Item?.Id;
        if (id == null) return;
        lock (_sync)
        {
            if (_disposed) return;
            Remember(id);
            if (_pending.Remove(id, out var timer)) timer.Dispose();
        }
    }
    private void Remember(string id)
    {
        if (_sent.Add(id)) _recent.Enqueue(id);
        while (_recent.Count > 512) _sent.Remove(_recent.Dequeue());
    }
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return; _disposed = true;
            foreach (var timer in _pending.Values) timer.Dispose();
            _pending.Clear(); _incoming.Clear(); _sent.Clear(); _recent.Clear();
        }
        SystemEvents.OnInboxItemAdded -= OnAdded; _sessions.OutboundMessageCreated -= OnOutbound;
    }
}
