using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Automaton.Core.Models;
using Automaton.Core.Services;

namespace Automaton.Cli.Services;

internal sealed record CliTreeSnapshotCacheLimits(int Peers, long Bytes, int EntryBytes, int Readers)
{
    internal static readonly CliTreeSnapshotCacheLimits Default = new(128, 128L * 1024 * 1024, 16 * 1024 * 1024, 128);
}

/// <summary>Reconnect hints with a byte budget that includes evicted entries still held by replay readers.</summary>
internal sealed class CliTreeSnapshotCache
{
    internal readonly object Sync = new();
    private readonly CliTreeSnapshotCacheLimits _limits;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;
    private int _readers;
    internal sealed class Entry(string peer, string text, int bytes)
    {
        internal readonly string Peer = peer, Text = text;
        internal readonly int Bytes = bytes;
        internal LinkedListNode<Entry>? Node;
        internal int Readers;
    }

    internal CliTreeSnapshotCache(CliTreeSnapshotCacheLimits? limits = null)
    {
        _limits = limits ?? CliTreeSnapshotCacheLimits.Default;
        if (_limits.Peers <= 0 || _limits.Bytes <= 0 || _limits.EntryBytes <= 0 || _limits.Readers <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }
    internal (int Peers, long Bytes, int Readers) Usage { get { lock (Sync) return (_entries.Count, _bytes, _readers); } }
    internal string[] Peers { get { lock (Sync) return _entries.Keys.ToArray(); } }
    internal bool Contains(string peer) { lock (Sync) return _entries.ContainsKey(peer); }

    internal bool Store(ConnectionEnvelope envelope)
    {
        lock (Sync)
        {
            if (string.IsNullOrWhiteSpace(envelope.SourceDeviceId)) return false;
            Remove(envelope.SourceDeviceId);
            if (envelope.Type != ConnectionMessageTypes.TreeSnapshot || !string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
                envelope.SourceDeviceId.Length > 128 ||
                envelope.Id?.Length > 128 || envelope.TargetDeviceId?.Length > 128 || envelope.ReplyTo?.Length > 128 || envelope.SessionId?.Length > 128 ||
                envelope.Body.ValueKind == JsonValueKind.Undefined || JsonMarshal.GetRawUtf8Value(envelope.Body).Length > _limits.EntryBytes) return false;
            // Serialize under the cache gate: simultaneous rejected large updates
            // cannot each create their own unaccounted temporary cache copy.
            var text = ConnectionMessageSerializer.Serialize(envelope);
            var bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes > _limits.EntryBytes || bytes > _limits.Bytes) return false;
            while (_lru.First != null && (_entries.Count >= _limits.Peers || bytes > _limits.Bytes - _bytes)) Evict(_lru.First.Value);
            if (bytes > _limits.Bytes - _bytes) return false; // Pinned replay data still owns the allowance.
            var entry = new Entry(envelope.SourceDeviceId, text, bytes);
            entry.Node = _lru.AddLast(entry); _entries.Add(entry.Peer, entry); _bytes += bytes;
            return true;
        }
    }

    internal Lease? Acquire(string peer)
    {
        lock (Sync)
        {
            if (_readers >= _limits.Readers || !_entries.TryGetValue(peer, out var entry)) return null;
            _lru.Remove(entry.Node!); entry.Node = _lru.AddLast(entry);
            _readers++; entry.Readers++;
            return new(this, entry);
        }
    }

    internal void Remove(string peer)
    { lock (Sync) { if (_entries.TryGetValue(peer, out var entry)) Evict(entry); } }
    internal void Clear()
    { lock (Sync) { while (_lru.First != null) Evict(_lru.First.Value); } }
    private void Evict(Entry entry)
    {
        _entries.Remove(entry.Peer); _lru.Remove(entry.Node!); entry.Node = null;
        if (entry.Readers == 0) _bytes -= entry.Bytes;
    }
    private void Release(Entry entry)
    {
        lock (Sync)
        {
            entry.Readers--; _readers--;
            if (entry.Readers == 0 && entry.Node == null) _bytes -= entry.Bytes;
        }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly CliTreeSnapshotCache _owner;
        private Entry? _entry;
        internal string Text => Volatile.Read(ref _entry)?.Text ?? throw new ObjectDisposedException(nameof(Lease));
        internal Lease(CliTreeSnapshotCache owner, Entry entry) { _owner = owner; _entry = entry; }
        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry != null) _owner.Release(entry);
        }
    }
}
