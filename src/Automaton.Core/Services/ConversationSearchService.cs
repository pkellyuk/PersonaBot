using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Automaton.Core.Models;

namespace Automaton.Core.Services;

/// <summary>
/// Service for full-text search over conversation history using SQLite FTS5.
/// Maintains an FTS index that stays in sync with the ConversationState table.
/// </summary>
public sealed class ConversationSearchService : IDisposable
{
    private static readonly object _lock = new();
    private static ConversationSearchService? _instance;
    private static int _isInitialized;
    private bool _disposed;
    private readonly Channel<IndexWorkItem> _indexQueue;
    private readonly CancellationTokenSource _indexQueueCancellation = new();
    private readonly Task _indexQueueWorker;

    private readonly record struct IndexWorkItem(ConversationState? State, bool RebuildAll, bool IsDream)
    {
        public static IndexWorkItem ForConversation(ConversationState state) => new(state, false, false);
        public static IndexWorkItem ForDream(ConversationState state) => new(state, false, true);
        public static IndexWorkItem Rebuild() => new(null, true, false);
    }

    /// <summary>
    /// Gets the singleton instance.
    /// </summary>
    public static ConversationSearchService Instance
    {
        get
        {
            if (_instance == null)
            {
                lock (_lock)
                {
                    _instance ??= new ConversationSearchService();
                }
            }

            return _instance;
        }
    }

    /// <summary>
    /// Event raised when a conversation is indexed.
    /// </summary>
    public event Action<string, string>? OnConversationIndexed;

    private ConversationSearchService()
    {
        _indexQueue = Channel.CreateUnbounded<IndexWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        InitializeFtsTable();
        _indexQueueWorker = Task.Run(ProcessIndexQueueAsync);
    }

    /// <summary>
    /// Initializes the search service and hooks into conversation persistence events.
    /// Call this once at application startup to enable automatic indexing.
    /// </summary>
    public static void Initialize()
    {
        try
        {
            var instance = Instance;
            if (Interlocked.Exchange(ref _isInitialized, 1) == 1)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[ConversationSearchService] Initialize called more than once; existing subscription retained");
                return;
            }

            SystemEvents.OnConversationSaved += state =>
            {
                try
                {
                    instance.QueueConversationIndex(state);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ConversationSearchService] Index failed: {ex.Message}");
                }
            };

