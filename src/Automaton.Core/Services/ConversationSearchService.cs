using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automaton.Core.Interfaces;
using Automaton.Core.Models;
using Automaton.Core.Services.Search;
using Microsoft.Data.Sqlite;

namespace Automaton.Core.Services;

/// <summary>
/// Full-text search over conversation history, using SQLite FTS5 in the derived
/// <see cref="SearchDatabase"/> (<c>search.db</c>).
/// </summary>
/// <remarks>
/// <para>
/// Reads run in any process. Writes run in the one process that owns the
/// <see cref="SearchIndexer"/>; everywhere else the write methods hand the work to the indexer
/// when one is present in this process and otherwise log and do nothing, because several
/// processes writing whole transcripts into one file is the contention this split removes.
/// See SEARCH.md.
/// </para>
/// <para>
/// Index rows are keyed two ways. <c>StateId</c> is the source row's key
/// (<c>ConversationState.Id</c>, or the dream mirror's id), which is what indexing and
/// reconciliation work in. <c>ConversationId</c> is the SessionId, which is what every search
/// result has always carried and what the rest of the application opens conversations by.
/// </para>
/// </remarks>
public sealed class ConversationSearchService : IDisposable
{
    /// <summary>Source name for ordinary chats in <c>IndexProgress</c>.</summary>
    public const string ChatSource = "chat";

    /// <summary>Source name for dream mirrors in <c>IndexProgress</c>.</summary>
    public const string DreamSource = "dream";

    private static readonly object InstanceLock = new();
    private static ConversationSearchService? _instance;
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly SearchDatabase _db;
    private readonly ConfigDatabase _source;
    private readonly object _writeLock = new();
    private bool _disposed;

    /// <summary>
    /// The shared instance over the shared databases. Rebuilt if the shared search database was
    /// replaced underneath it - which happens when something searched before the master declared
    /// itself writable, and an instance built on the read-only handle would refuse every write.
    /// </summary>
    public static ConversationSearchService Instance
    {
        get
        {
            lock (InstanceLock)
            {
                var db = SearchDatabase.Instance;
                if (_instance == null || !ReferenceEquals(_instance._db, db))
                {
                    if (_instance != null)
                    {
                        AutomatonDebug.Log("ConversationSearchService.Instance: search database changed; rebuilding the shared service");
                    }

                    _instance = new ConversationSearchService(db, ConfigDatabase.Instance);
                }

                return _instance;
            }
        }
    }

