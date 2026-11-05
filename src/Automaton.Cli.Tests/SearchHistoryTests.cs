using System.Text.Json;
using Automaton.Cli.Services;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Cli.Tests;

public sealed class SearchHistoryTests : IDisposable
{
    private readonly ConfigDatabase _db = new(Path.Combine(CliTestEnvironment.HomeDirectory, "search", Guid.NewGuid().ToString("N"), "configcli.db"));

    private void Save(string id, params string[] contents)
    {
        var state = new ConversationState { SessionId = "session-" + id, ProjectId = "older/path/value",
            Messages = contents.Select((content, i) => new Message { Id = "message-" + i, Role = "user", Content = content }).ToList() };
        _db.Execute("""
            INSERT INTO ConversationState(Id, ProjectId, State, SessionId, Revision, CreatedAt, UpdatedAt)
            VALUES(@id,'registered-project',@json,@session,1,@now,@now)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State, Revision=ConversationState.Revision+1, UpdatedAt=excluded.UpdatedAt
            """, new SqliteParameter("@id", id), new("@json", JsonSerializer.Serialize(state)), new("@session", state.SessionId), new("@now", DateTime.UtcNow.ToString("O")));
    }

    private CliSearchPage Search(CliSearchService search, string query, int offset = 0, int limit = 20,
        string archive = "active", bool cached = false, string origin = "all")
        => search.Search(query, offset, limit, "registered-project", archive, origin, cached, default);