            SystemEvents.OnDreamConversationSaved += state =>
            {
                try
                {
                    instance.QueueDreamIndex(state);
                }
                catch (Exception ex)
                {
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ConversationSearchService] Dream index failed: {ex.Message}");
                }
            };

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[ConversationSearchService] Initialized and hooked into conversation persistence");
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ConversationSearchService] Initialization failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Initializes the FTS5 virtual table for conversation search.
    /// </summary>
    private void InitializeFtsTable()
    {
        try
        {
            var db = ConfigDatabase.Instance;

            // NOTE: FTS5 virtual tables cannot have CREATE INDEX applied to them
            // ("virtual tables may not be indexed" — SQLite rejects it). FTS5 builds
            // its own internal shadow tables (ConversationSearch_idx etc.) for query
            // acceleration, so an explicit index is both redundant and a hard error.
            // Earlier versions of this file had CREATE INDEX statements here that
            // threw silently, aborting any code that came after them in the same try
            // block — keep the block index-free.
            db.Execute(@"
                CREATE VIRTUAL TABLE IF NOT EXISTS ConversationSearch USING fts5(
                    ConversationId,
                    SessionId,
                    ThreadId,
                    ProjectId,
                    Role,
                    Content,
                    Timestamp,
                    tokenize='porter unicode61'
                )");

            // Parallel FTS table for dream mirrors. Identical schema and tokenizer
            // so the same query pipeline can target either source.
            db.Execute(@"
                CREATE VIRTUAL TABLE IF NOT EXISTS DreamConversationSearch USING fts5(
                    ConversationId,
                    SessionId,
                    ThreadId,
                    ProjectId,
                    Role,
                    Content,
                    Timestamp,
                    tokenize='porter unicode61'
                )");

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO, "[ConversationSearchService] FTS5 tables initialized (ConversationSearch + DreamConversationSearch)");

            BackfillDreamIndexIfEmpty(db);
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ConversationSearchService] FTS5 table initialization failed: {ex.Message}");
        }
    }

    /// <summary>
    /// One-shot backfill: if the dream FTS table is empty but DreamConversationState
    /// has rows (e.g. mirrors were written by an earlier build that pre-dated the FTS
    /// table), index every mirror from the normalized tables. Idempotent — runs on
    /// every startup but exits immediately once the FTS table has any content.
    /// </summary>
    private void BackfillDreamIndexIfEmpty(ConfigDatabase db)
    {
        AutomatonDebug.Log("ConversationSearchService.BackfillDreamIndexIfEmpty: Entry");

        try
        {
            var ftsCount = db.ExecuteScalar<long>("SELECT COUNT(*) FROM DreamConversationSearch");
            if (ftsCount > 0)
            {
                AutomatonDebug.Log($"ConversationSearchService.BackfillDreamIndexIfEmpty: Exit - FTS already populated ({ftsCount} rows)");
                return;
            }

            var mirrorRows = db.Query(@"
                SELECT Id, SessionId, ProjectId
                FROM DreamConversationState");

            if (mirrorRows.Count == 0)
            {
                AutomatonDebug.Log("ConversationSearchService.BackfillDreamIndexIfEmpty: Exit - no mirrors to backfill");
                return;
            }

            AutomatonDebug.Log($"ConversationSearchService.BackfillDreamIndexIfEmpty: Backfilling {mirrorRows.Count} mirror(s)");

            var indexedAt = DateTime.UtcNow.ToString("O");
            var totalMessages = 0;

            foreach (var mirrorRow in mirrorRows)
            {
                var stateId = mirrorRow["Id"] as string;
                if (string.IsNullOrWhiteSpace(stateId))
                {
                    continue;
                }

                var sessionId = mirrorRow["SessionId"] as string ?? stateId;
                var projectId = mirrorRow["ProjectId"] as string;

                var messageRows = db.Query(@"
                    SELECT Role, Content
                    FROM DreamConversationMessages
                    WHERE StateId = @StateId
                    ORDER BY MessageIndex ASC",
                    new Microsoft.Data.Sqlite.SqliteParameter("@StateId", stateId));

                foreach (var msg in messageRows)
                {
                    var role = msg["Role"] as string ?? string.Empty;
                    var content = msg["Content"] as string ?? string.Empty;

                    if (string.IsNullOrWhiteSpace(content))
                    {
                        continue;
                    }

                    if (content.Length > 100000)
                    {
                        content = content[..100000] + "... [truncated]";
                    }

                    db.Execute(@"
                        INSERT INTO DreamConversationSearch (ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp)
                        VALUES (@ConversationId, @SessionId, @ThreadId, @ProjectId, @Role, @Content, @Timestamp)",
                        new Microsoft.Data.Sqlite.SqliteParameter("@ConversationId", sessionId),
                        new Microsoft.Data.Sqlite.SqliteParameter("@SessionId", sessionId),
                        new Microsoft.Data.Sqlite.SqliteParameter("@ThreadId", sessionId),
                        new Microsoft.Data.Sqlite.SqliteParameter("@ProjectId", (object?)projectId ?? DBNull.Value),
                        new Microsoft.Data.Sqlite.SqliteParameter("@Role", role),
                        new Microsoft.Data.Sqlite.SqliteParameter("@Content", content),
                        new Microsoft.Data.Sqlite.SqliteParameter("@Timestamp", indexedAt));

                    totalMessages++;
                }
            }

            AutomatonDebug.Log($"ConversationSearchService.BackfillDreamIndexIfEmpty: Exit - indexed {totalMessages} message(s) across {mirrorRows.Count} mirror(s)");
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR, $"[ConversationSearchService] BackfillDreamIndexIfEmpty failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Indexes a conversation's messages for full-text search.
    /// </summary>
    public void IndexConversation(ConversationState state)
    {
        if (state == null)
        {
            return;
        }

        using (EnterLock("IndexConversation"))
        {
            IndexConversationLocked(state, dream: false);
        }
    }

    /// <summary>
    /// Indexes a dream mirror conversation into the dream FTS table.
    /// </summary>
    public void IndexDreamConversation(ConversationState state)
    {
        if (state == null)
        {
            return;
        }

        using (EnterLock("IndexDreamConversation"))
        {
            IndexConversationLocked(state, dream: true);
        }
    }

    public void QueueConversationIndex(ConversationState state)
    {
        if (state == null)
        {
            return;
        }

        if (!_indexQueue.Writer.TryWrite(IndexWorkItem.ForConversation(state)))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING,
                $"[ConversationSearchService] Failed to queue conversation index for {state.SessionId}");
        }
    }

    public void QueueDreamIndex(ConversationState state)
    {
        if (state == null)
        {
            return;
        }

        if (!_indexQueue.Writer.TryWrite(IndexWorkItem.ForDream(state)))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING,
                $"[ConversationSearchService] Failed to queue dream index for {state.SessionId}");
        }
    }

    public void RebuildIndexInBackground()
    {
        if (!_indexQueue.Writer.TryWrite(IndexWorkItem.Rebuild()))
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING,
                "[ConversationSearchService] Failed to queue full index rebuild");
        }
    }

    private void IndexConversationLocked(ConversationState state, bool dream)
    {
        var db = ConfigDatabase.Instance;
        var now = DateTime.UtcNow.ToString("O");
        var tableName = dream ? "DreamConversationSearch" : "ConversationSearch";

        try
        {
            db.Execute(
                $"DELETE FROM {tableName} WHERE ConversationId = @ConversationId",
                new SqliteParameter("@ConversationId", state.SessionId));

            foreach (var message in state.Messages ?? [])
            {
                if (message == null)
                {
                    continue;
                }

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

                db.Execute($@"
                    INSERT INTO {tableName} (ConversationId, SessionId, ThreadId, ProjectId, Role, Content, Timestamp)
                    VALUES (@ConversationId, @SessionId, @ThreadId, @ProjectId, @Role, @Content, @Timestamp)",
                    new SqliteParameter("@ConversationId", state.SessionId),
                    new SqliteParameter("@SessionId", state.SessionId),
                    new SqliteParameter("@ThreadId", state.SessionId),
                    new SqliteParameter("@ProjectId", state.ProjectId ?? (object)DBNull.Value),
                    new SqliteParameter("@Role", message.Role),
                    new SqliteParameter("@Content", content),
                    new SqliteParameter("@Timestamp", now));
            }

            OnConversationIndexed?.Invoke(state.SessionId, now);
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                $"[ConversationSearchService] Indexed {(dream ? "dream " : "")}conversation {state.SessionId} with {state.Messages?.Count ?? 0} messages");
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                $"[ConversationSearchService] Failed to index {(dream ? "dream " : "")}conversation: {ex.Message}");
        }
    }

    private async Task ProcessIndexQueueAsync()
    {
        try
        {
            await foreach (var item in _indexQueue.Reader.ReadAllAsync(_indexQueueCancellation.Token))
            {
                if (item.RebuildAll)
                {
                    RebuildIndex();
                    continue;
                }

                if (item.State != null)
                {
                    if (item.IsDream)
                    {
                        IndexDreamConversation(item.State);
                    }
                    else
                    {
                        IndexConversation(item.State);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                $"[ConversationSearchService] Background indexing worker failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Indexes a conversation by its ID and state ID.
    /// </summary>
    public void IndexConversationById(string conversationId, string? projectId = null)
    {
        try
        {
            var db = ConfigDatabase.Instance;
            var row = db.Query(
                    "SELECT State FROM ConversationState WHERE Id = @Id",
                    new SqliteParameter("@Id", conversationId))
                .FirstOrDefault();

            if (row != null && row["State"] is string json)
            {
                var state = JsonSerializer.Deserialize<ConversationState>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (state != null)
                {
                    IndexConversation(state);
                }
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                $"[ConversationSearchService] Failed to index conversation by ID: {ex.Message}");
        }
    }

    /// <summary>
    /// Searches conversation history for matching text. By default searches normal chats only;
    /// pass <paramref name="source"/> to target dream mirrors or both pools.
    /// </summary>
    // ---- Index lock instrumentation ------------------------------------
    //
    // Search and indexing share _lock, so a search cannot begin until any
    // in-flight index write has finished. This records who waited, for how
    // long, and how long the holder kept it. It logs ONLY when something is
    // actually slow, so it adds nothing to ordinary log volume - the last
    // investigation drowned in 100 lines/second of routine tracing.
    private const int SlowLockMs = 200;

    private static string DescribeCaller()
    {
        var t = Thread.CurrentThread;
        var kind = t.IsThreadPoolThread ? "pool" : (t.ManagedThreadId == 1 ? "MAIN/UI" : "dedicated");
        return $"{kind} thread #{t.ManagedThreadId}";
    }

    private static TimedLock EnterLock(string what) => new(what);

    private readonly struct TimedLock : IDisposable
    {
        private readonly string _what;
        private readonly long _acquired;

        public TimedLock(string what)
        {
            _what = what;
            var start = Stopwatch.GetTimestamp();
            Monitor.Enter(_lock);
            _acquired = Stopwatch.GetTimestamp();

            var waited = Ms(start, _acquired);
            if (waited >= SlowLockMs)
            {
                AutomatonDebug.LogWarning(
                    $"[IndexLock] {what} BLOCKED {waited}ms waiting for the index lock, on {DescribeCaller()}");
            }
        }

        public void Dispose()
        {
            var held = Ms(_acquired, Stopwatch.GetTimestamp());
            Monitor.Exit(_lock);
            if (held >= SlowLockMs)
            {
                AutomatonDebug.LogWarning(
                    $"[IndexLock] {_what} HELD the index lock {held}ms, on {DescribeCaller()}");
            }
        }

        private static long Ms(long from, long to) => (to - from) * 1000 / Stopwatch.Frequency;
    }

    public List<ConversationSearchResult> Search(string query, int maxResults = 10, string? projectId = null, SearchSource source = SearchSource.Chats)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[ConversationSearchService] Search: query='{query}', max={maxResults}, projectId='{projectId ?? "null"}', source={source}");

        using (EnterLock("Search"))
        {
            var db = ConfigDatabase.Instance;
            var results = new List<ConversationSearchResult>();

            try
            {
                if (source == SearchSource.Chats || source == SearchSource.Both)
                {
                    AddSearchResults(db, query, maxResults, projectId, results, dream: false);
                }

                if (source == SearchSource.Dreams || source == SearchSource.Both)
                {
                    var remaining = source == SearchSource.Both
                        ? Math.Max(0, maxResults - results.Count)
                        : maxResults;
                    if (remaining > 0)
                    {
                        AddSearchResults(db, query, remaining, projectId, results, dream: true);
                    }
                }

                AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                    $"[ConversationSearchService] Search for '{query}' returned {results.Count} conversations (source={source})");
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                    $"[ConversationSearchService] Search failed: {ex.Message}");
            }

            return results;
        }
    }

    /// <summary>
    /// Searches chat history and returns every matching message as its own hit instead of
    /// collapsing to one row per conversation the way <see cref="Search"/> does. The desktop
    /// search dialog groups these hits under a conversation header, so it needs the individual
    /// messages rather than a single best snippet.
    /// Matched terms in <see cref="ConversationMessageHit.MarkedSnippet"/> are wrapped in
    /// <see cref="HighlightStart"/>/<see cref="HighlightEnd"/> so callers can render them.
    /// </summary>
    public List<ConversationMessageHit> SearchMessages(string query, int maxHits = 500, string? projectId = null)
    {
        AutomatonDebug.Log($"ConversationSearchService.SearchMessages: Entry - query='{query}', maxHits={maxHits}, projectId='{projectId ?? "null"}'");

        if (string.IsNullOrWhiteSpace(query))
        {
            AutomatonDebug.Log("ConversationSearchService.SearchMessages: Exit - blank query");
            return [];
        }

        if (maxHits <= 0)
        {
            AutomatonDebug.Log($"ConversationSearchService.SearchMessages: Exit - non-positive maxHits={maxHits}");
            return [];
        }

        using (EnterLock("SearchMessages"))
        {
            var db = ConfigDatabase.Instance;
            var hits = new List<ConversationMessageHit>();

            try
            {
                var ftsQuery = FormatFtsQuery(query, out var needsOrFallback);
                hits = QueryMessageHits(db, ftsQuery, maxHits, projectId);
                AutomatonDebug.Log($"ConversationSearchService.SearchMessages: FTS pass returned {hits.Count} hit(s) for ftsQuery='{ftsQuery}'");

                if (hits.Count == 0 && needsOrFallback)
                {
                    var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var orQuery = BuildOrFallbackQuery(tokens);
                    hits = QueryMessageHits(db, orQuery, maxHits, projectId);
                    AutomatonDebug.Log($"ConversationSearchService.SearchMessages: OR fallback returned {hits.Count} hit(s) for orQuery='{orQuery}'");
                }

                if (hits.Count == 0)
                {
                    hits = QueryLiteralMessageHits(db, query, maxHits, projectId);
                    AutomatonDebug.Log($"ConversationSearchService.SearchMessages: Literal fallback returned {hits.Count} hit(s)");
                }
            }
            catch (Exception ex)
            {
                AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                    $"[ConversationSearchService] SearchMessages failed for '{query}': {ex.Message}");
            }

            AutomatonDebug.Log($"ConversationSearchService.SearchMessages: Exiting - {hits.Count} hit(s)");
            return hits;
        }
    }

    /// <summary>
    /// Marker wrapped around each matched term inside a hit snippet. Control characters are
    /// used so they cannot collide with real conversation text the way '[' or '&lt;b&gt;' would.
    /// </summary>
    public static readonly string HighlightStart = ((char)1).ToString();

    /// <summary>
    /// Closing counterpart to <see cref="HighlightStart"/>.
    /// </summary>
    public static readonly string HighlightEnd = ((char)2).ToString();

    private static List<ConversationMessageHit> QueryMessageHits(ConfigDatabase db, string ftsQuery, int maxHits, string? projectId)
    {
        var hits = new List<ConversationMessageHit>();

        var sql = $@"
            SELECT
                ConversationId,
                ProjectId,
                Role,
                Timestamp,
                bm25(ConversationSearch) as Rank,
                snippet(ConversationSearch, 5, '{HighlightStart}', '{HighlightEnd}', '...', 24) as Snippet
            FROM ConversationSearch
            WHERE ConversationSearch MATCH @Query";

        if (!string.IsNullOrEmpty(projectId))
        {
            sql += " AND ProjectId = @ProjectId";
        }

        sql += " ORDER BY Rank LIMIT @Limit";

        var parameters = new List<SqliteParameter>
        {
            new("@Query", ftsQuery),
            new("@Limit", maxHits)
        };

        if (!string.IsNullOrEmpty(projectId))
        {
            parameters.Add(new SqliteParameter("@ProjectId", projectId));
        }

        var rows = db.Query(sql, parameters.ToArray());
        foreach (var row in rows)
        {
            var hit = BuildMessageHit(row);
            if (hit != null)
            {
                hits.Add(hit);
            }
        }

        return hits;
    }

    private static List<ConversationMessageHit> QueryLiteralMessageHits(ConfigDatabase db, string query, int maxHits, string? projectId)
    {
        var hits = new List<ConversationMessageHit>();

        // Only a window around the match is read back. Indexed messages run to 100k characters
        // and this arm can return hundreds of rows, so selecting whole message bodies here
        // would pull tens of megabytes just to throw nearly all of it away.
        var sql = @"
            SELECT
                ConversationId,
                ProjectId,
                Role,
                Timestamp,
                0 as Rank,
                instr(lower(Content), lower(@Query)) as MatchPos,
                length(Content) as TotalLength,
                substr(Content, MAX(1, instr(lower(Content), lower(@Query)) - 60), length(@Query) + 160) as Snippet
            FROM ConversationSearch
            WHERE instr(lower(Content), lower(@Query)) > 0";

        if (!string.IsNullOrEmpty(projectId))
        {
            sql += " AND ProjectId = @ProjectId";
        }

        sql += " ORDER BY Timestamp DESC LIMIT @Limit";

        var parameters = new List<SqliteParameter>
        {
            new("@Query", query),
            new("@Limit", maxHits)
        };

        if (!string.IsNullOrEmpty(projectId))
        {
            parameters.Add(new SqliteParameter("@ProjectId", projectId));
        }

        var rows = db.Query(sql, parameters.ToArray());
        foreach (var row in rows)
        {
            var hit = BuildMessageHit(row);
            if (hit == null)
            {
                continue;
            }

            // The literal arm has no snippet() to mark matches, so mark the window SQL
            // returned to keep the shape identical to the FTS arm.
            var matchPos = ConvertToDouble(row["MatchPos"]);
            var totalLength = ConvertToDouble(row["TotalLength"]);

            hit.MarkedSnippet = BuildMarkedLiteralSnippet(
                hit.MarkedSnippet,
                query,
                truncatedAtStart: matchPos > 61,
                truncatedAtEnd: matchPos + query.Length + 100 < totalLength);

            hits.Add(hit);
        }

        return hits;
    }

    private static ConversationMessageHit? BuildMessageHit(Dictionary<string, object?> row)
    {
        if (row == null)
        {
            return null;
        }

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
    /// Wraps the matched term inside an already-windowed snippet, and re-adds the ellipses the
    /// window lost. Kept verbatim otherwise — no whitespace collapsing — because callers strip
    /// the markers and edge ellipses to recover an exact substring of the message, which is how
    /// the search dialog finds the matched message inside a loaded transcript.
    /// </summary>
    private static string BuildMarkedLiteralSnippet(string window, string query, bool truncatedAtStart, bool truncatedAtEnd)
    {
        if (string.IsNullOrEmpty(window))
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(query))
        {
            return window;
        }

        var index = window.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return window;
        }

        var marked = window[..index]
            + HighlightStart
            + window[index..(index + query.Length)]
            + HighlightEnd
            + window[(index + query.Length)..];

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

    private void AddSearchResults(ConfigDatabase db, string query, int maxResults, string? projectId, List<ConversationSearchResult> accumulator, bool dream)
    {
        var tableName = dream ? "DreamConversationSearch" : "ConversationSearch";
        var sourceTag = dream ? "dream" : "chat";

        var (ftsHits, needsOrFallback) = SearchWithFts(db, query, maxResults, projectId, tableName, excludeDreamChats: !dream);
        foreach (var hit in ftsHits)
        {
            hit.Source = sourceTag;
            if (!accumulator.Any(r => r.ConversationId == hit.ConversationId && r.Source == hit.Source))
            {
                accumulator.Add(hit);
            }
        }

        // When AND-connected terms find nothing, retry with OR so terms can match
        // across different message rows. This adds a second FTS scan but only when
        // necessary. The OR arm is kept out of the primary query to avoid BM25/snippet
        // overhead on thousands of rows from common term matches.
        if (ftsHits.Count == 0 && needsOrFallback)
        {
            var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var orQuery = BuildOrFallbackQuery(tokens);
            var (orHits, _) = SearchWithFts(db, orQuery, maxResults, projectId, tableName, excludeDreamChats: !dream);
            foreach (var hit in orHits)
            {
                hit.Source = sourceTag;
                if (!accumulator.Any(r => r.ConversationId == hit.ConversationId && r.Source == hit.Source))
                {
                    accumulator.Add(hit);
                }
            }

            if (orHits.Count > 0)
            {
                return; // OR fallback found results, skip literal fallback
            }
        }

        var shouldTryLiteralFallback = accumulator.Count(r => r.Source == sourceTag) == 0 || ShouldUseLiteralFallback(query);
        if (accumulator.Count(r => r.Source == sourceTag) < maxResults && shouldTryLiteralFallback)
        {
            var remaining = maxResults - accumulator.Count(r => r.Source == sourceTag);
            var literalHits = SearchWithLiteralSubstring(db, query, remaining, projectId, ftsHits, tableName, excludeDreamChats: !dream);
            foreach (var hit in literalHits)
            {
                hit.Source = sourceTag;
                if (!accumulator.Any(r => r.ConversationId == hit.ConversationId && r.Source == hit.Source))
                {
                    accumulator.Add(hit);
                }
            }
        }
    }

    private static string BuildOrFallbackQuery(string[] tokens)
    {
        // Broad OR searches over many common words are the slow path for remote
        // remember queries. Keep the automatic fallback focused; callers can still
        // pass explicit OR syntax when they really want a broad search.
        var fallbackTokens = tokens
            .Select(t => t.Trim().Replace("\"", ""))
            .Where(t => t.Length > 0)
            .OrderByDescending(t => t.Any(char.IsDigit))
            .ThenByDescending(t => t.Length)
            .ThenBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Take(3);

        return string.Join(" OR ", fallbackTokens.Select(t => $"\"{t}\""));
    }

    private (List<ConversationSearchResult> Results, bool NeedsOrFallback) SearchWithFts(ConfigDatabase db, string query, int maxResults, string? projectId, string tableName, bool excludeDreamChats)
    {
        var results = new List<ConversationSearchResult>();
        var needsOrFallback = false;
        try
        {
            var ftsQuery = FormatFtsQuery(query, out needsOrFallback);

            var sql = $@"
                SELECT
                    ConversationId,
                    SessionId,
                    ThreadId,
                    ProjectId,
                    Role,
                    Timestamp,
                    bm25({tableName}) as Rank,
                    snippet({tableName}, 5, '[', ']', '...', 30) as Snippet
                FROM {tableName}
                WHERE {tableName} MATCH @Query";

            if (!string.IsNullOrEmpty(projectId))
            {
                sql += " AND ProjectId = @ProjectId";
            }

            // Filter out chats marked ExcludeFromDream — these are the dream-driver chats
            // themselves (full of [DREAM] injections and dream tool traffic) and would
            // recursively pollute future curation. Only applied when searching the chats
            // pool; dream mirrors don't carry this flag.
            if (excludeDreamChats)
            {
                sql += $@" AND NOT EXISTS (
                    SELECT 1 FROM ConversationState cs
                    WHERE cs.SessionId = {tableName}.ConversationId
                      AND cs.ExcludeFromDream = 1)";
            }

            sql += " ORDER BY Rank LIMIT @Limit";

            var parameters = new List<SqliteParameter>
            {
                new("@Query", ftsQuery),
                new("@Limit", maxResults)
            };

            if (!string.IsNullOrEmpty(projectId))
            {
                parameters.Add(new SqliteParameter("@ProjectId", projectId));
            }

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                $"[ConversationSearchService] Executing FTS search on {tableName}: query='{query}', ftsQuery='{ftsQuery}', projectId='{projectId ?? "null"}'");

            var rows = db.Query(sql, parameters.ToArray());
            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                $"[ConversationSearchService] FTS query on {tableName} returned {rows.Count} rows");

            foreach (var row in rows)
            {
                AddResultIfNew(results, row, row["Snippet"] as string ?? string.Empty, ConvertToDouble(row["Rank"]));
            }
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING,
                $"[ConversationSearchService] FTS search on {tableName} failed for '{query}': {ex.Message}");
        }

        return (results, needsOrFallback);
    }

    private List<ConversationSearchResult> SearchWithLiteralSubstring(
        ConfigDatabase db,
        string query,
        int maxResults,
        string? projectId,
        IEnumerable<ConversationSearchResult> existingResults,
        string tableName,
        bool excludeDreamChats)
    {
        var results = new List<ConversationSearchResult>();
        var excludedConversationIds = existingResults
            .Select(r => r.ConversationId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);

        var sql = $@"
            SELECT
                ConversationId,
                SessionId,
                ThreadId,
                ProjectId,
                Role,
                Timestamp,
                CASE
                    WHEN instr(lower(Content), lower(@Query)) > 51
                        THEN '...' || substr(Content, instr(lower(Content), lower(@Query)) - 50, length(@Query) + 100)
                    ELSE substr(Content, 1, length(@Query) + 100)
                END ||
                CASE
                    WHEN instr(lower(Content), lower(@Query)) + length(@Query) + 50 < length(Content)
                        THEN '...'
                    ELSE ''
                END as Snippet
            FROM {tableName}
            WHERE instr(lower(Content), lower(@Query)) > 0";

        if (!string.IsNullOrEmpty(projectId))
        {
            sql += " AND ProjectId = @ProjectId";
        }

        if (excludeDreamChats)
        {
            sql += $@" AND NOT EXISTS (
                SELECT 1 FROM ConversationState cs
                WHERE cs.SessionId = {tableName}.ConversationId
                  AND cs.ExcludeFromDream = 1)";
        }

        sql += " ORDER BY Timestamp DESC LIMIT @Limit";

        var parameters = new List<SqliteParameter>
        {
            new("@Query", query),
            new("@Limit", Math.Max(maxResults * 5, maxResults))
        };

        if (!string.IsNullOrEmpty(projectId))
        {
            parameters.Add(new SqliteParameter("@ProjectId", projectId));
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[ConversationSearchService] Executing literal fallback search on {tableName}: query='{query}', projectId='{projectId ?? "null"}'");

        var rows = db.Query(sql, parameters.ToArray());
        foreach (var row in rows)
        {
            var conversationId = row["ConversationId"] as string ?? string.Empty;
            if (excludedConversationIds.Contains(conversationId))
            {
                continue;
            }

            AddResultIfNew(results, row, row["Snippet"] as string ?? string.Empty, 0);
            excludedConversationIds.Add(conversationId);

            if (results.Count >= maxResults)
            {
                break;
            }
        }

        AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
            $"[ConversationSearchService] Literal fallback returned {results.Count} rows");

        return results;
    }

    /// <summary>
    /// Formats a user query into valid FTS5 syntax.
    /// </summary>
    private static string FormatFtsQuery(string query, out bool needsOrFallback)
    {
        needsOrFallback = false;
        query = query.Trim();

        if (query.Contains(" AND ") || query.Contains(" OR ") ||
            query.Contains(" NOT ") || query.StartsWith("\"") || query.Contains("*"))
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

        // AND-connect terms. Multi-word queries like "relay ssh password"
        // become "relay" AND "ssh" AND "password" — terms can match across
        // different message rows in the same conversation.
        // If this returns nothing, the caller retries with OR.
        needsOrFallback = true;
        return string.Join(" AND ", cleanTokens);
    }

    private static bool ShouldUseLiteralFallback(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        return Regex.IsMatch(query, @"[.:/\\@_-]") || Regex.IsMatch(query, @"\d+\.\d+\.\d+\.\d+");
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

    private static string BuildLiteralSnippet(string content, string query)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var index = content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return TruncateSnippet(content, 0, Math.Min(content.Length, 140));
        }

        var start = Math.Max(0, index - 50);
        var end = Math.Min(content.Length, index + query.Length + 50);
        return TruncateSnippet(content, start, end);
    }

    private static string TruncateSnippet(string content, int start, int end)
    {
        var snippet = content[start..end].Replace("\r", " ").Replace("\n", " ").Trim();
        if (start > 0)
        {
            snippet = "..." + snippet;
        }

        if (end < content.Length)
        {
            snippet += "...";
        }

        return snippet;
    }

    /// <summary>
    /// Gets the total number of indexed conversations.
    /// </summary>
    public int GetIndexedCount()
    {
        var db = ConfigDatabase.Instance;
        var result = db.ExecuteScalar<long>("SELECT COUNT(DISTINCT ConversationId) FROM ConversationSearch");
        return (int)result;
    }

    /// <summary>
    /// Gets the total number of indexed messages.
    /// </summary>
    public int GetTotalMessagesIndexed()
    {
        var db = ConfigDatabase.Instance;
        var result = db.ExecuteScalar<long>("SELECT COUNT(*) FROM ConversationSearch");
        return (int)result;
    }

    /// <summary>
    /// Rebuilds the entire FTS index from all stored conversations.
    /// Useful for maintenance or after data migration.
    /// </summary>
    public void RebuildIndex()
    {
        using (EnterLock("RebuildIndex"))
        {
            RebuildIndexLocked();
        }
    }

    private void RebuildIndexLocked()
    {
        var db = ConfigDatabase.Instance;

        try
        {
            db.Execute("DELETE FROM ConversationSearch");
            var rows = db.Query("SELECT Id, ProjectId, State FROM ConversationState");

            foreach (var row in rows)
            {
                var stateId = row["Id"] as string;
                var stateJson = row["State"] as string;

                if (string.IsNullOrEmpty(stateId) || string.IsNullOrEmpty(stateJson))
                {
                    continue;
                }

                try
                {
                    var state = JsonSerializer.Deserialize<ConversationState>(stateJson, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

                    if (state != null)
                    {
                        IndexConversationLocked(state, dream: false);
                    }
                }
                catch (Exception ex)
                {
                    AutomatonDebug.Log(AutomatonDebug.DEBUG_WARNING,
                        $"[ConversationSearchService] Failed to deserialize conversation {stateId}: {ex.Message}");
                }
            }

            AutomatonDebug.Log(AutomatonDebug.DEBUG_INFO,
                $"[ConversationSearchService] Index rebuilt with {GetIndexedCount()} conversations");
        }
        catch (Exception ex)
        {
            AutomatonDebug.Log(AutomatonDebug.DEBUG_ERROR,
                $"[ConversationSearchService] Failed to rebuild index: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes a conversation from the search index.
    /// </summary>
    public void RemoveFromIndex(string conversationId)
    {
        using (EnterLock("RemoveFromIndex"))
        {
            var db = ConfigDatabase.Instance;
            db.Execute(
                "DELETE FROM ConversationSearch WHERE ConversationId = @ConversationId",
                new SqliteParameter("@ConversationId", conversationId));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _indexQueue.Writer.TryComplete();
        _indexQueueCancellation.Cancel();
    }
}

/// <summary>
/// Result from a conversation search.
/// </summary>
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

    /// <summary>
    /// "chat" or "dream" — which pool this result came from.
    /// </summary>
    public string Source { get; set; } = "chat";
}

/// <summary>
/// A single matching message from <see cref="ConversationSearchService.SearchMessages"/>.
/// Unlike <see cref="ConversationSearchResult"/> these are not collapsed per conversation,
/// so one conversation can produce many hits.
/// </summary>
public class ConversationMessageHit
{
    /// <summary>
    /// The indexed conversation key, which is the conversation's SessionId.
    /// </summary>
    public string ConversationId { get; set; } = string.Empty;

    public string? ProjectId { get; set; }

    public string Role { get; set; } = string.Empty;

    /// <summary>
    /// When the message was indexed, not when it was sent — the FTS table stores the
    /// indexing time for every row of a conversation.
    /// </summary>
    public string Timestamp { get; set; } = string.Empty;

    /// <summary>
    /// BM25 rank; lower sorts first. Zero for literal-substring fallback hits.
    /// </summary>
    public double Rank { get; set; }

    /// <summary>
    /// Snippet with matched terms wrapped in <see cref="ConversationSearchService.HighlightStart"/>
    /// and <see cref="ConversationSearchService.HighlightEnd"/>.
    /// </summary>
    public string MarkedSnippet { get; set; } = string.Empty;
}

/// <summary>
/// Which conversation pool the remember/Search call should query.
/// </summary>
public enum SearchSource
{
    Chats = 0,
    Dreams = 1,
    Both = 2
}