    public ConversationSearchService(SearchDatabase database, ConfigDatabase source)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        AutomatonDebug.Log($"ConversationSearchService: constructed - available={_db.IsAvailable}, writable={_db.Writable}");
    }

    private static IEmbeddingClient? _embeddings;
    private static INearestNeighbours? _neighbours;
    private INearestNeighbours? _defaultScan;

    /// <summary>
    /// Points this process's searches at an embedding server and a vector index.
    /// </summary>
    /// <remarks>
    /// Called in every process that searches, not only the one that indexes: a conversation host
    /// runs the <c>remember</c> tool, and semantic recall is worth most exactly there. Hosts read
    /// the vectors and never write them, which the read-only search database already enforces.
    /// Passing a null client turns semantic search off again. The index defaults to a managed
    /// scan over whichever search database this service already holds, which is deliberately not
    /// built here: a host opens search.db on its first search, and constructing one at startup
    /// would move that decision earlier for no gain.
    /// </remarks>
    public static void ConfigureSemanticSearch(IEmbeddingClient? client, INearestNeighbours? neighbours = null)
    {
        _embeddings = client;
        _neighbours = neighbours;
        AutomatonDebug.Log($"ConversationSearchService.ConfigureSemanticSearch: embeddings={client != null}, index={neighbours != null}");
    }

    /// <summary>Whether a search here can also match by meaning.</summary>
    public bool SemanticAvailable => _embeddings != null && _db.IsAvailable;

    /// <summary>Raised when a conversation is indexed: (conversation id, indexed-at).</summary>
    public event Action<string, string>? OnConversationIndexed;

    /// <summary>False when this process cannot see the search database (the master has not built it yet).</summary>
    public bool IsAvailable => _db.IsAvailable;

    /// <summary>
    /// Whether a rebuild asked for here would actually happen: true in the process holding the
    /// indexer lock, false everywhere else. A caller that reports what it did needs to know.
    /// </summary>
    public bool CanIndex => SearchIndexer.Current != null || (_db.Writable && _db.IsAvailable);

    /// <summary>
    /// Makes sure the shared instance exists. Indexing is no longer hooked here: the
    /// <see cref="SearchIndexer"/> in the master hooks save events; this process may only read.
    /// Kept so existing callers need not change.
    /// </summary>
    public static void Initialize()
    {
        try
        {
            _ = Instance;
            AutomatonDebug.Log("ConversationSearchService.Initialize: instance ready");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ConversationSearchService.Initialize: failed - {ex.Message}");
        }
    }

    // ── Indexing ──────────────────────────────────────────────────────────

    /// <summary>
    /// Indexes one source row from what is stored, if the stored content differs from what the
    /// index was built from. Returns true when the index changed. The fingerprint is a hash of
    /// the stored State JSON, so it catches a change however the source's revision number was
    /// assigned. Removes the index rows when the source row is gone.
    /// </summary>
    public bool IndexStoredConversation(string source, string id)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException("source is required", nameof(source));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        AutomatonDebug.Log($"ConversationSearchService.IndexStoredConversation: Entry - {source}:{id}");
        if (!EnsureWritable(nameof(IndexStoredConversation)))
        {
            return false;
        }

        var loaded = LoadForIndexing(source, id);
        if (loaded == null)
        {
            RemoveStateFromIndex(source, id);
            AutomatonDebug.Log($"ConversationSearchService.IndexStoredConversation: Exit - {source}:{id} gone from source; removed");
            return true;
        }

        var progress = _db.Query(
            "SELECT FtsRevision FROM IndexProgress WHERE Source = @Source AND Id = @Id",
            new SqliteParameter("@Source", source), new SqliteParameter("@Id", id)).FirstOrDefault();

        if (progress != null && string.Equals(progress["FtsRevision"] as string, loaded.Fingerprint, StringComparison.Ordinal))
        {
            // Same content; only the cheap columns moved. Record them so the next poll skips this row.
            _db.Execute(
                "UPDATE IndexProgress SET SourceUpdatedAt = @Updated, SourceRevision = @Revision, SourceLength = @Len WHERE Source = @Source AND Id = @Id",
                new SqliteParameter("@Updated", (object?)loaded.UpdatedAt ?? DBNull.Value),
                new SqliteParameter("@Revision", loaded.Revision),
                new SqliteParameter("@Len", (long)loaded.JsonLength),
                new SqliteParameter("@Source", source),
                new SqliteParameter("@Id", id));
            AutomatonDebug.Log($"ConversationSearchService.IndexStoredConversation: Exit - {source}:{id} unchanged");
            return false;
        }

        var state = loaded.State;
        WriteIndex(source, id, state, loaded.Fingerprint, loaded.UpdatedAt, loaded.Revision, loaded.JsonLength);
        AutomatonDebug.Log($"ConversationSearchService.IndexStoredConversation: Exit - {source}:{id} indexed {state.Messages?.Count ?? 0} message(s)");
        return true;
    }

    /// <summary>
    /// Indexes a conversation from an in-memory state. The fingerprint recorded is of this
    /// object's serialisation, which may differ from the stored JSON, so the next reconciliation
    /// re-checks the row; correctness does not depend on the two matching.
    /// </summary>
    public void IndexConversation(ConversationState state, string? stateId = null)
    {
        if (state == null)
        {
            return;
        }

        var id = stateId ?? state.SessionId;
        if (string.IsNullOrWhiteSpace(id))
        {
            AutomatonDebug.LogWarning("ConversationSearchService.IndexConversation: state has no id; skipped");
            return;
        }

        if (!_db.Writable && SearchIndexer.Current == null)
        {
            AutomatonDebug.Log($"ConversationSearchService.IndexConversation: {id} - this process does not index");
            return;
        }

        if (!_db.Writable)
        {
            SearchIndexer.Current!.QueueConversation(id);
            return;
        }

        var json = JsonSerializer.Serialize(state, WriteOptions);
        WriteIndex(ChatSource, id, state, Fingerprint(json), null, null, null);
    }

    /// <summary>Indexes a dream mirror from an in-memory state. Its id is the source SessionId.</summary>
    public void IndexDreamConversation(ConversationState state)
    {
        if (state == null || string.IsNullOrWhiteSpace(state.SessionId))
        {
            return;
        }

        if (!_db.Writable)
        {
            SearchIndexer.Current?.QueueDream(state.SessionId);
            return;
        }

        var json = JsonSerializer.Serialize(state, WriteOptions);
        WriteIndex(DreamSource, state.SessionId, state, Fingerprint(json), null, null, null);
    }

    /// <summary>Indexes a conversation by its persistence state id.</summary>
    public void IndexConversationById(string conversationId, string? projectId = null)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        if (!_db.Writable)
        {
            SearchIndexer.Current?.QueueConversation(conversationId);
            return;
        }

        try
        {
            IndexStoredConversation(ChatSource, conversationId);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ConversationSearchService.IndexConversationById: {conversationId} failed: {ex.Message}");
        }
    }

    private void WriteIndex(string source, string stateId, ConversationState state, string fingerprint, string? updatedAt, long? revision, long? length)
    {
        var table = source == DreamSource ? "DreamConversationSearch" : "ConversationSearch";
        var now = DateTime.UtcNow.ToString("O");
        var conversationId = string.IsNullOrWhiteSpace(state.SessionId) ? stateId : state.SessionId;
        var messages = (state.Messages ?? new List<Message>()).Where(m => m != null).ToList();

        lock (_writeLock)
        {
            _db.ExecuteInTransaction(tx =>
            {
                tx.Execute($"DELETE FROM {table} WHERE StateId = @StateId", new SqliteParameter("@StateId", stateId));

                foreach (var message in messages)
                {
                    if (message.Role == "system" && (message.Content?.Length ?? 0) > 50000)
                    {
                        continue;
                    }

                    var content = message.Content ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        continue;
                    }

                    if (content.Length > 100000)
                    {
                        content = content[..100000] + "... [truncated]";
                    }

                    tx.Execute($@"
                        INSERT INTO {table} (StateId, ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp)
                        VALUES (@StateId, @ConversationId, @SessionId, @ThreadId, @ProjectId, @Role, @Content, @Timestamp)",
                        new SqliteParameter("@StateId", stateId),
                        new SqliteParameter("@ConversationId", conversationId),
                        new SqliteParameter("@SessionId", conversationId),
                        new SqliteParameter("@ThreadId", conversationId),
                        new SqliteParameter("@ProjectId", (object?)state.ProjectId ?? DBNull.Value),
                        new SqliteParameter("@Role", message.Role ?? string.Empty),
                        new SqliteParameter("@Content", content),
                        new SqliteParameter("@Timestamp", now));
                }

                tx.Execute(@"
                    INSERT INTO IndexProgress (Source, Id, FtsRevision, SourceUpdatedAt, SourceRevision, SourceLength, IndexedAt)
                    VALUES (@Source, @Id, @Fts, @Updated, @Revision, @Len, @Now)
                    ON CONFLICT(Source, Id) DO UPDATE SET
                        FtsRevision = excluded.FtsRevision,
                        SourceUpdatedAt = excluded.SourceUpdatedAt,
                        SourceRevision = excluded.SourceRevision,
                        SourceLength = excluded.SourceLength,
                        IndexedAt = excluded.IndexedAt",
                    new SqliteParameter("@Source", source),
                    new SqliteParameter("@Id", stateId),
                    new SqliteParameter("@Fts", fingerprint),
                    new SqliteParameter("@Updated", (object?)updatedAt ?? DBNull.Value),
                    new SqliteParameter("@Revision", (object?)revision ?? DBNull.Value),
                    new SqliteParameter("@Len", (object?)length ?? DBNull.Value),
                    new SqliteParameter("@Now", now));
            });
        }

        OnConversationIndexed?.Invoke(conversationId, now);
    }

    /// <summary>
    /// One stored conversation, loaded the way the index sees it.
    /// </summary>
    /// <param name="Fingerprint">
    /// A hash of exactly what is in <paramref name="State"/>, which is what
    /// <c>IndexProgress.FtsRevision</c> records. Both workers compare against this, so neither
    /// can believe it is current when the other indexed different content.
    /// </param>
    public sealed record IndexableConversation(
        string Source,
        string Id,
        string Fingerprint,
        ConversationState State,
        string? UpdatedAt,
        long Revision,
        int JsonLength);

    /// <summary>
    /// Reads one source row and assembles the state both the FTS worker and the vector worker
    /// index. Null when the row is gone.
    /// </summary>
    /// <remarks>
    /// Shared deliberately rather than duplicated. The two workers have to agree on which
    /// messages a conversation contains and in what order: the vector worker records a message's
    /// position so the search dialog can scroll to it, and a second loader that assembled the
    /// list differently would put chunks against the wrong messages without anything failing.
    /// </remarks>
    public IndexableConversation? LoadForIndexing(string source, string id)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException("source is required", nameof(source));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("id is required", nameof(id));
        }

        var dream = source == DreamSource;
        var table = dream ? "DreamConversationState" : "ConversationState";
        var row = _source.Query(
            $"SELECT Id, ProjectId, State, Revision, UpdatedAt FROM {table} WHERE Id = @Id",
            new SqliteParameter("@Id", id)).FirstOrDefault();

        if (row == null)
        {
            AutomatonDebug.Log($"ConversationSearchService.LoadForIndexing: {source}:{id} is not in the source");
            return null;
        }

        var json = row["State"] as string ?? string.Empty;

        // A conversation saved through UpdateStateAsync has fresh rows in ConversationMessages and
        // a stale State column, so the messages are read from the normalized table when it has
        // them and the fingerprint covers what is actually indexed - not the JSON alone.
        var normalized = dream ? new List<Message>() : LoadNormalizedMessages(id);
        var fingerprint = Fingerprint(json, normalized);

        ConversationState? state = null;
        try
        {
            state = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ConversationState>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchService.LoadForIndexing: {source}:{id} has unreadable state: {ex.Message}");
        }

        state ??= new ConversationState();
        if (normalized.Count > 0)
        {
            state.Messages = normalized;
        }

        if (dream && (state.Messages == null || state.Messages.Count == 0))
        {
            state.Messages = LoadDreamMessages(id);
        }

        state.SessionId = string.IsNullOrWhiteSpace(state.SessionId) ? id : state.SessionId;
        state.ProjectId ??= row["ProjectId"] as string;

        return new IndexableConversation(
            source,
            id,
            fingerprint,
            state,
            row["UpdatedAt"] as string,
            row["Revision"] == null ? 0L : Convert.ToInt64(row["Revision"]),
            json.Length);
    }

    private List<Message> LoadNormalizedMessages(string stateId)
    {
        try
        {
            return _source.LoadConversationMessages(stateId)
                .Select(r => new Message
                {
                    Id = r.TryGetValue("MessageId", out var mid) ? mid as string ?? string.Empty : string.Empty,
                    Role = r.TryGetValue("Role", out var role) ? role as string ?? string.Empty : string.Empty,
                    Content = r.TryGetValue("Content", out var content) ? content as string ?? string.Empty : string.Empty,
                })
                .ToList();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchService.LoadNormalizedMessages: {stateId}: {ex.Message}");
            return new List<Message>();
        }
    }

    /// <summary>The fingerprint over the stored JSON and the normalized messages together.</summary>
    public static string Fingerprint(string json, IReadOnlyList<Message> messages)
    {
        using var sha = SHA256.Create();
        void Feed(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            sha.TransformBlock(new byte[] { 0 }, 0, 1, null, 0);
        }

        Feed(json);
        foreach (var message in messages ?? Array.Empty<Message>())
        {
            Feed(message.Role ?? string.Empty);
            Feed(message.Content ?? string.Empty);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>());
    }

    private List<Message> LoadDreamMessages(string id)
    {
        try
        {
            return _source.Query(
                    "SELECT Role, Content FROM DreamConversationMessages WHERE StateId = @StateId ORDER BY MessageIndex ASC",
                    new SqliteParameter("@StateId", id))
                .Select(r => new Message { Role = r["Role"] as string ?? string.Empty, Content = r["Content"] as string ?? string.Empty })
                .ToList();
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchService.LoadDreamMessages: {id}: {ex.Message}");
            return new List<Message>();
        }
    }

    /// <summary>Removes one source row's index rows and its progress row.</summary>
    public void RemoveStateFromIndex(string source, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !EnsureWritable(nameof(RemoveStateFromIndex)))
        {
            return;
        }

        var table = source == DreamSource ? "DreamConversationSearch" : "ConversationSearch";
        lock (_writeLock)
        {
            _db.ExecuteInTransaction(tx =>
            {
                tx.Execute($"DELETE FROM {table} WHERE StateId = @Id", new SqliteParameter("@Id", id));
                tx.Execute("DELETE FROM IndexProgress WHERE Source = @Source AND Id = @Id",
                    new SqliteParameter("@Source", source), new SqliteParameter("@Id", id));
            });
        }

        AutomatonDebug.Log($"ConversationSearchService.RemoveStateFromIndex: removed {source}:{id}");
    }

    /// <summary>Removes a conversation from the chat index by the SessionId results carry.</summary>
    public void RemoveFromIndex(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !EnsureWritable(nameof(RemoveFromIndex)))
        {
            return;
        }

        lock (_writeLock)
        {
            _db.ExecuteInTransaction(tx =>
            {
                var stateIds = tx.Query("SELECT DISTINCT StateId FROM ConversationSearch WHERE ConversationId = @C", new SqliteParameter("@C", conversationId))
                    .Select(r => r["StateId"] as string)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();

                tx.Execute("DELETE FROM ConversationSearch WHERE ConversationId = @C", new SqliteParameter("@C", conversationId));
                foreach (var stateId in stateIds)
                {
                    tx.Execute("DELETE FROM IndexProgress WHERE Source = @Source AND Id = @Id",
                        new SqliteParameter("@Source", ChatSource), new SqliteParameter("@Id", stateId!));
                }
            });
        }
    }

    /// <summary>
    /// Rebuilds the index row by row from the source. In the indexing process this marks every
    /// row stale and reconciles, so search keeps answering throughout; elsewhere it asks the
    /// indexer in this process, or does nothing when this process does not index.
    /// </summary>
    public void RebuildIndex()
    {
        AutomatonDebug.Log("ConversationSearchService.RebuildIndex: Entry");
        var indexer = SearchIndexer.Current;
        if (indexer != null)
        {
            indexer.RequestRebuild();
            indexer.ReconcileAsync(CancellationToken.None).GetAwaiter().GetResult();
            AutomatonDebug.Log("ConversationSearchService.RebuildIndex: Exit - handed to the indexer");
            return;
        }

        if (!EnsureWritable(nameof(RebuildIndex)))
        {
            return;
        }

        try
        {
            _db.Execute("UPDATE IndexProgress SET FtsRevision = NULL");
            foreach (var (source, table) in new[] { (ChatSource, "ConversationState"), (DreamSource, "DreamConversationState") })
            {
                foreach (var row in _source.Query($"SELECT Id FROM {table}"))
                {
                    var id = row["Id"] as string;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        IndexStoredConversation(source, id);
                    }
                }
            }

            AutomatonDebug.Log($"ConversationSearchService.RebuildIndex: Exit - {GetIndexedCount()} conversations indexed");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ConversationSearchService.RebuildIndex: failed: {ex.Message}");
        }
    }

    public void RebuildIndexInBackground()
    {
        var indexer = SearchIndexer.Current;
        if (indexer != null)
        {
            indexer.RequestRebuild();
            return;
        }

        if (!_db.Writable)
        {
            AutomatonDebug.Log("ConversationSearchService.RebuildIndexInBackground: this process does not index");
            return;
        }

        _ = Task.Run(RebuildIndex);
    }

    private bool EnsureWritable(string what)
    {
        if (_db.Writable && _db.IsAvailable)
        {
            return true;
        }

        AutomatonDebug.Log($"ConversationSearchService.{what}: this process may only read the index; the master maintains it");
        return false;
    }

    /// <summary>SHA-256 of the stored JSON, hex. What <c>IndexProgress</c> compares.</summary>
    public static string Fingerprint(string json)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json ?? string.Empty));
        return Convert.ToHexString(bytes);
    }

    // ── Search ────────────────────────────────────────────────────────────

    /// <summary>Marker wrapped around each matched term inside a hit snippet.</summary>
    public static readonly string HighlightStart = ((char)1).ToString();

    /// <summary>Closing counterpart to <see cref="HighlightStart"/>.</summary>
    public static readonly string HighlightEnd = ((char)2).ToString();

    /// <summary>
    /// Searches conversation history for matching text, one result per conversation. By default
    /// searches normal chats only; pass <paramref name="source"/> to target dream mirrors or both.
    /// </summary>
    public List<ConversationSearchResult> Search(string query, int maxResults = 10, string? projectId = null, SearchSource source = SearchSource.Chats)
    {
        if (string.IsNullOrWhiteSpace(query) || !_db.IsAvailable)
        {
            return [];
        }

        AutomatonDebug.Log($"ConversationSearchService.Search: query='{query}', max={maxResults}, projectId='{projectId ?? "null"}', source={source}");
        var results = new List<ConversationSearchResult>();

        try
        {
            if (source is SearchSource.Chats or SearchSource.Both)
            {
                AddSearchResults(query, maxResults, projectId, results, dream: false);
            }

            if (source is SearchSource.Dreams or SearchSource.Both)
            {
                var remaining = source == SearchSource.Both ? Math.Max(0, maxResults - results.Count) : maxResults;
                if (remaining > 0)
                {
                    AddSearchResults(query, remaining, projectId, results, dream: true);
                }
            }

            AutomatonDebug.Log($"ConversationSearchService.Search: '{query}' returned {results.Count} conversations");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ConversationSearchService.Search: failed: {ex.Message}");
        }

        return results;
    }

    /// <summary>
    /// Every matching message as its own hit, for the search dialog that groups hits under a
    /// conversation. Matched terms are wrapped in <see cref="HighlightStart"/>/<see cref="HighlightEnd"/>.
    /// </summary>
    public List<ConversationMessageHit> SearchMessages(string query, int maxHits = 500, string? projectId = null)
    {
        AutomatonDebug.Log($"ConversationSearchService.SearchMessages: Entry - query='{query}', maxHits={maxHits}, projectId='{projectId ?? "null"}'");
        if (string.IsNullOrWhiteSpace(query) || maxHits <= 0 || !_db.IsAvailable)
        {
            return [];
        }

        var hits = new List<ConversationMessageHit>();
        try
        {
            var ftsQuery = FormatFtsQuery(query, out var needsOrFallback);
            hits = QueryMessageHits(ftsQuery, maxHits, projectId);

            if (hits.Count == 0 && needsOrFallback)
            {
                var orQuery = BuildOrFallbackQuery(query.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                hits = QueryMessageHits(orQuery, maxHits, projectId);
            }

            if (hits.Count == 0)
            {
                hits = QueryLiteralMessageHits(query, maxHits, projectId);
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ConversationSearchService.SearchMessages: failed for '{query}': {ex.Message}");
        }

        AutomatonDebug.Log($"ConversationSearchService.SearchMessages: Exit - {hits.Count} hit(s)");
        return hits;
    }


    // ── Semantic search ───────────────────────────────────────────────────

    /// <summary>How long a query embedding may take before the search gives up and stays lexical.</summary>
    private static readonly TimeSpan QueryEmbeddingTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Keyword search, plus conversations that mean what was asked, merged into one order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lexical half is exactly <see cref="Search(string, int, string?, SearchSource)"/> and is
    /// never degraded by this: when no model is configured, no server is answering, or no vector
    /// generation is live, the semantic list is empty and the fusion reproduces the lexical order
    /// unchanged.
    /// </para>
    /// <para>
    /// The query is embedded with a short timeout - shorter than the indexer's - so a server busy
    /// with a backfill batch costs a lexical answer rather than a stalled tool call.
    /// </para>
    /// </remarks>
    public async Task<List<ConversationSearchResult>> SearchAsync(
        string query,
        int maxResults = 10,
        string? projectId = null,
        SearchSource source = SearchSource.Chats,
        bool semantic = true,
        CancellationToken cancellationToken = default)
    {
        var lexical = Search(query, maxResults, projectId, source);
        if (!semantic || string.IsNullOrWhiteSpace(query))
        {
            return lexical;
        }

        var neighbours = await NearestAsync(query, projectId, source, maxResults * 4, cancellationToken).ConfigureAwait(false);
        if (neighbours.Count == 0)
        {
            return lexical;
        }

        // One result per conversation, keeping its nearest chunk - the same shape the lexical
        // half returns, so the two lists are comparable at all.
        var best = new Dictionary<string, ChunkNeighbour>(StringComparer.Ordinal);
        foreach (var neighbour in neighbours)
        {
            if (!best.TryGetValue(neighbour.ConversationId, out var existing) || neighbour.Distance < existing.Distance)
            {
                best[neighbour.ConversationId] = neighbour;
            }
        }

        var semanticResults = best.Values
            .OrderBy(n => n.Distance)
            .Select(n => new ConversationSearchResult
            {
                ConversationId = n.ConversationId,
                SessionId = n.ConversationId,
                ProjectId = n.ProjectId,
                Role = n.Role,
                Content = n.Text,
                Snippet = Excerpt(n.Text),
                Source = n.Source,
                MatchKind = MatchKinds.Semantic,
                Distance = n.Distance,
            })
            .ToList();

        var fused = HybridRanker.Fuse(lexical, semanticResults, r => r.ConversationId, maxResults);
        var merged = new List<ConversationSearchResult>(fused.Count);
        foreach (var hit in fused)
        {
            hit.Item.MatchKind = hit.MatchKind;
            if (hit.SemanticRank.HasValue && best.TryGetValue(hit.Item.ConversationId, out var neighbour))
            {
                hit.Item.Distance = neighbour.Distance;
            }

            merged.Add(hit.Item);
        }

        AutomatonDebug.Log($"ConversationSearchService.SearchAsync: '{query}' - {lexical.Count} lexical, {semanticResults.Count} semantic, {merged.Count} merged");
        return merged;
    }

    /// <summary>
    /// Message-level search, with chunks that mean what was asked merged into the same order.
    /// </summary>
    public async Task<List<ConversationMessageHit>> SearchMessagesAsync(
        string query,
        int maxHits = 500,
        string? projectId = null,
        bool semantic = true,
        CancellationToken cancellationToken = default)
    {
        var lexical = SearchMessages(query, maxHits, projectId);
        if (!semantic || string.IsNullOrWhiteSpace(query) || maxHits <= 0)
        {
            return lexical;
        }

        var neighbours = await NearestAsync(query, projectId, SearchSource.Chats, Math.Min(maxHits, 50), cancellationToken).ConfigureAwait(false);
        if (neighbours.Count == 0)
        {
            return lexical;
        }

        var semanticHits = neighbours
            .Select(n => new ConversationMessageHit
            {
                ConversationId = n.ConversationId,
                ProjectId = n.ProjectId,
                Role = n.Role,
                MarkedSnippet = Excerpt(n.Text),
                MatchKind = MatchKinds.Semantic,
                Distance = n.Distance,
                StateId = n.StateId,
                MessageIndex = n.MessageIndex,
                MessageId = n.MessageId,
            })
            .ToList();

        // Keyed by conversation and message, so a keyword hit and a semantic hit on the same
        // message are one row rather than two saying the same thing.
        var fused = HybridRanker.Fuse(
            lexical,
            semanticHits,
            h => h.MessageIndex >= 0 ? $"{h.ConversationId}#{h.MessageIndex}" : $"{h.ConversationId}#{h.MarkedSnippet}",
            maxHits);

        var merged = fused.Select(h =>
        {
            h.Item.MatchKind = h.MatchKind;
            return h.Item;
        }).ToList();

        AutomatonDebug.Log($"ConversationSearchService.SearchMessagesAsync: '{query}' - {lexical.Count} lexical, {semanticHits.Count} semantic, {merged.Count} merged");
        return merged;
    }

    /// <summary>
    /// Embeds the query and asks the index for its nearest chunks. Empty - never an exception -
    /// whenever semantic search cannot answer, so a caller's lexical results always stand.
    /// </summary>
    private async Task<IReadOnlyList<ChunkNeighbour>> NearestAsync(
        string query,
        string? projectId,
        SearchSource source,
        int k,
        CancellationToken cancellationToken)
    {
        var client = _embeddings;
        if (client == null || !_db.IsAvailable)
        {
            return Array.Empty<ChunkNeighbour>();
        }

        var index = _neighbours ?? (_defaultScan ??= new ManagedVectorScan(_db));

        try
        {
            var generation = new VectorIndex(_db).ActiveGeneration();
            if (generation == null)
            {
                AutomatonDebug.Log("ConversationSearchService.NearestAsync: no vector generation is active yet; lexical only");
                return Array.Empty<ChunkNeighbour>();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(QueryEmbeddingTimeout);

            if (!await client.IsAvailableAsync(timeout.Token).ConfigureAwait(false))
            {
                AutomatonDebug.Log("ConversationSearchService.NearestAsync: the embedding server is not answering; lexical only");
                return Array.Empty<ChunkNeighbour>();
            }

            var embedded = await client.EmbedAsync(new[] { EmbeddingContract.QueryText(query) }, timeout.Token).ConfigureAwait(false);
            if (embedded.Count == 0)
            {
                return Array.Empty<ChunkNeighbour>();
            }

            return index.Nearest(embedded[0], generation.Value, projectId, source, k);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchService.NearestAsync: '{query}' fell back to lexical: {ex.Message}");
            return Array.Empty<ChunkNeighbour>();
        }
    }

    /// <summary>
    /// The visible piece of a semantic hit. No highlight markers: nothing in it is guaranteed to
    /// match a word of the query, which is the point.
    /// </summary>
    private static string Excerpt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "...";
    }

    private List<ConversationMessageHit> QueryMessageHits(string ftsQuery, int maxHits, string? projectId)
    {
        var sql = $@"
            SELECT ConversationId, ProjectId, Role, Timestamp,
                   bm25(ConversationSearch) AS Rank,
                   snippet(ConversationSearch, 6, '{HighlightStart}', '{HighlightEnd}', '...', 24) AS Snippet
            FROM ConversationSearch
            WHERE ConversationSearch MATCH @Query";

        var parameters = new List<SqliteParameter> { new("@Query", ftsQuery), new("@Limit", maxHits) };
        if (!string.IsNullOrEmpty(projectId))
        {
            sql += " AND ProjectId = @ProjectId";
            parameters.Add(new SqliteParameter("@ProjectId", projectId));
        }

        sql += " ORDER BY Rank LIMIT @Limit";
        return _db.Query(sql, parameters.ToArray()).Select(BuildMessageHit).Where(h => h != null).Select(h => h!).ToList();
    }

    private List<ConversationMessageHit> QueryLiteralMessageHits(string query, int maxHits, string? projectId)
    {
        // Only a window around the match is read back; whole bodies would pull megabytes to discard.
        var sql = @"
            SELECT ConversationId, ProjectId, Role, Timestamp, 0 AS Rank,
                   instr(lower(Content), lower(@Query)) AS MatchPos,
                   length(Content) AS TotalLength,
                   substr(Content, MAX(1, instr(lower(Content), lower(@Query)) - 60), length(@Query) + 160) AS Snippet
            FROM ConversationSearch
            WHERE instr(lower(Content), lower(@Query)) > 0";

        var parameters = new List<SqliteParameter> { new("@Query", query), new("@Limit", maxHits) };
        if (!string.IsNullOrEmpty(projectId))
        {
            sql += " AND ProjectId = @ProjectId";
            parameters.Add(new SqliteParameter("@ProjectId", projectId));
        }

        sql += " ORDER BY Timestamp DESC LIMIT @Limit";

        var hits = new List<ConversationMessageHit>();
        foreach (var row in _db.Query(sql, parameters.ToArray()))
        {
            var hit = BuildMessageHit(row);
            if (hit == null)
            {
                continue;
            }

            var matchPos = ConvertToDouble(row["MatchPos"]);
            var totalLength = ConvertToDouble(row["TotalLength"]);
            hit.MarkedSnippet = BuildMarkedLiteralSnippet(hit.MarkedSnippet, query, matchPos > 61, matchPos + query.Length + 100 < totalLength);
            hits.Add(hit);
        }

        return hits;
    }

    private static ConversationMessageHit? BuildMessageHit(Dictionary<string, object?> row)
    {
        var conversationId = row["ConversationId"] as string ?? string.Empty;
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return null;
        }

        return new ConversationMessageHit
        {
            ConversationId = conversationId,
            ProjectId = row["ProjectId"] as string,
            Role = row["Role"] as string ?? string.Empty,
            Timestamp = row["Timestamp"] as string ?? string.Empty,
            Rank = ConvertToDouble(row["Rank"]),
            MarkedSnippet = row["Snippet"] as string ?? string.Empty
        };
    }

    /// <summary>
    /// Wraps the matched term inside an already-windowed snippet and re-adds the ellipses the
    /// window lost. No whitespace collapsing: callers strip the markers to recover an exact
    /// substring of the message.
    /// </summary>
    private static string BuildMarkedLiteralSnippet(string window, string query, bool truncatedAtStart, bool truncatedAtEnd)
    {
        if (string.IsNullOrEmpty(window) || string.IsNullOrEmpty(query))
        {
            return window ?? string.Empty;
        }

        var index = window.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return window;
        }

        var marked = window[..index] + HighlightStart + window[index..(index + query.Length)] + HighlightEnd + window[(index + query.Length)..];
        if (truncatedAtStart)
        {
            marked = "..." + marked;
        }

        if (truncatedAtEnd)
        {
            marked += "...";
        }

        return marked;
    }

    private void AddSearchResults(string query, int maxResults, string? projectId, List<ConversationSearchResult> accumulator, bool dream)
    {
        var tableName = dream ? "DreamConversationSearch" : "ConversationSearch";
        var sourceTag = dream ? "dream" : "chat";

        void Add(IEnumerable<ConversationSearchResult> hits)
        {
            foreach (var hit in hits)
            {
                hit.Source = sourceTag;
                if (!accumulator.Any(r => r.ConversationId == hit.ConversationId && r.Source == hit.Source))
                {
                    accumulator.Add(hit);
                }
            }
        }

        var (ftsHits, needsOrFallback) = SearchWithFts(query, maxResults, projectId, tableName, excludeDreamChats: !dream);
        Add(ftsHits);

        // AND found nothing: retry with OR so terms can match across different messages.
        if (ftsHits.Count == 0 && needsOrFallback)
        {
            var (orHits, _) = SearchWithFts(BuildOrFallbackQuery(query.Split(' ', StringSplitOptions.RemoveEmptyEntries)), maxResults, projectId, tableName, excludeDreamChats: !dream);
            Add(orHits);
            if (orHits.Count > 0)
            {
                return;
            }
        }

        var have = accumulator.Count(r => r.Source == sourceTag);
        if (have < maxResults && (have == 0 || ShouldUseLiteralFallback(query)))
        {
            Add(SearchWithLiteralSubstring(query, maxResults - have, projectId, ftsHits, tableName, excludeDreamChats: !dream));
        }
    }

    private static string BuildOrFallbackQuery(string[] tokens)
    {
        var fallbackTokens = tokens
            .Select(t => t.Trim().Replace("\"", ""))
            .Where(t => t.Length > 0)
            .OrderByDescending(t => t.Any(char.IsDigit))
            .ThenByDescending(t => t.Length)
            .ThenBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Take(3);

        return string.Join(" OR ", fallbackTokens.Select(t => $"\"{t}\""));
    }

    /// <summary>
    /// The predicate that keeps dream-driver chats (full of [DREAM] injections) out of chat
    /// results. It reads the source through the attached alias, so the index never has to
    /// copy the flag and go stale.
    /// </summary>
    private static string ExcludeDreamChatsPredicate(string tableName) =>
        $@" AND NOT EXISTS (
            SELECT 1 FROM {SearchDatabase.SourceAlias}.ConversationState cs
            WHERE cs.SessionId = {tableName}.ConversationId AND cs.ExcludeFromDream = 1)";

    private (List<ConversationSearchResult> Results, bool NeedsOrFallback) SearchWithFts(string query, int maxResults, string? projectId, string tableName, bool excludeDreamChats)
    {
        var results = new List<ConversationSearchResult>();
        var needsOrFallback = false;
        try
        {
            var ftsQuery = FormatFtsQuery(query, out needsOrFallback);
            var sql = $@"
                SELECT ConversationId, SessionId, ThreadId, ProjectId, Role, Timestamp,
                       bm25({tableName}) AS Rank,
                       snippet({tableName}, 6, '[', ']', '...', 30) AS Snippet
                FROM {tableName}
                WHERE {tableName} MATCH @Query";

            var parameters = new List<SqliteParameter> { new("@Query", ftsQuery), new("@Limit", maxResults) };
            if (!string.IsNullOrEmpty(projectId))
            {
                sql += " AND ProjectId = @ProjectId";
                parameters.Add(new SqliteParameter("@ProjectId", projectId));
            }

            if (excludeDreamChats)
            {
                sql += ExcludeDreamChatsPredicate(tableName);
            }

            sql += " ORDER BY Rank LIMIT @Limit";

            foreach (var row in _db.Query(sql, parameters.ToArray()))
            {
                AddResultIfNew(results, row, row["Snippet"] as string ?? string.Empty, ConvertToDouble(row["Rank"]));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ConversationSearchService.SearchWithFts: {tableName} failed for '{query}': {ex.Message}");
        }

        return (results, needsOrFallback);
    }

    private List<ConversationSearchResult> SearchWithLiteralSubstring(string query, int maxResults, string? projectId, IEnumerable<ConversationSearchResult> existingResults, string tableName, bool excludeDreamChats)
    {
        var results = new List<ConversationSearchResult>();
        var excluded = existingResults.Select(r => r.ConversationId).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);

        var sql = $@"
            SELECT ConversationId, SessionId, ThreadId, ProjectId, Role, Timestamp,
                CASE
                    WHEN instr(lower(Content), lower(@Query)) > 51
                        THEN '...' || substr(Content, instr(lower(Content), lower(@Query)) - 50, length(@Query) + 100)
                    ELSE substr(Content, 1, length(@Query) + 100)
                END ||
                CASE
                    WHEN instr(lower(Content), lower(@Query)) + length(@Query) + 50 < length(Content) THEN '...'
                    ELSE ''
                END AS Snippet
            FROM {tableName}
            WHERE instr(lower(Content), lower(@Query)) > 0";

        var parameters = new List<SqliteParameter> { new("@Query", query), new("@Limit", Math.Max(maxResults * 5, maxResults)) };
        if (!string.IsNullOrEmpty(projectId))
        {
            sql += " AND ProjectId = @ProjectId";
            parameters.Add(new SqliteParameter("@ProjectId", projectId));
        }

        if (excludeDreamChats)
        {
            sql += ExcludeDreamChatsPredicate(tableName);
        }

        sql += " ORDER BY Timestamp DESC LIMIT @Limit";

        foreach (var row in _db.Query(sql, parameters.ToArray()))
        {
            var conversationId = row["ConversationId"] as string ?? string.Empty;
            if (excluded.Contains(conversationId))
            {
                continue;
            }

            AddResultIfNew(results, row, row["Snippet"] as string ?? string.Empty, 0);
            excluded.Add(conversationId);
            if (results.Count >= maxResults)
            {
                break;
            }
        }

        return results;
    }

    /// <summary>Formats a user query into valid FTS5 syntax.</summary>
    private static string FormatFtsQuery(string query, out bool needsOrFallback)
    {
        needsOrFallback = false;
        query = query.Trim();

        if (query.Contains(" AND ") || query.Contains(" OR ") || query.Contains(" NOT ") || query.StartsWith('"') || query.Contains('*'))
        {
            return query;
        }

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return query;
        }

        var cleanTokens = tokens.Select(t => $"\"{t.Replace("\"", "")}\"").ToList();
        if (tokens.Length == 1)
        {
            return cleanTokens[0];
        }

        needsOrFallback = true;
        return string.Join(" AND ", cleanTokens);
    }

    private static bool ShouldUseLiteralFallback(string query)
    {
        return !string.IsNullOrWhiteSpace(query)
            && (Regex.IsMatch(query, @"[.:/\\@_-]") || Regex.IsMatch(query, @"\d+\.\d+\.\d+\.\d+"));
    }

    private static void AddResultIfNew(List<ConversationSearchResult> results, Dictionary<string, object?> row, string snippet, double rank)
    {
        var conversationId = row["ConversationId"] as string ?? string.Empty;
        if (string.IsNullOrWhiteSpace(conversationId) || results.Any(r => r.ConversationId == conversationId))
        {
            return;
        }

        results.Add(new ConversationSearchResult
        {
            ConversationId = conversationId,
            SessionId = row["SessionId"] as string ?? string.Empty,
            ThreadId = row["ThreadId"] as string ?? string.Empty,
            ProjectId = row["ProjectId"] as string,
            Role = row["Role"] as string ?? string.Empty,
            Content = row.TryGetValue("Content", out var content) ? content as string ?? string.Empty : string.Empty,
            Timestamp = row["Timestamp"] as string ?? string.Empty,
            Rank = rank,
            Snippet = snippet
        });
    }

    private static double ConvertToDouble(object? value)
    {
        return value switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            string s when double.TryParse(s, out var parsed) => parsed,
            _ => 0
        };
    }

    /// <summary>The number of indexed conversations.</summary>
    public int GetIndexedCount()
    {
        return _db.IsAvailable ? (int)_db.ExecuteScalar<long>("SELECT COUNT(DISTINCT ConversationId) FROM ConversationSearch") : 0;
    }

    /// <summary>The number of indexed messages.</summary>
    public int GetTotalMessagesIndexed()
    {
        return _db.IsAvailable ? (int)_db.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationSearch") : 0;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

/// <summary>Result from a conversation search.</summary>
public class ConversationSearchResult
{
    public string ConversationId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ThreadId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Timestamp { get; set; } = string.Empty;
    public double Rank { get; set; }
    public string Snippet { get; set; } = string.Empty;

    /// <summary>"chat" or "dream" — which pool this result came from.</summary>
    public string Source { get; set; } = "chat";

    /// <summary>
    /// How this result was found: <see cref="MatchKinds.Lexical"/>, <see cref="MatchKinds.Semantic"/>
    /// or <see cref="MatchKinds.Both"/>. A reader needs it to weigh a result whose text does not
    /// contain a single word of the query.
    /// </summary>
    public string MatchKind { get; set; } = MatchKinds.Lexical;

    /// <summary>
    /// Cosine distance from the query, 0 to 2, lower being nearer. Null unless this was found by
    /// meaning. Kept separate from <see cref="Rank"/> rather than folded into it: bm25 is
    /// unbounded and negative and a distance is neither, so one field holding both would be a
    /// number nothing could interpret.
    /// </summary>
    public double? Distance { get; set; }
}

/// <summary>
/// A single matching message from <see cref="ConversationSearchService.SearchMessages"/>. Not
/// collapsed per conversation, so one conversation can produce many hits.
/// </summary>
public class ConversationMessageHit
{
    /// <summary>The indexed conversation key, which is the conversation's SessionId.</summary>
    public string ConversationId { get; set; } = string.Empty;

    public string? ProjectId { get; set; }

    public string Role { get; set; } = string.Empty;

    /// <summary>When the message was indexed, not when it was sent.</summary>
    public string Timestamp { get; set; } = string.Empty;

    /// <summary>BM25 rank; lower sorts first. Zero for literal-substring fallback hits.</summary>
    public double Rank { get; set; }

    /// <summary>Snippet with matched terms wrapped in the highlight markers.</summary>
    public string MarkedSnippet { get; set; } = string.Empty;

    /// <summary>How this hit was found; see <see cref="MatchKinds"/>.</summary>
    public string MatchKind { get; set; } = MatchKinds.Lexical;

    /// <summary>Cosine distance, when this was found by meaning. Null otherwise.</summary>
    public double? Distance { get; set; }

    /// <summary>
    /// The stored row this came from. A SessionId can resolve to more than one stored row, so
    /// knowing which removes a guess when the transcript is opened.
    /// </summary>
    public string StateId { get; set; } = string.Empty;

    /// <summary>
    /// The matched message's position in the transcript, or -1 when unknown.
    /// </summary>
    /// <remarks>
    /// A keyword hit is located in the transcript by finding its snippet as a verbatim substring,
    /// which works because FTS5 returns a contiguous run of the original text. A hit found by
    /// meaning has no such anchor - the query's words need not appear in it at all - so it
    /// carries its position instead, which is exact rather than inferred.
    /// </remarks>
    public int MessageIndex { get; set; } = -1;

    /// <summary>The matched message's id, when the index has one.</summary>
    public string? MessageId { get; set; }
}

/// <summary>Which conversation pool the remember/Search call should query.</summary>
public enum SearchSource
{
    Chats = 0,
    Dreams = 1,
    Both = 2
}
