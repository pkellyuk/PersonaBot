using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Search;

/// <summary>
/// The search index lives in its own file, written by one indexer that compares source content
/// to what it indexed. These pin the file split, the ownership lock, reconciliation and the
/// read-only behaviour of every other process.
/// </summary>
public sealed class SearchIndexerTests : IDisposable
{
    private readonly string _directory;
    private readonly ConfigDatabase _source;
    private readonly SearchDatabase _search;
    private readonly ConversationSearchService _service;

    public SearchIndexerTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-search-tests", Guid.NewGuid().ToString("N"));
        _source = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _search = new SearchDatabase(SearchDatabase.PathFor(_source.DatabasePath), _source.DatabasePath, writable: true);
        _service = new ConversationSearchService(_search, _source);
    }

    public void Dispose()
    {
        _search.Dispose();
        _source.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private SearchIndexer NewIndexer()
    {
        return new SearchIndexer(_service, _search, _source, new SearchIndexerOptions
        {
            ReconcileInterval = TimeSpan.FromHours(1),
            QuietPeriod = TimeSpan.Zero,
            HookSystemEvents = false,
        });
    }

    private void SaveConversation(string stateId, string sessionId, long revision, params string[] contents)
    {
        var state = new ConversationState { SessionId = sessionId };
        state.Messages = contents.Select((c, i) => new Message { Id = $"m{i}", Role = i % 2 == 0 ? "user" : "assistant", Content = c }).ToList();
        var json = JsonSerializer.Serialize(state);
        var now = DateTime.UtcNow.ToString("O");
        _source.Execute(@"
            INSERT INTO ConversationState (Id, State, SessionId, Revision, CreatedAt, UpdatedAt)
            VALUES (@Id, @State, @Session, @Revision, @Now, @Now)
            ON CONFLICT(Id) DO UPDATE SET State = excluded.State, Revision = excluded.Revision, UpdatedAt = excluded.UpdatedAt",
            new SqliteParameter("@Id", stateId), new SqliteParameter("@State", json), new SqliteParameter("@Session", sessionId),
            new SqliteParameter("@Revision", revision), new SqliteParameter("@Now", now));
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), what);
            await Task.Delay(25);
        }
    }

    [Fact]
    public void TheSearchFile_SitsBesideTheConfigFileWithADerivedName()
    {
        Assert.Equal(Path.Combine(_directory, "search.db"), SearchDatabase.PathFor(Path.Combine(_directory, "config.db")));
        Assert.Equal(Path.Combine(_directory, "configcli.search.db"), SearchDatabase.PathFor(Path.Combine(_directory, "configcli.db")));
        Assert.True(File.Exists(_search.DatabasePath));
    }

    [Fact]
    public void TheConfigFile_NoLongerHoldsTheSearchTables()
    {
        var tables = _source.Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('ConversationSearch', 'DreamConversationSearch')");
        Assert.Empty(tables);
    }

    [Fact]
    public async Task AQueuedConversation_IsIndexedAndFound()
    {
        SaveConversation("state-1", "session-1", 1, "The parcel for order 88213 is stuck in the warehouse.");
        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());

        indexer.QueueConversation("state-1");
        await WaitForAsync(() => _service.GetIndexedCount() == 1, "conversation was not indexed");

        var hit = Assert.Single(_service.Search("warehouse"));
        Assert.Equal("session-1", hit.ConversationId);
    }

    [Fact]
    public async Task Reconciliation_IndexesRowsSavedWhileNoIndexerRan_AndRemovesDeletedOnes()
    {
        SaveConversation("state-a", "session-a", 1, "alpha content");
        SaveConversation("state-b", "session-b", 1, "beta content");
        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());

        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.GetIndexedCount() == 2, "catch-up did not index both");

        _source.Execute("DELETE FROM ConversationState WHERE Id = 'state-b'");
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.GetIndexedCount() == 1, "deleted conversation was not removed");

        Assert.Empty(_service.Search("beta"));
        Assert.Empty(_search.Query("SELECT 1 FROM IndexProgress WHERE Id = 'state-b'"));
    }

    [Fact]
    public async Task ChangedContentWithTheSameRevisionAndTimestamp_IsStillReIndexed()
    {
        SaveConversation("state-1", "session-1", 5, "first wording");
        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        indexer.QueueConversation("state-1");
        await WaitForAsync(() => _service.Search("first").Count == 1, "not indexed");

        // Same revision number, same UpdatedAt, different content of the same length: only the
        // fingerprint can see this, and a turn-end queue is what triggers the check.
        var updated = _source.ExecuteScalar<string>("SELECT UpdatedAt FROM ConversationState WHERE Id = 'state-1'");
        var state = new ConversationState { SessionId = "session-1" };
        state.Messages.Add(new Message { Id = "m0", Role = "user", Content = "later wording" });
        _source.Execute("UPDATE ConversationState SET State = @State, UpdatedAt = @Updated, Revision = 5 WHERE Id = 'state-1'",
            new SqliteParameter("@State", JsonSerializer.Serialize(state)), new SqliteParameter("@Updated", updated!));

        indexer.QueueConversation("state-1");
        await WaitForAsync(() => _service.Search("later").Count == 1, "changed content was not re-indexed");
        Assert.Empty(_service.Search("first"));
    }

    [Fact]
    public async Task UnchangedContent_IsNotRewritten()
    {
        SaveConversation("state-1", "session-1", 1, "steady content");
        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        indexer.QueueConversation("state-1");
        await WaitForAsync(() => _service.GetIndexedCount() == 1, "not indexed");
        var indexedAt = _search.ExecuteScalar<string>("SELECT IndexedAt FROM IndexProgress WHERE Id = 'state-1'");

        await Task.Delay(20);
        Assert.False(_service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1"));
        Assert.Equal(indexedAt, _search.ExecuteScalar<string>("SELECT IndexedAt FROM IndexProgress WHERE Id = 'state-1'"));
    }

    [Fact]
    public async Task RequestRebuild_ReIndexesEverythingWithoutEmptyingSearch()
    {
        SaveConversation("state-1", "session-1", 1, "rebuild me");
        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        indexer.QueueConversation("state-1");
        await WaitForAsync(() => _service.GetIndexedCount() == 1, "not indexed");

        indexer.RequestRebuild();
        // The row is marked stale, then re-indexed; at no point is the table emptied.
        await WaitForAsync(() => _search.ExecuteScalar<string>("SELECT FtsRevision FROM IndexProgress WHERE Id = 'state-1'") != null, "not re-indexed");
        Assert.Single(_service.Search("rebuild"));
    }

    [Fact]
    public void ASecondIndexer_CannotTakeTheLockAndDoesNotWrite()
    {
        using var first = NewIndexer();
        Assert.True(first.TryStart());

        using var second = NewIndexer();
        Assert.False(second.TryStart());
        Assert.False(second.IsRunning);
    }

    [Fact]
    public void TheLock_IsReleasedWhenTheIndexerGoes()
    {
        var first = NewIndexer();
        Assert.True(first.TryStart());
        first.Dispose();

        using var second = NewIndexer();
        Assert.True(second.TryStart());
    }

    [Fact]
    public async Task Graceful_stop_keeps_the_writer_lease_until_the_worker_exits_even_if_the_wait_is_cancelled()
    {
        SaveConversation("blocked", "session", 1, "index while shutting down");
        using var first = NewIndexer();
        using var second = NewIndexer();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Indexed += (_, id) => { if (id == "blocked") { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); } };
        Assert.True(first.TryStart());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            using var cancelled = new CancellationTokenSource();
            var waiting = first.StopAsync(cancelled.Token);
            Assert.False(first.IsRunning);
            Assert.False(second.TryStart());
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.False(second.TryStart());
        }
        finally { release.Set(); await first.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
        Assert.True(second.TryStart());
        await second.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Graceful_stop_cancels_embeddings_and_retains_ownership_until_a_noncooperative_embedding_finishes()
    {
        SaveConversation("embedding", "session", 1, string.Join(" ", Enumerable.Repeat("Search index shutdown must retain writer ownership while embeddings finish.", 20)));
        var embeddings = new BlockingEmbeddings();
        using var first = NewIndexer();
        using var second = NewIndexer();
        Assert.True(first.TryStart(embeddings));
        Task? stopping = null;
        try
        {
            await embeddings.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            stopping = first.StopAsync();
            await embeddings.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(stopping.IsCompleted);
            Assert.False(second.TryStart());
        }
        finally
        {
            embeddings.Release.TrySetResult();
            await (stopping ?? first.StopAsync()).WaitAsync(TimeSpan.FromSeconds(4));
        }
        Assert.True(second.TryStart());
        await second.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));
    }

    private sealed class BlockingEmbeddings : IEmbeddingClient
    {
        public EmbeddingContract Contract { get; } = new(Path.Combine(Path.GetTempPath(), "shutdown-test.gguf"), 16);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult(); await Release.Task;
            return texts.Select(_ => Enumerable.Repeat(0.25f, 16).ToArray()).ToList();
        }
    }

    [Fact]
    public void AReadOnlyProcess_CanSearchButNeverWrite()
    {
        SaveConversation("state-1", "session-1", 1, "readable content");
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        using var readOnly = new SearchDatabase(_search.DatabasePath, _source.DatabasePath, writable: false);
        var reader = new ConversationSearchService(readOnly, _source);

        Assert.True(readOnly.IsAvailable);
        Assert.Single(reader.Search("readable"));
        Assert.Throws<InvalidOperationException>(() => readOnly.Execute("DELETE FROM ConversationSearch"));

        // Write methods say no rather than throwing: a host calling them is expected.
        reader.RebuildIndex();
        reader.RemoveFromIndex("session-1");
        Assert.Single(reader.Search("readable"));
    }

    [Fact]
    public void AReadOnlyProcess_WithNoSearchFileYet_AnswersEmpty()
    {
        var missing = Path.Combine(_directory, "not-built.search.db");
        using var readOnly = new SearchDatabase(missing, _source.DatabasePath, writable: false);
        var reader = new ConversationSearchService(readOnly, _source);

        Assert.False(readOnly.IsAvailable);
        Assert.False(File.Exists(missing));
        Assert.Empty(reader.Search("anything"));
        Assert.Equal(0, reader.GetIndexedCount());
    }

    [Fact]
    public async Task DreamMirrors_AreIndexedFromTheirOwnTable()
    {
        var state = new ConversationState { SessionId = "dream-1" };
        state.Messages.Add(new Message { Id = "d0", Role = "assistant", Content = "curated dream text" });
        var now = DateTime.UtcNow.ToString("O");
        _source.Execute(@"INSERT INTO DreamConversationState (Id, ThreadId, State, SessionId, Revision, IterationCount, CreatedAt, UpdatedAt)
            VALUES ('dream-1', 'dream-1', @State, 'dream-1', 1, 1, @Now, @Now)",
            new SqliteParameter("@State", JsonSerializer.Serialize(state)), new SqliteParameter("@Now", now));

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.Search("curated", source: SearchSource.Dreams).Count == 1, "dream mirror not indexed");
        Assert.Empty(_service.Search("curated", source: SearchSource.Chats));
    }

    [Fact]
    public async Task ChatsExcludedFromDreaming_StayOutOfChatResults()
    {
        SaveConversation("state-x", "session-x", 1, "excluded driver chat text");
        _source.Execute("UPDATE ConversationState SET ExcludeFromDream = 1 WHERE Id = 'state-x'");
        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        indexer.QueueConversation("state-x");
        await WaitForAsync(() => _service.GetIndexedCount() == 1, "not indexed");

        // The predicate reads the source through the attached alias.
        Assert.Empty(_service.Search("driver"));
    }
}
