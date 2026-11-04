using System.Text;
using Automaton.Cli.Services;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class TreeSnapshotCacheTests
{
    private static ConnectionEnvelope Snapshot(string peer, string text = "value")
    {
        var envelope = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.TreeSnapshot, peer, new { sequence = 1, snapshot = new { text } }, envelopeId: "snapshot");
        envelope.TsUtc = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        return envelope;
    }
    private static int Size(ConnectionEnvelope envelope) => Encoding.UTF8.GetByteCount(ConnectionMessageSerializer.Serialize(envelope));

    [Fact]
    public void Eviction_obeys_the_peer_limit_and_replay_access_updates_recency()
    {
        var cache = new CliTreeSnapshotCache(new(2, 10000, 10000, 4));
        Assert.True(cache.Store(Snapshot("one"))); Assert.True(cache.Store(Snapshot("two")));
        using (cache.Acquire("one")) { }
        Assert.True(cache.Store(Snapshot("three")));
        Assert.True(cache.Contains("one")); Assert.True(cache.Contains("three")); Assert.False(cache.Contains("two"));
        Assert.Equal(2, cache.Usage.Peers);
    }

    [Fact]
    public void Evicted_replay_data_keeps_its_byte_allowance_until_the_last_reader_releases_it()
    {
        var first = Snapshot("one"); var second = Snapshot("two"); var bytes = Size(first);
        var cache = new CliTreeSnapshotCache(new(1, bytes, bytes, 4));
        Assert.True(cache.Store(first)); var a = cache.Acquire("one")!; var b = cache.Acquire("one")!;
        Assert.False(cache.Store(second)); Assert.Equal((0, (long)bytes, 2), cache.Usage);
        Assert.Equal(ConnectionMessageSerializer.Serialize(first), a.Text);
        a.Dispose(); Assert.False(cache.Store(second)); Assert.Equal((0, (long)bytes, 1), cache.Usage);
        b.Dispose(); Assert.Equal((0, 0L, 0), cache.Usage);
        Assert.True(cache.Store(second)); a.Dispose(); b.Dispose(); Assert.Equal((1, (long)bytes, 0), cache.Usage);
        Assert.Throws<ObjectDisposedException>(() => a.Text);
    }

    [Fact]
    public void Clearing_the_cache_does_not_forgive_active_replay_bytes()
    {
        var snapshot = Snapshot("one"); var cache = new CliTreeSnapshotCache(new(1, Size(snapshot), Size(snapshot), 1));
        Assert.True(cache.Store(snapshot)); using var lease = cache.Acquire("one")!;
        cache.Clear(); Assert.Equal((0, (long)Size(snapshot), 1), cache.Usage);
        Assert.False(cache.Store(snapshot)); lease.Dispose(); Assert.True(cache.Store(snapshot));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_snapshot_that_cannot_be_cached_invalidates_its_old_hint(bool entryLimit)
    {
        var old = Snapshot("one"); var cache = new CliTreeSnapshotCache(new(2, entryLimit ? 10000 : Size(old), entryLimit ? Size(old) : 10000, 2));
        Assert.True(cache.Store(old)); Assert.False(cache.Store(Snapshot("one", new string('x', 2000))));
        Assert.Null(cache.Acquire("one")); Assert.Equal((0, 0L, 0), cache.Usage);
    }

    [Fact]
    public void Reader_admission_is_global_even_when_a_hint_is_replaced()
    {
        var cache = new CliTreeSnapshotCache(new(4, 10000, 10000, 1));
        Assert.True(cache.Store(Snapshot("one"))); using var first = cache.Acquire("one")!;
        Assert.True(cache.Store(Snapshot("one", "replacement"))); Assert.Null(cache.Acquire("one"));
        first.Dispose(); using var replacement = cache.Acquire("one"); Assert.Contains("replacement", replacement!.Text);
    }

    [Fact]
    public void Entry_and_total_budgets_include_the_serialized_envelope_and_exact_encoding()
    {
        var envelope = Snapshot("one", "é😀"); var bytes = Size(envelope);
        var exact = new CliTreeSnapshotCache(new(2, bytes, bytes, 1)); Assert.True(exact.Store(envelope));
        Assert.Equal((1, (long)bytes, 0), exact.Usage);
        Assert.False(new CliTreeSnapshotCache(new(2, bytes - 1, bytes, 1)).Store(envelope));
        Assert.False(new CliTreeSnapshotCache(new(2, bytes, bytes - 1, 1)).Store(envelope));
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(1, 1, 0, 1)]
    [InlineData(1, 1, 1, 0)]
    public void Invalid_budgets_are_refused(int peers, long bytes, int entryBytes, int readers) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CliTreeSnapshotCache(new(peers, bytes, entryBytes, readers)));

    [Fact]
    public void Oversized_metadata_and_missing_owners_are_not_retained()
    {
        var cache = new CliTreeSnapshotCache(); var envelope = Snapshot("one"); envelope.Id = new string('x', 129);
        Assert.False(cache.Store(envelope)); envelope = Snapshot(new string('x', 129)); Assert.False(cache.Store(envelope));
        envelope.SourceDeviceId = null!; Assert.False(cache.Store(envelope)); Assert.Equal((0, 0L, 0), cache.Usage);
    }

    [Fact]
    public async Task Concurrent_replacement_clear_and_replay_release_all_capacity()
    {
        var cache = new CliTreeSnapshotCache(new(8, 10000, 2000, 4));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                var peer = "peer-" + worker; cache.Store(Snapshot(peer, "update-" + i));
                using var lease = cache.Acquire(peer);
                if (i % 10 == 0) cache.Clear();
                var usage = cache.Usage;
                Assert.InRange(usage.Peers, 0, 8); Assert.InRange(usage.Bytes, 0, 10000); Assert.InRange(usage.Readers, 0, 4);
            }
        })));
        cache.Clear(); Assert.Equal((0, 0L, 0), cache.Usage);
    }
}
