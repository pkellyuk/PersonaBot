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
/// Context compaction is lossy by design, and until now the loss became permanent on the save
/// that followed: the live message table is rewritten from the compacted context. These pin the
/// full-transcript store that sits beside it - every message ever saved, plus every summary the
/// compressor wrote - and the rule that search tags each hit as raw or compressed rather than
/// blending the two.
/// </summary>
[Collection("semantic-search-statics")]
public sealed class FullTranscriptTests : IDisposable
{
    private const string SummaryHeader = "[Compressed conversation summary]";

    private readonly string _directory;
    private readonly ConfigDatabase _source;
    private readonly SearchDatabase _search;
    private readonly ConversationSearchService _service;

    public FullTranscriptTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-fulltranscript-tests", Guid.NewGuid().ToString("N"));
        _source = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _search = new SearchDatabase(SearchDatabase.PathFor(_source.DatabasePath), _source.DatabasePath, writable: true);
        _service = new ConversationSearchService(_search, _source);

        // The bag-of-words stand-in's distances are not the model's; the floor was set from
        // the model. Lift it here so these tests exercise the plumbing, not the calibration.
        ConversationSearchService.MaxSemanticDistance = 2.0;
    }

    public void Dispose()
    {
        ConversationSearchService.ConfigureSemanticSearch(null);
        ConversationSearchService.MaxSemanticDistance = 0.45;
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

    // ── The store ─────────────────────────────────────────────────────────

    [Fact]
    public void FullTable_KeepsMessagesTheLiveTableDrops_AndStripsTheSummary()
    {
        SaveStateRow("state-1", "session-1");
        var before = new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton."),
            Dict("m1", "user", "The parcel for order 88213 is stuck in the warehouse."),
            Dict("m2", "assistant", "I will raise a ticket with the warehouse team."),
            Dict("m3", "user", "Thanks, keep me posted."),
        };
        _source.ReplaceConversationMessages("state-1", before);
        Assert.Equal(4, _source.UpsertFullConversationMessages("state-1", before));

        // Compaction: the summary is merged into the system prompt and the middle is gone.
        var summary = SummaryHeader + "\nEstimated tokens at compaction: 900. Safe threshold: 800.\n- user: parcel 88213 stuck in warehouse\n- assistant: raising a ticket";
        var after = new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton.\n\n" + summary),
            Dict("m3", "user", "Thanks, keep me posted."),
        };
        _source.ReplaceConversationMessages("state-1", after);
        _source.PruneConversationMessagesExcept("state-1", new[] { "sys", "m3" });
        Assert.Equal(0, _source.UpsertFullConversationMessages("state-1", after));
        Assert.True(_source.RecordConversationSummary("state-1", summary));

        Assert.Equal(2, _source.LoadConversationMessages("state-1").Count);

        var full = _source.LoadFullConversationMessages("state-1");
        Assert.Equal(new[] { "sys", "m1", "m2", "m3" }, full.Select(r => r["MessageId"] as string));
        Assert.Equal("You are Automaton.", full[0]["Content"] as string);
        Assert.DoesNotContain(full, r => (r["Content"] as string ?? string.Empty).Contains(SummaryHeader, StringComparison.Ordinal));
    }

    [Fact]
    public void FullTable_RefreshesAStreamingMessageInPlace()
    {
        SaveStateRow("state-1", "session-1");
        _source.UpsertFullConversationMessages("state-1", new List<Dictionary<string, object?>>
        {
            Dict("m1", "user", "question"),
            Dict("m2", "assistant", "the reply, half"),
        });
        _source.UpsertFullConversationMessages("state-1", new List<Dictionary<string, object?>>
        {
            Dict("m1", "user", "question"),
            Dict("m2", "assistant", "the reply, half way through, now complete"),
        });

        var full = _source.LoadFullConversationMessages("state-1");
        Assert.Equal(2, full.Count);
        Assert.Equal("the reply, half way through, now complete", full[1]["Content"] as string);
    }

    [Fact]
    public void Summaries_RecordEachDistinctSummaryOnce_InOrder()
    {
        SaveStateRow("state-1", "session-1");
        var first = SummaryHeader + "\nfirst pass";
        var second = SummaryHeader + "\nsecond pass";

        Assert.True(_source.RecordConversationSummary("state-1", first));
        Assert.False(_source.RecordConversationSummary("state-1", first));
        Assert.True(_source.RecordConversationSummary("state-1", second));
        Assert.False(_source.RecordConversationSummary("state-1", second));

        var rows = _source.LoadConversationSummaries("state-1");
        Assert.Equal(new[] { first, second }, rows.Select(r => r["Content"] as string));
        Assert.Equal(new object[] { 0L, 1L }, rows.Select(r => Convert.ToInt64(r["SummaryIndex"])).Cast<object>());
    }

    [Fact]
    public void FullTranscript_ListsRawMessagesThenSummaries_WithOrigins()
    {
        SaveStateRow("state-1", "session-1");
        _source.UpsertFullConversationMessages("state-1", new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton."),
            Dict("m1", "user", "first"),
            Dict("m2", "assistant", "second"),
        });
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- first and second");

        var transcript = _source.LoadFullTranscript("state-1");

        Assert.Equal(4, transcript.Count);
        Assert.Equal(new[] { "raw", "raw", "raw", "compressed" }, transcript.Select(r => r["Origin"] as string));
        Assert.Equal("system", transcript[3]["Role"] as string);
        Assert.StartsWith(SummaryHeader, transcript[3]["Content"] as string, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(transcript[3]["MessageId"] as string), "a summary entry needs an id the dialog can navigate by");
    }

    /// <summary>
    /// A conversation saved before the full table existed has only its live rows, with the
    /// summary merged into the system prompt. It is presented the same way as a new one.
    /// </summary>
    [Fact]
    public void FullTranscript_SplitsALegacyMergedSummary()
    {
        SaveStateRow("state-1", "session-1");
        var summary = SummaryHeader + "\n- an earlier exchange, condensed";
        _source.ReplaceConversationMessages("state-1", new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton.\n\n" + summary),
            Dict("m9", "user", "the latest message"),
        });

        var transcript = _source.LoadFullTranscript("state-1");

        Assert.Equal(3, transcript.Count);
        Assert.Equal("You are Automaton.", transcript[0]["Content"] as string);
        Assert.Equal("raw", transcript[0]["Origin"] as string);
        Assert.Equal("raw", transcript[1]["Origin"] as string);
        Assert.Equal("compressed", transcript[2]["Origin"] as string);
        Assert.Equal(summary, transcript[2]["Content"] as string);
    }

    /// <summary>
    /// Compaction with no system prompt to merge into makes a system message that is nothing
    /// but the summary. Stripping it leaves nothing raw, and a blank row would be a blank
    /// bubble in the viewer.
    /// </summary>
    [Fact]
    public void ASummaryThatIsTheWholeMessage_LeavesNoBlankRawRow()
    {
        SaveStateRow("state-1", "session-1");
        var summary = SummaryHeader + "\n- everything before this was condensed";
        var messages = new List<Dictionary<string, object?>>
        {
            Dict("s0", "system", summary),
            Dict("m9", "user", "the latest message"),
        };
        _source.ReplaceConversationMessages("state-1", messages);
        var (inserted, recorded) = _source.RecordFullTranscript("state-1", messages, new[] { summary });

        Assert.Equal(1, inserted);
        Assert.Equal(1, recorded);
        var transcript = _source.LoadFullTranscript("state-1");
        Assert.Equal(new[] { "raw", "compressed" }, transcript.Select(r => r["Origin"] as string));
        Assert.DoesNotContain(transcript, r => string.IsNullOrWhiteSpace(r["Content"] as string));

        // And the same when only legacy live rows exist.
        _source.Execute("DELETE FROM ConversationMessagesFull WHERE StateId = 'state-1'");
        _source.Execute("DELETE FROM ConversationSummaries WHERE StateId = 'state-1'");
        var legacy = _source.LoadFullTranscript("state-1");
        Assert.Equal(new[] { "raw", "compressed" }, legacy.Select(r => r["Origin"] as string));
        Assert.DoesNotContain(legacy, r => string.IsNullOrWhiteSpace(r["Content"] as string));

        var (split, origins) = ConversationSearchService.SplitForIndexing(new List<Message>
        {
            new() { Id = "s0", Role = "system", Content = summary },
        });
        Assert.Single(split);
        Assert.Equal(new[] { "compressed" }, origins);
    }

    [Fact]
    public void RecordFullTranscript_WritesMessagesAndSummariesTogether_AndDeduplicatesSummaries()
    {
        SaveStateRow("state-1", "session-1");
        var summary = SummaryHeader + "\n- the gist";
        var messages = new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton.\n\n" + summary),
            Dict("m9", "user", "latest"),
        };

        var first = _source.RecordFullTranscript("state-1", messages, new[] { summary });
        var second = _source.RecordFullTranscript("state-1", messages, new[] { summary });

        Assert.Equal((2, 1), first);
        Assert.Equal((0, 0), second);
        Assert.Equal("You are Automaton.", _source.LoadFullConversationMessages("state-1")[0]["Content"] as string);
        Assert.Single(_source.LoadConversationSummaries("state-1"));
    }

    [Fact]
    public void SearchDatabase_UpgradesAFileFromBeforeVectorProgressExisted()
    {
        var directory = Path.Combine(_directory, "older");
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.db");
        using (var config = new ConfigDatabase(configPath))
        {
            _ = config.DatabasePath;
        }

        var searchPath = SearchDatabase.PathFor(configPath);
        using (var legacy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = searchPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
        {
            legacy.Open();
            using var create = legacy.CreateCommand();
            create.CommandText = @"
                CREATE VIRTUAL TABLE ConversationSearch USING fts5(StateId UNINDEXED, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp, tokenize='porter unicode61');
                CREATE VIRTUAL TABLE DreamConversationSearch USING fts5(StateId UNINDEXED, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp, tokenize='porter unicode61');
                CREATE TABLE IndexProgress (Source TEXT NOT NULL, Id TEXT NOT NULL, FtsRevision TEXT, SourceUpdatedAt TEXT, SourceRevision INTEGER, SourceLength INTEGER, IndexedAt TEXT, PRIMARY KEY (Source, Id));
                INSERT INTO IndexProgress (Source, Id, FtsRevision) VALUES ('chat', 's', 'abc');";
            create.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var upgraded = new SearchDatabase(searchPath, configPath, writable: true);

        Assert.Contains("Origin", upgraded.Query("PRAGMA table_info(ConversationSearch)").Select(r => r["name"] as string));
        Assert.All(upgraded.Query("SELECT FtsRevision FROM IndexProgress"), r => Assert.Null(r["FtsRevision"]));
        Assert.Empty(upgraded.Query("SELECT Id FROM VectorProgress"));
    }

    [Fact]
    public void DeletingTheConversation_TakesTheFullRowsAndSummariesWithIt()
    {
        SaveStateRow("state-1", "session-1");
        _source.UpsertFullConversationMessages("state-1", new List<Dictionary<string, object?>> { Dict("m1", "user", "gone soon") });
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- gone soon");

        _source.Execute("DELETE FROM ConversationState WHERE Id = 'state-1'");

        Assert.Empty(_source.LoadFullConversationMessages("state-1"));
        Assert.Empty(_source.LoadConversationSummaries("state-1"));
    }

    // ── Helpers the index relies on ───────────────────────────────────────

    [Fact]
    public void StripAndExtract_AreExactInverses()
    {
        var prompt = "You are Automaton.";
        var summary = SummaryHeader + "\n- the gist";
        var merged = CompressionSupport.MergeSummary(prompt, summary);

        Assert.Equal(prompt, CompressionSupport.StripSummary(merged));
        Assert.Equal(summary, CompressionSupport.ExtractSummary(merged));
        Assert.Null(CompressionSupport.ExtractSummary(prompt));
        Assert.Equal(prompt, CompressionSupport.StripSummary(prompt));
    }

    [Fact]
    public void SplitForIndexing_MovesTheSummaryToTheEndAsCompressed()
    {
        var messages = new List<Message>
        {
            new() { Id = "sys", Role = "system", Content = CompressionSupport.MergeSummary("You are Automaton.", SummaryHeader + "\n- gist") },
            new() { Id = "m1", Role = "user", Content = "hello" },
        };

        var (split, origins) = ConversationSearchService.SplitForIndexing(messages);

        Assert.Equal(3, split.Count);
        Assert.Equal(new[] { "raw", "raw", "compressed" }, origins);
        Assert.Equal("You are Automaton.", split[0].Content);
        Assert.Equal(SummaryHeader + "\n- gist", split[2].Content);
    }

    [Fact]
    public void Fingerprint_MovesWhenOnlyTheOriginChanges()
    {
        var messages = new List<Message> { new() { Role = "system", Content = "same words" } };

        var raw = ConversationSearchService.Fingerprint("{}", messages, new[] { SearchOrigins.Raw });
        var compressed = ConversationSearchService.Fingerprint("{}", messages, new[] { SearchOrigins.Compressed });

        Assert.NotEqual(raw, compressed);
        Assert.Equal(raw, ConversationSearchService.Fingerprint("{}", messages));
    }

    [Fact]
    public void Chunker_EmbedsASummaryAndTagsItCompressed_ButStillSkipsARawSystemPrompt()
    {
        var state = new ConversationState
        {
            SessionId = "session-1",
            Messages = new List<Message>
            {
                new() { Id = "sys", Role = "system", Content = "a system prompt that is boilerplate across every conversation" },
                new() { Id = "m1", Role = "user", Content = "the first question about the search index and how it is written" },
                new() { Id = "s1", Role = "system", Content = SummaryHeader + "\n- the user asked how the search index is written" },
            },
        };

        var chunks = TranscriptChunker.Chunk(ConversationSearchService.ChatSource, "state-1", state, new[] { "raw", "raw", "compressed" });

        Assert.Equal(2, chunks.Count);
        Assert.Equal(new[] { 1, 2 }, chunks.Select(c => c.MessageIndex));
        Assert.Equal(new[] { SearchOrigins.Raw, SearchOrigins.Compressed }, chunks.Select(c => c.Origin));
    }

    // ── The index ─────────────────────────────────────────────────────────

    [Fact]
    public void Index_TagsEveryHitRawOrCompressed_AndReturnsBothForTheSameFact()
    {
        SaveCompactedConversation("state-1", "session-1");

        Assert.True(_service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1"));

        var hits = _service.SearchMessages("warehouse");
        var raw = hits.Where(h => h.Origin == SearchOrigins.Raw).ToList();
        var compressed = hits.Where(h => h.Origin == SearchOrigins.Compressed).ToList();

        Assert.NotEmpty(raw);
        Assert.Single(compressed);
        Assert.Contains(raw, h => h.Role == "user");
        Assert.Equal("system", compressed[0].Role);

        // The summary sits after every raw message, and its position says so.
        Assert.Equal(4, compressed[0].MessageIndex);
        Assert.All(raw, h => Assert.True(h.MessageIndex >= 0 && h.MessageIndex < 4));
    }

    [Fact]
    public void ConversationResult_CarriesTheOriginOfItsBestMatch()
    {
        SaveCompactedConversation("state-1", "session-1");
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        // "posted" is only in a raw message; "condensed" is only in the summary.
        var rawOnly = Assert.Single(_service.Search("posted"));
        var summaryOnly = Assert.Single(_service.Search("condensed"));

        Assert.Equal(SearchOrigins.Raw, rawOnly.Origin);
        Assert.Equal(SearchOrigins.Compressed, summaryOnly.Origin);
    }

    /// <summary>
    /// The dialog's tick boxes: raw only, summaries only, both, or neither. The filter is in
    /// the query, so the hit limit is spent on wanted rows, and an empty selection finds nothing.
    /// </summary>
    [Fact]
    public async Task SearchMessages_HonoursTheOriginFilter()
    {
        SaveCompactedConversation("state-1", "session-1");
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        var rawOnly = _service.SearchMessages("warehouse", 50, null, new[] { SearchOrigins.Raw });
        var summaryOnly = _service.SearchMessages("warehouse", 50, null, new[] { SearchOrigins.Compressed });
        var both = _service.SearchMessages("warehouse", 50, null, new[] { SearchOrigins.Raw, SearchOrigins.Compressed });
        var none = _service.SearchMessages("warehouse", 50, null, Array.Empty<string>());
        var unspecified = _service.SearchMessages("warehouse", 50, null, null);

        Assert.NotEmpty(rawOnly);
        Assert.All(rawOnly, h => Assert.Equal(SearchOrigins.Raw, h.Origin));
        Assert.Single(summaryOnly);
        Assert.Equal(SearchOrigins.Compressed, summaryOnly[0].Origin);
        Assert.Equal(rawOnly.Count + summaryOnly.Count, both.Count);
        Assert.Equal(both.Count, unspecified.Count);
        Assert.Empty(none);

        // A term only a raw message contains finds nothing when only summaries are ticked,
        // whichever path (FTS or the literal-substring fallback) answers it.
        var literal = _service.SearchMessages("posted", 50, null, new[] { SearchOrigins.Compressed });
        Assert.Empty(literal);

        // And the hybrid entry point carries it to both halves.
        var hybrid = await _service.SearchMessagesAsync("warehouse", 50, semantic: false, origins: new[] { SearchOrigins.Compressed });
        Assert.Single(hybrid);
        Assert.Equal(SearchOrigins.Compressed, hybrid[0].Origin);
    }

    /// <summary>
    /// The date range is about when a conversation was active - its first save to its last -
    /// because message rows are rewritten on every save and carry no send time.
    /// </summary>
    [Fact]
    public void SearchMessages_HonoursTheDateRange_OnConversationActivity()
    {
        SaveCompactedConversation("state-1", "session-1");
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        // Active from 1 to 3 March 2026.
        _source.Execute("UPDATE ConversationState SET CreatedAt = '2026-03-01T09:00:00.0000000+00:00', UpdatedAt = '2026-03-03T17:00:00.0000000Z' WHERE Id = 'state-1'");

        DateTimeOffset Day(int d) => new(2026, 3, d, 12, 0, 0, TimeSpan.Zero);

        Assert.NotEmpty(_service.SearchMessages("warehouse", 50, null, null, new SearchDateRange(Day(2), Day(2))));
        Assert.NotEmpty(_service.SearchMessages("warehouse", 50, null, null, new SearchDateRange(Day(3), null)));
        Assert.NotEmpty(_service.SearchMessages("warehouse", 50, null, null, new SearchDateRange(null, Day(1))));
        Assert.Empty(_service.SearchMessages("warehouse", 50, null, null, new SearchDateRange(Day(4), null)));
        Assert.Empty(_service.SearchMessages("warehouse", 50, null, null, new SearchDateRange(null, new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero))));
        Assert.Equal(
            _service.SearchMessages("warehouse", 50, null, null, default).Count,
            _service.SearchMessages("warehouse", 50, null, null, new SearchDateRange(Day(1), Day(3))).Count);
    }

    /// <summary>
    /// A reader's tag on a memory - 0 irrelevant to 10 important - is stored against the message
    /// and comes back on every search hit for it, both the message-level and the
    /// conversation-level shapes.
    /// </summary>
    [Fact]
    public void MemoryTags_AreStoredPerMessage_AndReturnedOnHits()
    {
        SaveCompactedConversation("state-1", "session-1");
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        Assert.True(_source.SetMemoryTag("state-1", "m3", 8));
        Assert.False(_source.SetMemoryTag("state-1", "m3", 11));
        Assert.False(_source.SetMemoryTag("state-1", "m3", -1));
        Assert.True(_source.SetMemoryTag("state-1", "m3", 9));

        var hit = _service.SearchMessages("posted").Single();
        Assert.Equal(9, hit.Importance);

        var untagged = _service.SearchMessages("condensed").Single();
        Assert.Null(untagged.Importance);

        var conversation = _service.Search("posted").Single();
        Assert.Equal("state-1", conversation.StateId);
        Assert.Equal("m3", conversation.MessageId);
        Assert.Equal(9, conversation.Importance);

        Assert.True(_source.ClearMemoryTag("state-1", "m3"));
        Assert.Null(_service.SearchMessages("posted").Single().Importance);

        _source.SetMemoryTag("state-1", "m3", 0);
        _source.Execute("DELETE FROM ConversationState WHERE Id = 'state-1'");
        Assert.Empty(_source.LoadMemoryTags(new[] { "state-1" }));
    }

    /// <summary>
    /// A fetched page that repeats the word still matches, but what a person said leads. The
    /// first live test put Wikipedia maintenance tags above a real answer for lack of this.
    /// </summary>
    [Fact]
    public void ToolOutput_RanksBehindWhatPeopleSaid_WhenBothMatch()
    {
        SaveStateRow("state-1", "session-1");
        var messages = new List<Dictionary<string, object?>>
        {
            Dict("t1", "tool", "service service service service"),
            Dict("u1", "user", "how does the notification service get started"),
        };
        _source.ReplaceConversationMessages("state-1", messages);
        _source.UpsertFullConversationMessages("state-1", messages);
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        var hits = _service.SearchMessages("service");

        Assert.Equal(2, hits.Count);
        Assert.Equal("user", hits[0].Role);
        Assert.Equal("tool", hits[1].Role);
        Assert.Equal("user", _service.Search("service").Single().Role);
    }

    // ── Query shaping, from the second live test ──────────────────────────

    private void SaveAndIndexPlainConversation(string stateId, string sessionId, params string[] roleThenContent)
    {
        SaveStateRow(stateId, sessionId);
        var messages = new List<Dictionary<string, object?>>();
        for (var i = 0; i + 1 < roleThenContent.Length; i += 2)
        {
            messages.Add(Dict($"{stateId}-m{i / 2}", roleThenContent[i], roleThenContent[i + 1]));
        }

        _source.ReplaceConversationMessages(stateId, messages);
        _source.UpsertFullConversationMessages(stateId, messages);
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, stateId);
    }

    [Fact]
    public void Stopwords_AreNotSearchedFor()
    {
        SaveAndIndexPlainConversation("s1", "c1", "user", "the minister was asleep at the wheel over this");
        SaveAndIndexPlainConversation("s2", "c2", "user", "the webview and the log and the other device");

        var hits = _service.SearchMessages("asleep at the wheel");

        Assert.Single(hits);
        Assert.Equal("c1", hits[0].ConversationId);
        Assert.Equal(new[] { "asleep", "wheel" }, ConversationSearchService.MeaningfulTerms("asleep at the wheel"));
        Assert.Equal(new[] { "the" }, ConversationSearchService.MeaningfulTerms("the"));
    }

    [Fact]
    public void NoStemmer_SoStatueDoesNotFindStatus_ButPrefixesStandInForPlurals()
    {
        SaveAndIndexPlainConversation("s1", "c1", "user", "add a golden statue of the president to the scene");
        SaveAndIndexPlainConversation("s2", "c2", "tool", "DSID delivery status fields and the order status");
        SaveAndIndexPlainConversation("s3", "c3", "user", "how are the notification services wired up");

        Assert.Equal("c1", _service.SearchMessages("statue").Single().ConversationId);
        Assert.Equal("c2", _service.SearchMessages("status").Single().ConversationId);
        Assert.Equal("c3", _service.SearchMessages("service").Single().ConversationId);
    }

    [Fact]
    public void ANonsenseQuery_DoesNotComeBackWithEverythingThatSharedOneWord()
    {
        SaveAndIndexPlainConversation("s1", "c1", "user", "the treatment of religious minorities in the region");
        SaveAndIndexPlainConversation("s2", "c2", "user", "authentication treatment for the loonies");
        SaveAndIndexPlainConversation("s3", "c3", "user", "a fracture treatment plan for a bird with a broken beak");

        var hits = _service.SearchMessages("penguin beak fracture treatment");

        var single = Assert.Single(hits);
        Assert.Equal("c3", single.ConversationId);
    }

    [Fact]
    public void ImagePlaceholders_AreNotIndexed()
    {
        SaveAndIndexPlainConversation("s1", "c1", "user", "[image from cu_zoom_out removed]", "assistant", "the zoom out removed the toolbar");

        var hits = _service.SearchMessages("removed");

        Assert.Single(hits);
        Assert.Equal("assistant", hits[0].Role);
        Assert.True(ConversationSearchService.IsPlaceholderContent(" [image from cu_screenshot removed] "));
        Assert.False(ConversationSearchService.IsPlaceholderContent("the image was removed"));
    }

    [Fact]
    public void SearchDatabase_RebuildsAStemmedIndex_WithoutTouchingVectors()
    {
        var directory = Path.Combine(_directory, "stemmed");
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.db");
        using (var config = new ConfigDatabase(configPath))
        {
            _ = config.DatabasePath;
        }

        var searchPath = SearchDatabase.PathFor(configPath);
        using (var legacy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = searchPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
        {
            legacy.Open();
            using var create = legacy.CreateCommand();
            create.CommandText = @"
                CREATE VIRTUAL TABLE ConversationSearch USING fts5(StateId UNINDEXED, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp, MessageId UNINDEXED, MessageIndex UNINDEXED, Origin UNINDEXED, tokenize='porter unicode61');
                CREATE VIRTUAL TABLE DreamConversationSearch USING fts5(StateId UNINDEXED, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp, MessageId UNINDEXED, MessageIndex UNINDEXED, Origin UNINDEXED, tokenize='porter unicode61');
                CREATE TABLE IndexProgress (Source TEXT NOT NULL, Id TEXT NOT NULL, FtsRevision TEXT, SourceUpdatedAt TEXT, SourceRevision INTEGER, SourceLength INTEGER, IndexedAt TEXT, PRIMARY KEY (Source, Id));
                CREATE TABLE VectorProgress (Source TEXT NOT NULL, Id TEXT NOT NULL, Generation INTEGER NOT NULL, VecRevision TEXT, VecFingerprint TEXT, ChunkCount INTEGER, IndexedAt TEXT, PRIMARY KEY (Source, Id, Generation));
                INSERT INTO IndexProgress (Source, Id, FtsRevision) VALUES ('chat', 's', 'abc');
                INSERT INTO VectorProgress (Source, Id, Generation, VecRevision) VALUES ('chat', 's', 1, 'abc');";
            create.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var upgraded = new SearchDatabase(searchPath, configPath, writable: true);

        var sql = upgraded.Query("SELECT sql FROM sqlite_master WHERE name = 'ConversationSearch'").Single()["sql"] as string ?? string.Empty;
        Assert.DoesNotContain("porter", sql, StringComparison.OrdinalIgnoreCase);
        Assert.All(upgraded.Query("SELECT FtsRevision FROM IndexProgress"), r => Assert.Null(r["FtsRevision"]));
        Assert.Single(upgraded.Query("SELECT Id FROM VectorProgress"));
    }

    /// <summary>
    /// An FTS rebuild marks every progress row stale. That must not cost the vectors: they were
    /// cut from content the rebuild does not change, and re-embedding 8,000 chunks for a
    /// tokenizer change is an hour on the GPU for nothing. Only a conversation whose progress
    /// row is gone - deleted at the source - loses its vectors.
    /// </summary>
    [Fact]
    public async Task AnFtsRebuild_DoesNotOrphanTheVectors()
    {
        var embeddings = new FakeEmbeddings();
        SaveStateRow("state-1", "session-1");
        var messages = new List<Dictionary<string, object?>>
        {
            Dict("m1", "user", "a message long enough to be embedded and then survive a rebuild"),
        };
        _source.ReplaceConversationMessages("state-1", messages);
        _source.UpsertFullConversationMessages("state-1", messages);

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _search.Query("SELECT Id FROM VectorProgress").Count == 1, "not embedded");
        await WaitForAsync(() => new VectorIndex(_search).ActiveGeneration() != null, "no generation");
        var generation = new VectorIndex(_search).ActiveGeneration()!.Value;
        var chunkTable = VectorIndex.ChunkTable(generation);
        Assert.Single(_search.Query($"SELECT ChunkId FROM {chunkTable}"));

        // The same thing the upgrade and RequestRebuild do.
        _search.Execute("UPDATE IndexProgress SET FtsRevision = NULL, SourceUpdatedAt = NULL, SourceRevision = NULL, SourceLength = NULL");
        indexer.Vectors!.Reconcile();

        Assert.Single(_search.Query($"SELECT ChunkId FROM {chunkTable}"));
        Assert.Single(_search.Query("SELECT Id FROM VectorProgress"));

        // Re-indexing with unchanged content embeds nothing new.
        var calls = embeddings.Calls;
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _search.Query("SELECT Id FROM IndexProgress WHERE FtsRevision IS NOT NULL").Count == 1, "not re-indexed");
        await Task.Delay(200);
        Assert.Equal(calls, embeddings.Calls);

        // A conversation that is actually gone still loses its vectors.
        _source.Execute("DELETE FROM ConversationState WHERE Id = 'state-1'");
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _search.Query("SELECT Id FROM IndexProgress").Count == 0, "progress row not removed");
        indexer.Vectors!.Reconcile();
        Assert.Empty(_search.Query($"SELECT ChunkId FROM {chunkTable}"));
    }

    [Fact]
    public void Reasoning_IsNotIndexed_ButTheReplyAroundItIs()
    {
        SaveAndIndexPlainConversation("s1", "c1",
            "assistant", "<think>Let me fix the query and try again.</think>The parcel was rerouted to the depot.",
            "assistant", "<think>Only reasoning here, nothing said.</think>",
            "assistant", "A reply cut off mid-thought <think>let me fix");

        Assert.Empty(_service.SearchMessages("fix"));
        Assert.Empty(_service.SearchMessages("reasoning"));
        Assert.Single(_service.SearchMessages("depot"));
        Assert.Single(_service.SearchMessages("mid-thought"));
        Assert.Equal("kept", ConversationSearchService.StripReasoning("<THINK>x</THINK> kept"));
        Assert.Equal(string.Empty, ConversationSearchService.StripReasoning("<think>only</think>"));
    }

    [Fact]
    public async Task SemanticHits_BeyondTheFloor_AreDropped()
    {
        var embeddings = new FakeEmbeddings();
        SaveStateRow("state-1", "session-1");
        var messages = new List<Dictionary<string, object?>>
        {
            Dict("m1", "user", "a message long enough to be embedded and then kept out by the floor"),
        };
        _source.ReplaceConversationMessages("state-1", messages);
        _source.UpsertFullConversationMessages("state-1", messages);

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => new VectorIndex(_search).ActiveGeneration() != null, "no generation");
        ConversationSearchService.ConfigureSemanticSearch(embeddings, new ManagedVectorScan(_search));

        var lifted = await _service.SearchMessagesAsync("a message kept out by the floor", origins: Array.Empty<string>());
        Assert.NotEmpty(lifted);

        ConversationSearchService.MaxSemanticDistance = 0.0;
        var floored = await _service.SearchMessagesAsync("a message kept out by the floor", origins: Array.Empty<string>());
        Assert.Empty(floored);
    }

    [Fact]
    public void KeywordHit_CarriesItsRowSoTheDialogNeedNotInferIt()
    {
        SaveCompactedConversation("state-1", "session-1");
        _service.IndexStoredConversation(ConversationSearchService.ChatSource, "state-1");

        var hit = _service.SearchMessages("posted").Single();

        Assert.Equal("state-1", hit.StateId);
        Assert.Equal("m3", hit.MessageId);
        Assert.Equal(3, hit.MessageIndex);
    }

    [Fact]
    public async Task ReIndexing_AfterCompaction_KeepsTheDroppedMessagesSearchable()
    {
        SaveStateRow("state-1", "session-1");
        var before = new List<Dictionary<string, object?>>
        {
            Dict("m1", "user", "the parcel is stuck in the warehouse"),
            Dict("m2", "assistant", "raising a ticket"),
        };
        _source.ReplaceConversationMessages("state-1", before);
        _source.UpsertFullConversationMessages("state-1", before);

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.SearchMessages("warehouse").Count == 1, "first index");

        var after = new List<Dictionary<string, object?>> { Dict("m2", "assistant", "raising a ticket") };
        _source.ReplaceConversationMessages("state-1", after);
        _source.PruneConversationMessagesExcept("state-1", new[] { "m2" });
        _source.UpsertFullConversationMessages("state-1", after);
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- the parcel was stuck in the warehouse");
        _source.Execute("UPDATE ConversationState SET Revision = Revision + 1, UpdatedAt = @Now WHERE Id = 'state-1'",
            new SqliteParameter("@Now", DateTime.UtcNow.AddSeconds(1).ToString("O")));

        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.SearchMessages("warehouse").Count == 2, "re-index after compaction");

        var hits = _service.SearchMessages("warehouse");
        Assert.Contains(hits, h => h.Origin == SearchOrigins.Raw && h.MessageId == "m1");
        Assert.Contains(hits, h => h.Origin == SearchOrigins.Compressed);
    }

    [Fact]
    public async Task SemanticHit_CarriesTheChunkOrigin()
    {
        var embeddings = new FakeEmbeddings();
        SaveStateRow("state-1", "session-1");
        var messages = new List<Dictionary<string, object?>>
        {
            Dict("m1", "user", "an opening question that is long enough to be embedded on its own"),
            Dict("m2", "assistant", "an answer that is also long enough to be embedded on its own"),
        };
        _source.ReplaceConversationMessages("state-1", messages);
        _source.UpsertFullConversationMessages("state-1", messages);
        _source.RecordConversationSummary("state-1", SummaryHeader + "\n- the warehouse parcel ticket was raised for the stuck order");

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _search.Query("SELECT Id FROM VectorProgress").Count >= 1, "not embedded");
        await WaitForAsync(() => new VectorIndex(_search).ActiveGeneration() != null, "no generation");

        ConversationSearchService.ConfigureSemanticSearch(embeddings, new ManagedVectorScan(_search));
        var hits = await _service.SearchMessagesAsync("warehouse parcel ticket stuck order");

        var semantic = hits.First(h => h.MatchKind != MatchKinds.Lexical);
        Assert.Equal(SearchOrigins.Compressed, semantic.Origin);
        Assert.Equal(2, semantic.MessageIndex);

        // By meaning stands alone: with no keyword source ticked, the semantic hits still come
        // back, and only they do.
        var alone = await _service.SearchMessagesAsync("warehouse parcel ticket stuck order", origins: Array.Empty<string>());
        Assert.NotEmpty(alone);
        Assert.All(alone, h => Assert.Equal(MatchKinds.Semantic, h.MatchKind));
    }

    /// <summary>
    /// A virtual table cannot gain a column. An index built before Origin existed is dropped on
    /// open and its progress cleared, so the first reconciliation rebuilds it.
    /// </summary>
    [Fact]
    public void SearchDatabase_RebuildsAnIndexBuiltBeforeOriginExisted()
    {
        var directory = Path.Combine(_directory, "legacy");
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.db");
        using (var config = new ConfigDatabase(configPath))
        {
            _ = config.DatabasePath;
        }

        var searchPath = SearchDatabase.PathFor(configPath);
        using (var legacy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = searchPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
        {
            legacy.Open();
            using var create = legacy.CreateCommand();
            create.CommandText = @"
                CREATE VIRTUAL TABLE ConversationSearch USING fts5(StateId UNINDEXED, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp, tokenize='porter unicode61');
                CREATE VIRTUAL TABLE DreamConversationSearch USING fts5(StateId UNINDEXED, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp, tokenize='porter unicode61');
                CREATE TABLE IndexProgress (Source TEXT NOT NULL, Id TEXT NOT NULL, FtsRevision TEXT, SourceUpdatedAt TEXT, SourceRevision INTEGER, SourceLength INTEGER, IndexedAt TEXT, PRIMARY KEY (Source, Id));
                CREATE TABLE VectorProgress (Source TEXT NOT NULL, Id TEXT NOT NULL, Generation INTEGER NOT NULL, VecRevision TEXT, VecFingerprint TEXT, ChunkCount INTEGER, IndexedAt TEXT, PRIMARY KEY (Source, Id, Generation));
                INSERT INTO ConversationSearch (StateId, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp) VALUES ('s', 'c', 'c', 'c', NULL, 'user', 'old shape', 'now');
                INSERT INTO IndexProgress (Source, Id, FtsRevision) VALUES ('chat', 's', 'abc');";
            create.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var upgraded = new SearchDatabase(searchPath, configPath, writable: true);

        var columns = upgraded.Query("PRAGMA table_info(ConversationSearch)").Select(r => r["name"] as string).ToList();
        Assert.Contains("Origin", columns);
        Assert.All(upgraded.Query("SELECT FtsRevision FROM IndexProgress"), r => Assert.Null(r["FtsRevision"]));
        Assert.Empty(upgraded.Query("SELECT StateId FROM ConversationSearch"));
    }

    // ── Harness ───────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Dict(string id, string role, string content) => new()
    {
        ["messageId"] = id,
        ["role"] = role,
        ["content"] = content,
        ["parts"] = null,
    };

    private void SaveStateRow(string stateId, string sessionId)
    {
        var state = new ConversationState { SessionId = sessionId };
        var now = DateTime.UtcNow.ToString("O");
        _source.Execute(@"
            INSERT INTO ConversationState (Id, State, SessionId, Revision, CreatedAt, UpdatedAt)
            VALUES (@Id, @State, @Session, 1, @Now, @Now)",
            new SqliteParameter("@Id", stateId),
            new SqliteParameter("@State", JsonSerializer.Serialize(state)),
            new SqliteParameter("@Session", sessionId),
            new SqliteParameter("@Now", now));
    }

    /// <summary>
    /// A conversation after one compaction: four raw messages in the full table, the live table
    /// holding only the summary-bearing system prompt and the last user turn, and the summary
    /// recorded. "warehouse" appears in a dropped message and in the summary; "posted" only in
    /// a kept raw message; "condensed" only in the summary.
    /// </summary>
    private void SaveCompactedConversation(string stateId, string sessionId)
    {
        SaveStateRow(stateId, sessionId);
        var summary = SummaryHeader + "\n- condensed: the parcel for order 88213 was stuck in the warehouse and a ticket was raised";
        var before = new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton."),
            Dict("m1", "user", "The parcel for order 88213 is stuck in the warehouse."),
            Dict("m2", "assistant", "I will raise a ticket with the warehouse team."),
            Dict("m3", "user", "Thanks, keep me posted."),
        };
        _source.UpsertFullConversationMessages(stateId, before);
        _source.ReplaceConversationMessages(stateId, new List<Dictionary<string, object?>>
        {
            Dict("sys", "system", "You are Automaton.\n\n" + summary),
            Dict("m3", "user", "Thanks, keep me posted."),
        });
        _source.RecordConversationSummary(stateId, summary);
    }

    private SearchIndexer NewIndexer()
    {
        return new SearchIndexer(_service, _search, _source, new SearchIndexerOptions
        {
            ReconcileInterval = TimeSpan.FromHours(1),
            QuietPeriod = TimeSpan.Zero,
            HookSystemEvents = false,
            VectorOptions = new VectorWorkerOptions { BatchSize = 4, RetryDelay = TimeSpan.FromMilliseconds(50) },
        });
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

    /// <summary>A bag-of-words stand-in for the embedding server, enough to carry an origin out to a caller.</summary>
    private sealed class FakeEmbeddings : IEmbeddingClient
    {
        private const int Dimensions = 16;

        public FakeEmbeddings()
        {
            Contract = new EmbeddingContract(Path.Combine(Path.GetTempPath(), "fake-fulltranscript.gguf"), Dimensions);
        }

        public EmbeddingContract Contract { get; }

        public int Calls { get; private set; }

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
        {
            Calls += texts.Count;
            return Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Vector).ToList());
        }

        public static float[] Vector(string text)
        {
            var vector = new float[Dimensions];
            foreach (var word in (text ?? string.Empty).ToLowerInvariant().Split(new[] { ' ', '\n', '-', ':', ',', '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                uint hash = 2166136261;
                foreach (var c in word)
                {
                    hash = (hash ^ c) * 16777619;
                }

                vector[(int)(hash % Dimensions)] += 1;
            }

            var norm = Math.Sqrt(vector.Sum(v => (double)v * v));
            if (norm > 0)
            {
                for (var i = 0; i < vector.Length; i++)
                {
                    vector[i] = (float)(vector[i] / norm);
                }
            }

            return vector;
        }
    }
}
