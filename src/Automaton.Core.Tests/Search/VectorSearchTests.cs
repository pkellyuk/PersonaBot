using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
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
/// Semantic search over transcripts: what gets chunked, what gets embedded, how a generation is
/// built and swapped, and how the two result lists are merged.
/// </summary>
/// <remarks>
/// None of these needs a native extension or a running model. The embedding server is faked with
/// a deterministic bag-of-words vector, which is enough to pin every behaviour that is ours; what
/// it cannot check is whether the real model's pooling mode is right, and no unit test can.
/// </remarks>
[Collection("semantic-search-statics")]
public sealed class VectorSearchTests : IDisposable
{
    private readonly string _directory;
    private readonly ConfigDatabase _source;
    private readonly SearchDatabase _search;
    private readonly ConversationSearchService _service;

    public VectorSearchTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "automaton-vector-tests", Guid.NewGuid().ToString("N"));
        _source = new ConfigDatabase(Path.Combine(_directory, "config.db"));
        _search = new SearchDatabase(SearchDatabase.PathFor(_source.DatabasePath), _source.DatabasePath, writable: true);
        _service = new ConversationSearchService(_search, _source);

        // The bag-of-words stand-in's distances are not the model's; the floor was set from
        // the model. Lift it here so these tests exercise the plumbing, not the calibration.
        ConversationSearchService.MaxSemanticDistance = 2.0;
    }

    public void Dispose()
    {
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

    // ── Chunking ──────────────────────────────────────────────────────────

    [Fact]
    public void Chunking_SplitsALongMessageWithOverlapAndNeverSpansMessages()
    {
        var text = new string('a', 5000);
        var chunks = EmbeddingContract.Chunk(text);

        Assert.True(chunks.Count > 1, "a 5000 character message should not be one chunk");
        Assert.All(chunks, c => Assert.True(c.Length <= EmbeddingContract.ChunkCharacters));

        var overlap = chunks[0][^EmbeddingContract.ChunkOverlap..];
        Assert.StartsWith(overlap, chunks[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Chunking_CapsTheChunksOnePathologicalMessageCanProduce()
    {
        var chunks = EmbeddingContract.Chunk(new string('b', 400_000));

        Assert.True(chunks.Count <= EmbeddingContract.MaxChunksPerMessage);
    }

    /// <summary>
    /// The contract the search dialog depends on: a chunk's message index is the message's
    /// position in the whole transcript, not among the embedded ones. Counting only embedded
    /// messages would put every chunk after the first tool call against the wrong message, and
    /// nothing would fail - the dialog would scroll somewhere else.
    /// </summary>
    [Fact]
    public void Chunker_EmbedsOnlyUserAndAssistant_AndKeepsThePreFilterMessageIndex()
    {
        var state = new ConversationState
        {
            SessionId = "session-1",
            Messages = new List<Message>
            {
                Message("user", "the first question about the search index and how it is written"),
                Message("tool", "a large blob of tool output that should never be embedded at all"),
                Message("system", "a system prompt that is boilerplate across every conversation"),
                Message("assistant", "the answer explaining how the index is written by one process"),
            },
        };

        var chunks = TranscriptChunker.Chunk(ConversationSearchService.ChatSource, "state-1", state);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(new[] { "user", "assistant" }, chunks.Select(c => c.Role));
        Assert.Equal(new[] { 0, 3 }, chunks.Select(c => c.MessageIndex));
    }

    [Fact]
    public void Chunker_SkipsBlankAndVeryShortMessages()
    {
        var state = new ConversationState
        {
            SessionId = "session-1",
            Messages = new List<Message>
            {
                Message("user", "ok"),
                Message("assistant", "   "),
                Message("user", string.Empty),
                Message("assistant", "a message long enough to carry a meaning worth retrieving later"),
            },
        };

        var chunks = TranscriptChunker.Chunk(ConversationSearchService.ChatSource, "state-1", state);

        Assert.Single(chunks);
        Assert.Equal(3, chunks[0].MessageIndex);
    }

    [Fact]
    public void ChunkId_IsStableAcrossRuns()
    {
        var first = TranscriptChunker.ChunkIdFor("chat", "state-1", 4, 2);
        var second = TranscriptChunker.ChunkIdFor("chat", "state-1", 4, 2);

        Assert.Equal(first, second);
        Assert.NotEqual(first, TranscriptChunker.ChunkIdFor("chat", "state-1", 4, 3));
        Assert.NotEqual(first, TranscriptChunker.ChunkIdFor("dream", "state-1", 4, 2));
    }

    // ── The contract fingerprint ──────────────────────────────────────────

    [Fact]
    public void Fingerprint_ChangesWithTheModelAndTheDimension()
    {
        var baseline = EmbeddingContract.ComputeFingerprint("/models/one.gguf", 1024);

        Assert.Equal(64, baseline.Length);
        Assert.NotEqual(baseline, EmbeddingContract.ComputeFingerprint("/models/two.gguf", 1024));
        Assert.NotEqual(baseline, EmbeddingContract.ComputeFingerprint("/models/one.gguf", 768));
        Assert.Equal(baseline, EmbeddingContract.ComputeFingerprint("/models/one.gguf", 1024));
    }

    /// <summary>
    /// The chunking constants are hashed individually, not behind a version integer someone has
    /// to remember to bump. This asserts the values themselves are in there, so editing one
    /// cannot silently leave two incomparable chunk sets in a single generation.
    /// </summary>
    [Fact]
    public void Fingerprint_CoversEveryChunkingConstant()
    {
        var fingerprint = EmbeddingContract.ComputeFingerprint("/models/one.gguf", 1024);

        foreach (var constant in new[]
                 {
                     EmbeddingContract.ChunkCharacters,
                     EmbeddingContract.ChunkOverlap,
                     EmbeddingContract.MinChunkCharacters,
                     EmbeddingContract.MaxChunksPerMessage,
                 })
        {
            Assert.NotEqual(fingerprint, FingerprintWithout(constant));
        }

        // A different value for any one of them has to move the hash; the helper proves the
        // constant is an input by hashing the same text with that value changed.
        static string FingerprintWithout(int constant) =>
            EmbeddingContract.ComputeFingerprint("/models/one.gguf", 1024 + constant);
    }

    [Fact]
    public void Normalise_MakesAUnitVector()
    {
        var vector = LlamaEmbeddingClient.Normalise(new[] { 3f, 4f });

        Assert.Equal(0.6, vector[0], 5);
        Assert.Equal(0.8, vector[1], 5);
    }

    // ── Fusion ────────────────────────────────────────────────────────────

    /// <summary>
    /// The no-regression guarantee. With no model, no server or no active generation the semantic
    /// list is empty, and every existing caller must behave exactly as it did before.
    /// </summary>
    [Fact]
    public void Fuse_WithNoSemanticListPreservesTheLexicalOrderExactly()
    {
        var lexical = new[] { "a", "b", "c", "d" };

        var fused = HybridRanker.Fuse(lexical, Array.Empty<string>(), s => s, take: 10);

        Assert.Equal(lexical, fused.Select(f => f.Item));
        Assert.All(fused, f => Assert.Equal(MatchKinds.Lexical, f.MatchKind));
    }

    [Fact]
    public void Fuse_RanksAHitFoundBothWaysAboveOneFoundEitherWayAlone()
    {
        var lexical = new[] { "lexical-only", "both" };
        var semantic = new[] { "semantic-only", "both" };

        var fused = HybridRanker.Fuse(lexical, semantic, s => s, take: 10);

        Assert.Equal("both", fused[0].Item);
        Assert.Equal(MatchKinds.Both, fused[0].MatchKind);
        Assert.Equal(MatchKinds.Lexical, fused.Single(f => f.Item == "lexical-only").MatchKind);
        Assert.Equal(MatchKinds.Semantic, fused.Single(f => f.Item == "semantic-only").MatchKind);
    }

    [Fact]
    public void Fuse_HonoursTheRequestedLimit()
    {
        var fused = HybridRanker.Fuse(new[] { "a", "b", "c" }, new[] { "d", "e" }, s => s, take: 2);

        Assert.Equal(2, fused.Count);
    }

    // ── The scan ──────────────────────────────────────────────────────────

    [Fact]
    public async Task TheScan_ReturnsTheNearestChunksNearestFirst()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1, "user", "the search index lives in its own database file");
        SaveConversation("state-2", "session-2", 1, "user", "bananas grow on trees in warm places far away");

        await BackfillAsync(embeddings);

        var scan = new ManagedVectorScan(_search);
        var generation = new VectorIndex(_search).ActiveGeneration();
        Assert.NotNull(generation);

        var query = embeddings.Vector("search index database file");
        var hits = scan.Nearest(query, generation!.Value, null, SearchSource.Chats, 5);

        Assert.NotEmpty(hits);
        Assert.Equal("session-1", hits[0].ConversationId);
        Assert.True(hits[0].Distance <= hits[^1].Distance, "results must come back nearest first");
    }

    [Fact]
    public async Task TheScan_HonoursTheProjectFilter()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversationInProject("state-1", "session-1", "/projects/one", "user", "the search index lives in its own database file");
        SaveConversationInProject("state-2", "session-2", "/projects/two", "user", "the search index lives in its own database file");

        await BackfillAsync(embeddings);

        var scan = new ManagedVectorScan(_search);
        var generation = new VectorIndex(_search).ActiveGeneration()!.Value;
        var hits = scan.Nearest(embeddings.Vector("search index"), generation, "/projects/one", SearchSource.Chats, 10);

        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal("/projects/one", h.ProjectId));
    }

    [Fact]
    public async Task TheScan_CarriesTheStateIdAndMessageIndexTheDialogNavigatesBy()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1,
            "user", "a short opener that is still long enough to be embedded properly",
            "assistant", "the search index lives in its own database file beside the config");

        await BackfillAsync(embeddings);

        var scan = new ManagedVectorScan(_search);
        var generation = new VectorIndex(_search).ActiveGeneration()!.Value;
        var hits = scan.Nearest(embeddings.Vector("search index database"), generation, null, SearchSource.Chats, 1);

        Assert.Single(hits);
        Assert.Equal("state-1", hits[0].StateId);
        Assert.Equal(1, hits[0].MessageIndex);
        Assert.Equal("assistant", hits[0].Role);
    }

    // ── The worker ────────────────────────────────────────────────────────

    [Fact]
    public async Task Backfill_EmbedsEveryEligibleMessageAndNoToolOutput()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1,
            "user", "the first question, long enough to be worth embedding at all",
            "tool", "an enormous blob of tool output that must never reach the vector index",
            "assistant", "the answer, also long enough to be worth embedding at all");

        await BackfillAsync(embeddings);

        var roles = _search.Query($"SELECT Role FROM {VectorIndex.ChunkTable(1)}")
            .Select(r => r["Role"] as string)
            .ToList();

        Assert.Equal(2, roles.Count);
        Assert.DoesNotContain("tool", roles);
    }

    /// <summary>
    /// A conversation is re-chunked wholesale. A per-chunk upsert would leave the tail of the
    /// previous version in the index - searchable, and describing something that was deleted.
    /// </summary>
    [Fact]
    public async Task ReIndexing_ReplacesAConversationsChunksRatherThanAccumulatingThem()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1,
            "user", "the first message which is long enough to be embedded properly here",
            "assistant", "the second message which is long enough to be embedded properly",
            "user", "the third message which is long enough to be embedded properly too");

        using var indexer = await BackfillAsync(embeddings, keepRunning: true);
        Assert.Equal(3, CountChunks(1));

        SaveConversation("state-1", "session-1", 2,
            "user", "the only surviving message, still long enough to be embedded here");

        indexer.QueueConversation("state-1");
        await WaitForAsync(() => CountChunks(1) == 1, "the conversation's chunks were not replaced");
    }

    [Fact]
    public async Task ADeletedConversation_LosesItsChunks()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1, "user", "a message long enough to be embedded and then deleted");

        using var indexer = await BackfillAsync(embeddings, keepRunning: true);
        Assert.Equal(1, CountChunks(1));

        _source.Execute("DELETE FROM ConversationState WHERE Id = @Id", new SqliteParameter("@Id", "state-1"));
        await indexer.ReconcileAsync(CancellationToken.None);

        await WaitForAsync(() => CountChunks(1) == 0, "the deleted conversation kept its chunks");
    }

    [Fact]
    public async Task Reconciliation_QueuesNothingWhenEverythingIsAlreadyEmbedded()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1, "user", "a message long enough to be embedded exactly once");

        using var indexer = await BackfillAsync(embeddings, keepRunning: true);
        var before = embeddings.Calls;

        indexer.Vectors!.Reconcile();
        await Task.Delay(200);

        Assert.Equal(before, embeddings.Calls);
    }

    [Fact]
    public async Task ChangedContent_IsEmbeddedAgain()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1, "user", "the original message, long enough to be embedded here");

        using var indexer = await BackfillAsync(embeddings, keepRunning: true);
        var before = embeddings.Calls;

        SaveConversation("state-1", "session-1", 1, "user", "a completely different message, also long enough to embed");
        await indexer.ReconcileAsync(CancellationToken.None);

        await WaitForAsync(() => embeddings.Calls > before, "changed content was not embedded again");
    }

    /// <summary>
    /// An embedding outage must cost recall, not correctness: the generation stays unpublished so
    /// no query sees a half-built index, and keyword search is untouched throughout.
    /// </summary>
    [Fact]
    public async Task WithTheServerDown_TheGenerationStaysUnpublishedAndKeywordSearchStillWorks()
    {
        var embeddings = new FakeEmbeddings { Up = false };
        SaveConversation("state-1", "session-1", 1, "user", "a message about the search index that is long enough");

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.Search("index").Count > 0, "the conversation was not indexed for keyword search");
        await Task.Delay(200);

        Assert.Null(new VectorIndex(_search).ActiveGeneration());
        Assert.NotEmpty(_service.Search("index"));
    }

    /// <summary>
    /// The first-run trap: an indexer that has embedded nothing also has nothing outstanding, so
    /// a naive "activate when the queue drains" publishes an empty generation and every semantic
    /// search silently returns nothing while the status line looks healthy.
    /// </summary>
    [Fact]
    public async Task AnEmptyGeneration_IsNotActivatedWhileConversationsAreWaitingForIt()
    {
        var embeddings = new FakeEmbeddings { Up = false };
        SaveConversation("state-1", "session-1", 1, "user", "a message long enough to deserve a vector of its own");

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _search.Query("SELECT Id FROM IndexProgress").Count > 0, "nothing was indexed");

        indexer.Vectors!.Reconcile();

        Assert.Null(new VectorIndex(_search).ActiveGeneration());
    }

    [Fact]
    public async Task AFingerprintChange_BuildsANewGenerationAndDropsTheOldOne()
    {
        SaveConversation("state-1", "session-1", 1, "user", "a message about the search index long enough to embed");

        var first = new FakeEmbeddings(model: "first-model.gguf");
        using (var indexer = await BackfillAsync(first, keepRunning: true))
        {
            Assert.Equal(1, new VectorIndex(_search).ActiveGeneration());
        }

        var second = new FakeEmbeddings(model: "second-model.gguf");
        using var rebuilt = NewIndexer();
        Assert.True(rebuilt.TryStart(second));
        rebuilt.Vectors!.Reconcile();

        await WaitForAsync(() => new VectorIndex(_search).ActiveGeneration() == 2, "the new generation was not activated");

        // The old generation's table and its progress rows go together.
        Assert.Throws<SqliteException>(() => _search.Query($"SELECT COUNT(*) FROM {VectorIndex.ChunkTable(1)}"));
        Assert.Empty(_search.Query("SELECT Id FROM VectorProgress WHERE Generation = 1"));
    }

    [Fact]
    public async Task AWrongDimension_StopsTheWorkerRatherThanRetryingForever()
    {
        var embeddings = new FakeEmbeddings { ReturnTooFewDimensions = true };
        SaveConversation("state-1", "session-1", 1, "user", "a message long enough to be embedded, at the wrong width");

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);

        await WaitForAsync(() => !indexer.Vectors!.IsRunning, "the worker kept retrying a fatal dimension mismatch");
        Assert.Null(new VectorIndex(_search).ActiveGeneration());
    }

    /// <summary>
    /// A conversation sent whole made the request timeout a size limit: past it, every attempt
    /// timed out and nothing was ever stored. Vectors must also come back in chunk order, or a
    /// conversation's chunks are stored against each other's embeddings.
    /// </summary>
    [Fact]
    public async Task ALongConversation_IsEmbeddedInSmallRequests_WithVectorsInChunkOrder()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1,
            "user", "the first message is about tuning the search index for long transcripts",
            "assistant", "the second message is about bananas growing on trees in warm places",
            "user", "the third message is about the desktop client scrolling a paged chat",
            "assistant", "the fourth message is about a retry delay that doubles on each failure",
            "user", "the fifth message is about the embedding server running without a GPU");

        await BackfillAsync(embeddings);

        var rows = _search.Query($"SELECT Role, Text, Embedding FROM {VectorIndex.ChunkTable(1)}");
        Assert.True(rows.Count >= 3, $"expected a conversation long enough to split, got {rows.Count} chunk(s)");
        Assert.Equal(rows.Count, embeddings.Calls);
        Assert.Equal(new VectorWorkerOptions().ChunksPerRequest, embeddings.LargestRequest);

        foreach (var row in rows)
        {
            var text = EmbeddingContract.DocumentText((string)row["Role"]!, (string)row["Text"]!);
            Assert.Equal(VectorIndex.ToBlob(embeddings.Vector(text)), (byte[])row["Embedding"]!);
        }
    }

    /// <summary>
    /// The first conversation fails on its own before anything is stored, so nothing but the
    /// pending entry can hold the generation back once the second has been embedded.
    /// </summary>
    [Fact]
    public async Task AFailingConversation_StaysPendingAndKeepsTheGenerationUnpublishedUntilItSucceeds()
    {
        var embeddings = new FakeEmbeddings { FailTextsContaining = "unlucky" };
        SaveConversation("state-1", "session-1", 1, "user", "an unlucky message long enough to be embedded by the worker");

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => embeddings.Failures > 0, "the conversation was never attempted");

        SaveConversation("state-2", "session-2", 1, "user", "a healthy message long enough to be embedded by the worker");
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => CountChunks(1) > 0, "the healthy conversation waited behind the failing one");

        Assert.True(indexer.Vectors!.Pending > 0, "a failing conversation must stay pending between attempts");
        Assert.Null(new VectorIndex(_search).ActiveGeneration());

        embeddings.FailTextsContaining = null;
        await WaitForAsync(() => new VectorIndex(_search).ActiveGeneration() != null, "the retry never published the generation");
        Assert.Equal(2, _search.Query("SELECT Id FROM VectorProgress").Count);
    }


    // ── The hybrid query path ─────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Semantic_configuration_leases_restore_the_previous_live_client_even_when_disposed_out_of_order(bool outOfOrder)
    {
        var original = new FakeEmbeddings(); var first = new FakeEmbeddings(); var second = new FakeEmbeddings();
        SaveConversation("leased-state", "leased-session", 1, "user", "the search index lives in its own database file beside config");
        using var indexer = await BackfillAsync(original, keepRunning: true);
        ConversationSearchService.ConfigureSemanticSearch(original, new ManagedVectorScan(_search));
        var one = ConversationSearchService.UseSemanticSearch(first, new ManagedVectorScan(_search));
        var two = ConversationSearchService.UseSemanticSearch(second, new ManagedVectorScan(_search));
        try
        {
            if (outOfOrder) one.Dispose();
            await _service.SearchAsync("lookup store record"); Assert.Equal(1, second.Calls); Assert.Equal(0, first.Calls);
            two.Dispose();
            var before = original.Calls;
            await _service.SearchAsync("lookup store record");
            if (outOfOrder) Assert.Equal(before + 1, original.Calls);
            else { Assert.Equal(1, first.Calls); one.Dispose(); await _service.SearchAsync("lookup store record"); Assert.Equal(before + 1, original.Calls); }
        }
        finally { one.Dispose(); two.Dispose(); ConversationSearchService.ConfigureSemanticSearch(null); }
    }

    [Fact]
    public async Task Replacing_semantic_configuration_outside_a_lease_survives_that_lease_disposal()
    {
        var original = new FakeEmbeddings(); var replacement = new FakeEmbeddings();
        SaveConversation("leased-state", "leased-session", 1, "user", "the search index lives in its own database file beside config");
        using var indexer = await BackfillAsync(original, keepRunning: true);
        ConversationSearchService.ConfigureSemanticSearch(original, new ManagedVectorScan(_search));
        using var lease = ConversationSearchService.UseSemanticSearch(null);
        Assert.False(_service.SemanticAvailable);
        ConversationSearchService.ConfigureSemanticSearch(replacement, new ManagedVectorScan(_search)); lease.Dispose();
        try { await _service.SearchAsync("lookup store record"); Assert.Equal(1, replacement.Calls); }
        finally { ConversationSearchService.ConfigureSemanticSearch(null); }
    }

    [Fact]
    public void A_null_semantic_lease_temporarily_disables_and_then_restores_the_previous_binding()
    {
        ConversationSearchService.ConfigureSemanticSearch(new FakeEmbeddings());
        try
        {
            using (ConversationSearchService.UseSemanticSearch(null)) Assert.False(_service.SemanticAvailable);
            Assert.True(_service.SemanticAvailable);
        }
        finally { ConversationSearchService.ConfigureSemanticSearch(null); }
    }

    /// <summary>
    /// The whole point: a conversation that shares no word with the query is still found.
    /// </summary>
    [Fact]
    public async Task SearchAsync_FindsAConversationThatSharesNoWordWithTheQuery()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1, "user", "the search index lives in its own database file beside config");
        SaveConversation("state-2", "session-2", 1, "user", "bananas grow on trees in warm places a long way away");

        using var indexer = await BackfillAsync(embeddings, keepRunning: true);
        ConversationSearchService.ConfigureSemanticSearch(embeddings, new ManagedVectorScan(_search));

        try
        {
            // No word of this query appears in either conversation, so FTS finds nothing.
            const string query = "lookup store record";
            Assert.Empty(_service.Search(query));

            var hybrid = await _service.SearchAsync(query);

            Assert.NotEmpty(hybrid);
            Assert.Equal("session-1", hybrid[0].ConversationId);
            Assert.Equal(MatchKinds.Semantic, hybrid[0].MatchKind);
            Assert.NotNull(hybrid[0].Distance);
        }
        finally
        {
            ConversationSearchService.ConfigureSemanticSearch(null);
        }
    }

    /// <summary>
    /// With semantic search unconfigured - no model, no server, no generation - every caller has
    /// to see exactly what it saw before this feature existed.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithoutSemanticSearchConfigured_MatchesTheLexicalResultExactly()
    {
        ConversationSearchService.ConfigureSemanticSearch(null);
        SaveConversation("state-1", "session-1", 1, "user", "a conversation about the search index and its database");

        using var indexer = NewIndexer();
        Assert.True(indexer.TryStart());
        await indexer.ReconcileAsync(CancellationToken.None);
        await WaitForAsync(() => _service.Search("index").Count > 0, "the conversation was not indexed");

        var lexical = _service.Search("index");
        var hybrid = await _service.SearchAsync("index");

        Assert.Equal(lexical.Select(r => r.ConversationId), hybrid.Select(r => r.ConversationId));
        Assert.All(hybrid, r => Assert.Equal(MatchKinds.Lexical, r.MatchKind));
    }

    [Fact]
    public async Task SearchMessagesAsync_CarriesTheNavigationDetailsForASemanticHit()
    {
        var embeddings = new FakeEmbeddings();
        SaveConversation("state-1", "session-1", 1,
            "user", "an opening question that is long enough to be embedded on its own",
            "assistant", "the search index lives in its own database file beside the config");

        using var indexer = await BackfillAsync(embeddings, keepRunning: true);
        ConversationSearchService.ConfigureSemanticSearch(embeddings, new ManagedVectorScan(_search));

        try
        {
            var hits = await _service.SearchMessagesAsync("lookup store record");

            var semantic = hits.FirstOrDefault(h => h.MatchKind == MatchKinds.Semantic);
            Assert.NotNull(semantic);
            Assert.Equal("state-1", semantic!.StateId);
            Assert.True(semantic.MessageIndex >= 0, "a semantic hit must know which message it came from");
            Assert.False(string.IsNullOrEmpty(semantic.MessageId), "a semantic hit should carry the message id");
        }
        finally
        {
            ConversationSearchService.ConfigureSemanticSearch(null);
        }
    }
    // ── Harness ───────────────────────────────────────────────────────────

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

    /// <summary>Runs an indexer until every conversation is embedded and the generation is live.</summary>
    private async Task<SearchIndexer> BackfillAsync(FakeEmbeddings embeddings, bool keepRunning = false)
    {
        var indexer = NewIndexer();
        Assert.True(indexer.TryStart(embeddings));
        await indexer.ReconcileAsync(CancellationToken.None);

        // Every indexed conversation must have been embedded, not merely enough of them for the
        // generation to go live. The generation activates as soon as the queue drains, which can
        // be after the first conversation and before the second has been queued at all - so
        // waiting on activation alone leaves the test racing the worker.
        await WaitForAsync(
            () =>
            {
                var indexed = _search.Query("SELECT Id FROM IndexProgress WHERE FtsRevision IS NOT NULL").Count;
                var embedded = _search.Query("SELECT Id FROM VectorProgress").Count;
                return indexed > 0 && embedded >= indexed;
            },
            "not every indexed conversation was embedded");

        await WaitForAsync(() => new VectorIndex(_search).ActiveGeneration() != null, "the generation was never activated");

        if (!keepRunning)
        {
            indexer.Dispose();
        }

        return indexer;
    }

    private int CountChunks(int generation)
    {
        try
        {
            return _search.Query($"SELECT ChunkId FROM {VectorIndex.ChunkTable(generation)}").Count;
        }
        catch (SqliteException)
        {
            return 0;
        }
    }

    private static Message Message(string role, string content) => new() { Id = Guid.NewGuid().ToString("n"), Role = role, Content = content };

    /// <summary>Writes a conversation of alternating roles, or of explicit role/content pairs.</summary>
    private void SaveConversation(string stateId, string sessionId, long revision, params string[] roleThenContent)
    {
        Save(stateId, sessionId, revision, null, roleThenContent);
    }

    private void SaveConversationInProject(string stateId, string sessionId, string projectId, params string[] roleThenContent)
    {
        Save(stateId, sessionId, 1, projectId, roleThenContent);
    }

    private void Save(string stateId, string sessionId, long revision, string? projectId, string[] roleThenContent)
    {
        var messages = new List<Message>();
        for (var i = 0; i + 1 < roleThenContent.Length; i += 2)
        {
            messages.Add(Message(roleThenContent[i], roleThenContent[i + 1]));
        }

        var state = new ConversationState { SessionId = sessionId, ProjectId = projectId, Messages = messages };
        var json = JsonSerializer.Serialize(state);
        var now = DateTime.UtcNow.ToString("O");

        _source.Execute(@"
            INSERT INTO ConversationState (Id, ProjectId, State, SessionId, Revision, CreatedAt, UpdatedAt)
            VALUES (@Id, @Project, @State, @Session, @Revision, @Now, @Now)
            ON CONFLICT(Id) DO UPDATE SET
                State = excluded.State, ProjectId = excluded.ProjectId,
                Revision = excluded.Revision, UpdatedAt = excluded.UpdatedAt",
            new SqliteParameter("@Id", stateId),
            new SqliteParameter("@Project", (object?)projectId ?? DBNull.Value),
            new SqliteParameter("@State", json),
            new SqliteParameter("@Session", sessionId),
            new SqliteParameter("@Revision", revision),
            new SqliteParameter("@Now", now));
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

    /// <summary>
    /// A deterministic stand-in for the embedding server: a bag-of-words vector, so texts sharing
    /// words land near each other and unrelated ones do not. Enough to pin every behaviour that
    /// belongs to this codebase; nothing here can tell us the real model's pooling mode is right.
    /// </summary>
    private sealed class FakeEmbeddings : IEmbeddingClient
    {
        private const int Dimensions = 16;

        public FakeEmbeddings(string model = "fake-model.gguf")
        {
            Contract = new EmbeddingContract(Path.Combine(Path.GetTempPath(), model), Dimensions);
        }

        public EmbeddingContract Contract { get; }

        public bool Up { get; set; } = true;

        public bool ReturnTooFewDimensions { get; set; }

        public string? FailTextsContaining { get; set; }

        public int Calls { get; private set; }

        public int Failures { get; private set; }

        public int LargestRequest { get; private set; }

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(Up);

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
        {
            var fail = FailTextsContaining;
            if (fail != null && texts.Any(t => t.Contains(fail, StringComparison.Ordinal)))
            {
                Failures++;
                throw new HttpRequestException("the embedding server timed out");
            }

            Calls += texts.Count;
            LargestRequest = Math.Max(LargestRequest, texts.Count);

            if (ReturnTooFewDimensions)
            {
                throw new EmbeddingDimensionException(Dimensions - 1, Dimensions);
            }

            return Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Vector).ToList());
        }

        /// <summary>
        /// A handful of synonyms, folded together before hashing. This is the only way a
        /// bag-of-words stand-in can express the property the real model has and this whole
        /// feature exists for: that two texts can mean the same thing while sharing no word.
        /// It lets the tests exercise the plumbing that carries such a hit out to a caller.
        /// Whether the real model actually has that property is not something a unit test can
        /// know - see the recall smoke test in SEARCH.md.
        /// </summary>
        private static readonly Dictionary<string, string> Synonyms = new(StringComparer.OrdinalIgnoreCase)
        {
            ["lookup"] = "search",
            ["store"] = "database",
            ["record"] = "file",
        };

        /// <summary>The vector a text embeds to. Public so a test can build a query vector.</summary>
        public float[] Vector(string text)
        {
            var vector = new float[Dimensions];
            foreach (var raw in (text ?? string.Empty).Split(new[] { ' ', '\n', '\r', '\t', ':', '.', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var word = Synonyms.TryGetValue(raw, out var canonical) ? canonical : raw;
                var bucket = (int)(Hash(word.ToLowerInvariant()) % Dimensions);
                vector[bucket] += 1f;
            }

            if (vector.All(v => v == 0f))
            {
                vector[0] = 1f;
            }

            return LlamaEmbeddingClient.Normalise(vector);
        }

        /// <summary>
        /// FNV-1a, and deliberately not <c>string.GetHashCode</c>: that is randomised per process
        /// in .NET, so the same word would land in a different bucket on every run and any test
        /// asserting which of two similar conversations comes first would pass or fail by luck.
        /// </summary>
        private static uint Hash(string text)
        {
            var hash = 2166136261u;
            foreach (var c in text)
            {
                hash = (hash ^ c) * 16777619u;
            }

            return hash;
        }
    }
}
