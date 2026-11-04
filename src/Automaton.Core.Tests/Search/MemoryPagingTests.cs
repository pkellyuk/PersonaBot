using System.Text.Json;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.Core.Services.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Automaton.Core.Tests.Search;

public sealed class MemoryPagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "automaton-memory-pages", Guid.NewGuid().ToString("N"));
    private readonly ConfigDatabase _db;
    private readonly MemoryPagingService _pages;
    public MemoryPagingTests() { _db = new(Path.Combine(_root, "config.db")); _pages = new(_db); }
    public void Dispose() => _db.Dispose();

    private void Save(string id, params string[] content)
    {
        var state = new ConversationState { SessionId = "shared-session", Messages = content.Select((text, i) => new Message { Id = id + "-" + i, Role = "user", Content = text }).ToList() };
        _db.Execute("""
            INSERT INTO ConversationState(Id,ProjectId,State,SessionId,Revision,CreatedAt,UpdatedAt)
            VALUES(@id,'project',@state,'shared-session',1,@now,@now)
            """, new SqliteParameter("@id", id), new("@state", JsonSerializer.Serialize(state)), new("@now", DateTime.UtcNow.ToString("O")));
    }
    private void Index(params string[] states)
    {
        using var index = new SearchDatabase(SearchDatabase.PathFor(_db.DatabasePath), _db.DatabasePath, true);
        using var search = new ConversationSearchService(index, _db);
        foreach (var id in states) search.IndexStoredConversation(ConversationSearchService.ChatSource, id);
    }

    [Fact]
    public async Task Capability_probe_has_no_index_side_effect_and_legacy_wire_messages_keep_page_null()
    {
        var probe = new MemorySearchPageRequest { Probe = true, Limit = 1 };
        var result = await _pages.SearchAsync("probe", probe, default);
        Assert.Equal(probe, result.Request); Assert.True(result.SupportsSearch); Assert.True(result.SupportsHistory); Assert.Empty(result.Hits);
        Assert.False(File.Exists(SearchDatabase.PathFor(_db.DatabasePath)));
        Assert.Null(JsonSerializer.Deserialize<RememberSearchBody>("{\"query\":\"old\"}")!.Page);
        Assert.Null(JsonSerializer.Deserialize<RememberGetBody>("{\"conversationId\":\"old\"}")!.Page);
        var wire = ConnectionMessageSerializer.CreateEnvelope(ConnectionMessageTypes.RememberSearch, "reader",
            new RememberSearchBody { Query = "probe", Page = probe }, "owner");
        Assert.Equal(probe, ConnectionMessageSerializer.DeserializeBody<RememberSearchBody>(wire)!.Page);
    }

    [Fact]
    public async Task Search_is_bounded_by_owner_project_archive_and_origin_before_paging_even_with_shared_session_ids()
    {
        _db.SaveProject("project", "Owner project", _root);
        Save("active", Enumerable.Repeat("needle", 25).ToArray()); Save("archived", "needle archived");
        _db.SaveThread("archived-thread", "project", "Saved archive", "archived", false, DateTime.UtcNow, DateTime.UtcNow);
        _db.SetThreadArchived("archived-thread", true);
        _db.RecordFullTranscript("archived", [], ["needle chapter"]);
        Index("active", "archived");
        var first = await _pages.SearchAsync("needle", new() { Project = "Owner project" }, default);
        Assert.Equal(20, first.Hits.Count); Assert.True(first.HasMore); Assert.Equal("current", first.Freshness);
        Assert.All(first.Hits, hit => Assert.Equal("active", hit.StateId));
        var last = await _pages.SearchAsync("needle", new() { Offset = 20 }, default);
        Assert.Equal(5, last.Hits.Count); Assert.False(last.HasMore);
        Assert.Equal(25, first.Hits.Concat(last.Hits).Select(hit => hit.MessageId).Distinct().Count());
        var chapter = await _pages.SearchAsync("needle", new() { Archive = "archived", Origin = "compressed" }, default);
        Assert.Equal("archived", Assert.Single(chapter.Hits).StateId);
        Assert.True(chapter.Chats["archived"].Archived); Assert.Equal("Saved archive", chapter.Chats["archived"].Name);
        var read = _pages.History(new() { StateId = "archived", Chapters = true, MessageId = chapter.Hits[0].MessageId }, default);
        Assert.Equal("needle chapter", Assert.Single(read.Data!.Messages).Content);
    }

    [Fact]
    public async Task Missing_or_stale_owner_indexes_are_errors_without_creating_or_rebuilding_them()
    {
        Save("chat", "original");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _pages.SearchAsync("original", new(), default));
        Assert.False(File.Exists(SearchDatabase.PathFor(_db.DatabasePath)));
        Index("chat");
        _db.Execute("UPDATE ConversationState SET Revision=Revision+1 WHERE Id='chat'");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _pages.SearchAsync("original", new(), default));
        Assert.Contains("stale", error.Message);
    }

    [Fact]
    public void History_uses_exact_state_and_message_identity_and_bounded_Unicode_chunks()
    {
        Save("live", "Wrong live namesake"); Save("archive", "α😀" + new string('x', 10000));
        var first = _pages.History(new() { StateId = "archive", MessageId = "archive-0", MaxChars = 2, Limit = 1 }, default);
        Assert.Equal("archive", first.Data!.StateId); Assert.Equal("α😀", Assert.Single(first.Data.Messages).Content);
        Assert.True(first.Data.Messages[0].HasMoreContent);
        var tail = _pages.History(new() { StateId = "archive", MessageId = "archive-0", ContentOffset = 10000, Limit = 1 }, default);
        Assert.Equal("xx", Assert.Single(tail.Data!.Messages).Content);
        Assert.Throws<ArgumentException>(() => _pages.History(new() { StateId = "shared-session" }, default));
        Assert.Throws<ArgumentException>(() => _pages.History(new() { StateId = "archive", MessageId = "live-0" }, default));
    }

    [Theory]
    [InlineData(101, 1)]
    [InlineData(100, 16000)]
    [InlineData(1, 16001)]
    public void Remote_history_rejects_oversized_row_or_aggregate_body_budgets(int limit, int chars)
        => Assert.Throws<ArgumentException>(() => _pages.History(new() { StateId = "missing", Limit = limit, MaxChars = chars }, default));

    [Fact]
    public async Task Unknown_versions_and_cancelled_requests_fail_before_reading_or_building_an_index()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _pages.SearchAsync("query", new() { Version = 2, Probe = true }, default));
        Assert.Throws<ArgumentException>(() => _pages.History(new() { Version = 2 }, default));
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _pages.SearchAsync("query", new() { Probe = true }, stop.Token));
        Assert.False(File.Exists(SearchDatabase.PathFor(_db.DatabasePath)));
    }

    [Theory]
    [InlineData(false, "\n\n", "[Compressed conversation summary]")]
    [InlineData(false, "\r\n\r\n", "[Compressed shorthand context]")]
    [InlineData(true, "\n\n", "[Compressed shorthand context]")]
    [InlineData(true, "\r\n\r\n", "[Compressed conversation summary]")]
    public async Task Embedded_legacy_chapter_hits_open_the_same_exact_id_and_body_as_the_shared_index(bool jsonOnly, string separator, string header)
    {
        var summary = header + "\nlegacysummary α😀";
        var merged = "Original instructions\u2003" + separator + summary + "\u2003\n" + ConversationChapters.IndexHeader + "\n1. Older chapter";
        SaveLegacy("legacy", jsonOnly, new Message { Id = "system", Role = "system", Content = merged },
            new Message { Id = "user", Role = "user", Content = "Raw input" });
        Index("legacy");
        var found = await _pages.SearchAsync("legacysummary", new() { Origin = "compressed" }, default);
        var hit = Assert.Single(found.Hits);
        Assert.Equal(jsonOnly ? "summary/system" : "legacy-summary/legacy/2", hit.MessageId);
        var chapter = _pages.History(new() { StateId = hit.StateId!, Chapters = true, MessageId = hit.MessageId }, default);
        Assert.Equal(summary, Assert.Single(chapter.Data!.Messages).Content);
        var raw = _pages.History(new() { StateId = "legacy", MessageId = "system" }, default);
        Assert.Equal("Original instructions", Assert.Single(raw.Data!.Messages).Content);
        Assert.Equal(merged, _db.ExecuteScalar<string>("SELECT json_extract(State,'$.messages[0].content') FROM ConversationState WHERE Id='legacy'"));
    }

    [Fact]
    public void Summary_only_messages_do_not_shift_synthetic_ids_and_persisted_chapters_take_precedence()
    {
        const string first = "[Compressed conversation summary]\nFirst chapter";
        const string second = "[Compressed shorthand context]\nSecond chapter";
        SaveLegacy("legacy", false, new Message { Id = "only", Role = "system", Content = first },
            new Message { Id = "user", Role = "user", Content = "Input" },
            new Message { Id = "both", Role = "system", Content = "Prompt\n\n" + second });
        var reader = new BoundedConversationHistoryReader(_db);
        var raw = reader.Read("legacy", false, 0, 20, null, 0, 4000, default);
        Assert.Equal(new[] { "user", "both" }, raw.Messages.Select(item => item.MessageId));
        var chapters = reader.Read("legacy", true, 0, 20, null, 0, 4000, default);
        Assert.Equal(new[] { "legacy-summary/legacy/2", "legacy-summary/legacy/3" }, chapters.Messages.Select(item => item.MessageId));
        Assert.Equal(new[] { first, second }, chapters.Messages.Select(item => item.Content));
        var expected = _db.LoadFullTranscript("legacy").Where(item => item["Origin"] as string == "compressed").ToList();
        Assert.Equal(expected.Select(item => (string)item["MessageId"]!), chapters.Messages.Select(item => item.MessageId));
        _db.RecordFullTranscript("legacy", [], ["Authoritative saved chapter"]);
        var saved = reader.Read("legacy", true, 0, 20, null, 0, 4000, default);
        Assert.Equal("Authoritative saved chapter", Assert.Single(saved.Messages).Content);
        Assert.DoesNotContain("legacy-summary", saved.Messages[0].MessageId);
    }

    [Fact]
    public void Legacy_chapter_body_windows_are_bounded_and_markers_in_a_sentence_are_not_summaries()
    {
        var summary = "[Compressed conversation summary]\n" + new string('α', 50000) + "😀tail";
        SaveLegacy("large", true, new Message { Id = "system", Role = "system", Content = summary },
            new Message { Id = "ordinary", Role = "system", Content = "Literal [Compressed conversation summary] in a sentence" });
        var reader = new BoundedConversationHistoryReader(_db);
        var page = reader.Read("large", true, 0, 1, "summary/system", 50000, 100, default);
        Assert.InRange(Assert.Single(page.Messages).Content.Length, 1, 100);
        Assert.Contains("😀tail", page.Messages[0].Content);
        Assert.False(page.Messages[0].HasMoreContent);
        Assert.Single(reader.Read("large", true, 0, 20, null, 0, 4000, default).Messages);
        Assert.Equal("ordinary", Assert.Single(reader.Read("large", false, 0, 20, null, 0, 4000, default).Messages).MessageId);
    }

    [Fact]
    public void Pascal_case_JSON_legacy_messages_use_the_same_summary_ids_and_skip_null_entries()
    {
        Save("pascal");
        var json = JsonSerializer.Serialize(new { SessionId = "session", Messages = new object?[] { null,
            new { Id = "system", Role = "system", Content = "[Compressed shorthand context]\nOld summary" } } });
        _db.Execute("UPDATE ConversationState SET State=@json WHERE Id='pascal'", new SqliteParameter("@json", json));
        var page = new BoundedConversationHistoryReader(_db).Read("pascal", true, 0, 20, null, 0, 4000, default);
        Assert.Equal("summary/system", Assert.Single(page.Messages).MessageId);
        Assert.Empty(new BoundedConversationHistoryReader(_db).Read("pascal", false, 0, 20, null, 0, 4000, default).Messages);
    }

    private void SaveLegacy(string id, bool jsonOnly, params Message[] messages)
    {
        Save(id);
        var state = new ConversationState { SessionId = "shared-session", Messages = messages.ToList() };
        _db.Execute("UPDATE ConversationState SET State=@state WHERE Id=@id", new SqliteParameter("@state", JsonSerializer.Serialize(state)), new("@id", id));
        if (!jsonOnly) _db.ReplaceConversationMessages(id, messages.Select(item => new Dictionary<string, object?>
            { ["messageId"] = item.Id, ["role"] = item.Role, ["content"] = item.Content }).ToList());
    }
}