    [Fact]
    public void Standalone_search_reconciles_saves_deletions_and_keeps_desktop_database_separate()
    {
        Save("chat", "needle original");
        var search = new CliSearchService(_db);
        var page = Search(search, "needle");
        Assert.Equal("current", page.Freshness);
        Assert.EndsWith("configcli.search.db", page.IndexPath);
        Assert.Equal("chat", Assert.Single(page.Hits).StateId);
        Assert.Equal("session-chat", page.Hits[0].ConversationId);
        Save("chat", "replacement phrase");
        Assert.Empty(Search(search, "needle").Hits);
        Assert.Single(Search(search, "replacement").Hits);
        _db.Execute("DELETE FROM ConversationState WHERE Id='chat'");
        Assert.Empty(Search(search, "replacement").Hits);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_db.DatabasePath)!, "search.db")));
    }

    [Fact]
    public void Archive_and_source_project_filters_apply_before_paging_without_reindexing()
    {
        Save("active", "uniquefilter"); Save("archived", "uniquefilter"); Save("thread-archive", "uniquefilter");
        _db.SaveProject("registered-project", "Project", CliTestEnvironment.HomeDirectory);
        _db.SaveThread("thread", "registered-project", "Archived thread", "thread-archive", false, DateTime.UtcNow, DateTime.UtcNow);
        _db.SetThreadArchived("thread", true);
        _db.Execute("UPDATE ConversationState SET IsArchived=1 WHERE Id='archived'");
        var search = new CliSearchService(_db);
        Assert.Equal("active", Assert.Single(Search(search, "uniquefilter", limit: 1).Hits).StateId);
        Assert.Equal(2, Search(search, "uniquefilter", archive: "archived").Hits.Count);
        Assert.Equal(3, Search(search, "uniquefilter", archive: "all").Hits.Count);
        _db.SetThreadArchived("thread", false);
        Assert.Equal(2, Search(search, "uniquefilter", cached: true).Hits.Count);
    }

    [Theory]
    [InlineData("needle", "needle")]
    [InlineData("needle missing", "needle")]
    [InlineData("+++", "+++")]
    public void Paging_has_no_duplicate_hits_and_never_changes_fallback_strategy_on_an_empty_page(string query, string content)
    {
        Save("many", Enumerable.Repeat(content, 55).ToArray());
        var search = new CliSearchService(_db);
        var first = Search(search, query, limit: 20);
        var second = Search(search, query, offset: 20, cached: true);
        var third = Search(search, query, offset: 40, cached: true);
        Assert.True(first.HasMore); Assert.True(second.HasMore); Assert.False(third.HasMore);
        Assert.Equal(55, first.Hits.Concat(second.Hits).Concat(third.Hits).Select(hit => hit.MessageId).Distinct().Count());
        Assert.Empty(Search(search, query, offset: 60, cached: true).Hits);
    }

    [Fact]
    public void Exhausted_AND_page_does_not_repeat_OR_only_matches()
    {
        Save("chat", "needle specific", "needle alone");
        var search = new CliSearchService(_db);
        Assert.Single(Search(search, "needle specific", limit: 1).Hits);
        Assert.Empty(Search(search, "needle specific", offset: 1, limit: 1).Hits);
    }

    [Fact]
    public void Held_index_lease_fails_closed_and_cached_results_are_explicitly_unchecked()
    {
        Save("chat", "needle");
        var search = new CliSearchService(_db);
        Search(search, "needle");
        using var lease = new FileStream(SearchDatabase.PathFor(_db.DatabasePath) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<InvalidOperationException>(() => Search(search, "needle"));
        Assert.Equal("unchecked", Search(search, "needle", cached: true).Freshness);
    }

    [Fact]
    public void Cached_search_does_not_create_an_empty_index_and_claim_no_matches()
    {
        Save("chat", "needle");
        var search = new CliSearchService(_db);
        Assert.Throws<InvalidOperationException>(() => Search(search, "needle", cached: true));
        Assert.False(File.Exists(SearchDatabase.PathFor(_db.DatabasePath)));
        Assert.False(File.Exists(SearchDatabase.PathFor(_db.DatabasePath) + ".lock"));
    }

    [Fact]
    public void Legacy_null_revision_is_indexed_and_a_failed_index_write_is_reported_and_recoverable()
    {
        Save("chat", "needle");
        _db.Execute("UPDATE ConversationState SET Revision=NULL WHERE Id='chat'");
        var path = SearchDatabase.PathFor(_db.DatabasePath);
        using (var index = new SearchDatabase(path, _db.DatabasePath, true))
            index.Execute("CREATE TRIGGER reject_index BEFORE INSERT ON IndexProgress BEGIN SELECT RAISE(FAIL, 'Injected index failure'); END");
        var search = new CliSearchService(_db);
        Assert.Throws<SqliteException>(() => Search(search, "needle"));
        using (var index = new SearchDatabase(path, _db.DatabasePath, true))
        {
            Assert.Equal(0, index.ExecuteScalar<long>("SELECT COUNT(*) FROM IndexProgress"));
            Assert.Equal(0, index.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationSearch"));
            index.Execute("DROP TRIGGER reject_index");
        }
        Assert.Single(Search(search, "needle").Hits);
        Assert.Single(Search(search, "needle").Hits);
    }

    [Fact]
    public void Legacy_thread_separators_preserve_archive_project_and_history_identity()
    {
        Save("project/chat.json", "specificneedle");
        _db.SaveProject("legacy-project", "Legacy", CliTestEnvironment.HomeDirectory);
        _db.SaveThread("thread", "legacy-project", "Legacy", "project\\chat.json", false, DateTime.UtcNow, DateTime.UtcNow);
        _db.SetThreadArchived("thread", true);
        _db.Execute("UPDATE ConversationState SET ProjectId=NULL WHERE Id='project/chat.json'");
        var search = new CliSearchService(_db);
        Assert.Empty(search.Search("specificneedle", 0, 20, "legacy-project", "active", "all", false, default).Hits);
        Assert.Single(search.Search("specificneedle", 0, 20, "legacy-project", "archived", "all", false, default).Hits);
        Assert.Equal("project/chat.json", new CliHistoryService(_db).Read("thread", false, 0, 20, null, 0, 4000, default).StateId);
    }

    [Fact]
    public void Search_snippets_remain_bounded_for_a_single_huge_token()
    {
        Save("chat", new string('a', 50000));
        var search = new CliSearchService(_db);
        Assert.InRange(Assert.Single(Search(search, new string('a', 100) + "*").Hits).MarkedSnippet.Length, 1, 1600);
    }

    [Fact]
    public void History_pages_complete_raw_store_and_chapters_by_exact_ids_even_after_projection_compaction()
    {
        Save("chat", "live context");
        _db.RecordFullTranscript("chat", Enumerable.Range(0, 125).Select(i => new Dictionary<string, object?>
            { ["messageId"] = "full-" + i, ["role"] = "assistant", ["content"] = "Original " + i }).ToList(), ["Chapter one", "Chapter two"]);
        var history = new CliHistoryService(_db);
        var first = history.Read("chat", false, 0, 100, null, 0, 4000, default);
        Assert.Equal("full", first.Store); Assert.True(first.HasMore); Assert.Equal(100, first.Messages.Count);
        var last = history.Read("chat", false, 100, 100, null, 0, 4000, default);
        Assert.False(last.HasMore); Assert.Equal(25, last.Messages.Count);
        Assert.Equal("Original 124", last.Messages[^1].Content);
        Assert.Equal("Original 110", Assert.Single(history.Read("chat", false, 0, 1, "full-110", 0, 4000, default).Messages).Content);
        _db.SetMemoryTag("chat", "full-110", 8);
        _db.SetMemoryTag("chat", "full-111", 2);
        var chapters = history.Read("chat", true, 0, 1, null, 0, 4000, default);
        Assert.True(chapters.HasMore);
        Assert.Equal("Chapter one", Assert.Single(chapters.Messages).Content);
        var search = new CliSearchService(_db);
        Assert.Equal(8, Assert.Single(Search(search, "\"Original 110\"").Hits).Importance);
        var hit = Assert.Single(Search(search, "\"Chapter two\"", origin: "compressed").Hits);
        Assert.Equal("Chapter two", Assert.Single(history.Read(hit.StateId, true, 0, 1, hit.MessageId, 0, 4000, default).Messages).Content);
    }

    [Fact]
    public void Legacy_projection_JSON_and_large_body_windows_are_bounded_without_dropping_UNICODE()
    {
        Save("json-only", "α😀" + new string('x', 100000));
        var history = new CliHistoryService(_db);
        var first = history.Read("json-only", false, 0, 1, null, 0, 2, default);
        Assert.Equal("json", first.Store); Assert.Equal("α😀", Assert.Single(first.Messages).Content); Assert.True(first.Messages[0].HasMoreContent);
        Assert.Equal(100002, first.Messages[0].ContentLength); // SQLite counts Unicode scalar values.
        var tail = history.Read("json-only", false, 0, 1, "message-0", 100000, 20, default);
        Assert.Equal("xx", Assert.Single(tail.Messages).Content); Assert.False(tail.Messages[0].HasMoreContent);
        _db.ReplaceConversationMessages("json-only", [new Dictionary<string, object?> { ["messageId"] = "old-row", ["role"] = "user", ["content"] = "Normalized legacy row" }]);
        Assert.Equal("projection", history.Read("json-only", false, 0, 20, null, 0, 4000, default).Store);
        Assert.Throws<ArgumentException>(() => history.Read("json-only", false, 0, 20, "not-found", 0, 4000, default));
        _db.Execute("UPDATE ConversationState SET State='corrupt' WHERE Id='json-only'");
        Assert.Equal("Normalized legacy row", Assert.Single(history.Read("json-only", false, 0, 20, null, 0, 4000, default).Messages).Content);
        Save("corrupt"); _db.Execute("UPDATE ConversationState SET State='corrupt' WHERE Id='corrupt'");
        Assert.Throws<InvalidOperationException>(() => history.Read("corrupt", false, 0, 20, null, 0, 4000, default));
    }

    [Fact]
    public void Precancelled_search_and_history_do_not_claim_success()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var search = new CliSearchService(_db);
        Assert.Throws<OperationCanceledException>(() => search.Search("needle", 0, 20, null, "all", "all", false, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => new CliHistoryService(_db).Read("missing", false, 0, 20, null, 0, 4000, cancelled.Token));
    }

    [Fact]
    public async Task Interactive_search_waits_for_the_existing_owner_and_observes_changes_and_deletions()
    {
        Save("chat", "needle original");
        using var index = new SearchDatabase(SearchDatabase.PathFor(_db.DatabasePath), _db.DatabasePath, true);
        using var core = new ConversationSearchService(index, _db);
        using var worker = new SearchIndexer(core, index, _db, new() { QuietPeriod = TimeSpan.Zero, HookSystemEvents = false });
        Assert.True(worker.TryStart());
        var search = new CliSearchService(_db);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            Assert.Single((await search.SearchInteractiveAsync("needle", 0, 20, null, "all", "all", worker, timeout.Token)).Hits);
            Save("chat", "replacement");
            Assert.Empty((await search.SearchInteractiveAsync("needle", 0, 20, null, "all", "all", worker, timeout.Token)).Hits);
            Assert.Single((await search.SearchInteractiveAsync("replacement", 0, 20, null, "all", "all", worker, timeout.Token)).Hits);
            _db.Execute("DELETE FROM ConversationState WHERE Id='chat'");
            Assert.Empty((await search.SearchInteractiveAsync("replacement", 0, 20, null, "all", "all", worker, timeout.Token)).Hits);
        }
        finally { await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
    }

    [Fact]
    public async Task Interactive_search_cancelled_while_owner_is_busy_never_reports_stale_results_as_current()
    {
        Save("chat", "original");
        using var index = new SearchDatabase(SearchDatabase.PathFor(_db.DatabasePath), _db.DatabasePath, true);
        using var core = new ConversationSearchService(index, _db);
        using var worker = new SearchIndexer(core, index, _db, new() { QuietPeriod = TimeSpan.Zero, HookSystemEvents = false });
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.Indexed += (_, id) => { if (id == "chat") { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); } };
        Assert.True(worker.TryStart());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Save("chat", "changed");
            using var cancelled = new CancellationTokenSource();
            var search = new CliSearchService(_db).SearchInteractiveAsync("changed", 0, 20, null, "all", "all", worker, cancelled.Token);
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (worker.Pending == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.True(worker.Pending > 0); Assert.False(search.IsCompleted);
            cancelled.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        }
        finally { release.Set(); await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
    }

    [Fact]
    public async Task Interactive_search_refuses_an_indexer_for_another_database()
    {
        using var foreign = new SearchDatabase(Path.Combine(Path.GetDirectoryName(_db.DatabasePath)!, "foreign.search.db"), _db.DatabasePath, true);
        using var core = new ConversationSearchService(foreign, _db);
        using var worker = new SearchIndexer(core, foreign, _db);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new CliSearchService(_db).SearchInteractiveAsync("needle", 0, 20, null, "all", "all", worker, default));
        Assert.Contains("another profile", error.Message);
    }

    [Theory]
    [InlineData("search", "query", "--limit", "101")]
    [InlineData("search", "query", "--origin", "bad")]
    [InlineData("search", "query", "--archive", "bad")]
    [InlineData("search", "query", "--cached", "--cached")]
    [InlineData("chat", "history", "id", "--max-chars", "16001")]
    [InlineData("chat", "history", "id", "--offset", "-1")]
    [InlineData("chat", "history", "id", "--limit", "2", "--limit", "2")]
    [InlineData("search", "query", "--chapters")]
    public void Invalid_arguments_fail_before_services(params string[] args) => Assert.Throws<ArgumentException>(() => CliCommandLine.Parse(args));

    public void Dispose() => _db.Dispose();
}
